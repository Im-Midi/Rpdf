using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Rpdf.Core.Pdf;

public sealed class ExtractedTextSpan
{
    public double X { get; set; }
    public double Y { get; set; } // Top-down Y from page top
    public double Width { get; set; }
    public double FontSize { get; set; }
    public string Text { get; set; } = string.Empty;
    public string FontName { get; set; } = "等线";
    public bool IsBold { get; set; }
    public bool IsItalic { get; set; }
    public uint ColorRgb { get; set; } = 0x2B2A28;
    public int Order { get; set; }
}

public sealed class ExtractedLine
{
    public double X1 { get; set; }
    public double Y1 { get; set; }
    public double X2 { get; set; }
    public double Y2 { get; set; }
    public bool IsHorizontal => Math.Abs(Y1 - Y2) <= 1.5 && Math.Abs(X2 - X1) >= 8.0;
    public bool IsVertical => Math.Abs(X1 - X2) <= 1.5 && Math.Abs(Y2 - Y1) >= 6.0;
}

public sealed class ExtractedImage
{
    public double X { get; set; }
    public double Y { get; set; }
    public double WidthPt { get; set; }
    public double HeightPt { get; set; }
    public int PixelWidth { get; set; }
    public int PixelHeight { get; set; }
    public byte[] ImageBytes { get; set; } = [];
    public string MimeType { get; set; } = "image/png";
}

public sealed class PageExtractResult
{
    public int PageNumber { get; init; }
    public double WidthPt { get; init; }
    public double HeightPt { get; init; }
    public List<ExtractedTextSpan> TextSpans { get; } = [];
    public List<ExtractedLine> Lines { get; } = [];
    public List<ExtractedImage> Images { get; } = [];
}

public static class PdfContentExtractor
{
    private readonly struct Matrix2D
    {
        public readonly double A, B, C, D, E, F;

        public Matrix2D(double a, double b, double c, double d, double e, double f)
        {
            A = a; B = b; C = c; D = d; E = e; F = f;
        }

        public static readonly Matrix2D Identity = new(1, 0, 0, 1, 0, 0);

        public static Matrix2D Multiply(in Matrix2D m1, in Matrix2D m2) => new(
            m1.A * m2.A + m1.B * m2.C,
            m1.A * m2.B + m1.B * m2.D,
            m1.C * m2.A + m1.D * m2.C,
            m1.C * m2.B + m1.D * m2.D,
            m1.E * m2.A + m1.F * m2.C + m2.E,
            m1.E * m2.B + m1.F * m2.D + m2.F);

        public (double X, double Y) Transform(double x, double y) =>
            (A * x + C * y + E, B * x + D * y + F);
    }

    private sealed class GraphicsState
    {
        public Matrix2D Ctm = Matrix2D.Identity;
        public string FontKey = string.Empty;
        public double FontSize = 11;
        public double CharSpace = 0;
        public double WordSpace = 0;
        public double HorizScale = 100;
        public double Leading = 0;
        public double Rise = 0;
        public uint FillRgb = 0x2B2A28;

        public GraphicsState Clone() => (GraphicsState)MemberwiseClone();
    }

    private sealed class ExtractContext
    {
        public required PdfDocumentParser Doc;
        public required PageExtractResult Result;
        public required double CropMinX;
        public required double CropMaxY;
        public int SpanOrder;
        public int FormDepth;
    }

    public static PageExtractResult ExtractPage(PdfDocumentParser doc, PdfPageNode page)
    {
        double[] box = page.CropBox;
        double widthPt = Math.Max(1, box[2] - box[0]);
        double heightPt = Math.Max(1, box[3] - box[1]);

        var result = new PageExtractResult
        {
            PageNumber = page.PageNumber,
            WidthPt = widthPt,
            HeightPt = heightPt
        };

        byte[] contentBytes = CombinePageContents(doc, page);
        if (contentBytes.Length == 0)
            return result;

        var ctx = new ExtractContext
        {
            Doc = doc,
            Result = result,
            CropMinX = box[0],
            CropMaxY = box[3]
        };

        var fontCache = BuildFontCache(doc, page.Resources);
        ProcessContentStream(contentBytes, page.Resources, fontCache, Matrix2D.Identity, ctx);
        return result;
    }

