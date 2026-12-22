using System.Text.Json;

namespace Tear.Host;

/// <summary>What one act did: a single send's reply, and the commands tear performs after it.</summary>
internal sealed record ActOutcome(JsonElement Result, IReadOnlyList<Command> Commands);

/// <summary>An open trial, with the test's state type hidden: what the serve loop drives.</summary>
internal abstract class Trial(TestInfo info)
{
    public TestInfo Info => info;

    public abstract ulong NowNs { get; }

    public abstract ulong? NextTimerNs { get; }

    /// <summary>The labels the latest check collected.</summary>
    public abstract IReadOnlyList<Label> Labels { get; }

    /// <summary>The state as JSON; one that can't be written fails as an assertion named "state".</summary>
    public abstract JsonElement State();

    public abstract IReadOnlyList<Choice> ReadChoices(Moment at);

    public abstract IReadOnlyList<ActOutcome> Act(Moment at, IReadOnlyList<JsonElement> actions, Schedule? schedule);

    public abstract void Turn(Moment at, Schedule? schedule);

    public abstract JsonElement Settle(Moment at);

    public abstract void DeliverReplies(Moment at);

    public abstract void Check(Moment at);

    public abstract IReadOnlyList<HostEvent> TakeEvents();

    public abstract ScheduleLog TakeSchedule();

    public abstract void Close();
}

/// <summary>When a request happens: its step, tear's clock, and the calls open to stand-ins.</summary>
internal readonly record struct Moment(int Step, bool BeginsStep, ulong NowNs, IReadOnlyList<OpenCall> Calls);

/// <summary>
/// One trial of a test: its state, its apps, their snapshots, and the replies waiting for the
/// test's reply hook. Every hook runs on the serve thread, one at a time.
/// </summary>
internal sealed class Trial<TState> : Trial
{
    private const int MaxTimersPerAdvance = 10_000;
    private static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(2);

    private readonly TearTest<TState> _test;
    private readonly HashSet<string> _services;
    private readonly List<(string Name, ITearHost App)> _apps = [];
    private readonly List<HostEvent> _events = [];
    private readonly Queue<(Sent Sent, JsonElement Reply)> _replies = new();
    private readonly Dictionary<string, int> _sendCounts = [];
    private Dictionary<string, JsonElement> _snapshots = [];
    private List<Label> _collected = [];
    private List<Recorded>? _recording;
    private TState _state;
    private bool _checking;
    private bool _observed;
    private bool _acted;
    private int _serviceReplies;
    private int _reportedDecisions;
    private ulong _reportedForced;

    public Trial(TearTest<TState> test, TestInfo info, Request.Open open)
        : base(info)
    {
        _test = test;
        _services = [.. open.Urls.Keys, .. info.Services ?? []];
        var clock = new VirtualTimeProvider(open.NowNs);
        Context = new HostContext(open, clock, new ControlledTasks(clock, test.Options.Quiet));
        _state = test.InitialState();
        try
        {
            foreach (var host in test.Hosts)
            {
                _apps.Add((host.Name, Wait(host.OpenAsync(Context))));
            }

            ControlledTasks.LearnBusyThreads();
            SettleHosts();
            Observe();
            RunCheck(0);
        }
        catch
        {
            Close();
            throw;
        }
    }

    public HostContext Context { get; }

    public IReadOnlyList<OpenCall> Calls { get; private set; } = [];

    public override ulong NowNs => Context.Clock.NowNs;

    public override ulong? NextTimerNs => Context.Clock.NextTimerNs;

    public override IReadOnlyList<Label> Labels => _collected;

    private ControlledTasks Tasks => Context.Tasks;

    public override JsonElement State()
    {
        try
        {
            return TearJson.From(_state);
        }
        catch (Exception error)
        {
            throw new TearAssertException(new FailureWire("state", error.Message));
        }
    }

    public override IReadOnlyList<Choice> ReadChoices(Moment at)
    {
        Prepare(at);
        BeginSchedule(null);
        return ReadOnly("Choices", "its choices were read", at.Step, w => _test.Choices(w).ToArray());
    }

