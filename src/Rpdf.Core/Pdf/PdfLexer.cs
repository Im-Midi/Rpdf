using System.Globalization;
using System.Text;

namespace Rpdf.Core.Pdf;

public sealed class PdfLexer
{
    private readonly byte[] _data;
    private int _pos;

    public PdfLexer(byte[] data, int startPos = 0)
    {
        _data = data;
        _pos = Math.Clamp(startPos, 0, data.Length);
    }

    public int Position
    {
        get => _pos;
        set => _pos = Math.Clamp(value, 0, _data.Length);
    }

    public int Length => _data.Length;

    public static bool IsWhitespace(byte b) =>
        b is 0x00 or 0x09 or 0x0A or 0x0C or 0x0D or 0x20;

    public static bool IsDelimiter(byte b) =>
        b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

    public void SkipWhitespaceAndComments()
    {
        while (_pos < _data.Length)
        {
            byte b = _data[_pos];
            if (IsWhitespace(b))
            {
                _pos++;
            }
            else if (b == '%')
            {
                while (_pos < _data.Length && _data[_pos] != '\r' && _data[_pos] != '\n')
                    _pos++;
            }
            else
            {
                break;
            }
        }
    }

    public PdfObject? ReadObject(Func<PdfRef, int?>? resolveStreamLength = null, bool contentStreamMode = false)
    {
        SkipWhitespaceAndComments();
        if (_pos >= _data.Length)
            return null;

        byte b = _data[_pos];
        if (b == '(')
            return ReadLiteralString();
        if (b == '<')
        {
            if (_pos + 1 < _data.Length && _data[_pos + 1] == '<')
                return ReadDictOrStream(resolveStreamLength, contentStreamMode);
            return ReadHexString();
        }
        if (b == '>')
        {
            if (_pos + 1 < _data.Length && _data[_pos + 1] == '>')
            {
                _pos += 2;
                return null;
            }
            _pos++;
            return null;
        }
        if (b == '[')
            return ReadArray(resolveStreamLength, contentStreamMode);
        if (b == ']')
        {
            _pos++;
            return null;
        }
        if (b == '/')
            return ReadName();

        if (b == '{' || b == '}')
        {
            _pos++;
            return new PdfOperator(((char)b).ToString());
        }

        string token = ReadWordToken();
        if (string.IsNullOrEmpty(token))
        {
            _pos++;
            return null;
        }

        if (token == "true") return new PdfBool(true);
        if (token == "false") return new PdfBool(false);
        if (token == "null") return PdfNull.Instance;

        if (TryParseInt(token, out long intVal))
        {
            if (!contentStreamMode)
            {
                int savedPos = _pos;
                SkipWhitespaceAndComments();
                string nextTok = PeekWordToken(out int afterSecond);
                if (TryParseInt(nextTok, out long genVal) && genVal >= 0)
                {
                    int saved2 = _pos;
                    _pos = afterSecond;
                    SkipWhitespaceAndComments();
                    string rTok = PeekWordToken(out int afterR);
                    if (rTok == "R")
                    {
                        _pos = afterR;
                        return new PdfRef((int)intVal, (int)genVal);
                    }
                    _pos = saved2;
                }
                _pos = savedPos;
            }
            return new PdfInt(intVal);
        }

        if (TryParseReal(token, out double realVal))
            return new PdfReal(realVal);

        return new PdfOperator(token);
    }

