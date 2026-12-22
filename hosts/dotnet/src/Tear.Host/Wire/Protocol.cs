using System.Text.Json;

namespace Tear.Host;

/// <summary>A call an app opened to one of its stand-in services, waiting for the test to answer it.</summary>
/// <param name="Id">The call's id, unique in the trial: <c>payments#1</c>.</param>
/// <param name="Service">The stand-in service the app called.</param>
/// <param name="Method">The HTTP method.</param>
/// <param name="Path">The request's path and query.</param>
/// <param name="Headers">The request's headers by lowercase name, each with its values in order.</param>
/// <param name="Body">The request's body: JSON when it was JSON, else text.</param>
/// <param name="Started">Whether a streamed reply to it has begun.</param>
public sealed record OpenCall(
    string Id,
    string Service,
    string Method,
    string Path,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Headers,
    JsonElement Body,
    bool Started);

/// <summary>A label a passing run must reach in at least this share of its trials.</summary>
public sealed record Cover(string Label, double MinPercent);

internal static class Protocol
{
    public const int Version = 4;
    public const int MaxFrameBytes = 1024 * 1024;
    public const int MaxReassembledBytes = 64 * 1024 * 1024;
    public const int MaxChunksPerFrame = 4096;
    public const int MaxStreams = 16;
    public const ulong MaxId = (1UL << 53) - 1;
}

/// <summary>A frame that breaks the protocol. Nothing after it on the connection can be trusted.</summary>
internal sealed class ProtocolException(string message, ulong? requestId = null) : Exception(message)
{
    /// <summary>The request to answer with the error, when its id could be read.</summary>
    public ulong? RequestId { get; } = requestId;
}

internal sealed record Schedules(Schedule? Platform, Schedule? Runtime, Schedule? Db);

internal abstract record Request
{
    public sealed record Describe : Request;

    public sealed record Open(
        ulong Seed,
        ulong NowNs,
        IReadOnlyList<string> Nodes,
        IReadOnlyDictionary<string, string> Urls,
        string DataDir,
        string? SharedDir,
        string? RecordDir,
        string? Test,
        string? Bug,
        bool Restart) : Request;

    public sealed record Choices(ulong NowNs, IReadOnlyList<OpenCall> Calls) : Request;

    public sealed record Act(string Node, ulong NowNs, JsonElement Action, Schedules Schedules) : Request;

    /// <summary>Runs the timers, or takes one message when <c>Deliver</c> is set.</summary>
    public sealed record Turn(string Node, ulong NowNs, JsonElement? Deliver, Schedules Schedules) : Request;

    public sealed record Settle(string Node, ulong NowNs) : Request;

    public sealed record Evict(string Node, ulong NowNs) : Request;

    public sealed record Reply(string Node, ulong NowNs, IReadOnlyList<OpenCall> Calls) : Request;

    public sealed record Check(ulong NowNs, IReadOnlyList<OpenCall> Calls) : Request;

    public sealed record Close : Request;

    public string Op => GetType().Name.ToLowerInvariant();

    /// <summary>The node the request addresses, when it names one.</summary>
    public string? Target => this switch
    {
        Act act => act.Node,
        Turn turn => turn.Node,
        Settle settle => settle.Node,
        Evict evict => evict.Node,
        Reply reply => reply.Node,
        _ => null,
    };
}

internal sealed record TestInfo(string Id, IReadOnlyList<string> Hosts)
{
    public string? Description { get; init; }
    public int? MaxSteps { get; init; }
    public string? Bug { get; init; }
    public IReadOnlyList<string>? Services { get; init; }
    public int? Concurrency { get; init; }
    public bool? AllowPending { get; init; }
    public int? Processes { get; init; }
    public IReadOnlyList<Cover>? Cover { get; init; }
}

internal sealed record HostEvent(string Name, JsonElement? Data);

internal sealed record WireEvent(string Node, string Name, ulong TimeNs, JsonElement? Data);

internal sealed record Label(string Tag, string? Category = null);

internal abstract record Command
{
    public sealed record ServiceReply(string Service, string Call, JsonElement Part) : Command;

    public sealed record Env(JsonElement Action) : Command;
}

internal sealed record FailureWire(string? Name, string Message)
{
    public JsonElement? Expected { get; init; }
    public JsonElement? Observed { get; init; }
    public JsonElement? Pattern { get; init; }
    public bool KnownBug { get; init; }
    public string? Issue { get; init; }
}

internal sealed record ReplyError(string Kind, string Message, string? Stack = null, FailureWire? Failure = null);

/// <summary>One reply. <c>Result</c> is raw JSON, already written.</summary>
internal sealed record ReplyFrame
{
    public string? Result { get; init; }
    public ReplyError? Error { get; init; }
    public ulong? NextTimerNs { get; init; }

    /// <summary>The node whose timer the reply reports; null before a trial is open.</summary>
    public string? Node { get; init; }

    public IReadOnlyList<WireEvent> Events { get; init; } = [];
    public ScheduleLog Runtime { get; init; } = ScheduleLog.Empty;
    public IReadOnlyList<Command> Commands { get; init; } = [];
    public ulong? NowNs { get; init; }
    public JsonElement? State { get; init; }
    public IReadOnlyList<Label> Labels { get; init; } = [];
}