    private static byte[] CombinePageContents(PdfDocumentParser doc, PdfPageNode page)
    {
        var contentsObj = doc.Resolve(page.Dict.Get("Contents"));
        if (contentsObj == null) return [];

        using var ms = new MemoryStream();
        if (contentsObj is PdfStream single)
        {
            byte[] b = doc.DecodeStream(single);
            ms.Write(b, 0, b.Length);
        }
        else if (contentsObj is PdfArray arr)
        {
            foreach (var item in arr.Items)
            {
                if (doc.Resolve(item) is PdfStream stm)
                {
                    byte[] b = doc.DecodeStream(stm);
                    ms.Write(b, 0, b.Length);
                    ms.WriteByte((byte)'\n');
                }
            }
        }
        return ms.ToArray();
    }

    private static Dictionary<string, PdfFontInfo> BuildFontCache(PdfDocumentParser doc, PdfDict resources)
    {
        var cache = new Dictionary<string, PdfFontInfo>(StringComparer.Ordinal);
        if (doc.Resolve(resources.Get("Font")) is not PdfDict fontsDict)
            return cache;

        foreach (var kv in fontsDict.Entries)
        {
            if (doc.Resolve(kv.Value) is PdfDict fDict)
            {
                cache[kv.Key] = PdfFontDecoder.BuildFont(fDict, doc);
            }
        }
        return cache;
    }

