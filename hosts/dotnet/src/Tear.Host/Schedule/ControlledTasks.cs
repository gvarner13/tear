using System.Collections.Concurrent;
using System.Diagnostics;

namespace Tear.Host;

/// <summary>How long <see cref="ControlledTasks"/> waits before it calls an app quiet, or stuck.</summary>
public sealed record QuietOptions
{
    /// <summary>
    /// How long a flow that waits on something outside the process (a socket, a database) must
    /// show no activity before it counts as waiting. Raise it when the app calls a real database
    /// whose answers can take longer.
    /// </summary>
    public TimeSpan QuietWindow { get; init; } = TimeSpan.FromMilliseconds(20);

    /// <summary>How long to wait for the app to notice a stand-in service's reply.</summary>
    public TimeSpan ReplyWait { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>When to give up on an app that never goes quiet. Keep it below tear's 10-second call timeout.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(8);
}

/// <summary>
/// Runs an app's async flows one continuation at a time, in an order tear chooses. Each flow (a
/// request, a job) gets its own <see cref="TaskScheduler"/>, so every <c>await</c> in it that keeps
/// its scheduler comes back here, and becomes a point where another flow may go first.
/// </summary>
/// <remarks>
/// Code that leaves its scheduler (<c>ConfigureAwait(false)</c>, <c>Task.Run</c>) runs on the
/// thread pool. It isn't explored, but it's kept apart from the flows: a step takes the pool's only
/// worker, and what it starts runs after it, one item at a time, before the next choice. Otherwise an
/// <c>await</c> would sometimes find its task done already and go on without coming back here.
/// </remarks>
public sealed class ControlledTasks
{
    /// <summary>A step's thread also stops for a moment for the JIT, which isn't a wait of the app's.</summary>
    private const int BlockedLooks = 3;

    private const string NeverRests = "the app never comes to rest. Something in it keeps running: a loop, a blocking call in Task.Run, "
        + "or a poll on the real clock (use the injected TimeProvider)";

    private readonly List<Flow> _flows = [];
    private readonly VirtualTimeProvider _clock;
    private readonly QuietOptions _options;
    private long _movedAt = Stopwatch.GetTimestamp();
    private long _calmActivity;
    private long _quietActivity;
    private bool _timerFired;
    private volatile bool _released;
    private string? _stuck;

    /// <summary>Creates a scheduler whose flows live on <paramref name="clock"/>.</summary>
    internal ControlledTasks(VirtualTimeProvider clock, QuietOptions options)
    {
        _clock = clock;
        _options = options;
    }

    /// <summary>
    /// The scheduler that picks between flows, for a host that orders some of its work itself.
    /// </summary>
    public StepScheduler Scheduler { get; } = new();

    /// <summary>How much this scheduler has done; it doesn't move while the app is only read.</summary>
    internal ulong Progress => Scheduler.Progress + (ulong)_flows.Count;

    /// <summary>
    /// Starts a flow. <paramref name="run"/> is called on the thread pool with the flow's
    /// scheduler; the work it starts there is what tear orders. The label names the flow in
    /// recorded schedules, so keep it the same across code changes.
    /// </summary>
    public Task Start(string label, Func<TaskScheduler, Task> run)
    {
        var flow = new Flow(this, $"{_flows.Count + 1}", label);
        _flows.Add(flow);
        flow.Completion = Task.Run(() => run(flow.Tasks));
        flow.Moved = true;
        _movedAt = Stopwatch.GetTimestamp();
        return flow.Completion;
    }

    /// <summary>
    /// Runs the flows until nothing can move without the test: every flow is done or waiting on
    /// time, a stand-in service or the outside world.
    /// </summary>
    /// <exception cref="NoQuietException">The app kept working, or a flow blocked its thread.</exception>
    public void RunToQuiet() => RunToQuiet(serviceReplies: 0, last: true);

    /// <param name="serviceReplies">How many stand-in replies tear has just sent, which the app is about to see.</param>
    /// <param name="last">
    /// False while the clock is on its way through several timers: work outside any flow then gets
    /// its quiet window once, at the end, instead of once a timer.
    /// </param>
    internal void RunToQuiet(int serviceReplies, bool last)
    {
        if (_stuck is not null)
        {
            throw new NoQuietException(_stuck);
        }

        var elapsed = Stopwatch.StartNew();
        if (serviceReplies > 0)
        {
            while (PoolProbe.Activity == _quietActivity && elapsed.Elapsed < _options.ReplyWait)
            {
                Thread.Sleep(1);
            }

            _movedAt = Stopwatch.GetTimestamp();
            foreach (var flow in _flows)
            {
                flow.Moved = true;
            }
        }

        WaitForPool(elapsed);
        PoolProbe.Narrow();
        try
        {
            RunFlows(elapsed, last);
        }
        finally
        {
            PoolProbe.Widen();
        }

        _quietActivity = PoolProbe.Activity;
    }

