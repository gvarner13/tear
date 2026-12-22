using System.Diagnostics;

namespace Tear.Host.Tests;

/// <summary>Flows of real async code, one continuation at a time.</summary>
public class ControlledTasksTests
{
    private static readonly QuietOptions Quick = new() { QuietWindow = TimeSpan.FromMilliseconds(5), StallTimeout = TimeSpan.FromSeconds(1) };

    private static Task OnFlow(TaskScheduler flow, Func<Task> run) =>
        Task.Factory.StartNew(run, CancellationToken.None, TaskCreationOptions.None, flow).Unwrap();

    /// <summary>Runs the body on a thread of its own, as the serve loop does.</summary>
    private static Task Serve(Action<ControlledTasks, VirtualTimeProvider> body, QuietOptions? options = null) =>
        Task.Factory.StartNew(
            () =>
            {
                var clock = new VirtualTimeProvider(0);
                var tasks = new ControlledTasks(clock, options ?? Quick);
                PoolProbe.LearnBusyThreads();
                try
                {
                    body(tasks, clock);
                }
                finally
                {
                    tasks.Release();
                    tasks.Drain(TimeSpan.FromSeconds(1));
                }
            },
            TaskCreationOptions.LongRunning);

    private static async Task<string> Race(Schedule schedule)
    {
        var log = new List<string>();
        await Serve((tasks, _) =>
        {
            tasks.Scheduler.Begin(schedule);
            foreach (var name in new[] { "a", "b", "c" })
            {
                tasks.Start(name, flow => OnFlow(flow, async () =>
                {
                    for (var i = 0; i < 3; i++)
                    {
                        log.Add($"{name}{i}");
                        await (i == 0 ? Task.Yield().AsTask() : Task.Run(() => Thread.SpinWait(100)));
                    }
                }));
            }

            tasks.RunToQuiet();
        });
        return string.Join(' ', log);
    }

    [Fact]
    public async Task The_default_order_runs_one_flow_after_another() =>
        Assert.Equal("a0 a1 a2 b0 b1 b2 c0 c1 c2", await Race(new Schedule.Replay([])));

    [Fact]
    public async Task A_seed_decides_the_order_and_seeds_differ()
    {
        var orders = new HashSet<string>();
        for (ulong seed = 0; seed < 20; seed++)
        {
            var schedule = new Schedule.Strategy(ScheduleKind.Random, seed);
            var order = await Race(schedule);
            Assert.Equal(order, await Race(schedule));
            orders.Add(order);
        }

        Assert.True(orders.Count > 10, $"only {orders.Count} orders in 20 seeds");
    }

    /// <summary>
    /// The pool is usually faster than the few instructions between starting work and awaiting it.
    /// An await that finds its task done doesn't yield, and the other flow would lose its turn.
    /// </summary>
    [Fact]
    public Task Pool_work_never_finishes_inside_the_step_that_started_it() => Serve((tasks, _) =>
    {
        var early = 0;
        tasks.Start("job", flow => OnFlow(flow, async () =>
        {
            for (var i = 0; i < 200; i++)
            {
                var work = Task.Run(() => { });
                Thread.SpinWait(2000);
                early += work.IsCompleted ? 1 : 0;
                await work;
            }
        }));
        tasks.RunToQuiet();
        Assert.Equal(0, early);
    }, new QuietOptions());

    [Fact]
    public Task A_step_may_block_on_pool_work_that_blocks_on_more() => Serve((tasks, _) =>
    {
        var result = 0;
        tasks.Start("nested", flow => OnFlow(flow, () =>
        {
            result = Task.Run(() => Task.Run(() => Task.Run(() => 7).Result).Result).Result;
            return Task.CompletedTask;
        }));
        tasks.RunToQuiet();
        Assert.Equal(7, result);
    });

    [Fact]
    public async Task The_pool_gets_its_limits_back()
    {
        ThreadPool.GetMinThreads(out var min, out _);
        ThreadPool.GetMaxThreads(out var max, out _);
        await Race(new Schedule.Replay([]));
        ThreadPool.GetMinThreads(out var minAfter, out _);
        ThreadPool.GetMaxThreads(out var maxAfter, out _);
        Assert.Equal((min, max), (minAfter, maxAfter));
    }

