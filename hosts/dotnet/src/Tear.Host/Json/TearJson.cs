using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Tear.Host;

/// <summary>
/// JSON as tear's protocol reads it: strict on the way in, and written the way the other hosts write it.
/// </summary>
public static class TearJson
{
    /// <summary>The deepest nesting a frame may have.</summary>
    public const int MaxDepth = 64;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// How app and test values become JSON: ASP.NET Core's web defaults (camelCase names,
    /// case-insensitive reads). Replace it before serving when the app uses other conventions.
    /// </summary>
    public static JsonSerializerOptions Options { get; set; } = new(JsonSerializerDefaults.Web)
    {
        // Frames and requests aren't HTML, and escaped text is hard to read in a report.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static JsonElement Null { get; } = Parse("null");

    /// <summary>Parses strict JSON; see <see cref="Parse(ReadOnlySpan{byte})"/>.</summary>
    /// <exception cref="JsonException">The text isn't JSON tear accepts.</exception>
    public static JsonElement Parse(string text)
    {
        byte[] bytes;
        try
        {
            bytes = StrictUtf8.GetBytes(text);
        }
        catch (EncoderFallbackException)
        {
            throw new JsonException("the text has an unpaired surrogate");
        }

        return Parse(bytes);
    }

    /// <summary>
    /// Parses strict JSON. Beyond the JSON grammar it refuses what tear's other codecs refuse:
    /// duplicate keys, <c>__proto__</c>, negative zero, numbers that aren't finite, unpaired
    /// surrogates, invalid UTF-8, and nesting past <see cref="MaxDepth"/>.
    /// </summary>
    /// <exception cref="JsonException">The bytes aren't JSON tear accepts.</exception>
    public static JsonElement Parse(ReadOnlySpan<byte> utf8)
    {
        try
        {
            StrictUtf8.GetCharCount(utf8);
        }
        catch (DecoderFallbackException)
        {
            throw new JsonException("the text isn't valid UTF-8");
        }

        var options = new JsonReaderOptions { MaxDepth = MaxDepth };
        var scan = new Utf8JsonReader(utf8, options);
        var objects = new Stack<HashSet<string>>();
        while (scan.Read())
        {
            switch (scan.TokenType)
            {
                case JsonTokenType.StartObject:
                    objects.Push(new HashSet<string>(StringComparer.Ordinal));
                    break;
                case JsonTokenType.EndObject:
                    objects.Pop();
                    break;
                case JsonTokenType.PropertyName:
                    var name = Text(ref scan);
                    CheckKey(name);
                    if (!objects.Peek().Add(name))
                    {
                        throw new JsonException($"duplicate key \"{name}\"");
                    }

                    break;
                case JsonTokenType.String:
                    Text(ref scan);
                    break;
                case JsonTokenType.Number:
                    CheckNumber(scan.ValueSpan, scan.GetDouble());
                    break;
            }
        }

        var reader = new Utf8JsonReader(utf8, options);
        return JsonElement.ParseValue(ref reader);
    }

    /// <summary>
    /// A .NET value as the JSON tear carries. A <see cref="JsonElement"/> is taken as it is;
    /// anything else is serialized with <see cref="Options"/>.
    /// </summary>
    public static JsonElement From(object? value) => value switch
    {
        null => Null,
        JsonElement { ValueKind: JsonValueKind.Undefined } => Null,
        JsonElement element => element,
        _ => JsonSerializer.SerializeToElement(value, value.GetType(), Options),
    };

    /// <summary>Reads a JSON value as <typeparamref name="T"/>, with <see cref="Options"/>.</summary>
    public static T? As<T>(this JsonElement value) => value.Deserialize<T>(Options);

    /// <summary>
    /// Whether two JSON values are equal: object keys in any order, and numbers by value, so
    /// <c>5</c> and <c>5.0</c> are the same number.
    /// </summary>
    public static bool Same(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
        {
            return false;
        }

        switch (left.ValueKind)
        {
            case JsonValueKind.Object:
                var count = 0;
                foreach (var property in left.EnumerateObject())
                {
                    count++;
                    if (!right.TryGetProperty(property.Name, out var other) || !Same(property.Value, other))
                    {
                        return false;
                    }
                }

                return count == right.EnumerateObject().Count();
            case JsonValueKind.Array:
                if (left.GetArrayLength() != right.GetArrayLength())
                {
                    return false;
                }

                for (var i = 0; i < left.GetArrayLength(); i++)
                {
                    if (!Same(left[i], right[i]))
                    {
                        return false;
                    }
                }

                return true;
            case JsonValueKind.String:
                return left.GetString() == right.GetString();
            case JsonValueKind.Number:
                return left.GetRawText() == right.GetRawText()
                    || (IsWhole(left) && IsWhole(right)
                        ? left.GetDecimal() == right.GetDecimal()
                        : left.GetDouble() == right.GetDouble());
            default:
                return true;
        }
    }

    /// <summary>
    /// Whether <paramref name="actual"/> matches <paramref name="pattern"/>: an object pattern
    /// checks only the keys it names, an array pattern matches position for position, and
    /// anything else compares exactly.
    /// </summary>
    public static bool Matches(JsonElement actual, JsonElement pattern) => pattern.ValueKind switch
    {
        JsonValueKind.Object => actual.ValueKind == JsonValueKind.Object
            && pattern.EnumerateObject().All(p => actual.TryGetProperty(p.Name, out var at) && Matches(at, p.Value)),
        JsonValueKind.Array => actual.ValueKind == JsonValueKind.Array
            && actual.GetArrayLength() == pattern.GetArrayLength()
            && pattern.EnumerateArray().Zip(actual.EnumerateArray()).All(pair => Matches(pair.Second, pair.First)),
        _ => Same(actual, pattern),
    };

    /// <summary>The value's compact JSON text.</summary>
    /// <exception cref="JsonException">The value can't go on the wire.</exception>
    public static string Write(JsonElement value)
    {
        var writer = new FrameWriter();
        writer.Value(value);
        return writer.ToString();
    }

    internal static void CheckKey(string key)
    {
        if (key == "__proto__")
        {
            throw new JsonException("the key \"__proto__\" isn't allowed");
        }
    }

    private static bool IsWhole(JsonElement number) => number.TryGetInt64(out _) || number.TryGetUInt64(out _);

    private static string Text(ref Utf8JsonReader reader)
    {
        try
        {
            return reader.GetString()!;
        }
        catch (InvalidOperationException)
        {
            throw new JsonException("a string has an unpaired surrogate");
        }
    }

    private static void CheckNumber(ReadOnlySpan<byte> text, double value)
    {
        if (!double.IsFinite(value))
        {
            throw new JsonException($"the number {Encoding.UTF8.GetString(text)} isn't finite");
        }

        if (value == 0 && text[0] == (byte)'-')
        {
            throw new JsonException("negative zero isn't allowed");
        }
    }
}