    private static void ProcessContentStream(
        byte[] contentBytes,
        PdfDict resources,
        Dictionary<string, PdfFontInfo> fonts,
        Matrix2D initialCtm,
        ExtractContext ctx)
    {
        var lexer = new PdfLexer(contentBytes, 0);
        var operands = new List<PdfObject>(16);
        var stack = new Stack<GraphicsState>();
        var gs = new GraphicsState { Ctm = initialCtm };

        Matrix2D tm = Matrix2D.Identity;
        Matrix2D tlm = Matrix2D.Identity;
        bool inText = false;

        var pathPoints = new List<(double X, double Y)>();
        var pathRects = new List<(double X, double Y, double W, double H)>();
        double curX = 0, curY = 0;

        while (true)
        {
            var obj = lexer.ReadObject(contentStreamMode: true);
            if (obj == null)
            {
                if (lexer.Position >= lexer.Length) break;
                continue;
            }

            if (obj is not PdfOperator op)
            {
                operands.Add(obj);
                continue;
            }

            switch (op.Name)
            {
                case "BI":
                    lexer.SkipInlineImage();
                    break;
                case "q":
                    stack.Push(gs.Clone());
                    break;
                case "Q":
                    if (stack.Count > 0) gs = stack.Pop();
                    break;
                case "cm":
                    if (operands.Count >= 6)
                    {
                        var m = new Matrix2D(
                            operands[^6].AsDouble(), operands[^5].AsDouble(),
                            operands[^4].AsDouble(), operands[^3].AsDouble(),
                            operands[^2].AsDouble(), operands[^1].AsDouble());
                        gs.Ctm = Matrix2D.Multiply(m, gs.Ctm);
                    }
                    break;
                case "rg":
                    if (operands.Count >= 3)
                        gs.FillRgb = RgbFromDoubles(operands[^3].AsDouble(), operands[^2].AsDouble(), operands[^1].AsDouble());
                    break;
                case "g":
                    if (operands.Count >= 1)
                    {
                        double gv = operands[^1].AsDouble();
                        gs.FillRgb = RgbFromDoubles(gv, gv, gv);
                    }
                    break;
                case "k":
                    if (operands.Count >= 4)
                    {
                        double c = operands[^4].AsDouble();
                        double m = operands[^3].AsDouble();
                        double y = operands[^2].AsDouble();
                        double k = operands[^1].AsDouble();
                        gs.FillRgb = RgbFromDoubles((1 - c) * (1 - k), (1 - m) * (1 - k), (1 - y) * (1 - k));
                    }
                    break;
                case "BT":
                    inText = true;
                    tm = Matrix2D.Identity;
                    tlm = Matrix2D.Identity;
                    break;
                case "ET":
                    inText = false;
                    break;
                case "Tf":
                    if (operands.Count >= 2 && operands[^2] is PdfName fn)
                    {
                        gs.FontKey = fn.Value;
                        gs.FontSize = Math.Abs(operands[^1].AsDouble(11));
                    }
                    break;
                case "Tc":
                    if (operands.Count >= 1) gs.CharSpace = operands[^1].AsDouble();
                    break;
                case "Tw":
                    if (operands.Count >= 1) gs.WordSpace = operands[^1].AsDouble();
                    break;
                case "Tz":
                    if (operands.Count >= 1) gs.HorizScale = operands[^1].AsDouble(100);
                    break;
                case "TL":
                    if (operands.Count >= 1) gs.Leading = operands[^1].AsDouble();
                    break;
                case "Ts":
                    if (operands.Count >= 1) gs.Rise = operands[^1].AsDouble();
                    break;
                case "Tm":
                    if (operands.Count >= 6)
                    {
                        tm = new Matrix2D(
                            operands[^6].AsDouble(), operands[^5].AsDouble(),
                            operands[^4].AsDouble(), operands[^3].AsDouble(),
                            operands[^2].AsDouble(), operands[^1].AsDouble());
                        tlm = tm;
                    }
                    break;
                case "Td":
                    if (operands.Count >= 2)
                    {
                        var t = new Matrix2D(1, 0, 0, 1, operands[^2].AsDouble(), operands[^1].AsDouble());
                        tlm = Matrix2D.Multiply(t, tlm);
                        tm = tlm;
                    }
                    break;
                case "TD":
                    if (operands.Count >= 2)
                    {
                        double ty = operands[^1].AsDouble();
                        gs.Leading = -ty;
                        var t = new Matrix2D(1, 0, 0, 1, operands[^2].AsDouble(), ty);
                        tlm = Matrix2D.Multiply(t, tlm);
                        tm = tlm;
                    }
                    break;
                case "T*":
                    {
                        var t = new Matrix2D(1, 0, 0, 1, 0, -gs.Leading);
                        tlm = Matrix2D.Multiply(t, tlm);
                        tm = tlm;
                    }
                    break;
                case "Tj":
                    if (inText && operands.Count >= 1 && operands[^1] is PdfString ps)
                        EmitTextString(ps, gs, ref tm, fonts, ctx);
                    break;
                case "'":
                    if (inText && operands.Count >= 1 && operands[^1] is PdfString psQuote)
                    {
                        var t = new Matrix2D(1, 0, 0, 1, 0, -gs.Leading);
                        tlm = Matrix2D.Multiply(t, tlm);
                        tm = tlm;
                        EmitTextString(psQuote, gs, ref tm, fonts, ctx);
                    }
                    break;
                case "\"":
                    if (inText && operands.Count >= 3 && operands[^1] is PdfString psDQuote)
                    {
                        gs.WordSpace = operands[^3].AsDouble();
                        gs.CharSpace = operands[^2].AsDouble();
                        var t = new Matrix2D(1, 0, 0, 1, 0, -gs.Leading);
                        tlm = Matrix2D.Multiply(t, tlm);
                        tm = tlm;
                        EmitTextString(psDQuote, gs, ref tm, fonts, ctx);
                    }
                    break;
                case "TJ":
                    if (inText && operands.Count >= 1 && operands[^1] is PdfArray tjArr)
                    {
                        foreach (var item in tjArr.Items)
                        {
                            if (item is PdfString sItem)
                            {
                                EmitTextString(sItem, gs, ref tm, fonts, ctx);
                            }
                            else if (item is PdfInt or PdfReal)
                            {
                                double kern = item.AsDouble();
                                double tx = (-kern / 1000.0) * gs.FontSize * (gs.HorizScale / 100.0);
                                tm = Matrix2D.Multiply(new Matrix2D(1, 0, 0, 1, tx, 0), tm);
                            }
                        }
                    }
                    break;
                case "m":
                    if (operands.Count >= 2)
                    {
                        curX = operands[^2].AsDouble();
                        curY = operands[^1].AsDouble();
                        pathPoints.Add((curX, curY));
                    }
                    break;
                case "l":
                    if (operands.Count >= 2)
                    {
                        double nx = operands[^2].AsDouble();
                        double ny = operands[^1].AsDouble();
                        pathPoints.Add((curX, curY));
                        pathPoints.Add((nx, ny));
                        curX = nx;
                        curY = ny;
                    }
                    break;
                case "re":
                    if (operands.Count >= 4)
                    {
                        pathRects.Add((
                            operands[^4].AsDouble(), operands[^3].AsDouble(),
                            operands[^2].AsDouble(), operands[^1].AsDouble()));
                    }
                    break;
                case "S" or "s" or "B" or "B*" or "b" or "b*":
                    FlushPathLines(pathPoints, pathRects, gs.Ctm, stroke: true, ctx);
                    pathPoints.Clear();
                    pathRects.Clear();
                    break;
                case "f" or "F" or "f*":
                    FlushPathLines(pathPoints, pathRects, gs.Ctm, stroke: false, ctx);
                    pathPoints.Clear();
                    pathRects.Clear();
                    break;
                case "n":
                    pathPoints.Clear();
                    pathRects.Clear();
                    break;
                case "Do":
                    if (operands.Count >= 1 && operands[^1] is PdfName xName)
                        InvokeXObject(xName.Value, resources, gs.Ctm, ctx);
                    break;
            }

            operands.Clear();
        }
    }