    [Fact]
    public Task A_lost_update_happens_only_when_the_schedule_asks() => Serve((tasks, _) =>
    {
        int Add(Schedule schedule)
        {
            var value = 0;
            tasks.Scheduler.Begin(schedule);
            for (var i = 0; i < 2; i++)
            {
                tasks.Start("add", flow => OnFlow(flow, async () =>
                {
                    var read = value;
                    await Task.Yield();
                    value = read + 1;
                }));
            }

            tasks.RunToQuiet();
            return value;
        }

        Assert.Equal(2, Add(new Schedule.Replay([])));
        Assert.Equal(1, Add(new Schedule.Replay([new ReplayDecision(1, 1)])));
    });

    [Fact]
    public Task Quiet_waits_for_work_that_left_its_flow() => Serve((tasks, _) =>
    {
        var done = false;
        tasks.Start("job", flow => OnFlow(flow, async () =>
        {
            await Task.Run(() => Thread.Sleep(60)).ConfigureAwait(false);
            await Task.Yield();
            done = true;
        }));
        tasks.RunToQuiet();
        Assert.True(done);
    });

    [Fact]
    public Task A_flow_waiting_on_time_is_quiet_until_the_clock_moves() => Serve((tasks, clock) =>
    {
        var done = tasks.Start("wait", flow => OnFlow(flow, () => Task.Delay(TimeSpan.FromMinutes(5), clock)));
        tasks.RunToQuiet();
        Assert.False(done.IsCompleted);
        Assert.Equal(300_000_000_000UL, clock.NextTimerNs);

        Assert.True(tasks.FireNext(300_000_000_000));
        tasks.RunToQuiet();
        Assert.True(done.IsCompleted);
    });

    [Fact]
    public Task A_step_may_block_on_its_own_later_work() => Serve((tasks, _) =>
    {
        async Task<int> Later()
        {
            await Task.Yield();
            return 7;
        }

        var result = 0;
        tasks.Start("sync over async", flow => OnFlow(flow, () =>
        {
            result = Later().Result;
            return Task.CompletedTask;
        }));
        tasks.RunToQuiet();
        Assert.Equal(7, result);
    });

    [Fact]
    public Task A_step_that_blocks_on_another_flow_is_named() => Serve((tasks, _) =>
    {
        using var gate = new ManualResetEventSlim();
        tasks.Start("GET /stuck", flow => OnFlow(flow, () =>
        {
            gate.Wait();
            return Task.CompletedTask;
        }));
        var error = Assert.Throws<NoQuietException>(tasks.RunToQuiet);
        Assert.Contains("GET /stuck blocked its thread", error.Message);
        Assert.Throws<NoQuietException>(tasks.RunToQuiet);
        gate.Set();
    });

    [Fact]
    public Task An_app_that_never_rests_is_reported() => Serve((tasks, _) =>
    {
        var stop = false;
        tasks.Start("loop", flow => OnFlow(flow, async () =>
        {
            while (!Volatile.Read(ref stop))
            {
                await Task.Yield();
            }
        }));
        Assert.Contains("never comes to rest", Assert.Throws<NoQuietException>(tasks.RunToQuiet).Message);
        Volatile.Write(ref stop, true);
    });

    [Fact]
    public async Task A_thread_the_app_keeps_for_good_does_not_count_as_work()
    {
        using var stop = new ManualResetEventSlim();
        var consumer = Task.Run(stop.Wait);
        await Serve((tasks, _) =>
        {
            var elapsed = Stopwatch.StartNew();
            var done = tasks.Start("job", flow => OnFlow(flow, () => Task.Delay(1)));
            tasks.RunToQuiet();
            Assert.True(elapsed.ElapsedMilliseconds < 500);
        });
        stop.Set();
        await consumer;
    }

    [Fact]
    public async Task Released_flows_finish_by_themselves()
    {
        Task? done = null;
        await Serve((tasks, _) => done = tasks.Start("job", flow => OnFlow(flow, async () => await Task.Yield())));
        await done!.WaitAsync(TimeSpan.FromSeconds(5));
    }
}

internal static class Yielding
{
    public static async Task AsTask(this System.Runtime.CompilerServices.YieldAwaitable yield) => await yield;
}
