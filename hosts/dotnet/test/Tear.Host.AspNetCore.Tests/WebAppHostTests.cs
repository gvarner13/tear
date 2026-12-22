using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SampleApi;
using Tear.Host.Tests;

namespace Tear.Host.AspNetCore.Tests;

/// <summary>A real ASP.NET Core app, driven through the serve loop one request at a time.</summary>
public class WebAppHostTests
{
    private sealed class WebTest(Action<WebAppOptions>? configure) : StatelessTest
    {
        public override string Id => "web";

        public override TestOptions Options { get; } = new() { Services = ["payments"], Concurrency = 2, AllowPending = true };

        public override IReadOnlyList<HostSpec> Hosts { get; } = [WebAppHost.For<Counter>("app", configure)];

        public override IEnumerable<Choice> Choices(World<NoState> w) => [];
    }

    private const string Open = """{"v":4,"id":1,"op":"open","seed":"7","nowNs":"0","nodes":["app"],"urls":{"payments":"http://127.0.0.1:9/pay"},"dataDir":"","bug":null,"restart":false}""";

    private static string Send(object request) => TearJson.Write(Actions.Send("app", request));

    /// <summary>Opens the app, takes each action as a step and settles after it.</summary>
    private static async Task<(JsonElement[] Acts, WebSnapshot Last)> Drive(Action<WebAppOptions>? configure, params string[] actions)
    {
        var requests = new List<string> { Open };
        ulong id = 1;
        foreach (var action in actions)
        {
            requests.Add(Serving.Act(++id, action));
            requests.Add(Serving.Settle(++id));
        }

        if (actions.Length == 0)
        {
            requests.Add(Serving.Settle(++id));
        }

        requests.Add(Serving.Close);
        var replies = await Serving.Run(new WebTest(configure), [.. requests]);
        Assert.All(replies, reply => Assert.True(reply.Ok(), reply.GetRawText()));
        var acts = replies.Skip(1).Where((_, i) => i % 2 == 0).Take(actions.Length).ToArray();
        return (acts, replies[^2].GetProperty("result").As<WebSnapshot>()!);
    }

    private static async Task<HttpExchange> One(object request, Action<WebAppOptions>? configure = null) =>
        (await Drive(configure, Send(request))).Last.Requests.Single();

    [Fact]
    public async Task An_answer_has_its_status_and_json_body()
    {
        var answer = await One(Http.Post("/increments"));
        Assert.Equal(("r1", "POST", "/increments", 201, false), (answer.Request, answer.Method, answer.Path, answer.Status, answer.Pending));
        Assert.Equal("""{"value":1}""", answer.Body!.Value.GetRawText());
        Assert.Null(answer.Headers);
        Assert.Null(answer.Error);
    }

    [Fact]
    public async Task The_act_replies_with_the_same_exchange_as_the_snapshot()
    {
        var (acts, last) = await Drive(null, Send(Http.Post("/increments")));
        Assert.Contains(TearJson.From(last.Requests[0]).GetRawText(), acts[0].GetRawText());
    }

    [Fact]
    public async Task Controllers_read_the_trials_clock()
    {
        var (_, last) = await Drive(null, TearJson.Write(Actions.Advance(TimeSpan.FromHours(1))), Send(Http.Get("/things/4")), Send(Http.Get("/things/0")));
        Assert.Equal(new ThingsController.Thing(4, DateTimeOffset.UnixEpoch.AddHours(1)), last.Requests[0].BodyAs<ThingsController.Thing>());
        Assert.Equal(404, last.Requests[1].Status);
    }

    [Fact]
    public async Task A_request_waits_for_time_and_then_answers()
    {
        var (_, waiting) = await Drive(null, Send(Http.Get("/wait")), TearJson.Write(Actions.Advance(TimeSpan.FromSeconds(299))));
        Assert.True(waiting.Pending.Single().Pending);
        Assert.Empty(waiting.Answered);

        var (_, done) = await Drive(null, Send(Http.Get("/wait")), TearJson.Write(Actions.Advance(TimeSpan.FromMinutes(5))));
        Assert.Equal(200, done.Answered.Single().Status);
        Assert.Empty(done.Pending);
    }

    [Fact]
    public async Task Background_services_run_on_the_trials_clock()
    {
        var (_, last) = await Drive(ShowCounter, TearJson.Write(Actions.Advance(TimeSpan.FromMinutes(3))));
        Assert.Equal(3, last.StateAs<Counter>()!.Ticks);
    }

    [Fact]
    public async Task An_aborted_request_cancels_the_apps_token()
    {
        var (_, last) = await Drive(ShowCounter, Send(Http.Get("/wait")), Send(Http.Abort("r1")));
        var dropped = last.Requests.Single();
        Assert.Equal((true, false, null, null), (dropped.Aborted, dropped.Pending, dropped.Status, dropped.Error));
        Assert.Equal(1, last.StateAs<Counter>()!.Cancelled);
    }

