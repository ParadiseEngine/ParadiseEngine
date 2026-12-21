using System.Globalization;
using System.Text;

namespace Paradise.Rendering.Pbr.Generators;

/// <summary>Reads JSON into dictionaries, lists, strings, doubles, booleans and nulls.</summary>
/// <remarks>Enough for Slang's reflection output; an analyzer cannot load System.Text.Json on every host.</remarks>
internal sealed class MiniJson
{
    private readonly string _text;
    private int _at;

    private MiniJson(string text) => _text = text;

    /// <exception cref="FormatException">The text is not one JSON value.</exception>
    public static object? Parse(string text)
    {
        var reader = new MiniJson(text);
        var value = reader.Value();
        reader.SkipSpace();
        if (reader._at != text.Length) throw reader.Error("trailing text");
        return value;
    }

    private object? Value()
    {
        SkipSpace();
        if (_at >= _text.Length) throw Error("unexpected end");
        switch (_text[_at])
        {
            case '{': return Object();
            case '[': return Array();
            case '"': return String();
            case 't': Expect("true"); return true;
            case 'f': Expect("false"); return false;
            case 'n': Expect("null"); return null;
            default: return Number();
        }
    }

    private Dictionary<string, object?> Object()
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        _at++;
        SkipSpace();
        if (Peek('}')) return result;
        while (true)
        {
            SkipSpace();
            var key = String();
            SkipSpace();
            Take(':');
            result[key] = Value();
            SkipSpace();
            if (Peek('}')) return result;
            Take(',');
        }
    }

    private List<object?> Array()
    {
        var result = new List<object?>();
        _at++;
        SkipSpace();
        if (Peek(']')) return result;
        while (true)
        {
            result.Add(Value());
            SkipSpace();
            if (Peek(']')) return result;
            Take(',');
        }
    }

    private string String()
    {
        Take('"');
        var builder = new StringBuilder();
        while (true)
        {
            if (_at >= _text.Length) throw Error("unterminated string");
            var c = _text[_at++];
            if (c == '"') return builder.ToString();
            if (c != '\\')
            {
                builder.Append(c);
                continue;
            }

            if (_at >= _text.Length) throw Error("unterminated escape");
            var escape = _text[_at++];
            switch (escape)
            {
                case 'b': builder.Append('\b'); break;
                case 'f': builder.Append('\f'); break;
                case 'n': builder.Append('\n'); break;
                case 'r': builder.Append('\r'); break;
                case 't': builder.Append('\t'); break;
                case 'u':
                    if (_at + 4 > _text.Length) throw Error("short unicode escape");
                    builder.Append((char)int.Parse(_text.Substring(_at, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                    _at += 4;
                    break;
                default: builder.Append(escape); break;
            }
        }
    }

    private double Number()
    {
        var start = _at;
        while (_at < _text.Length && "+-0123456789.eE".IndexOf(_text[_at]) >= 0) _at++;
        if (start == _at) throw Error($"unexpected '{_text[_at]}'");
        return double.Parse(_text.Substring(start, _at - start), NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    private void Expect(string word)
    {
        if (string.CompareOrdinal(_text, _at, word, 0, word.Length) != 0) throw Error($"expected '{word}'");
        _at += word.Length;
    }

    private bool Peek(char c)
    {
        if (_at >= _text.Length || _text[_at] != c) return false;
        _at++;
        return true;
    }

    private void Take(char c)
    {
        if (!Peek(c)) throw Error($"expected '{c}'");
    }

    private void SkipSpace()
    {
        while (_at < _text.Length && char.IsWhiteSpace(_text[_at])) _at++;
    }

    private FormatException Error(string what) => new($"Invalid JSON at character {_at}: {what}.");
}
