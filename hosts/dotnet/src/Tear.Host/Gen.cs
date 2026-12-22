using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tear.Host;

/// <summary>
/// A generator, as data: tear draws the value from its own tape, so every draw replays and
/// shrinks. Build one with <see cref="Gen"/>.
/// </summary>
public sealed class GenDesc
{
    private readonly JsonObject _json;

    internal GenDesc(JsonObject json)
    {
        _json = json;
        Json = JsonSerializer.SerializeToElement(json);
    }

    internal JsonElement Json { get; }

    /// <summary>The shortest a generated string or array may be.</summary>
    public GenDesc MinLength(int length) => WithLength("minLen", length);

    /// <summary>The longest a generated string or array may be.</summary>
    public GenDesc MaxLength(int length) => WithLength("maxLen", length);

    private GenDesc WithLength(string name, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (_json["kind"]!.GetValue<string>() is not ("string" or "array"))
        {
            throw new InvalidOperationException("only strings and arrays have a length");
        }

        var json = (JsonObject)_json.DeepClone();
        json[name] = length;
        return new GenDesc(json);
    }
}

/// <summary>Builds the generators a <see cref="Choice"/> can draw its action from.</summary>
public static class Gen
{
    /// <summary>The value itself; draws nothing.</summary>
    public static GenDesc Constant(object? value) => Make("const", ("value", Node(value)));

    /// <summary><c>true</c> or <c>false</c>.</summary>
    public static GenDesc Bool() => Make("bool");

    /// <summary>A whole number from <paramref name="min"/> to <paramref name="max"/>, both included.</summary>
    public static GenDesc Int(long min, long max)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(min, max);
        return Make("int", ("min", min), ("max", max));
    }

    /// <summary>A Unicode string.</summary>
    public static GenDesc String() => Make("string", ("charset", "unicode"));

    /// <summary>A string of letters and digits.</summary>
    public static GenDesc Alphanumeric() => Make("string", ("charset", "alphanumeric"));

    /// <summary>A string of ASCII characters.</summary>
    public static GenDesc Ascii() => Make("string", ("charset", "ascii"));

    /// <summary>A string of printable ASCII characters.</summary>
    public static GenDesc AsciiPrintable() => Make("string", ("charset", "ascii_printable"));

    /// <summary>One of the values.</summary>
    public static GenDesc Element(params object?[] values) =>
        Make("element", ("values", List(values.Select(Node))));

    /// <summary>One of the branches.</summary>
    public static GenDesc OneOf(params GenDesc[] of) => Make("oneOf", ("of", List(of.Select(Node))));

    /// <summary>One of the branches, by weight; each weight is at least 1.</summary>
    public static GenDesc Frequency(params (int Weight, GenDesc Gen)[] of)
    {
        foreach (var (weight, _) in of)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(weight, 1, nameof(of));
        }

        return Make("frequency", ("of", List(of.Select(branch =>
            (JsonNode?)new JsonObject { ["weight"] = branch.Weight, ["gen"] = Node(branch.Gen) }))));
    }

    /// <summary>The value, or <c>null</c>.</summary>
    public static GenDesc Option(GenDesc of) => Make("option", ("of", Node(of)));

    /// <summary>An array of the element.</summary>
    public static GenDesc Array(GenDesc of) => Make("array", ("of", Node(of)));

    /// <summary>A fixed-length array, one value per part.</summary>
    public static GenDesc Tuple(params GenDesc[] of) => Make("tuple", ("of", List(of.Select(Node))));

    /// <summary>
    /// An object drawn field by field:
    /// <c>Gen.Object(("sku", Gen.Element("tea", "mug")), ("quantity", Gen.Int(1, 3)))</c>.
    /// </summary>
    public static GenDesc Object(params (string Name, GenDesc Gen)[] fields)
    {
        if (fields.Length == 0)
        {
            throw new ArgumentException("an object generator needs at least one field", nameof(fields));
        }

        var json = new JsonObject();
        foreach (var (name, gen) in fields)
        {
            json.Add(name, Node(gen));
        }

        // JavaScript moves integer-like keys first, so their order has to be sent separately.
        return fields.Any(field => IsIntegerLike(field.Name))
            ? Make("object", ("fields", json), ("order", List(fields.Select(field => (JsonNode?)field.Name))))
            : Make("object", ("fields", json));
    }

    private static bool IsIntegerLike(string name) =>
        name == "0" || (name.Length > 0 && name[0] != '0' && name.All(char.IsAsciiDigit));

    private static GenDesc Make(string kind, params (string Name, JsonNode? Value)[] fields)
    {
        var json = new JsonObject { ["kind"] = kind };
        foreach (var (name, value) in fields)
        {
            json[name] = value;
        }

        return new GenDesc(json);
    }

    private static JsonArray List(IEnumerable<JsonNode?> items)
    {
        var list = new JsonArray(items.ToArray());
        return list.Count > 0 ? list : throw new ArgumentException("a generator needs at least one value to draw from");
    }

    private static JsonNode? Node(GenDesc gen) => JsonSerializer.SerializeToNode(gen.Json);

    private static JsonNode? Node(object? value) => JsonSerializer.SerializeToNode(TearJson.From(value));
}