    public override IReadOnlyList<ActOutcome> Act(Moment at, IReadOnlyList<JsonElement> actions, Schedule? schedule)
    {
        Prepare(at);
        var acts = actions.Select(action => Record(at.Step, action)).ToArray();
        CheckOrder(acts.SelectMany(act => act).ToArray(), concurrent: actions.Count > 1);
        BeginSchedule(schedule);
        _acted = true;

        var answers = Send(acts);
        var commands = new List<Command>();
        foreach (var item in acts.SelectMany(act => act))
        {
            switch (item)
            {
                case Recorded.Advance advance:
                    Advance(advance.ByNs);
                    commands.Add(new Command.Env(advance.Action));
                    break;
                case Recorded.Service service:
                    _serviceReplies++;
                    commands.Add(service.Reply);
                    break;
            }
        }

        return acts.Select((act, index) => new ActOutcome(
            act.OfType<Recorded.Send>().ToArray() is [var only] ? answers[only.Sent.Id] : TearJson.Null,
            index == 0 ? commands : [])).ToArray();
    }

    public override void Turn(Moment at, Schedule? schedule)
    {
        Prepare(at);
        BeginSchedule(schedule, continuation: true);
        SettleHosts();
        _acted = true;
    }

    public override JsonElement Settle(Moment at)
    {
        Prepare(at);
        SettleHosts();
        Observe();
        return _apps.Count == 1
            ? Snapshot(_apps[0].Name)
            : TearJson.From(_snapshots);
    }

    public override void DeliverReplies(Moment at)
    {
        Prepare(at);
        while (_replies.TryDequeue(out var item))
        {
            var (sent, reply) = item;
            try
            {
                Hook(at.Step, w =>
                {
                    _test.Reply(w, sent, reply);
                    return true;
                });
            }
            catch (TearAssertException error)
            {
                var tag = Tag(sent.Action) ?? sent.Host;
                throw new TearAssertException(error.Failure with
                {
                    Name = error.Failure.Name ?? tag,
                    Message = $"reply to {sent.Host}/{tag} (sent in step {sent.Step}): {error.Failure.Message}",
                });
            }
            catch (Exception error)
            {
                throw new HostException(HostException.Defect, $"reply to {sent.Host} (sent in step {sent.Step}): {error}");
            }
        }
    }

    public override void Check(Moment at)
    {
        Prepare(at);
        RunCheck(at.Step);
    }

    public override IReadOnlyList<HostEvent> TakeEvents()
    {
        var events = _events.ToArray();
        _events.Clear();
        return events;
    }

    public override ScheduleLog TakeSchedule()
    {
        var log = Tasks.Scheduler.Log();
        var part = log with
        {
            Decisions = log.Decisions.Skip(_reportedDecisions).ToArray(),
            Forced = log.Forced - _reportedForced,
        };
        (_reportedDecisions, _reportedForced) = (log.Decisions.Count, log.Forced);
        return part;
    }

    public override void Close()
    {
        Tasks.Release();
        for (var i = _apps.Count - 1; i >= 0; i--)
        {
            try
            {
                Wait(_apps[i].App.DisposeAsync().AsTask());
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"tear host: closing {_apps[i].Name}: {error.Message}");
            }
        }

        _apps.Clear();
        if (!Tasks.Drain(CloseLimit))
        {
            Console.Error.WriteLine($"tear host: work from this trial is still running after {CloseLimit.TotalSeconds:0} s and may disturb the next one");
        }

