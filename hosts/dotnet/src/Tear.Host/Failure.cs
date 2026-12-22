using System.Text.Json;

namespace Tear.Host;

/// <summary>A failed assertion, with a name that identifies it across runs.</summary>
public sealed class TearAssertException : Exception
{
    internal TearAssertException(FailureWire failure)
        : base(failure.Name is null ? failure.Message : $"{failure.Name}: {failure.Message}") => Failure = failure;

    /// <summary>The assertion's name: tear's identity for the failure.</summary>
    public string? Name => Failure.Name;

    internal FailureWire Failure { get; }
}

/// <summary>
/// Assertions for a test's hooks. Each one has a name, and tear shrinks towards a failure with the
/// same name, so give every rule its own.
/// </summary>
public static class Expect
{
    private const int PreviewLimit = 2000;

    /// <summary>Starts a comparison: <c>Expect.That(stock, "stock is never negative").ToEqual(0)</c>.</summary>
    public static Expectation That(object? actual, string name) => new(TearJson.From(actual), Named(name));

    /// <summary>Asserts that a condition holds.</summary>
    public static void True(bool condition, string name, string? message = null)
    {
        if (!condition)
        {
            throw Fail(name, message);
        }
    }

    /// <summary>A failure to throw: <c>throw Expect.Fail("no double charge", $"charged {n} times")</c>.</summary>
    public static TearAssertException Fail(string name, string? message = null) =>
        new(new FailureWire(Named(name), message ?? name));

    /// <summary>
    /// Marks the step as a bug you already know: tear skips it, stops or fails as its
    /// <c>--masks</c> says.
    /// </summary>
    public static TearAssertException KnownBug(string name, string? issue = null) =>
        new(new FailureWire(Named(name), "known bug: " + name) { KnownBug = true, Issue = string.IsNullOrEmpty(issue) ? null : issue });

    internal static string Preview(JsonElement value)
    {
        var text = value.GetRawText();
        return text.Length <= PreviewLimit ? text : text[..PreviewLimit] + "…";
    }

    private static string Named(string name) =>
        name.Length > 0 ? name : throw new ArgumentException("an assertion needs a name", nameof(name));
}

/// <summary>A value an assertion looks at; see <see cref="Expect.That"/>.</summary>
public sealed class Expectation
{
    private readonly JsonElement _actual;
    private readonly string _name;

    internal Expectation(JsonElement actual, string name) => (_actual, _name) = (actual, name);

    /// <summary>Asserts that the value is exactly <paramref name="expected"/>, compared as JSON.</summary>
    public void ToEqual(object? expected)
    {
        var want = TearJson.From(expected);
        if (!TearJson.Same(_actual, want))
        {
            throw new TearAssertException(new FailureWire(_name, $"{Expect.Preview(_actual)} != {Expect.Preview(want)}")
            {
                Expected = want,
                Observed = _actual,
            });
        }
    }

    /// <summary>Asserts that the value has everything in <paramref name="pattern"/>; objects may have more keys.</summary>
    public void ToMatch(object? pattern)
    {
        var want = TearJson.From(pattern);
        if (!TearJson.Matches(_actual, want))
        {
            throw new TearAssertException(new FailureWire(_name, $"observed {Expect.Preview(_actual)} does not match pattern {Expect.Preview(want)}")
            {
                Pattern = want,
                Observed = _actual,
            });
        }
    }
}

/// <summary>A host error that isn't an assertion, with the protocol's kind.</summary>
internal sealed class HostException(string kind, string message) : Exception(message)
{
    public const string Defect = "defect";
    public const string SettleDidWork = "settle-did-work";
    public const string NoQuiet = "no-quiet";
    public const string UnknownNode = "unknown-node";
    public const string NotOpen = "not-open";
    public const string ProtocolError = "protocol";
    public const string Assert = "assert";

    public string Kind { get; } = kind;
}

/// <summary>The app never came to rest: work kept arriving, or something blocked a thread.</summary>
public sealed class NoQuietException(string message) : Exception(message);
