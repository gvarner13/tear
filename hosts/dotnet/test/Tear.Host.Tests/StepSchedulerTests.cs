namespace Tear.Host.Tests;

/// <summary>The draws every tear host makes from the same schedule.</summary>
public class StepSchedulerTests
{
    private static ScheduledTask[] Ids(params string[] ids) => ids.Select(id => new ScheduledTask(id)).ToArray();

    private static string Draws(Schedule schedule, ScheduledTask[] tasks, int count = 10)
    {
        var scheduler = new StepScheduler();
        scheduler.Begin(schedule);
        return string.Join(',', Enumerable.Range(0, count).Select(_ => tasks[scheduler.Pick(tasks)].Id));
    }

    private static Schedule.Strategy Pct(ulong seed, uint depth, uint points) => new(ScheduleKind.Pct, seed, depth, points);

    [Fact]
    public void The_same_seed_draws_the_same_tasks_as_every_host()
    {
        var plain = Ids("1", "2", "3");
        var mixed = Ids("1a", "2", "10", "00", "0");

        Assert.Equal("3,3,1,1,3,1,1,2,1,2", Draws(new Schedule.Strategy(ScheduleKind.Random, 42), plain));
        Assert.Equal("1,1,3,3,3,3,3,3,3,3", Draws(Pct(ulong.MaxValue, 3, 6), plain));
        Assert.Equal("1a,2,0,10,0,10,10,2,1a,2", Draws(new Schedule.Strategy(ScheduleKind.Random, 42), mixed));
        Assert.Equal("0,0,2,1a,2,2,2,2,2,2", Draws(Pct(ulong.MaxValue, 3, 6), mixed));
        Assert.Equal(["0", "00", "2", "10", "1a"], new StepScheduler().Order(mixed).Select(task => task.Id));
    }

    [Fact]
    public void A_continuation_keeps_the_steps_change_points_and_demotions()
    {
        var three = Ids("1", "2", "3");
        var two = Ids("2", "3");
        var scheduler = new StepScheduler();

        scheduler.Begin(Pct(6, 2, 2));
        Assert.Equal("3", three[scheduler.Pick(three)].Id);
        scheduler.Begin(Pct(6, 2, 8), continuation: true);
        Assert.Equal("2", two[scheduler.Pick(two)].Id);
        scheduler.Begin(Pct(6, 2, 2));
        Assert.Equal("3", three[scheduler.Pick(three)].Id);
    }

    [Fact]
    public void A_replayed_demotion_lasts_for_its_step()
    {
        var scheduler = new StepScheduler();
        var early = Ids("1", "2");
        var late = Ids("1", "3");

        scheduler.Begin(new Schedule.Replay([new ReplayDecision(0, 1)]));
        Assert.Equal(1, scheduler.Pick(early));
        scheduler.Begin(new Schedule.Replay([]), continuation: true);
        Assert.Equal(1, scheduler.Pick(late));
        scheduler.Begin(new Schedule.Replay([]));
        Assert.Equal(0, scheduler.Pick(late));
    }

    public static TheoryData<string, string?, uint, string> LabelledPicks => new()
    {
        { "a b", "b a", 2, "a,a,a" },
        { "a b", "b a", uint.MaxValue, "a,a,a" },
        { "a b", "a b", 2, "b,b,b" },
        { "a b c", "c b a", 3, "a,a,a" },
        { "a b c", "b c a", 5, "a,a,a" },
        { "1:w 2:w 3:x", "w x w", 7, "2,2,2" },
        { "1:w 2:w 3:x", "x w w", uint.MaxValue, "2,2,2" },
        { "a b", null, 7, "b,b,b" },
        { "a b", null, uint.MaxValue, "b,b,b" },
        { "a b", "b a", 1, "a,a,a" },
        { "a b", "b a", 0, "b,b,b" },
    };

    [Theory]
    [MemberData(nameof(LabelledPicks))]
    public void A_replayed_pick_clamps_in_the_order_it_was_recorded_in(string tasks, string? among, uint pick, string expected)
    {
        var runnable = tasks.Split(' ').Select(task => task.Split(':')).Select(parts => new ScheduledTask(parts[0], parts.ElementAtOrDefault(1))).ToArray();
        var decision = new ReplayDecision(0, pick, among?.Split(' '), among is null ? null : 1);
        Assert.Equal(expected, Draws(new Schedule.Replay([decision]), runnable, 3));
    }

    [Fact]
    public void One_runnable_task_is_counted_and_not_drawn()
    {
        var scheduler = new StepScheduler();
        scheduler.Begin(new Schedule.Strategy(ScheduleKind.Random, 1));
        scheduler.Pick(Ids("1"));
        Assert.Empty(scheduler.Log().Decisions);
        Assert.Equal(1UL, scheduler.Log().Forced);
    }
}
