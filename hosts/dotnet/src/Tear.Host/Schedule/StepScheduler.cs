using System.Text;

namespace Tear.Host;

/// <summary>
/// Picks which runnable task goes next at each choice point, and records every decision so tear can
/// replay and shrink it. It draws exactly what tear's Rust, TypeScript, Swift and Kotlin schedulers
/// draw from the same seed.
/// </summary>
/// <remarks>
/// Runnable tasks have a default order: ascending ids, then tasks demoted earlier in the step.
/// Pick 0 runs the first. Any other pick also demotes the task that would have run, so one
/// deviation lasts for the rest of the step.
/// </remarks>
public sealed class StepScheduler
{
    private const uint DefaultDepth = 2;
    private const uint DefaultPoints = 8;

    private readonly HashSet<ulong> _changePoints = [];
    private readonly List<string> _demoted = [];
    private readonly Dictionary<string, uint> _met = [];
    private readonly List<ScheduleDecision> _decisions = [];
    private readonly SortedDictionary<string, string> _labels = new(Utf8Order.Instance);
    private Schedule? _schedule;
    private SplitMix64 _random = new(0);
    private bool[] _used = [];
    private ulong _points;
    private ulong _forced;

    /// <summary>How much scheduling this request has done.</summary>
    internal ulong Progress => (ulong)_decisions.Count + _forced;

    /// <summary>
    /// Starts a request. A step's <c>act</c> starts over; its <c>turn</c> is a
    /// <paramref name="continuation"/> that keeps the demotions, and under the same strategy the
    /// change points and the generator, so a change point is never applied twice.
    /// </summary>
    public void Begin(Schedule? schedule, bool continuation = false)
    {
        _decisions.Clear();
        _labels.Clear();
        _forced = 0;
        if (continuation
            && _schedule is Schedule.Strategy current
            && schedule is Schedule.Strategy next
            && current.Kind == next.Kind)
        {
            _schedule = schedule;
            return;
        }

        if (!continuation)
        {
            _demoted.Clear();
        }

        _schedule = schedule;
        _changePoints.Clear();
        _met.Clear();
        _points = 0;
        _used = schedule is Schedule.Replay replay ? new bool[replay.Decisions.Count] : [];
        if (schedule is not Schedule.Strategy strategy)
        {
            return;
        }

        _random = new SplitMix64(strategy.Seed);
        if (strategy.Kind == ScheduleKind.Pct)
        {
            var depth = Math.Clamp(strategy.Depth ?? DefaultDepth, 1, Schedule.MaxDepth);
            var points = Math.Max(strategy.Points ?? DefaultPoints, 1);
            for (var i = 1; i < depth; i++)
            {
                _changePoints.Add(_random.Below(points));
            }
        }
    }

    /// <summary>The runnable tasks in the default order.</summary>
    public IReadOnlyList<ScheduledTask> Order(IReadOnlyList<ScheduledTask> runnable)
    {
        var ordered = runnable.ToList();
        ordered.Sort((left, right) =>
        {
            var l = _demoted.IndexOf(left.Id);
            var r = _demoted.IndexOf(right.Id);
            return (l < 0, r < 0) switch
            {
                (true, true) => CompareIds(left.Id, right.Id),
                (true, false) => -1,
                (false, true) => 1,
                _ => l.CompareTo(r),
            };
        });
        return ordered;
    }

    /// <summary>
    /// Picks the next task to run from <paramref name="runnable"/> and returns its index there.
    /// With one runnable task there's nothing to choose, so it's only counted.
    /// </summary>
    public int Pick(IReadOnlyList<ScheduledTask> runnable)
    {
        if (runnable.Count == 0)
        {
            throw new ArgumentException("pick needs a runnable task", nameof(runnable));
        }

        if (runnable.Count == 1)
        {
            _forced++;
            return 0;
        }

        var ordered = Order(runnable);
        var point = _points++;
        var others = (ulong)ordered.Count - 1;
        var pick = _schedule switch
        {
            Schedule.Replay replay => Recorded(replay, ordered, point),
            Schedule.Strategy { Kind: ScheduleKind.Random } => _random.Heads() ? 0 : 1 + (int)_random.Below(others),
            Schedule.Strategy => _changePoints.Contains(point) ? 1 + (int)_random.Below(others) : 0,
            _ => 0,
        };

        if (pick > 0)
        {
            _demoted.Remove(ordered[0].Id);
            _demoted.Add(ordered[0].Id);
        }

        foreach (var task in ordered)
        {
            if (task.Label is not null)
            {
                _labels[task.Id] = task.Label;
            }
        }

        _decisions.Add(new ScheduleDecision(pick, ordered.Select(task => task.Id).ToArray()));
        var chosen = ordered[pick];
        for (var i = 0; i < runnable.Count; i++)
        {
            if (ReferenceEquals(runnable[i], chosen))
            {
                return i;
            }
        }

        throw new InvalidOperationException("the picked task left the runnable list");
    }

