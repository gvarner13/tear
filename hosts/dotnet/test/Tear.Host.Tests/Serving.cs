using System.Text;
using System.Text.Json;

// Whether the thread pool is idle is a fact about the whole process.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Tear.Host.Tests;

/// <summary>Drives the real serve loop in memory, one request line at a time.</summary>
internal static class Serving
{
    public const string Open = """{"v":4,"id":1,"op":"open","seed":"7","nowNs":"1000","nodes":["app"],"urls":{},"dataDir":"","bug":null,"restart":false}""";
    public const string Close = """{"v":4,"id":99,"op":"close"}""";

    public static string Choices(ulong id, string calls = "[]") => $$"""{"v":4,"id":{{id}},"op":"choices","nowNs":"0","calls":{{calls}}}""";

    public static string Act(ulong id, string action, string schedules = "{}") =>
        $$"""{"v":4,"id":{{id}},"op":"act","node":"app","nowNs":"0","action":{{action}},"schedules":{{schedules}}}""";

    public static string Turn(ulong id, string schedules = "{}") =>
        $$"""{"v":4,"id":{{id}},"op":"turn","node":"app","nowNs":"0","timers":true,"schedules":{{schedules}}}""";

    public static string Settle(ulong id) => $$"""{"v":4,"id":{{id}},"op":"settle","node":"app","nowNs":"0"}""";

    public static string Reply(ulong id) => $$"""{"v":4,"id":{{id}},"op":"reply","node":"app","nowNs":"0","calls":[]}""";

    public static string Check(ulong id) => $$"""{"v":4,"id":{{id}},"op":"check","nowNs":"0","calls":[]}""";

    public static Task<JsonElement[]> Run(TearTest test, params string[] requests) => Run([test], requests);

    public static async Task<JsonElement[]> Run(TearTest[] tests, params string[] requests)
    {
        var (replies, error) = await RunRaw(tests, requests);
        return error is null ? replies : throw error;
    }

    public static async Task<(JsonElement[] Replies, Exception? Error)> RunRaw(TearTest[] tests, params string[] requests)
    {
        var input = new Queue<string>(requests);
        var replies = new List<JsonElement>();
        var done = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            try
            {
                new ServeLoop(
                    tests,
                    () => input.TryDequeue(out var line) ? Encoding.UTF8.GetBytes(line) : null,
                    line => replies.Add(TearJson.Parse(line))).Run();
                done.SetResult(null);
            }
            catch (Exception error)
            {
                done.SetResult(error);
            }
        }).Start();
        var failure = await done.Task;
        return (replies.ToArray(), failure);
    }

    public static bool Ok(this JsonElement reply) => reply.GetProperty("ok").GetBoolean();

    public static string Kind(this JsonElement reply) => reply.GetProperty("error").GetProperty("kind").GetString()!;

    public static string Message(this JsonElement reply) => reply.GetProperty("error").GetProperty("message").GetString()!;

    public static string Raw(this JsonElement reply, params string[] path) =>
        path.Aggregate(reply, (at, name) => at.GetProperty(name)).GetRawText();
}
