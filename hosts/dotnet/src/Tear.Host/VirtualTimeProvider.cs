namespace Tear.Host;

/// <summary>
/// A trial's clock. Time stands still until the test advances it, and timers made from it fire in
/// due order. Give it to the app wherever it takes a <see cref="TimeProvider"/>.
/// </summary>
public sealed class VirtualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<Timer> _timers = [];
    private ulong _now;
    private long _made;

    internal VirtualTimeProvider(ulong nowNs) => _now = nowNs;

    /// <summary>The trial's time, in nanoseconds since the Unix epoch.</summary>
    public ulong NowNs
    {
        get
        {
            lock (_gate)
            {
                return _now;
            }
        }
    }

    /// <summary>UTC: a trial must not depend on the machine's time zone.</summary>
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    /// <inheritdoc/>
    public override long TimestampFrequency => 1_000_000_000;

    /// <summary>When the next timer is due, or null when none is set.</summary>
    internal ulong? NextTimerNs
    {
        get
        {
            lock (_gate)
            {
                return Next()?.Due;
            }
        }
    }

    /// <inheritdoc/>
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks((long)(NowNs / 100));

    /// <inheritdoc/>
    public override long GetTimestamp() => (long)NowNs;

    /// <inheritdoc/>
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new Timer(this, callback, state, Interlocked.Increment(ref _made));
        timer.Change(dueTime, period);
        return timer;
    }

    internal void MoveTo(ulong nowNs)
    {
        lock (_gate)
        {
            _now = Math.Max(_now, nowNs);
        }
    }

    /// <summary>
    /// Fires the next timer due by <paramref name="limitNs"/>, moving the clock to its due time
    /// first. Returns false when there's none.
    /// </summary>
    internal bool FireNext(ulong limitNs)
    {
        Timer? timer;
        lock (_gate)
        {
            timer = Next();
            if (timer?.Due is not { } due || due > limitNs)
            {
                return false;
            }

            _now = Math.Max(_now, due);
            timer.Due = timer.Period is { } period ? due + period : null;
            if (timer.Due is null)
            {
                _timers.Remove(timer);
            }
        }

        timer.Fire();
        return true;
    }

    private Timer? Next() => _timers.MinBy(timer => (timer.Due, timer.Order));

    private sealed class Timer(VirtualTimeProvider clock, TimerCallback callback, object? state, long order) : ITimer
    {
        private readonly ExecutionContext? _context = ExecutionContext.Capture();
        private bool _disposed;

        public long Order => order;

        public ulong? Due { get; set; }

        public ulong? Period { get; private set; }

        public void Fire()
        {
            if (_context is null)
            {
                callback(state);
            }
            else
            {
                ExecutionContext.Run(_context, _ => callback(state), null);
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                if (_disposed)
                {
                    return false;
                }

                clock._timers.Remove(this);
                Due = Nanoseconds(dueTime, nameof(dueTime)) is { } delay ? clock._now + delay : null;
                Period = Nanoseconds(period, nameof(period)) is { } every and > 0 ? every : null;
                if (Due is not null)
                {
                    clock._timers.Add(this);
                }

                return true;
            }
        }

        public void Dispose()
        {
            lock (clock._gate)
            {
                _disposed = true;
                clock._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        private static ulong? Nanoseconds(TimeSpan span, string name) =>
            span == Timeout.InfiniteTimeSpan ? null
            : span >= TimeSpan.Zero ? (ulong)span.Ticks * 100
            : throw new ArgumentOutOfRangeException(name);
    }
}
