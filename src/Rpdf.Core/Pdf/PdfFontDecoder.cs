using System.Globalization;
using System.Text;

namespace Rpdf.Core.Pdf;

public sealed class PdfFontInfo
{
    public string BaseFont { get; init; } = "Helvetica";
    public bool IsBold { get; set; }
    public bool IsItalic { get; set; }
    public bool IsTwoByte { get; init; }
    public double DefaultWidth { get; set; } = 500;
    public Dictionary<int, string> ToUnicode { get; } = new();
    public Dictionary<int, double> Widths { get; } = new();
    public string[] SingleByteMap { get; } = new string[256];

    public (string Text, double WidthIn1000Em) DecodeAndMeasure(byte[] bytes)
    {
        if (bytes.Length == 0)
            return (string.Empty, 0);

        var sb = new StringBuilder(bytes.Length);
        double totalWidth = 0;

        if (IsTwoByte)
        {
            for (int i = 0; i + 1 < bytes.Length; i += 2)
            {
                int code = (bytes[i] << 8) | bytes[i + 1];
                if (ToUnicode.TryGetValue(code, out string? mapped))
                {
                    sb.Append(mapped);
                }
                else if (code >= 0x20 && code <= 0xFFFF)
                {
                    sb.Append((char)code);
                }
                totalWidth += Widths.TryGetValue(code, out double w) ? w : DefaultWidth;
            }
            if ((bytes.Length & 1) == 1)
            {
                int last = bytes[^1];
                if (ToUnicode.TryGetValue(last, out string? m)) sb.Append(m);
            }
        }
        else
        {
            foreach (byte b in bytes)
            {
                if (ToUnicode.TryGetValue(b, out string? mapped))
                    sb.Append(mapped);
                else
                    sb.Append(SingleByteMap[b]);

                totalWidth += Widths.TryGetValue(b, out double w) ? w : DefaultWidth;
            }
        }

        return (sb.ToString(), totalWidth);
    }
}

public static class PdfFontDecoder
{
    private static readonly string[] WinAnsiTable = BuildWinAnsiTable();
    private static readonly string[] MacRomanTable = BuildMacRomanTable();

    public static PdfFontInfo BuildFont(PdfDict fontDict, PdfDocumentParser doc)
    {
        string baseFont = (doc.Resolve(fontDict.Get("BaseFont")) as PdfName)?.Value ?? "Helvetica";
        string subtype = (doc.Resolve(fontDict.Get("Subtype")) as PdfName)?.Value ?? string.Empty;

        bool isBold = baseFont.Contains("Bold", StringComparison.OrdinalIgnoreCase) ||
                      baseFont.Contains("Black", StringComparison.OrdinalIgnoreCase) ||
                      baseFont.Contains("Heavy", StringComparison.OrdinalIgnoreCase) ||
                      baseFont.Contains("Semibold", StringComparison.OrdinalIgnoreCase) ||
                      baseFont.Contains("Dengb", StringComparison.OrdinalIgnoreCase);

        bool isItalic = baseFont.Contains("Italic", StringComparison.OrdinalIgnoreCase) ||
                        baseFont.Contains("Oblique", StringComparison.OrdinalIgnoreCase);

        var desc = doc.Resolve(fontDict.Get("FontDescriptor")) as PdfDict;
        if (desc != null)
        {
            int flags = (doc.Resolve(desc.Get("Flags")) as PdfInt)?.AsInt() ?? 0;
            if ((flags & 0x40) != 0) isItalic = true;
            double weight = (doc.Resolve(desc.Get("FontWeight")) as PdfInt)?.AsDouble() ?? 400;
            if (weight >= 600) isBold = true;
        }

        bool isTwoByte = subtype == "Type0";
        string? encName = null;
        PdfDict? encDict = null;
        var encObj = doc.Resolve(fontDict.Get("Encoding"));
        if (encObj is PdfName en) encName = en.Value;
        else if (encObj is PdfDict ed) encDict = ed;

        if (encName is "Identity-H" or "Identity-V" ||
            (encName != null && (encName.Contains("UTF16") || encName.Contains("UCS2") || encName.Contains("UniGB"))))
        {
            isTwoByte = true;
        }

        var info = new PdfFontInfo
        {
            BaseFont = baseFont,
            IsBold = isBold,
            IsItalic = isItalic,
            IsTwoByte = isTwoByte,
            DefaultWidth = subtype == "Type0" ? 1000 : 500
        };

        // Base single-byte table
        string? baseEncName = encName ?? (doc.Resolve(encDict?.Get("BaseEncoding")) as PdfName)?.Value;
        string[] baseMap = baseEncName == "MacRomanEncoding" ? MacRomanTable : WinAnsiTable;
        Array.Copy(baseMap, info.SingleByteMap, 256);

        if (encDict != null && doc.Resolve(encDict.Get("Differences")) is PdfArray diffs)
        {
            int curCode = 0;
            foreach (var item in diffs.Items)
            {
                var r = doc.Resolve(item);
                if (r is PdfInt codeObj)
                {
                    curCode = (int)codeObj.Value;
                }
                else if (r is PdfName gName && curCode >= 0 && curCode < 256)
                {
                    info.SingleByteMap[curCode] = ResolveGlyphName(gName.Value) ?? info.SingleByteMap[curCode];
                    curCode++;
                }
            }
        }

        // Widths
        if (subtype == "Type0")
        {
            if (doc.Resolve(fontDict.Get("DescendantFonts")) is PdfArray descArr && descArr.Count > 0)
            {
                if (doc.Resolve(descArr[0]) is PdfDict cidFont)
                {
                    if (doc.Resolve(cidFont.Get("DW")) is PdfInt dw)
                        info.DefaultWidth = dw.AsDouble(1000);
                    ParseCidWidths(cidFont, doc, info.Widths);
                    if (doc.Resolve(cidFont.Get("FontDescriptor")) is PdfDict cidDesc)
                    {
                        double weight = (doc.Resolve(cidDesc.Get("FontWeight")) as PdfInt)?.AsDouble() ?? 400;
                        if (weight >= 600)
                            info.IsBold = true;
                    }
                }
            }
        }
        else
        {
            int firstChar = (doc.Resolve(fontDict.Get("FirstChar")) as PdfInt)?.AsInt() ?? 0;
            if (doc.Resolve(fontDict.Get("Widths")) is PdfArray wArr)
            {
                for (int i = 0; i < wArr.Count; i++)
                {
                    double w = doc.Resolve(wArr[i])?.AsDouble(500) ?? 500;
                    info.Widths[firstChar + i] = w;
                }
            }
        }

        // ToUnicode CMap
        if (doc.Resolve(fontDict.Get("ToUnicode")) is PdfStream toUniStm)
        {
            byte[] cmapBytes = doc.DecodeStream(toUniStm);
            ParseToUnicodeCMap(cmapBytes, info.ToUnicode);
        }

        return info;
    }