    private static void EmitTextString(
        PdfString ps,
        GraphicsState gs,
        ref Matrix2D tm,
        Dictionary<string, PdfFontInfo> fonts,
        ExtractContext ctx)
    {
        if (!fonts.TryGetValue(gs.FontKey, out var fontInfo))
        {
            fontInfo = new PdfFontInfo();
        }

        var (decodedText, widthIn1000Em) = fontInfo.DecodeAndMeasure(ps.RawBytes);
        double scale = gs.HorizScale / 100.0;
        double advanceX = (widthIn1000Em / 1000.0 * gs.FontSize) * scale;
        if (decodedText.Length > 0)
            advanceX += gs.CharSpace * decodedText.Length * scale;

        if (!string.IsNullOrEmpty(decodedText) && !string.IsNullOrWhiteSpace(decodedText.Replace('\u00A0', ' ')))
        {
            var trm = Matrix2D.Multiply(tm, gs.Ctm);
            double x = trm.E - ctx.CropMinX;
            double yTopDown = ctx.CropMaxY - trm.F;
            double effSize = Math.Sqrt(trm.A * trm.A + trm.B * trm.B) * gs.FontSize;
            if (effSize < 1) effSize = Math.Abs(gs.FontSize);
            double effWidth = Math.Abs(advanceX * Math.Sqrt(gs.Ctm.A * gs.Ctm.A + gs.Ctm.B * gs.Ctm.B));

            ctx.Result.TextSpans.Add(new ExtractedTextSpan
            {
                X = x,
                Y = yTopDown,
                Width = effWidth,
                FontSize = effSize,
                Text = CleanControlChars(decodedText),
                FontName = NormalizeDisplayFontName(fontInfo.BaseFont),
                IsBold = fontInfo.IsBold,
                IsItalic = fontInfo.IsItalic,
                ColorRgb = gs.FillRgb,
                Order = ctx.SpanOrder++
            });
        }

        tm = Matrix2D.Multiply(new Matrix2D(1, 0, 0, 1, advanceX, 0), tm);
    }

    private static void FlushPathLines(
        List<(double X, double Y)> points,
        List<(double X, double Y, double W, double H)> rects,
        Matrix2D ctm,
        bool stroke,
        ExtractContext ctx)
    {
        if (stroke)
        {
            for (int i = 0; i + 1 < points.Count; i += 2)
            {
                var p1 = ctm.Transform(points[i].X, points[i].Y);
                var p2 = ctm.Transform(points[i + 1].X, points[i + 1].Y);
                AddLine(p1.X, p1.Y, p2.X, p2.Y, ctx);
            }
        }

        foreach (var (rx, ry, rw, rh) in rects)
        {
            var p1 = ctm.Transform(rx, ry);
            var p2 = ctm.Transform(rx + rw, ry + rh);
            double minX = Math.Min(p1.X, p2.X);
            double maxX = Math.Max(p1.X, p2.X);
            double minY = Math.Min(p1.Y, p2.Y);
            double maxY = Math.Max(p1.Y, p2.Y);
            double w = maxX - minX;
            double h = maxY - minY;

            if (stroke && w >= 6 && h >= 6)
            {
                AddLine(minX, minY, maxX, minY, ctx);
                AddLine(minX, maxY, maxX, maxY, ctx);
                AddLine(minX, minY, minX, maxY, ctx);
                AddLine(maxX, minY, maxX, maxY, ctx);
            }
            else if (!stroke)
            {
                // Thin filled rectangles are commonly used as table borders/rules
                if (h > 0 && h <= 3.0 && w >= 12.0)
                    AddLine(minX, (minY + maxY) * 0.5, maxX, (minY + maxY) * 0.5, ctx);
                else if (w > 0 && w <= 3.0 && h >= 10.0)
                    AddLine((minX + maxX) * 0.5, minY, (minX + maxX) * 0.5, maxY, ctx);
            }
        }
    }