    /// <summary>The decisions made since <see cref="Begin"/>.</summary>
    public ScheduleLog Log() => new(
        _decisions.ToArray(),
        _labels.ToDictionary(entry => entry.Key, entry => entry.Value),
        _forced);

    private int Recorded(Schedule.Replay replay, IReadOnlyList<ScheduledTask> ordered, ulong point)
    {
        if (replay.Decisions.Any(decision => decision.Among is not null))
        {
            var names = ordered.Select(task => task.Name).ToArray();
            var key = MeetingKey(names);
            var nth = _met.GetValueOrDefault(key) + 1;
            _met[key] = nth;
            for (var i = 0; i < _used.Length; i++)
            {
                var decision = replay.Decisions[i];
                if (!_used[i] && decision.Among is { } among && (decision.Nth ?? 1) == nth && MeetingKey(among) == key)
                {
                    _used[i] = true;
                    return PickByName(among, decision.Pick, names);
                }
            }
        }

        for (var i = 0; i < _used.Length; i++)
        {
            var decision = replay.Decisions[i];
            if (!_used[i] && decision.Among is null && decision.At == point)
            {
                _used[i] = true;
                return (int)Math.Min(decision.Pick, (uint)ordered.Count - 1);
            }
        }

        return 0;
    }

    private static string MeetingKey(IEnumerable<string> names) =>
        string.Join('\0', names.Order(StringComparer.Ordinal));

    /// <summary>Finds the recorded pick in today's order: the same name, and the same one among equal names.</summary>
    private static int PickByName(IReadOnlyList<string> among, uint recorded, IReadOnlyList<string> names)
    {
        if (among.Count == 0)
        {
            return 0;
        }

        var pick = (int)Math.Min(recorded, (uint)among.Count - 1);
        var skip = among.Take(pick).Count(name => name == among[pick]);
        for (var i = 0; i < names.Count; i++)
        {
            if (names[i] == among[pick] && skip-- == 0)
            {
                return i;
            }
        }

        return 0;
    }

    private static int CompareIds(string left, string right)
    {
        var l = IsNumeric(left);
        var r = IsNumeric(right);
        if (l != r)
        {
            return l ? -1 : 1;
        }

        if (!l)
        {
            return Utf8Order.Instance.Compare(left, right);
        }

        var a = left.TrimStart('0');
        var b = right.TrimStart('0');
        var byValue = a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(a, b);
        return byValue != 0 ? byValue : left.Length.CompareTo(right.Length);
    }

    private static bool IsNumeric(string id) => id.Length > 0 && id.All(char.IsAsciiDigit);

    /// <summary>Orders strings by their UTF-8 bytes, as Rust does; ordinal order compares UTF-16 units.</summary>
    internal sealed class Utf8Order : IComparer<string>
    {
        public static Utf8Order Instance { get; } = new();

        public int Compare(string? x, string? y) =>
            Encoding.UTF8.GetBytes(x!).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(y!));
    }

    private struct SplitMix64(ulong state)
    {
        private ulong _state = state;

        public ulong Below(ulong width)
        {
            if (width <= 1)
            {
                return 0;
            }

            var threshold = unchecked(0 - width) % width;
            while (true)
            {
                var draw = Next();
                if (draw >= threshold)
                {
                    return draw % width;
                }
            }
        }

        public bool Heads() => Below(1UL << 53) < 1UL << 52;

        private ulong Next()
        {
            unchecked
            {
                _state += 0x9E37_79B9_7F4A_7C15;
                var z = _state;
                z = (z ^ (z >> 30)) * 0xBF58_476D_1CE4_E5B9;
                z = (z ^ (z >> 27)) * 0x94D0_49BB_1331_11EB;
                return z ^ (z >> 31);
            }
        }
    }
}
