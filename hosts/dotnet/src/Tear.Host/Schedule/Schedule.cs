namespace Tear.Host;

/// <summary>How a schedule explores: a biased coin at every choice point, or a few priority changes (PCT).</summary>
public enum ScheduleKind
{
    /// <summary>At each choice point, keep the default task or pick another at random.</summary>
    Random,

    /// <summary>Probabilistic concurrency testing: <c>depth - 1</c> priority changes at random points.</summary>
    Pct,
}

/// <summary>What tear asks of a host's task order for one request.</summary>
public abstract record Schedule
{
    /// <summary>The largest PCT depth tear sends.</summary>
    public const int MaxDepth = 1024;

    private Schedule(uint? calls) => Calls = calls;

    /// <summary>How many acts form this request's concurrent round, when it's a round.</summary>
    public uint? Calls { get; }

    /// <summary>Explores with a seeded strategy.</summary>
    public sealed record Strategy(ScheduleKind Kind, ulong Seed, uint? Depth = null, uint? Points = null, uint? Round = null)
        : Schedule(Round);

    /// <summary>Repeats recorded deviations from the default order.</summary>
    public sealed record Replay(IReadOnlyList<ReplayDecision> Decisions, uint? Round = null) : Schedule(Round);
}

/// <summary>One recorded deviation: at choice point <c>At</c>, or at the <c>Nth</c> meeting of the labels <c>Among</c>, run task <c>Pick</c>.</summary>
public sealed record ReplayDecision(uint At, uint Pick, IReadOnlyList<string>? Among = null, uint? Nth = null);

/// <summary>One decision: the index picked, and the runnable tasks in the default order.</summary>
public sealed record ScheduleDecision(int Pick, IReadOnlyList<string> Runnable);

/// <summary>The decisions a request made.</summary>
public sealed record ScheduleLog(IReadOnlyList<ScheduleDecision> Decisions, IReadOnlyDictionary<string, string> Labels, ulong Forced)
{
    /// <summary>A log with nothing in it.</summary>
    public static ScheduleLog Empty { get; } = new([], new Dictionary<string, string>(), 0);
}

/// <summary>A runnable task: an id, and a label that stays the same when code around it changes.</summary>
public sealed record ScheduledTask(string Id, string? Label = null)
{
    internal string Name => Label ?? Id;
}
