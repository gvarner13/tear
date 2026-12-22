using System.Text.Json;

namespace Tear.Host;

/// <summary>
/// One app a test drives. tear opens a fresh one for every trial. Actions come in as JSON and
/// replies go back as anything that serializes.
/// </summary>
public interface ITearHost : IAsyncDisposable
{
    /// <summary>
    /// Carries one action out and returns its reply. Work that may wait on time, a stand-in
    /// service or another action must not be awaited here: start it with
    /// <see cref="ControlledTasks.Start"/>, call <see cref="ControlledTasks.RunToQuiet()"/>, reply
    /// that it's pending when it hasn't finished, and show its end in <see cref="ObserveAsync"/>.
    /// </summary>
    Task<object?> ActAsync(JsonElement action);

    /// <summary>
    /// Carries several actions out at once and returns their replies in the same order. The
    /// default runs them one after another.
    /// </summary>
    async Task<IReadOnlyList<object?>> RoundAsync(IReadOnlyList<JsonElement> actions)
    {
        var replies = new List<object?>();
        foreach (var action in actions)
        {
            replies.Add(await ActAsync(action).ConfigureAwait(false));
        }

        return replies;
    }

    /// <summary>
    /// Brings work tear can't see to rest: threads or loops the app runs itself. The thread pool,
    /// timers on <see cref="HostContext.Clock"/> and flows are already taken care of.
    /// </summary>
    Task SettleAsync() => Task.CompletedTask;

    /// <summary>
    /// The host's snapshot at quiet, which the test reads with <c>w.Snapshot(name)</c>. Read-only:
    /// a snapshot that makes the app do work fails the trial.
    /// </summary>
    Task<object?> ObserveAsync() => Task.FromResult<object?>(null);
}

/// <summary>What a trial tells a host when it opens it.</summary>
public sealed class HostContext
{
    private static int _opened;

    internal HostContext(Request.Open open, VirtualTimeProvider clock, ControlledTasks tasks)
    {
        Seed = open.Seed;
        Bug = open.Bug;
        Urls = open.Urls;
        DataDirectory = Path.Combine(open.DataDir.Length > 0 ? open.DataDir : Path.GetTempPath(), $"tear-trial-{Environment.ProcessId}-{Interlocked.Increment(ref _opened)}");
        Directory.CreateDirectory(DataDirectory);
        SharedDirectory = open.SharedDir;
        RecordDirectory = open.RecordDir;
        Clock = clock;
        Tasks = tasks;
    }

    /// <summary>The trial's seed, for any randomness the host needs.</summary>
    public ulong Seed { get; }

    /// <summary>The bug to plant, when tear was asked for one (<c>--plant-bug</c>).</summary>
    public string? Bug { get; }

    /// <summary>Each stand-in service's address.</summary>
    public IReadOnlyDictionary<string, string> Urls { get; }

    /// <summary>A directory for this trial's files: empty when the trial opens, deleted when it closes.</summary>
    public string DataDirectory { get; }

    /// <summary>A directory that outlives trials, when tear gives one.</summary>
    public string? SharedDirectory { get; }

    /// <summary>Where a recording's files go, when tear is recording.</summary>
    public string? RecordDirectory { get; }

    /// <summary>The trial's clock. Pass it to the app as its <see cref="TimeProvider"/>.</summary>
    public VirtualTimeProvider Clock { get; }

    /// <summary>The trial's task scheduler, shared by its hosts. Start the app's requests and jobs on it.</summary>
    public ControlledTasks Tasks { get; }

    /// <summary>tear keeps one directory for a whole run, so each trial clears up its own.</summary>
    internal void DeleteData()
    {
        try
        {
            Directory.Delete(DataDirectory, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
            // tear removes the whole run's directory when it's done, which can come first.
        }
    }
}

/// <summary>A host a test names, and how to open it for a trial.</summary>
public sealed record HostSpec(string Name, Func<HostContext, Task<ITearHost>> OpenAsync);