    private static void AddLine(double x1, double y1, double x2, double y2, ExtractContext ctx)
    {
        var line = new ExtractedLine
        {
            X1 = x1 - ctx.CropMinX,
            Y1 = ctx.CropMaxY - y1,
            X2 = x2 - ctx.CropMinX,
            Y2 = ctx.CropMaxY - y2
        };
        if (line.IsHorizontal || line.IsVertical)
            ctx.Result.Lines.Add(line);
    }

    private static void InvokeXObject(string name, PdfDict resources, Matrix2D ctm, ExtractContext ctx)
    {
        if (ctx.Doc.Resolve(resources.Get("XObject")) is not PdfDict xobjDict)
            return;
        if (ctx.Doc.Resolve(xobjDict.Get(name)) is not PdfStream stm)
            return;

        string? subtype = stm.Dict.GetName("Subtype");
        if (subtype == "Form" && ctx.FormDepth < 6)
        {
            ctx.FormDepth++;
            try
            {
                var formCtm = ctm;
                if (ctx.Doc.Resolve(stm.Dict.Get("Matrix")) is PdfArray mArr && mArr.Count >= 6)
                {
                    var fm = new Matrix2D(
                        mArr[0].AsDouble(), mArr[1].AsDouble(),
                        mArr[2].AsDouble(), mArr[3].AsDouble(),
                        mArr[4].AsDouble(), mArr[5].AsDouble());
                    formCtm = Matrix2D.Multiply(fm, ctm);
                }
                var formRes = ctx.Doc.Resolve(stm.Dict.Get("Resources")) as PdfDict ?? resources;
                var formFonts = BuildFontCache(ctx.Doc, formRes);
                byte[] formBytes = ctx.Doc.DecodeStream(stm);
                ProcessContentStream(formBytes, formRes, formFonts, formCtm, ctx);
            }
            finally
            {
                ctx.FormDepth--;
            }
        }
        else if (subtype == "Image")
        {
            ExtractImageXObject(stm, ctm, ctx);
        }
    }

    private static void ExtractImageXObject(PdfStream stm, Matrix2D ctm, ExtractContext ctx)
    {
        int pxW = stm.Dict.GetInt("Width") ?? 0;
        int pxH = stm.Dict.GetInt("Height") ?? 0;
        if (pxW <= 1 || pxH <= 1) return;

        // In PDF, image space is 1x1 unit square transformed by CTM
        var p00 = ctm.Transform(0, 0);
        var p11 = ctm.Transform(1, 1);
        double x = Math.Min(p00.X, p11.X) - ctx.CropMinX;
        double topY = ctx.CropMaxY - Math.Max(p00.Y, p11.Y);
        double wPt = Math.Abs(p11.X - p00.X);
        double hPt = Math.Abs(p11.Y - p00.Y);
        if (wPt < 4 || hPt < 4) return;

        string? filter = (ctx.Doc.Resolve(stm.Dict.Get("Filter")) as PdfName)?.Value;
        if (filter == null && ctx.Doc.Resolve(stm.Dict.Get("Filter")) is PdfArray arr && arr.Count > 0)
            filter = (ctx.Doc.Resolve(arr[^1]) as PdfName)?.Value;

        if (filter is "DCTDecode" or "DCT")
        {
            ctx.Result.Images.Add(new ExtractedImage
            {
                X = x,
                Y = topY,
                WidthPt = wPt,
                HeightPt = hPt,
                PixelWidth = pxW,
                PixelHeight = pxH,
                ImageBytes = stm.RawData,
                MimeType = "image/jpeg"
            });
            return;
        }

        if (filter is "FlateDecode" or "Fl" or null)
        {
            string? colorSpace = (ctx.Doc.Resolve(stm.Dict.Get("ColorSpace")) as PdfName)?.Value;
            int bpc = stm.Dict.GetInt("BitsPerComponent") ?? 8;
            if (bpc != 8) return;

            int channels = colorSpace switch
            {
                "DeviceGray" or "G" => 1,
                "DeviceRGB" or "RGB" => 3,
                _ => 0
            };
            if (channels == 0) return;

            byte[] rawPixels = ctx.Doc.DecodeStream(stm);
            int expected = pxW * pxH * channels;
            if (rawPixels.Length < expected) return;

            byte[] png = EncodeRawToPng(pxW, pxH, channels, rawPixels);
            ctx.Result.Images.Add(new ExtractedImage
            {
                X = x,
                Y = topY,
                WidthPt = wPt,
                HeightPt = hPt,
                PixelWidth = pxW,
                PixelHeight = pxH,
                ImageBytes = png,
                MimeType = "image/png"
            });
        }
    }