    [Fact]
    public async Task Aborting_an_answered_request_changes_nothing()
    {
        var (_, last) = await Drive(null, Send(Http.Post("/increments")), Send(Http.Abort("r1")));
        Assert.Equal((201, false), (last.Requests[0].Status, last.Requests[0].Aborted));
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public async Task An_unhandled_exception_is_a_plain_500_that_names_it(string environment)
    {
        var crash = await One(Http.Get("/crash"), options => options.Environment = environment);
        Assert.Equal(500, crash.Status);
        Assert.Null(crash.Body);
        Assert.Equal("InvalidOperationException: the endpoint broke", crash.Error);
    }

    [Fact]
    public async Task A_crash_after_the_response_started_has_no_status()
    {
        var crash = await One(Http.Get("/crash-late"), options => options.Environment = "Production");
        Assert.Null(crash.Status);
        Assert.Equal("InvalidOperationException: the endpoint broke halfway", crash.Error);
    }

    [Fact]
    public async Task Methods_bodies_and_headers_reach_the_app()
    {
        var headers = new Dictionary<string, string> { ["x-user"] = "gary" };
        var (_, last) = await Drive(
            null,
            Send(Http.Put("/echo", new { a = 1 }, headers)),
            Send(Http.Patch("/echo", new[] { 1 })),
            Send(new { method = "POST", path = "/echo", text = "a=1", headers = new Dictionary<string, string> { ["Content-Type"] = "application/x-www-form-urlencoded" } }),
            Send(Http.Delete("/increments")));
        Assert.Equal("""{"method":"PUT","type":"application/json; charset=utf-8","body":"{\"a\":1}","user":"gary"}""", last.Requests[0].Body!.Value.GetRawText());
        Assert.Equal("[1]", last.Requests[1].Body!.Value.GetProperty("body").GetString());
        Assert.Equal(("a=1", "application/x-www-form-urlencoded"), (last.Requests[2].Body!.Value.GetProperty("body").GetString(), last.Requests[2].Body!.Value.GetProperty("type").GetString()));
        Assert.Equal((204, null), (last.Requests[3].Status, last.Requests[3].Body));
    }

    [Fact]
    public async Task Bodies_that_are_not_json_are_shown_as_they_are()
    {
        Assert.Equal("""{"base64":"/wA="}""", (await One(Http.Get("/bytes"))).Body!.Value.GetRawText());
        Assert.Equal("{oops", (await One(Http.Get("/not-json"))).Body!.Value.GetString());
    }

    [Fact]
    public async Task Only_the_headers_asked_for_are_shown()
    {
        var answer = await One(Http.Post("/increments"), options => options.ReplyHeaders.Add("Location"));
        Assert.Equal(new Dictionary<string, string> { ["location"] = "/increments/1" }, answer.Headers);
    }

    [Fact]
    public async Task Settings_and_service_addresses_reach_the_apps_configuration()
    {
        var (_, last) = await Drive(
            options =>
            {
                options.ServiceUrls["payments"] = "Payments:BaseUrl";
                options.Settings["Limits:Max"] = "3";
            },
            Send(Http.Get("/setting?key=Payments:BaseUrl")),
            Send(Http.Get("/setting?key=Limits:Max")));
        Assert.Equal(["http://127.0.0.1:9/pay", "3"], last.Requests.Select(request => request.Body!.Value.GetString()));
    }

    [Fact]
    public async Task Started_runs_before_the_first_look_and_services_can_be_replaced()
    {
        var replacement = new Counter { Value = 41 };
        var (_, last) = await Drive(options =>
        {
            ShowCounter(options);
            options.ConfigureServices = (_, services) => services.AddSingleton(replacement);
            options.Started = (_, services) =>
            {
                services.GetRequiredService<Counter>().Seeded = true;
                return Task.CompletedTask;
            };
        });
        Assert.Equal((41, true), (last.StateAs<Counter>()!.Value, last.StateAs<Counter>()!.Seeded));
    }

    [Fact]
    public async Task Each_trial_gets_a_fresh_app()
    {
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal("""{"value":1}""", (await One(Http.Post("/increments"))).Body!.Value.GetRawText());
        }
    }

    [Theory]
    [InlineData("[]", "[1,2]")]
    [InlineData("""[{"at":1,"pick":1}]""", "[1,1]")]
    public async Task Concurrent_requests_interleave_as_the_schedule_says(string replay, string values)
    {
        var schedules = "{\"runtime\":{\"calls\":2,\"replay\":" + replay + "}}";
        var increment = Send(Http.Post("/increments"));
        // Left to the thread pool, one try can come out right by luck.
        for (var i = 0; i < 10; i++)
        {
            var replies = await Serving.Run(
                new WebTest(null),
                Open,
                Serving.Choices(2),
                Serving.Act(3, increment, schedules),
                Serving.Act(4, increment, schedules),
                Serving.Settle(5));
            var last = replies[4].GetProperty("result").As<WebSnapshot>()!;
            Assert.Equal(values, TearJson.From(last.Requests.Select(request => request.Body!.Value.GetProperty("value"))).GetRawText());
        }
    }

    [Theory]
    [InlineData("""{"app":{"path":"/increments"}}""", "a request needs a \"method\"")]
    [InlineData("""{"app":{"method":"GET","path":"increments"}}""", "a request's path starts with /")]
    [InlineData("""{"app":{"abort":"r9"}}""", "there's no request r9 to abort")]
    [InlineData("""{"app":3}""", "a web host's action is a request")]
    public async Task A_malformed_action_says_what_is_wrong(string action, string message)
    {
        var replies = await Serving.Run(new WebTest(null), Open, Serving.Act(2, action));
        Assert.Contains(message, replies[1].Message());
    }

    [Fact]
    public async Task A_service_url_for_an_undeclared_service_fails_at_boot()
    {
        var replies = await Serving.Run(new WebTest(options => options.ServiceUrls["mail"] = "Mail:Url"), Open);
        Assert.Contains("ServiceUrls names \"mail\"", replies[0].Message());
    }

    private static void ShowCounter(WebAppOptions options) =>
        options.Snapshot = services => Task.FromResult<object?>(services.GetRequiredService<Counter>());
}
