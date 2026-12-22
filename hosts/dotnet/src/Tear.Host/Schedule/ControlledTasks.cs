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
/// thread pool. It isn't explored, but it's finished before the next choice, so it never runs
/// beside another flow's step.
/// </remarks>
public sealed class ControlledTasks
{
    private readonly List<Flow> _flows = [];
    private readonly Stack<Runner> _idleRunners = new();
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
        LearnBusyThreads();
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
                break;
            }
        }

        _quietActivity = PoolProbe.Activity;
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
    /// Learns how many pool threads the app holds for good, such as a blocking consumer started
    /// with Task.Run. Called while the app is at rest.
    /// </summary>
    internal static void LearnBusyThreads() => PoolProbe.Calibrate();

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

        while (_idleRunners.TryPop(out var runner))
        {
            runner.Stop();
        }
    }

    private void WaitForPool(Stopwatch elapsed)
    {
        var spin = new SpinWait();
        while (!PoolProbe.IsIdle())
        {
            GiveUpAfter(elapsed, () => "the app is still working on the thread pool. "
                + "Something in it never finishes: a loop, a blocking call in Task.Run, or a poll on the real clock (use the injected TimeProvider)");
            spin.SpinOnce();
        }

        GiveUpAfter(elapsed, () => "the app kept working without coming to rest: a loop of awaits, or a poll on the real clock (use the injected TimeProvider)");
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

        var runner = _idleRunners.TryPop(out var idle) ? idle : new Runner();
        runner.Run(() => flow.Tasks.Run(task));
        var elapsed = Stopwatch.StartNew();
        while (!runner.Wait(TimeSpan.FromMilliseconds(2)))
        {
            // Sync over async: the step blocks its thread on later work of its own flow. A real
            // server would run that on another thread, so this does too. No other flow runs.
            if (runner.IsBlocked && flow.HasWork && PoolProbe.IsIdle())
            {
                Execute(flow);
                continue;
            }

            GiveUpAfter(elapsed, () => $"{flow.Identity.Label} blocked its thread for {_options.StallTimeout.TotalSeconds:0.#} s. "
                + "A synchronous wait (.Result, .Wait(), a lock or a sync HTTP call) on another request, a stand-in service or time "
                + "can't finish while tear holds the app still; await it instead");
        }

        _idleRunners.Push(runner);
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

    /// <summary>
    /// A thread that runs one step at a time. It isn't a pool thread, so a step in progress never
    /// makes the pool look busy.
    /// </summary>
    private sealed class Runner
    {
        private readonly SemaphoreSlim _start = new(0);
        private readonly ManualResetEventSlim _done = new(false);
        private readonly Thread _thread;
        private Action? _work;

        public Runner()
        {
            _thread = new Thread(Loop) { IsBackground = true, Name = "tear flow step" };
            _thread.Start();
        }

        public bool IsBlocked => _thread.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin);

        public void Run(Action work)
        {
            _done.Reset();
            _work = work;
            _start.Release();
        }

        public bool Wait(TimeSpan timeout) => _done.Wait(timeout);

        public void Stop()
        {
            _work = null;
            _start.Release();
        }

        private void Loop()
        {
            while (true)
            {
                _start.Wait();
                if (_work is not { } work)
                {
                    return;
                }

                work();
                _done.Set();
            }
        }
    }
}

/// <summary>Whether the process's thread pool has anything to do.</summary>
internal static class PoolProbe
{
    private static int _alwaysBusy;

    /// <summary>A counter that moves whenever the pool finishes a work item.</summary>
    public static long Activity => ThreadPool.CompletedWorkItemCount;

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

        if (busy < _alwaysBusy)
        {
            _alwaysBusy = busy;
        }

        return busy <= _alwaysBusy;
    }

    /// <summary>
    /// Learns how many pool threads the app holds for good, such as a blocking consumer started
    /// with Task.Run. Called while the app is at rest: a thread that's busy through a third of a
    /// second in which the pool finishes nothing is one of those.
    /// </summary>
    public static void Calibrate()
    {
        var spin = new SpinWait();
        var still = Stopwatch.StartNew();
        var last = (Activity, Busy());
        while (!IsIdle())
        {
            var now = (Activity, Busy());
            if (now != last || ThreadPool.PendingWorkItemCount != 0)
            {
                last = now;
                still.Restart();
            }
            else if (still.ElapsedMilliseconds > 333)
            {
                _alwaysBusy = now.Item2;
                return;
            }

            spin.SpinOnce();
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