        try
        {
            Context.DeleteData();
        }
        catch (IOException error)
        {
            Console.Error.WriteLine($"tear host: the trial's files stay behind: {error.Message}");
        }
    }

    public bool HasHost(string name) => Info.Hosts.Contains(name);

    public ITearHost? App(string name) => _apps.FirstOrDefault(entry => entry.Name == name).App;

    public JsonElement Snapshot(string host) => HasHost(host)
        ? _snapshots.GetValueOrDefault(host, TearJson.Null)
        : throw new InvalidOperationException($"no host is called \"{host}\"");

    public Sent RecordSend(string host, JsonElement action, int step)
    {
        if (!HasHost(host))
        {
            throw new InvalidOperationException($"no host is called \"{host}\"");
        }

        var recording = Recording("Send");
        var count = _sendCounts[host] = _sendCounts.GetValueOrDefault(host) + 1;
        var sent = new Sent($"{host}#{count}", step, host, action);
        recording.Add(new Recorded.Send(sent));
        return sent;
    }

    public void RecordReply(string service, string call, JsonElement part)
    {
        if (!_services.Contains(service))
        {
            throw new InvalidOperationException($"the test declares no service \"{service}\"; list it in TestOptions.Services");
        }

        Recording("Reply").Add(new Recorded.Service(new Command.ServiceReply(service, call, part)));
    }

    public void RecordAdvance(JsonElement action) => Recording("Advance").Add(new Recorded.Advance(action, Duration(action)));

    public void Emit(HostEvent item) => _events.Add(item);

    public void Collect(Label label)
    {
        if (!_checking)
        {
            throw new InvalidOperationException("Collect works only in Check");
        }

        if (!_collected.Contains(label))
        {
            _collected.Add(label);
        }
    }

    private List<Recorded> Recording(string what) =>
        _recording ?? throw new InvalidOperationException($"{what} works only in Act");

    private List<Recorded> Record(int step, JsonElement action)
    {
        var recording = _recording = [];
        try
        {
            Hook(step, w =>
            {
                _test.Act(w, action);
                return true;
            });
        }
        finally
        {
            _recording = null;
        }

        return recording;
    }

    /// <summary>Carries the acts' sends out, each host's together when the acts are concurrent.</summary>
    private Dictionary<string, JsonElement> Send(IReadOnlyList<List<Recorded>> acts)
    {
        var sends = acts.SelectMany(act => act).OfType<Recorded.Send>().Select(send => send.Sent).ToArray();
        var answers = new Dictionary<string, JsonElement>();
        var groups = acts.Count > 1 ? sends.GroupBy(send => send.Host).Select(group => group.ToArray()) : sends.Select(send => new[] { send });
        foreach (var group in groups)
        {
            var app = App(group[0].Host)!;
            var replies = group.Length > 1
                ? Wait(app.RoundAsync(group.Select(send => send.Action).ToArray()))
                : [Wait(app.ActAsync(group[0].Action))];
            if (replies.Count != group.Length)
            {
                throw new HostException(HostException.Defect, $"{group[0].Host}'s round returned {replies.Count} replies for {group.Length} actions");
            }

            for (var i = 0; i < group.Length; i++)
            {
                answers[group[i].Id] = TearJson.From(replies[i]);
            }
        }

        foreach (var send in sends)
        {
            _replies.Enqueue((send, answers[send.Id]));
        }

        return answers;
    }

    private void Advance(ulong byNs)
    {
        var target = checked(NowNs + byNs);
        for (var fired = 0; Tasks.FireNext(target); fired++)
        {
            if (fired == MaxTimersPerAdvance)
            {
                throw new NoQuietException($"more than {MaxTimersPerAdvance} timers fired in one advance; advance by less, or make the app's timer rarer in tests");
            }

            Tasks.RunToQuiet(0, last: false);
        }

        Context.Clock.MoveTo(target);
        SettleHosts();
    }

    private void Prepare(Moment at)
    {
        if (at.BeginsStep)
        {
            _events.Clear();
        }

        Calls = at.Calls;
        Context.Clock.MoveTo(at.NowNs);
    }

    private void SettleHosts()
    {
        foreach (var (name, app) in _apps)
        {
            try
            {
                Wait(app.SettleAsync());
            }
            catch (Exception error) when (error is not (HostException or NoQuietException or TearAssertException))
            {
                throw new NoQuietException($"{name} didn't settle: {error.Message}");
            }
        }

        Tasks.RunToQuiet(_serviceReplies, last: true);
        _serviceReplies = 0;
    }

    private void Observe()
    {
        var before = Work();
        var next = new Dictionary<string, JsonElement>();
        foreach (var (name, app) in _apps)
        {
            var snapshot = TearJson.From(Wait(app.ObserveAsync()));
            if (snapshot.ValueKind != JsonValueKind.Null)
            {
                next[name] = snapshot;
            }
        }

        var moved = _observed && !_acted
            && (next.Count != _snapshots.Count || next.Any(entry => !_snapshots.TryGetValue(entry.Key, out var old) || !TearJson.Same(old, entry.Value)));
        if (moved || Work() != before)
        {
            throw new HostException(HostException.SettleDidWork, "the app did work while it was only being observed");
        }

        _snapshots = next;
        _observed = true;
        _acted = false;
    }

    private void RunCheck(int step)
    {
        BeginSchedule(null);
        _collected = [];
        _checking = true;
        try
        {
            ReadOnly("Check", "it was checked", step, w =>
            {
                _test.Check(w);
                return true;
            });
        }
        finally
        {
            _checking = false;
        }
    }

    private T ReadOnly<T>(string hook, string moment, int step, Func<World<TState>, T> run)
    {
        var work = Work();
        var state = State();
        var result = Hook(step, run);
        if (Work() != work)
        {
            throw new HostException(HostException.SettleDidWork, $"the app did work while {moment}");
        }

        return TearJson.Same(state, State())
            ? result
            : throw new HostException(HostException.Defect, $"{hook} changed the state; only Act and Reply may");
    }

    private T Hook<T>(int step, Func<World<TState>, T> run)
    {
        var world = new World<TState>(this, _state, step);
        try
        {
            return run(world);
        }
        finally
        {
            _state = world.State;
        }
    }

    private (ulong, ulong?) Work() => (Tasks.Progress, NextTimerNs);

    private void BeginSchedule(Schedule? schedule, bool continuation = false)
    {
        (_reportedDecisions, _reportedForced) = (0, 0);
        Tasks.Scheduler.Begin(schedule, continuation);
    }

    /// <summary>
    /// tear performs an act's service replies after the act returns, so nothing in the same act can
    /// come after one. Concurrent acts have no order at all, so they hold sends only.
    /// </summary>
    private static void CheckOrder(IReadOnlyList<Recorded> items, bool concurrent)
    {
        if (concurrent && items.Any(item => item is Recorded.Send) && items.Any(item => item is not Recorded.Send))
        {
            throw new HostException(HostException.Defect, "Act: a concurrent step can't mix sends with service replies or time");
        }

        Recorded? last = null;
        foreach (var item in items)
        {
            if (item is Recorded.Send && last is not (null or Recorded.Send))
            {
                throw new HostException(HostException.Defect, "Act: a step can't send after a service reply or an advance; send first, or make two actions");
            }

            if (item is Recorded.Advance && last is Recorded.Service)
            {
                throw new HostException(HostException.Defect, "Act: a step can't advance time after a service reply, because tear sends the reply once the step is over; make two actions");
            }

            last = item;
        }
    }

    /// <summary>An action's tag: its kind, op or type, or its one key.</summary>
    private static string? Tag(JsonElement action)
    {
        if (action.ValueKind == JsonValueKind.String)
        {
            return action.GetString() is { Length: > 0 } text ? text : null;
        }

        if (action.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var key in new[] { "kind", "op", "type" })
        {
            if (action.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } tag)
            {
                return tag;
            }
        }

        return action.EnumerateObject().ToArray() is [{ Name.Length: > 0 } only] ? only.Name : null;
    }

    private static ulong Duration(JsonElement action)
    {
        if (action.ValueKind == JsonValueKind.Object
            && action.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() == "advance"
            && action.TryGetProperty("by", out var by) && by.ValueKind == JsonValueKind.Object
            && by.TryGetProperty("ms", out var ms) && ms.ValueKind == JsonValueKind.Number
            && ms.GetDouble() is >= 0 and < 1e13 and var amount)
        {
            return (ulong)Math.Round(amount * 1e6);
        }

        throw new InvalidOperationException("a .NET host takes one env action: { kind: \"advance\", by: { ms } }, with 0 or more ms");
    }

    private static void Wait(Task task) => task.GetAwaiter().GetResult();

    private static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();

    private abstract record Recorded
    {
        public sealed record Send(Sent Sent) : Recorded;

        public sealed record Service(Command.ServiceReply Reply) : Recorded;

        public sealed record Advance(JsonElement Action, ulong ByNs) : Recorded;
    }
}