    private void RunFlows(Stopwatch elapsed, bool last)
    {
        while (true)
        {
            WaitForPool(elapsed);
            if (OutsideAnswered(last))
            {
                continue;
            }

            var runnable = _flows.Where(flow => flow.HasWork).ToArray();
            if (runnable.Length > 0)
            {
                var flow = runnable[Scheduler.Pick(runnable.Select(f => f.Identity).ToArray())];
                Execute(flow);
                flow.Moved = true;
                _movedAt = Stopwatch.GetTimestamp();
            }
            else if (!FireNext(_clock.NowNs))
            {
                return;
            }
        }
    }

    /// <summary>Fires the next timer due by <paramref name="limitNs"/>; false when there's none.</summary>
    internal bool FireNext(ulong limitNs)
    {
        if (!_clock.FireNext(limitNs))
        {
            return false;
        }

        _timerFired = true;
        _movedAt = Stopwatch.GetTimestamp();
        return true;
    }

    /// <summary>
    /// Waits for the flows to end and the pool to empty, up to a limit, so what a closed trial left
    /// running can't reach into the next one. Only after <see cref="Release"/>.
    /// </summary>
    internal bool Drain(TimeSpan limit)
    {
        var elapsed = Stopwatch.StartNew();
        var spin = new SpinWait();
        while (_flows.Any(flow => !flow.IsDone) || !PoolProbe.IsIdle())
        {
            if (elapsed.Elapsed > limit)
            {
                return false;
            }

            spin.SpinOnce();
        }

        return true;
    }

    /// <summary>
    /// Lets every flow go on the thread pool, uncontrolled, so nothing in the app's shutdown waits
    /// for a turn that never comes.
    /// </summary>
    internal void Release()
    {
        _released = true;
        foreach (var flow in _flows)
        {
            flow.Tasks.Release();
        }
    }

    private void WaitForPool(Stopwatch elapsed)
    {
        var spin = new SpinWait();
        PoolProbe.StartWaiting();
        while (!PoolProbe.IsIdle())
        {
            GiveUpAfter(elapsed, () => NeverRests);
            PoolProbe.GrowIfStuck();
            spin.SpinOnce();
        }

        GiveUpAfter(elapsed, () => NeverRests);
    }

    /// <summary>
    /// Gives work that may be waiting on a socket one quiet window to hear back. Returns true when
    /// something happened, so the caller looks again; false once the window passes with nothing
    /// heard, or when nothing has moved since the last one did.
    /// </summary>
    private bool OutsideAnswered(bool last)
    {
        var waiting = _flows.Any(flow => flow is { Moved: true, IsDone: false, HasWork: false });
        var background = last
            && !_flows.Any(flow => flow.HasWork)
            && PoolProbe.Activity != _calmActivity
            && (_timerFired || _flows.Any(flow => !flow.IsDone));
        if (!waiting && !background)
        {
            return false;
        }

        var ready = _flows.Count(flow => flow.HasWork);
        var before = PoolProbe.Activity;
        while (Stopwatch.GetElapsedTime(_movedAt) < _options.QuietWindow)
        {
            Thread.Sleep(1);
            if (PoolProbe.Activity != before || _flows.Count(flow => flow.HasWork) != ready)
            {
                _movedAt = Stopwatch.GetTimestamp();
                return true;
            }
        }

        foreach (var flow in _flows)
        {
            flow.Moved = false;
        }

        _timerFired = false;
        _calmActivity = before;
        return false;
    }