    private PdfObject ReadDictOrStream(Func<PdfRef, int?>? resolveStreamLength, bool contentStreamMode)
    {
        _pos += 2; // <<
        var dict = new PdfDict();
        while (_pos < _data.Length)
        {
            SkipWhitespaceAndComments();
            if (_pos + 1 < _data.Length && _data[_pos] == '>' && _data[_pos + 1] == '>')
            {
                _pos += 2;
                break;
            }

            var keyObj = ReadObject(resolveStreamLength, contentStreamMode: true);
            if (keyObj == null)
                break;
            if (keyObj is not PdfName keyName)
                continue;

            var valObj = ReadObject(resolveStreamLength, contentStreamMode: false);
            if (valObj == null)
                break;
            dict.Set(keyName.Value, valObj);
        }

        if (!contentStreamMode)
        {
            int saved = _pos;
            SkipWhitespaceAndComments();
            if (MatchKeywordAtCurrent("stream"))
            {
                _pos += 6;
                if (_pos < _data.Length && _data[_pos] == '\r') _pos++;
                if (_pos < _data.Length && _data[_pos] == '\n') _pos++;

                int streamStart = _pos;
                int? len = dict.GetInt("Length");
                if (len == null && dict.Get("Length") is PdfRef lenRef && resolveStreamLength != null)
                    len = resolveStreamLength(lenRef);

                byte[] streamBytes;
                if (len.HasValue && len.Value >= 0 && streamStart + len.Value <= _data.Length)
                {
                    streamBytes = new byte[len.Value];
                    Buffer.BlockCopy(_data, streamStart, streamBytes, 0, len.Value);
                    _pos = streamStart + len.Value;
                    SkipWhitespaceAndComments();
                    if (MatchKeywordAtCurrent("endstream"))
                        _pos += 9;
                }
                else
                {
                    int endIdx = FindEndStream(streamStart);
                    int byteLen = Math.Max(0, endIdx - streamStart);
                    streamBytes = new byte[byteLen];
                    Buffer.BlockCopy(_data, streamStart, streamBytes, 0, byteLen);
                    _pos = endIdx;
                    SkipWhitespaceAndComments();
                    if (MatchKeywordAtCurrent("endstream"))
                        _pos += 9;
                }

                return new PdfStream(dict, streamBytes);
            }
            _pos = saved;
        }

        return dict;
    }

    private int FindEndStream(int start)
    {
        ReadOnlySpan<byte> target = "endstream"u8;
        var span = _data.AsSpan(start);
        int idx = span.IndexOf(target);
        if (idx < 0) return _data.Length;
        int abs = start + idx;
        if (abs > start && _data[abs - 1] == '\n')
        {
            abs--;
            if (abs > start && _data[abs - 1] == '\r')
                abs--;
        }
        else if (abs > start && _data[abs - 1] == '\r')
        {
            abs--;
        }
        return abs;
    }

    private PdfArray ReadArray(Func<PdfRef, int?>? resolveStreamLength, bool contentStreamMode)
    {
        _pos++; // [
        var items = new List<PdfObject>();
        while (_pos < _data.Length)
        {
            SkipWhitespaceAndComments();
            if (_pos >= _data.Length) break;
            if (_data[_pos] == ']')
            {
                _pos++;
                break;
            }
            var item = ReadObject(resolveStreamLength, contentStreamMode);
            if (item != null)
                items.Add(item);
        }
        return new PdfArray(items);
    }

    private PdfName ReadName()
    {
        _pos++; // /
        var bytes = new List<byte>(32);
        while (_pos < _data.Length)
        {
            byte b = _data[_pos];
            if (IsWhitespace(b) || IsDelimiter(b))
                break;
            if (b == '#' && _pos + 2 < _data.Length)
            {
                int h1 = HexNibble(_data[_pos + 1]);
                int h2 = HexNibble(_data[_pos + 2]);
                if (h1 >= 0 && h2 >= 0)
                {
                    bytes.Add((byte)((h1 << 4) | h2));
                    _pos += 3;
                    continue;
                }
            }
            bytes.Add(b);
            _pos++;
        }
        return new PdfName(Encoding.UTF8.GetString(bytes.ToArray()));
    }