    public static byte[] EncodeRawToPng(int width, int height, int channels, byte[] pixels)
    {
        // channels: 1 (Gray), 3 (RGB), 4 (RGBA)
        byte colorType = channels switch
        {
            1 => 0,
            3 => 2,
            4 => 6,
            _ => 2
        };

        int stride = width * channels;
        byte[] scanlines = new byte[(stride + 1) * height];
        for (int y = 0; y < height; y++)
        {
            int dstRow = y * (stride + 1);
            scanlines[dstRow] = 0; // None filter
            Buffer.BlockCopy(pixels, y * stride, scanlines, dstRow + 1, stride);
        }

        byte[] idatPayload;
        using (var zlibOut = new MemoryStream())
        {
            using (var zs = new ZLibStream(zlibOut, CompressionLevel.Optimal, leaveOpen: true))
                zs.Write(scanlines, 0, scanlines.Length);
            idatPayload = zlibOut.ToArray();
        }

        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = colorType;
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WritePngChunk(ms, "IHDR"u8, ihdr);
        WritePngChunk(ms, "IDAT"u8, idatPayload);
        WritePngChunk(ms, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        s.Write(lenBuf);
        s.Write(type);
        if (!data.IsEmpty) s.Write(data);

        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc32(crc, type);
        crc = UpdateCrc32(crc, data);
        crc ^= 0xFFFFFFFFu;
        Span<byte> crcBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBuf, crc);
        s.Write(crcBuf);
    }

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : (crc >> 1);
        }
        return crc;
    }

    private static uint RgbFromDoubles(double r, double g, double b)
    {
        uint ri = (uint)Math.Clamp((int)Math.Round(r * 255), 0, 255);
        uint gi = (uint)Math.Clamp((int)Math.Round(g * 255), 0, 255);
        uint bi = (uint)Math.Clamp((int)Math.Round(b * 255), 0, 255);
        return (ri << 16) | (gi << 8) | bi;
    }

    private static string NormalizeDisplayFontName(string baseFont)
    {
        int plusIdx = baseFont.IndexOf('+');
        string clean = plusIdx >= 0 ? baseFont[(plusIdx + 1)..] : baseFont;
        if (clean.Contains("Deng", StringComparison.OrdinalIgnoreCase)) return "等线";
        if (clean.Contains("SimHei", StringComparison.OrdinalIgnoreCase)) return "黑体";
        if (clean.Contains("SimSun", StringComparison.OrdinalIgnoreCase)) return "宋体";
        if (clean.Contains("YaHei", StringComparison.OrdinalIgnoreCase)) return "微软雅黑";
        if (clean.Contains("Kai", StringComparison.OrdinalIgnoreCase)) return "楷体";
        return string.IsNullOrWhiteSpace(clean) ? "等线" : clean;
    }

    private static string CleanControlChars(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (c >= 0x20 || c == '\t')
                sb.Append(c);
        }
        return sb.ToString();
    }
}