    private static void ParseCidWidths(PdfDict cidFont, PdfDocumentParser doc, Dictionary<int, double> widths)
    {
        if (doc.Resolve(cidFont.Get("W")) is not PdfArray wArr)
            return;

        int i = 0;
        while (i + 1 < wArr.Count)
        {
            int startCid = (doc.Resolve(wArr[i]) as PdfInt)?.AsInt() ?? -1;
            if (startCid < 0) { i++; continue; }

            var second = doc.Resolve(wArr[i + 1]);
            if (second is PdfArray list)
            {
                for (int j = 0; j < list.Count; j++)
                {
                    widths[startCid + j] = doc.Resolve(list[j])?.AsDouble(1000) ?? 1000;
                }
                i += 2;
            }
            else if (i + 2 < wArr.Count)
            {
                int endCid = second?.AsInt() ?? startCid;
                double w = doc.Resolve(wArr[i + 2])?.AsDouble(1000) ?? 1000;
                for (int c = startCid; c <= endCid && c - startCid < 65536; c++)
                    widths[c] = w;
                i += 3;
            }
            else
            {
                break;
            }
        }
    }

    public static void ParseToUnicodeCMap(byte[] cmapBytes, Dictionary<int, string> map)
    {
        string text = Encoding.Latin1.GetString(cmapBytes);
        var tokens = TokenizeCMap(text);

        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i] == "beginbfchar")
            {
                i++;
                while (i + 1 < tokens.Count && tokens[i] != "endbfchar")
                {
                    string src = tokens[i++];
                    string dst = tokens[i++];
                    if (TryParseHexCode(src, out int code) && TryDecodeUtf16Hex(dst, out string uni))
                    {
                        map[code] = uni;
                    }
                }
            }
            else if (tokens[i] == "beginbfrange")
            {
                i++;
                while (i + 2 < tokens.Count && tokens[i] != "endbfrange")
                {
                    string startTok = tokens[i++];
                    string endTok = tokens[i++];
                    if (!TryParseHexCode(startTok, out int start) || !TryParseHexCode(endTok, out int end))
                        continue;

                    if (i < tokens.Count && tokens[i] == "[")
                    {
                        i++;
                        int cur = start;
                        while (i < tokens.Count && tokens[i] != "]")
                        {
                            string dst = tokens[i++];
                            if (cur <= end && TryDecodeUtf16Hex(dst, out string uni))
                                map[cur] = uni;
                            cur++;
                        }
                        if (i < tokens.Count && tokens[i] == "]") i++;
                    }
                    else if (i < tokens.Count)
                    {
                        string dstStart = tokens[i++];
                        if (TryParseHexCode(dstStart, out int dstBase))
                        {
                            for (int c = start; c <= end && c - start < 65536; c++)
                            {
                                int codePoint = dstBase + (c - start);
                                map[c] = char.ConvertFromUtf32(Math.Clamp(codePoint, 0, 0x10FFFF));
                            }
                        }
                    }
                }
            }
        }
    }

    private static List<string> TokenizeCMap(string text)
    {
        var list = new List<string>();
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '%')
            {
                while (i < text.Length && text[i] != '\n' && text[i] != '\r') i++;
                continue;
            }
            if (c == '<')
            {
                if (i + 1 < text.Length && text[i + 1] == '<') { i += 2; continue; }
                int end = text.IndexOf('>', i + 1);
                if (end < 0) break;
                list.Add(text.Substring(i, end - i + 1));
                i = end + 1;
                continue;
            }
            if (c == '>') { i++; continue; }
            if (c == '[') { list.Add("["); i++; continue; }
            if (c == ']') { list.Add("]"); i++; continue; }

            int s = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not '<' and not '>' and not '[' and not ']')
                i++;
            if (i == s) { i++; continue; }
            list.Add(text.Substring(s, i - s));
        }
        return list;
    }

    private static bool TryParseHexCode(string tok, out int code)
    {
        code = 0;
        if (tok.Length < 3 || tok[0] != '<' || tok[^1] != '>') return false;
        string hex = tok.Substring(1, tok.Length - 2).Replace(" ", "");
        return int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code);
    }

    private static bool TryDecodeUtf16Hex(string tok, out string result)
    {
        result = string.Empty;
        if (tok.Length < 3 || tok[0] != '<' || tok[^1] != '>') return false;
        string hex = tok.Substring(1, tok.Length - 2).Replace(" ", "");
        if (hex.Length % 2 == 1) hex = "0" + hex;
        if (hex.Length == 2)
        {
            if (int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int v))
            {
                result = ((char)v).ToString();
                return true;
            }
            return false;
        }

        byte[] bytes = new byte[hex.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            if (!byte.TryParse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
                return false;
        }
        result = Encoding.BigEndianUnicode.GetString(bytes);
        return true;
    }

    private static string? ResolveGlyphName(string name) => name switch
    {
        "space" => " ",
        "exclam" => "!",
        "quotedbl" => "\"",
        "numbersign" => "#",
        "dollar" => "$",
        "percent" => "%",
        "ampersand" => "&",
        "quotesingle" => "'",
        "parenleft" => "(",
        "parenright" => ")",
        "asterisk" => "*",
        "plus" => "+",
        "comma" => ",",
        "hyphen" or "minus" => "-",
        "period" => ".",
        "slash" => "/",
        "colon" => ":",
        "semicolon" => ";",
        "less" => "<",
        "equal" => "=",
        "greater" => ">",
        "question" => "?",
        "at" => "@",
        "bracketleft" => "[",
        "backslash" => "\\",
        "bracketright" => "]",
        "underscore" => "_",
        "bullet" => "\u2022",
        "endash" => "\u2013",
        "emdash" => "\u2014",
        "quoteleft" => "\u2018",
        "quoteright" => "\u2019",
        "quotedblleft" => "\u201C",
        "quotedblright" => "\u201D",
        "Euro" => "\u20AC",
        "zero" => "0",
        "one" => "1",
        "two" => "2",
        "three" => "3",
        "four" => "4",
        "five" => "5",
        "six" => "6",
        "seven" => "7",
        "eight" => "8",
        "nine" => "9",
        _ when name.Length == 1 => name,
        _ when name.StartsWith("uni", StringComparison.Ordinal) && name.Length == 7 &&
               int.TryParse(name.AsSpan(3), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int u) => ((char)u).ToString(),
        _ => null
    };

    private static string[] BuildWinAnsiTable()
    {
        var t = new string[256];
        for (int i = 0; i < 256; i++) t[i] = ((char)i).ToString();
        t[0x80] = "\u20AC"; t[0x82] = "\u201A"; t[0x83] = "\u0192"; t[0x84] = "\u201E";
        t[0x85] = "\u2026"; t[0x86] = "\u2020"; t[0x87] = "\u2021"; t[0x88] = "\u02C6";
        t[0x89] = "\u2030"; t[0x8A] = "\u0160"; t[0x8B] = "\u2039"; t[0x8C] = "\u0152";
        t[0x8E] = "\u017D"; t[0x91] = "\u2018"; t[0x92] = "\u2019"; t[0x93] = "\u201C";
        t[0x94] = "\u201D"; t[0x95] = "\u2022"; t[0x96] = "\u2013"; t[0x97] = "\u2014";
        t[0x98] = "\u02DC"; t[0x99] = "\u2122"; t[0x9A] = "\u0161"; t[0x9B] = "\u203A";
        t[0x9C] = "\u0153"; t[0x9E] = "\u017E"; t[0x9F] = "\u0178";
        return t;
    }

    private static string[] BuildMacRomanTable()
    {
        var t = new string[256];
        for (int i = 0; i < 128; i++) t[i] = ((char)i).ToString();
        for (int i = 128; i < 256; i++) t[i] = ((char)i).ToString();
        t[0xD0] = "\u2013"; t[0xD1] = "\u2014"; t[0xD2] = "\u201C"; t[0xD3] = "\u201D";
        t[0xD4] = "\u2018"; t[0xD5] = "\u2019"; t[0xA5] = "\u2022";
        return t;
    }
}