    private void Execute(Flow flow)
    {
        if (!flow.Tasks.TryTake(out var task))
        {
            return;
        }

        var step = new Step(() => flow.Tasks.Run(task));
        PoolProbe.Run(step);
        var elapsed = Stopwatch.StartNew();
        var blocked = 0;
        var lent = false;
        try
        {
            while (!step.Wait(TimeSpan.FromMilliseconds(2)))
            {
                blocked = step.IsBlocked ? blocked + 1 : 0;
                if (blocked >= BlockedLooks)
                {
                    // Sync over async: the step waits for work that needs the pool, or for later work
                    // of its own flow. A real server would run that on another thread, so this does
                    // too. No other flow runs.
                    if (!lent)
                    {
                        lent = true;
                        PoolProbe.Lend();
                    }

                    PoolProbe.GrowIfStuck();
                    if (flow.HasWork && PoolProbe.IsIdle())
                    {
                        Execute(flow);
                        continue;
                    }
                }

                GiveUpAfter(elapsed, () => $"{flow.Identity.Label} blocked its thread for {_options.StallTimeout.TotalSeconds:0.#} s. "
                    + "A synchronous wait (.Result, .Wait(), a lock or a sync HTTP call) on another request, a stand-in service or time "
                    + "can't finish while tear holds the app still; await it instead");
            }
        }
        finally
        {
            if (lent)
            {
                PoolProbe.TakeBack();
            }
        }
    }

    private void GiveUpAfter(Stopwatch elapsed, Func<string> why)
    {
        if (elapsed.Elapsed > _options.StallTimeout)
        {
            _stuck = why();
            throw new NoQuietException(_stuck);
        }
    }

    /// <summary>One async flow: a request or a job.</summary>
    private sealed class Flow(ControlledTasks owner, string id, string label)
    {
        public Task Completion { get; set; } = Task.CompletedTask;

        public ScheduledTask Identity { get; } = new(id, label);

        public FlowScheduler Tasks { get; } = new(owner);

        public bool IsDone => Completion.IsCompleted;

        public bool HasWork => Tasks.HasWork;

        /// <summary>Whether it ran, or may have heard from outside, since the last quiet window.</summary>
        public bool Moved { get; set; }
    }

    private sealed class FlowScheduler(ControlledTasks owner) : TaskScheduler
    {
        private readonly ConcurrentQueue<Task> _queue = new();

        public override int MaximumConcurrencyLevel => 1;

        public bool HasWork
        {
            get
            {
                // A wait inside the flow may have run a queued task already.
                while (_queue.TryPeek(out var next) && next.IsCompleted)
                {
                    _queue.TryDequeue(out _);
                }

                return !_queue.IsEmpty;
            }
        }

        public bool TryTake(out Task task) => _queue.TryDequeue(out task!);

        public void Run(Task task) => TryExecuteTask(task);

        public void Release()
        {
            while (_queue.TryDequeue(out var task))
            {
                RunOnPool(task);
            }
        }

        protected override void QueueTask(Task task)
        {
            _queue.Enqueue(task);
            if (owner._released)
            {
                Release();
            }
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) =>
            Current == this && TryExecuteTask(task);

        protected override IEnumerable<Task> GetScheduledTasks() => _queue.ToArray();

        private void RunOnPool(Task task) => ThreadPool.UnsafeQueueUserWorkItem(_ => TryExecuteTask(task), null);
    }

}

/// <summary>One continuation of a flow, on the pool's worker.</summary>
internal sealed class Step(Action work) : IThreadPoolWorkItem
{
    private readonly ManualResetEventSlim _done = new(false);
    private volatile Thread? _thread;

    public bool IsBlocked => _thread?.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin) ?? false;

    public bool Wait(TimeSpan timeout) => _done.Wait(timeout);

    public void Execute()
    {
        _thread = Thread.CurrentThread;
        try
        {
            work();
        }
        finally
        {
            _done.Set();
        }
    }
}

/// <summary>
/// Watches the process's thread pool, and keeps it to one item at a time while flows run. All of it is called from
/// the serve thread.
/// </summary>
internal static class PoolProbe
{
    private static readonly TimeSpan LearnWindow = TimeSpan.FromMilliseconds(333);
    private static readonly TimeSpan UnlearnWindow = TimeSpan.FromMilliseconds(50);

    private static readonly TimeSpan StuckWindow = TimeSpan.FromMilliseconds(30);
    private static readonly (int Min, int Max) Wide = Limits();

    private static int _alwaysBusy;
    private static long? _belowSince;
    private static long _steps;
    private static int _workers;
    private static int _lent;
    private static (long Activity, long Since) _progress;

    /// <summary>A counter that moves whenever the pool finishes a work item of the app's.</summary>
    public static long Activity => ThreadPool.CompletedWorkItemCount - _steps;

    /// <summary>
    /// Leaves the pool one worker besides the threads the app holds for good, so its items run one
    /// at a time, in the order they were queued.
    /// </summary>
    public static void Narrow() => SetWorkers(1 + _alwaysBusy + _lent);

