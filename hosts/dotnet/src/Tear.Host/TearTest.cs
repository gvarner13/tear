using System.Text.Json;

namespace Tear.Host;

/// <summary>What <c>tear test</c> needs to know about a test before it opens anything.</summary>
public sealed record TestOptions
{
    /// <summary>One line about the test, for <c>tear test --list</c>.</summary>
    public string? Description { get; init; }

    /// <summary>The most steps a trial takes.</summary>
    public int? MaxSteps { get; init; }

    /// <summary>The bug <c>--plant-bug</c> asks for.</summary>
    public string? Bug { get; init; }

    /// <summary>The external services the app calls. tear stands in for each, and the test answers their calls.</summary>
    public IReadOnlyList<string> Services { get; init; } = [];

    /// <summary>The most actions one step may start together; 2 or more turns concurrent steps on.</summary>
    public int? Concurrency { get; init; }

    /// <summary>Whether a send may still be waiting when the trial ends.</summary>
    public bool? AllowPending { get; init; }

    /// <summary>How many host processes tear may run at once.</summary>
    public int? Processes { get; init; }

    /// <summary>Labels a passing run has to reach.</summary>
    public IReadOnlyList<Cover> Cover { get; init; } = [];

    /// <summary>How tear decides the apps are at rest.</summary>
    public QuietOptions Quiet { get; init; } = new();
}

/// <summary>One action a test offers for the next step: an exact one, or a named generator tear draws from.</summary>
public sealed class Choice
{
    private Choice(int weight)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(weight, 1);
        Weight = weight;
    }

    internal int Weight { get; }

    internal JsonElement Action { get; private init; }

    internal string? Name { get; private init; }

    internal GenDesc? Generator { get; private init; }

    /// <summary>Offers exactly this action. A choice with weight 3 is drawn three times as often as one with 1.</summary>
    public static Choice Exact(object action, int weight = 1) => new(weight) { Action = TearJson.From(action) };

    /// <summary>Offers actions drawn from a generator, listed under a name.</summary>
    public static Choice Generated(string name, GenDesc generator, int weight = 1)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(generator);
        return new Choice(weight) { Name = name, Generator = generator };
    }
}

/// <summary>
/// The action shapes the default <see cref="TearTest{TState}.Act"/> carries out, so most tests
/// need no <c>Act</c> of their own.
/// </summary>
public static class Actions
{
    /// <summary>Sends an action to a host.</summary>
    public static JsonElement Send(string host, object? action) =>
        TearJson.From(new Dictionary<string, object?> { [host] = action });

    /// <summary>Answers a call the app opened to a stand-in service.</summary>
    public static JsonElement Reply(OpenCall call, ServiceReply reply) =>
        TearJson.From(new Dictionary<string, object?> { [call.Service] = new { call = call.Id, part = reply.Part } });

    /// <summary>Moves the trial's clock forward.</summary>
    public static JsonElement Advance(TimeSpan by) => TearJson.From(new { env = AdvanceCommand(by) });

    internal static object AdvanceCommand(TimeSpan by) =>
        by >= TimeSpan.Zero
            ? new { kind = "advance", by = new { ms = by.TotalMilliseconds } }
            : throw new ArgumentOutOfRangeException(nameof(by), by, "time only moves forward");
}

/// <summary>A send a test made, as its reply hook sees it.</summary>
/// <param name="Id"><c>host#n</c>: this host's nth send in the trial.</param>
/// <param name="Step">The step that sent it.</param>
/// <param name="Host">The host it went to.</param>
/// <param name="Action">The action.</param>
public sealed record Sent(string Id, int Step, string Host, JsonElement Action);

/// <summary>A test, with its state type hidden. Derive from <see cref="TearTest{TState}"/>.</summary>
public abstract class TearTest
{
    private protected TearTest()
    {
    }

    /// <summary>The test's name for <c>tear test</c>.</summary>
    public abstract string Id { get; }

    /// <summary>What tear should know before it opens the test.</summary>
    public virtual TestOptions Options { get; } = new();

    /// <summary>The apps the test composes.</summary>
    public abstract IReadOnlyList<HostSpec> Hosts { get; }

    internal abstract Trial Open(Request.Open open);

    internal TestInfo Describe()
    {
        var options = Options;
        var info = new TestInfo(Id, Hosts.Select(host => host.Name).ToArray())
        {
            Description = options.Description,
            MaxSteps = options.MaxSteps,
            Bug = options.Bug,
            Services = options.Services.Count > 0 ? options.Services : null,
            Concurrency = options.Concurrency,
            AllowPending = options.AllowPending,
            Processes = options.Processes,
            Cover = options.Cover.Count > 0 ? options.Cover : null,
        };
        Require(Id.Length > 0, "a test needs a non-empty Id");
        Require(info.Hosts.Count > 0, "it has no hosts");
        Require(info.Hosts.All(name => name.Length > 0) && info.Hosts.Distinct().Count() == info.Hosts.Count, "its host names must be non-empty and different");
        Require(info.MaxSteps is null or > 0, "MaxSteps is 1 or more");
        Require(info.Bug is null or { Length: > 0 }, "Bug must not be empty");
        Require(options.Services.All(name => name.Length > 0 && name != "env" && !info.Hosts.Contains(name)) && options.Services.Distinct().Count() == options.Services.Count, "its service names must be non-empty, different, and not a host's name or \"env\"");
        Require(info.Concurrency is null or >= 2, "Concurrency is 2 or more; leave it out for one action at a time");
        Require(info.Processes is null or > 0, "Processes is 1 or more");
        Require(options.Cover.All(item => item.Label.Length > 0 && item.MinPercent is >= 0 and <= 100) && options.Cover.DistinctBy(item => item.Label).Count() == options.Cover.Count, "a Cover label is non-empty and given once, with a percentage from 0 to 100");
        return info;
    }