    private PdfString ReadLiteralString()
    {
        _pos++; // (
        var ms = new List<byte>(64);
        int depth = 1;
        while (_pos < _data.Length && depth > 0)
        {
            byte b = _data[_pos++];
            if (b == '(')
            {
                depth++;
                ms.Add(b);
            }
            else if (b == ')')
            {
                depth--;
                if (depth > 0)
                    ms.Add(b);
            }
            else if (b == '\\' && _pos < _data.Length)
            {
                byte esc = _data[_pos++];
                switch (esc)
                {
                    case (byte)'n': ms.Add((byte)'\n'); break;
                    case (byte)'r': ms.Add((byte)'\r'); break;
                    case (byte)'t': ms.Add((byte)'\t'); break;
                    case (byte)'b': ms.Add((byte)'\b'); break;
                    case (byte)'f': ms.Add((byte)'\f'); break;
                    case (byte)'(': ms.Add((byte)'('); break;
                    case (byte)')': ms.Add((byte)')'); break;
                    case (byte)'\\': ms.Add((byte)'\\'); break;
                    case (byte)'\r':
                        if (_pos < _data.Length && _data[_pos] == '\n') _pos++;
                        break;
                    case (byte)'\n':
                        break;
                    default:
                        if (esc >= '0' && esc <= '7')
                        {
                            int oct = esc - '0';
                            for (int k = 0; k < 2 && _pos < _data.Length; k++)
                            {
                                byte d = _data[_pos];
                                if (d >= '0' && d <= '7')
                                {
                                    oct = (oct << 3) | (d - '0');
                                    _pos++;
                                }
                                else break;
                            }
                            ms.Add((byte)(oct & 0xFF));
                        }
                        else
                        {
                            ms.Add(esc);
                        }
                        break;
                }
            }
            else
            {
                ms.Add(b);
            }
        }
        return new PdfString(ms.ToArray(), isHex: false);
    }

    private PdfString ReadHexString()
    {
        _pos++; // <
        var bytes = new List<byte>(32);
        int hi = -1;
        while (_pos < _data.Length)
        {
            byte b = _data[_pos++];
            if (b == '>') break;
            if (IsWhitespace(b)) continue;
            int n = HexNibble(b);
            if (n < 0) continue;
            if (hi < 0)
                hi = n;
            else
            {
                bytes.Add((byte)((hi << 4) | n));
                hi = -1;
            }
        }
        if (hi >= 0)
            bytes.Add((byte)(hi << 4));
        return new PdfString(bytes.ToArray(), isHex: true);
    }

    public string ReadWordToken()
    {
        int start = _pos;
        while (_pos < _data.Length && !IsWhitespace(_data[_pos]) && !IsDelimiter(_data[_pos]))
            _pos++;
        return Encoding.ASCII.GetString(_data, start, _pos - start);
    }

    private string PeekWordToken(out int endPos)
    {
        int p = _pos;
        while (p < _data.Length && !IsWhitespace(_data[p]) && !IsDelimiter(_data[p]))
            p++;
        endPos = p;
        return Encoding.ASCII.GetString(_data, _pos, p - _pos);
    }

    private bool MatchKeywordAtCurrent(string kw)
    {
        if (_pos + kw.Length > _data.Length) return false;
        for (int i = 0; i < kw.Length; i++)
        {
            if (_data[_pos + i] != (byte)kw[i]) return false;
        }
        if (_pos + kw.Length < _data.Length)
        {
            byte next = _data[_pos + kw.Length];
            if (!IsWhitespace(next) && !IsDelimiter(next))
                return false;
        }
        return true;
    }

    public void SkipInlineImage()
    {
        // Reads after "BI" operator until "ID" and then scans for "EI" preceded by whitespace
        while (_pos < _data.Length)
        {
            SkipWhitespaceAndComments();
            string tok = ReadWordToken();
            if (tok == "ID" || string.IsNullOrEmpty(tok))
                break;
        }
        if (_pos < _data.Length && IsWhitespace(_data[_pos]))
            _pos++;

        while (_pos + 2 < _data.Length)
        {
            if (IsWhitespace(_data[_pos]) &&
                _data[_pos + 1] == 'E' &&
                _data[_pos + 2] == 'I' &&
                (_pos + 3 >= _data.Length || IsWhitespace(_data[_pos + 3])))
            {
                _pos += 3;
                return;
            }
            _pos++;
        }
    }

    private static int HexNibble(byte b)
    {
        if (b >= '0' && b <= '9') return b - '0';
        if (b >= 'a' && b <= 'f') return b - 'a' + 10;
        if (b >= 'A' && b <= 'F') return b - 'A' + 10;
        return -1;
    }

    private static bool TryParseInt(string s, out long val) =>
        long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out val);

    private static bool TryParseReal(string s, out double val) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out val);
}
