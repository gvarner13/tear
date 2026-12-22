using System.Text.Json;
using static Tear.Host.Tests.Serving;

namespace Tear.Host.Tests;

/// <summary>The serve loop and a trial, driven request by request.</summary>
public class ServeTests
{
    private sealed record Tally(int Total);

    /// <summary>A host whose app is a number.</summary>
    private sealed class Counter : ITearHost
    {
        public int Value { get; set; }

        public bool Closed { get; private set; }

        public Task<object?> ActAsync(JsonElement action) => Task.FromResult<object?>(Value += action.GetProperty("add").GetInt32());

        public Task<object?> ObserveAsync() => Task.FromResult<object?>(new { value = Value });

        public ValueTask DisposeAsync()
        {
            Closed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CounterTest : TearTest<Tally>
    {
        public string Name { get; init; } = "counter";

        public TestOptions With { get; init; } = new();

        public Action<World<Tally>>? OnChoices { get; init; }

        public Action<World<Tally>, JsonElement>? OnAct { get; init; }

        public Action<World<Tally>, Sent, JsonElement>? OnReply { get; init; }

        public Action<World<Tally>>? OnCheck { get; init; }

        public List<Counter> Opened { get; } = [];

        public List<HostContext> Contexts { get; } = [];

        public override string Id => Name;

        public override TestOptions Options => With;

        public override IReadOnlyList<HostSpec> Hosts =>
        [
            new("app", context =>
            {
                Contexts.Add(context);
                Opened.Add(new Counter());
                return Task.FromResult<ITearHost>(Opened[^1]);
            }),
        ];

        public override Tally InitialState() => new(0);

        public override IEnumerable<Choice> Choices(World<Tally> w)
        {
            OnChoices?.Invoke(w);
            yield return Choice.Exact(Actions.Send("app", new { add = 1 }));
        }

        public override void Act(World<Tally> w, JsonElement action)
        {
            if (OnAct is null)
            {
                base.Act(w, action);
            }
            else
            {
                OnAct(w, action);
            }
        }

        public override void Reply(World<Tally> w, Sent sent, JsonElement reply)
        {
            w.State = w.State with { Total = w.State.Total + sent.Action.GetProperty("add").GetInt32() };
            OnReply?.Invoke(w, sent, reply);
        }

        public override void Check(World<Tally> w)
        {
            Expect.That(w.Snapshot("app").GetProperty("value"), "value").ToEqual(w.State.Total);
            OnCheck?.Invoke(w);
        }
    }

    private const string AddOne = """{"app":{"add":1}}""";
    private const string Pair = """{"runtime":{"strategy":"random","seed":"1","calls":2}}""";

    [Fact]
    public async Task A_step_runs_from_choices_to_check()
    {
        var test = new CounterTest();
        var replies = await Run(test, Open, Choices(2), Act(3, AddOne), Turn(4), Settle(5), Reply(6), Check(7), Close);

        Assert.All(replies, reply => Assert.True(reply.Ok(), reply.GetRawText()));
        Assert.Equal("""{"choices":[{"action":{"app":{"add":1}}}]}""", replies[1].Raw("result"));
        Assert.Equal("1", replies[2].Raw("result"));
        Assert.Equal("""{"value":1}""", replies[4].Raw("result"));
        Assert.Equal("""{"total":0}""", replies[4].Raw("state"));
        Assert.Equal("""{"total":1}""", replies[5].Raw("state"));
        Assert.Equal("\"1000\"", replies[0].Raw("nowNs"));
        Assert.True(test.Opened.Single().Closed);
    }

    [Fact]
    public async Task A_broken_rule_fails_the_check_with_its_name()
    {
        var test = new CounterTest { OnReply = (w, _, _) => w.State = new Tally(5) };
        var replies = await Run(test, Open, Choices(2), Act(3, AddOne), Settle(4), Reply(5), Check(6));

        Assert.Equal("assert", replies[5].Kind());
        Assert.Equal("value: 1 != 5", replies[5].Message());
        Assert.Equal("5", replies[5].Raw("error", "failure", "expected"));
    }

    [Fact]
    public async Task A_failed_reply_names_its_send()
    {
        var test = new CounterTest { OnReply = (_, _, _) => throw Expect.Fail("no ones") };
        var replies = await Run(test, Open, Choices(2), Act(3, AddOne), Settle(4), Reply(5));

        Assert.Equal("no ones: reply to app/add (sent in step 1): no ones", replies[4].Message());
        Assert.Equal("\"no ones\"", replies[4].Raw("error", "failure", "name"));
    }

    [Fact]
    public async Task Hooks_that_should_only_read_may_not_change_the_state()
    {
        var choices = await Run(new CounterTest { OnChoices = w => w.State = new Tally(9) }, Open, Choices(2));
        Assert.Equal("defect", choices[1].Kind());
        Assert.Contains("Choices changed the state", choices[1].Message());

        var check = await Run(new CounterTest { OnCheck = w => w.State = new Tally(9) }, Open);
        Assert.Contains("Check changed the state", check[0].Message());
    }

    [Fact]
    public async Task A_check_that_makes_the_app_work_is_caught()
    {
        CounterTest test = null!;
        test = new CounterTest
        {
            OnCheck = w =>
            {
                if (w.Step > 0)
                {
                    test.Contexts[^1].Tasks.Start("job", _ => Task.CompletedTask);
                }
            },
        };
        var replies = await Run(test, Open, Choices(2), Act(3, AddOne), Settle(4), Reply(5), Check(6));
        Assert.Equal("settle-did-work", replies[5].Kind());
    }

    [Fact]
    public async Task A_snapshot_that_changes_by_itself_is_caught()
    {
        CounterTest test = null!;
        test = new CounterTest();
        var replies = await Run(test, Open, Settle(2));
        Assert.True(replies[1].Ok());

        test = new CounterTest { OnChoices = _ => test.Opened[^1].Value++ };
        replies = await Run(test, Open, Choices(2), Settle(3));
        Assert.Equal("settle-did-work", replies[2].Kind());
    }

    [Fact]
    public async Task Commands_reach_tear_in_order_and_time_moves_in_the_act()
    {
        var fired = 0;
        CounterTest test = null!;
        test = new CounterTest
        {
            With = new TestOptions { Services = ["bank"] },
            OnAct = (w, _) =>
            {
                test.Contexts[^1].Clock.CreateTimer(_ => fired++, null, TimeSpan.FromMilliseconds(4), Timeout.InfiniteTimeSpan);
                w.Send("app", new { add = 2 });
                w.Advance(TimeSpan.FromMilliseconds(5));
                w.Reply(w.Calls[0], ServiceReply.End());
            },
        };
        const string call = """[{"id":"bank#1","service":"bank","method":"GET","path":"/","headers":{},"body":null,"started":true}]""";
        var replies = await Run(test, Open, Choices(2, call), Act(3, "null"));

        Assert.True(replies[2].Ok(), replies[2].GetRawText());
        Assert.Equal("""[{"env":{"kind":"advance","by":{"ms":5}}},{"serviceReply":{"service":"bank","call":"bank#1","part":{"kind":"end"}}}]""", replies[2].Raw("commands"));
        Assert.Equal("\"5001000\"", replies[2].Raw("nowNs"));
        Assert.Equal(1, fired);
    }

    [Theory]
    [InlineData("advance", "send")]
    [InlineData("reply", "send")]
    [InlineData("reply", "advance")]
    public async Task Orders_tear_cannot_keep_are_refused(string first, string second)
    {
        var call = new OpenCall("bank#1", "bank", "GET", "/", new Dictionary<string, IReadOnlyList<string>>(), default, false);
        var test = new CounterTest
        {
            With = new TestOptions { Services = ["bank"] },
            OnAct = (w, _) =>
            {
                foreach (var kind in new[] { first, second })
                {
                    switch (kind)
                    {
                        case "send":
                            w.Send("app", new { add = 1 });
                            break;
                        case "advance":
                            w.Advance(TimeSpan.FromSeconds(1));
                            break;
                        default:
                            w.Reply(call, ServiceReply.Cut());
                            break;
                    }
                }
            },
        };
        var replies = await Run(test, Open, Choices(2), Act(3, "null"));
        Assert.Equal("defect", replies[2].Kind());
        Assert.Contains("a step can't", replies[2].Message());
    }

    [Fact]
    public async Task A_round_waits_for_all_its_acts()
    {
        var test = new CounterTest { With = new TestOptions { Concurrency = 2 } };
        var replies = await Run(test, Open, Choices(2), Act(3, AddOne, Pair), Act(4, """{"app":{"add":2}}"""), Settle(5), Reply(6), Check(7));

        Assert.All(replies, reply => Assert.True(reply.Ok(), reply.GetRawText()));
        Assert.Equal(["1", "3"], replies[2..4].Select(reply => reply.Raw("result")));
        Assert.Equal("""{"total":3}""", replies[6].Raw("state"));
    }

    [Fact]
    public async Task Rounds_that_are_too_wide_or_cut_short_are_refused()
    {
        var wide = await Run(new CounterTest(), Open, Choices(2), Act(3, AddOne, Pair));
        Assert.Equal("protocol", wide[2].Kind());

        var test = new CounterTest { With = new TestOptions { Concurrency = 2 } };
        var cut = await Run(test, Open, Choices(2), Act(3, AddOne, Pair), Close, Settle(5));
        Assert.Equal(["protocol", "not-open"], cut[2..].Select(reply => reply.Kind()));
        Assert.True(test.Opened.Single().Closed);
    }

    [Fact]
    public async Task Requests_that_do_not_fit_the_trial_are_refused()
    {
        var test = new CounterTest();
        var early = await Run(test, Settle(1), Open, Open, Settle(3).Replace("app", "edge"));
        Assert.Equal(("not-open", "protocol", "unknown-node"), (early[0].Kind(), early[2].Kind(), early[3].Kind()));

        var two = new TearTest[] { new CounterTest(), new CounterTest { Name = "other" } };
        Assert.Contains("open must name one", (await Run(two, Open))[0].Message());
        Assert.True((await Run(two, Open.Replace("\"bug\"", "\"test\":\"other\",\"bug\"")))[0].Ok());
        Assert.Contains("no test named 'x'", (await Run(two, Open.Replace("\"bug\"", "\"test\":\"x\",\"bug\"")))[0].Message());
        await Assert.ThrowsAsync<ArgumentException>(() => Run([new CounterTest(), new CounterTest()], Open));
    }

    [Fact]
    public async Task A_failed_open_closes_what_it_opened()
    {
        var test = new CounterTest { OnCheck = _ => throw Expect.Fail("never") };
        var replies = await Run(test, Open, Open);
        Assert.Equal(["assert", "assert"], replies.Select(reply => reply.Kind()));
        Assert.Equal([true, true], test.Opened.Select(app => app.Closed));
    }

    [Fact]
    public async Task Events_are_reported_once_and_labels_with_the_check()
    {
        var test = new CounterTest
        {
            OnReply = (w, _, reply) => w.Emit("added", new { now = reply }),
            OnCheck = w => w.Collect(w.Step == 0 ? "boot" : "moved"),
        };
        var replies = await Run(test, Open, Choices(2), Act(3, AddOne), Settle(4), Reply(5), Check(6));
        Assert.Equal("""[{"tag":"boot"}]""", replies[0].Raw("labels"));
        Assert.Equal("""[{"node":"app","name":"added","tNs":"1000","data":{"now":1}}]""", replies[4].Raw("events"));
        Assert.Equal("[]", replies[5].Raw("events"));
        Assert.Equal("""[{"tag":"moved"}]""", replies[5].Raw("labels"));

        var early = await Run(new CounterTest { OnChoices = w => w.Collect("x") }, Open, Choices(2));
        Assert.Contains("Collect works only in Check", early[1].Message());
    }

    [Fact]
    public async Task Sends_outside_an_act_are_refused()
    {
        var replies = await Run(new CounterTest { OnChoices = w => w.Send("app", 1) }, Open, Choices(2));
        Assert.Contains("Send works only in Act", replies[1].Message());
    }

    [Fact]
    public async Task Each_trial_gets_an_empty_directory_and_leaves_nothing()
    {
        var test = new CounterTest();
        await Run(test, Open, Close, Open, Close);
        Assert.Equal(2, test.Contexts.Select(context => context.DataDirectory).Distinct().Count());
        Assert.All(test.Contexts, context => Assert.False(Directory.Exists(context.DataDirectory)));
    }

    [Fact]
    public async Task A_line_that_is_not_the_protocol_is_answered_and_ends_the_serve()
    {
        var (replies, error) = await RunRaw([new CounterTest()], """{"v":4,"id":5,"op":"wat"}""", Open);
        Assert.Equal("protocol", Assert.Single(replies).Kind());
        Assert.IsType<ProtocolException>(error);
    }

    [Theory]
    [InlineData("env")]
    [InlineData("app")]
    public async Task A_service_may_not_take_another_name(string service) =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new CounterTest { With = new TestOptions { Services = [service] } }, Open));
}