    private void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"test \"{Id}\": {message}");
        }
    }
}

/// <summary>
/// A test: it composes real apps, offers choices for each step, and checks its rules whenever the
/// apps are at rest.
/// </summary>
/// <typeparam name="TState">
/// The test's own record of what should be true. It's shown with every step, so it must serialize.
/// </typeparam>
public abstract class TearTest<TState> : TearTest
{
    /// <summary>The state a trial starts from; a new one for every trial.</summary>
    public abstract TState InitialState();

    /// <summary>What may happen next. Read-only.</summary>
    public abstract IEnumerable<Choice> Choices(World<TState> w);

    /// <summary>
    /// Carries the chosen action out. The default does what the <see cref="Actions"/> builders
    /// describe: an object whose one key is a host, a service or <c>env</c>.
    /// </summary>
    public virtual void Act(World<TState> w, JsonElement action) => w.Perform(action);

    /// <summary>Receives a host's reply to one send. May update the state and assert.</summary>
    public virtual void Reply(World<TState> w, Sent sent, JsonElement reply)
    {
    }

    /// <summary>The rules that hold whenever the apps are at rest, after boot and after every step. Read-only.</summary>
    public virtual void Check(World<TState> w)
    {
    }

    internal sealed override Trial Open(Request.Open open) => new Trial<TState>(this, Describe(), open);
}

/// <summary>
/// A test that needs no record of its own, because the apps' snapshots already show everything its
/// rules are about. Most web API tests are this kind.
/// </summary>
public abstract class StatelessTest : TearTest<NoState>
{
    /// <inheritdoc/>
    public sealed override NoState InitialState() => new();
}

/// <summary>The state of a <see cref="StatelessTest"/>: empty.</summary>
public sealed record NoState;

/// <summary>What a test's hooks see and do.</summary>
public sealed class World<TState>
{
    private readonly Trial<TState> _trial;

    internal World(Trial<TState> trial, TState state, int step)
    {
        _trial = trial;
        State = state;
        Step = step;
    }

    /// <summary>The test's state. <c>Act</c> and <c>Reply</c> may change or replace it.</summary>
    public TState State { get; set; }

    /// <summary>The current step: 1 for the first, 0 at boot.</summary>
    public int Step { get; }

    /// <summary>The trial's seed: the only randomness a test may use.</summary>
    public ulong Seed => _trial.Context.Seed;

    /// <summary>The planted bug, when there is one.</summary>
    public string? Bug => _trial.Context.Bug;

    /// <summary>The trial's time.</summary>
    public DateTimeOffset Now => _trial.Context.Clock.GetUtcNow();

    /// <summary>The calls the apps have open to stand-in services, oldest first.</summary>
    public IReadOnlyList<OpenCall> Calls => _trial.Calls;

    /// <summary>A host's snapshot from the last time the apps were at rest; JSON <c>null</c> when it has none.</summary>
    public JsonElement Snapshot(string host) => _trial.Snapshot(host);

    /// <summary>The live app, to read from. Its host type is what the spec's open function returned.</summary>
    public THost App<THost>(string host)
        where THost : class, ITearHost => _trial.App(host) as THost
            ?? throw new InvalidOperationException($"host \"{host}\" isn't a {typeof(THost).Name}");

    /// <summary>Sends an action to a host. The reply comes to <see cref="TearTest{TState}.Reply"/>. Only in <c>Act</c>.</summary>
    public Sent Send(string host, object? action) => _trial.RecordSend(host, TearJson.From(action), Step);

    /// <summary>Answers a call the app opened to a stand-in service. Only in <c>Act</c>.</summary>
    public void Reply(OpenCall call, ServiceReply reply) => _trial.RecordReply(call.Service, call.Id, reply.Part);

    /// <summary>Moves the trial's clock forward, firing the timers that fall due. Only in <c>Act</c>.</summary>
    public void Advance(TimeSpan by) => _trial.RecordAdvance(TearJson.From(Actions.AdvanceCommand(by)));

    /// <summary>Adds an entry to the trial's history, shown with the step.</summary>
    public void Emit(string name, object? data = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        _trial.Emit(new HostEvent(name, data is null ? null : TearJson.From(data)));
    }

    /// <summary>Reports that this check saw something worth covering; see <see cref="TestOptions.Cover"/>. Only in <c>Check</c>.</summary>
    public void Collect(string label, string? category = null) => _trial.Collect(new Label(label, category));

    internal void Perform(JsonElement action)
    {
        if (action.ValueKind != JsonValueKind.Object || action.EnumerateObject().Count() != 1)
        {
            throw new InvalidOperationException("the default Act takes an object with one key: a host, a service or env (see Actions)");
        }

        var only = action.EnumerateObject().First();
        if (_trial.HasHost(only.Name))
        {
            Send(only.Name, only.Value);
        }
        else if (only.Name == "env")
        {
            _trial.RecordAdvance(only.Value);
        }
        else if (only.Value.ValueKind == JsonValueKind.Object
            && only.Value.TryGetProperty("call", out var call) && call.ValueKind == JsonValueKind.String
            && only.Value.TryGetProperty("part", out var part))
        {
            _trial.RecordReply(only.Name, call.GetString()!, part);
        }
        else
        {
            throw new InvalidOperationException($"\"{only.Name}\" is neither a host, a service call to answer nor env");
        }
    }
}
