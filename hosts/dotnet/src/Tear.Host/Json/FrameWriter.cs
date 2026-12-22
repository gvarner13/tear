using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Tear.Host;

/// <summary>
/// Writes compact JSON byte for byte as tear's Rust codec does. <see cref="Utf8JsonWriter"/> can't:
/// its encoders escape characters serde writes raw.
/// </summary>
internal sealed class FrameWriter
{
    private readonly StringBuilder _out = new();
    private bool _first = true;

    public FrameWriter Open(char bracket)
    {
        _out.Append(bracket);
        _first = true;
        return this;
    }

    public FrameWriter Close(char bracket)
    {
        _out.Append(bracket);
        _first = false;
        return this;
    }

    /// <summary>Starts an array element, or a field when a name is given.</summary>
    public FrameWriter Next(string? name = null)
    {
        if (!_first)
        {
            _out.Append(',');
        }

        _first = false;
        if (name is not null)
        {
            Quote(name);
            _out.Append(':');
        }

        return this;
    }

    public FrameWriter Text(string value)
    {
        Quote(value);
        return this;
    }

    public FrameWriter Number(ulong value) => Raw(value.ToString(CultureInfo.InvariantCulture));

    /// <summary>A u64 as the decimal string the protocol uses for clocks and seeds.</summary>
    public FrameWriter Decimal(ulong value) => Text(value.ToString(CultureInfo.InvariantCulture));

    public FrameWriter Bool(bool value) => Raw(value ? "true" : "false");

    public FrameWriter Null() => Raw("null");

    public FrameWriter Raw(string text)
    {
        _out.Append(text);
        return this;
    }

    public FrameWriter Value(JsonElement value, int depth = 0)
    {
        if (depth > TearJson.MaxDepth)
        {
            throw new JsonException($"a value is nested past {TearJson.MaxDepth} levels");
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                Open('{');
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject())
                {
                    TearJson.CheckKey(property.Name);
                    if (!seen.Add(property.Name))
                    {
                        throw new JsonException($"duplicate key \"{property.Name}\"");
                    }

                    Next(property.Name).Value(property.Value, depth + 1);
                }

                return Close('}');
            case JsonValueKind.Array:
                Open('[');
                foreach (var item in value.EnumerateArray())
                {
                    Next().Value(item, depth + 1);
                }

                return Close(']');
            case JsonValueKind.String:
                return Text(value.GetString()!);
            case JsonValueKind.Number:
                var number = value.GetDouble();
                if (!double.IsFinite(number))
                {
                    throw new JsonException($"the number {value.GetRawText()} isn't finite");
                }

                var text = value.GetRawText();
                return Raw(number == 0 && text[0] == '-' ? "0" : text);
            case JsonValueKind.True:
                return Bool(true);
            case JsonValueKind.False:
                return Bool(false);
            default:
                return Null();
        }
    }

    public override string ToString() => _out.ToString();

    private void Quote(string value)
    {
        _out.Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            switch (c)
            {
                case '"': _out.Append("\\\""); break;
                case '\\': _out.Append("\\\\"); break;
                case '\b': _out.Append("\\b"); break;
                case '\f': _out.Append("\\f"); break;
                case '\n': _out.Append("\\n"); break;
                case '\r': _out.Append("\\r"); break;
                case '\t': _out.Append("\\t"); break;
                case < ' ': _out.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); break;
                default:
                    if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                    {
                        _out.Append(c).Append(value[++i]);
                    }
                    else if (char.IsSurrogate(c))
                    {
                        throw new JsonException("a string has an unpaired surrogate");
                    }
                    else
                    {
                        _out.Append(c);
                    }

                    break;
            }
        }

        _out.Append('"');
    }
}