    /// <summary>Gives the pool its own limits back.</summary>
    public static void Widen()
    {
        ThreadPool.GetMaxThreads(out _, out var ports);
        ThreadPool.SetMaxThreads(Wide.Max, ports);
        ThreadPool.GetMinThreads(out _, out ports);
        ThreadPool.SetMinThreads(Wide.Min, ports);
    }

    /// <summary>Starts the time that <see cref="GrowIfStuck"/> measures.</summary>
    public static void StartWaiting() => _progress = (Activity, Stopwatch.GetTimestamp());

    /// <summary>
    /// Adds a worker when the pool has work and hasn't finished any of it for a while: what's
    /// running may be blocked on what's queued.
    /// </summary>
    public static void GrowIfStuck()
    {
        if (Activity != _progress.Activity || ThreadPool.PendingWorkItemCount == 0)
        {
            StartWaiting();
        }
        else if (Stopwatch.GetElapsedTime(_progress.Since) > StuckWindow)
        {
            SetWorkers(_workers + 1);
            StartWaiting();
        }
    }

    /// <summary>
    /// Runs a step on the narrowed pool's worker, so what's queued meanwhile waits for it. Only
    /// while the pool is idle.
    /// </summary>
    public static void Run(Step step)
    {
        if (_workers != 1 + _alwaysBusy + _lent)
        {
            Narrow();
        }

        _steps++;
        ThreadPool.UnsafeQueueUserWorkItem(step, preferLocal: false);
    }

    /// <summary>Gives the pool another worker in place of one that a step has blocked.</summary>
    public static void Lend()
    {
        _lent++;
        Narrow();
        StartWaiting();
    }

    /// <summary>The blocked step is over, or given up on.</summary>
    public static void TakeBack() => _lent--;

    /// <summary>
    /// No item is queued or running. The counters aren't read together, so an item can move from
    /// queued to running between them: the queue is read again last, and any completion voids the look.
    /// </summary>
    public static bool IsIdle()
    {
        var before = Activity;
        if (ThreadPool.PendingWorkItemCount != 0)
        {
            return false;
        }

        var busy = Busy();
        if (ThreadPool.PendingWorkItemCount != 0 || Activity != before)
        {
            return false;
        }

        Unlearn(busy - _lent);
        return busy <= _alwaysBusy + _lent;
    }

    /// <summary>
    /// Learns how many pool threads the process holds for good, such as a blocking consumer started
    /// with Task.Run. Called while the app is at rest: threads that stay busy through the whole
    /// window are those. A pool that's idle at any look has none, and costs no waiting.
    /// </summary>
    public static void LearnBusyThreads()
    {
        _alwaysBusy = 0;
        _belowSince = null;
        var least = int.MaxValue;
        var spin = new SpinWait();
        var elapsed = Stopwatch.StartNew();
        while (!IsIdle())
        {
            least = Math.Min(least, Busy());
            if (elapsed.Elapsed > LearnWindow)
            {
                _alwaysBusy = least;
                return;
            }

            spin.SpinOnce();
        }
    }

    /// <summary>
    /// Forgets a thread that turned out to be only slow, so its successor's work counts again. A
    /// loop that hops between threads drops out for an instant, which isn't enough.
    /// </summary>
    private static void Unlearn(int busy)
    {
        if (busy >= _alwaysBusy)
        {
            _belowSince = null;
        }
        else if (_belowSince is not { } since)
        {
            _belowSince = Stopwatch.GetTimestamp();
        }
        else if (Stopwatch.GetElapsedTime(since) > UnlearnWindow)
        {
            _alwaysBusy = busy;
            _belowSince = null;
        }
    }

    private static (int, int) Limits()
    {
        ThreadPool.GetMinThreads(out var min, out _);
        ThreadPool.GetMaxThreads(out var max, out _);
        return (min, max);
    }

    private static void SetWorkers(int workers)
    {
        _workers = workers;
        ThreadPool.GetMinThreads(out var min, out var minPorts);
        ThreadPool.GetMaxThreads(out _, out var maxPorts);
        if (min > workers)
        {
            ThreadPool.SetMinThreads(workers, minPorts);
            ThreadPool.SetMaxThreads(workers, maxPorts);
        }
        else
        {
            ThreadPool.SetMaxThreads(workers, maxPorts);
            ThreadPool.SetMinThreads(workers, minPorts);
        }
    }

    private static int Busy()
    {
        ThreadPool.GetMaxThreads(out var most, out _);
        ThreadPool.GetAvailableThreads(out var free, out _);
        // A caller on the pool isn't work the app is doing.
        return most - free - (Thread.CurrentThread.IsThreadPoolThread ? 1 : 0);
    }
}
