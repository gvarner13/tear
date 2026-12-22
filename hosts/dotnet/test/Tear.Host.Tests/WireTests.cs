using System.Text;
using System.Text.Json;

namespace Tear.Host.Tests;

/// <summary>The lines <c>crates/tear-protocol</c> pins, as this host reads and writes them.</summary>
public class WireTests
{
    private const string Quiet = "\"decisions\":{\"platform\":{\"decisions\":[],\"forced\":0},\"runtime\":{\"decisions\":[],\"forced\":0}}";
    private const string Middle = "\"idle\":true,\"out\":[],\"nextTimerNs\":null,\"timers\":{},\"events\":[],\"done\":[]," + Quiet + ",\"nodes\":[]";

    private static Request Decode(string line) => RequestCodec.Decode(Encoding.UTF8.GetBytes(line)).Request;

    private static string Encode(ulong id, ReplyFrame reply) => ReplyCodec.Encode(id, reply).TrimEnd('\n');

    private static JsonElement Json(string text) => TearJson.Parse(text);

    [Fact]
    public void An_open_decodes_every_field()
    {
        var open = Assert.IsType<Request.Open>(Decode("""{"v":4,"id":2,"op":"open","seed":"18446744073709551615","nowNs":"0","nodes":["app","edge"],"urls":{"llm":"http://127.0.0.1:9"},"dataDir":"/tmp/trial","sharedDir":"/tmp/shared","recordDir":"/tmp/record","test":"counter","bug":null,"restart":true}"""));

        Assert.Equal(ulong.MaxValue, open.Seed);
        Assert.Equal(["app", "edge"], open.Nodes);
        Assert.Equal("http://127.0.0.1:9", open.Urls["llm"]);
        Assert.Equal(("/tmp/trial", "/tmp/shared", "/tmp/record", "counter"), (open.DataDir, open.SharedDir, open.RecordDir, open.Test));
        Assert.Null(open.Bug);
        Assert.True(open.Restart);
    }

    [Fact]
    public void Choices_decode_the_open_calls()
    {
        var choices = Assert.IsType<Request.Choices>(Decode("""{"v":4,"id":3,"op":"choices","nowNs":"9","calls":[{"id":"llm#1","service":"llm","method":"POST","path":"/v1/chat","headers":{"content-type":"application/json","x-tags":["a","b"]},"body":{"text":"hi"},"started":true}]}"""));

        Assert.Equal(9UL, choices.NowNs);
        var call = Assert.Single(choices.Calls);
        Assert.Equal(("llm#1", "llm", "POST", "/v1/chat", true), (call.Id, call.Service, call.Method, call.Path, call.Started));
        Assert.Equal(["application/json"], call.Headers["content-type"]);
        Assert.Equal(["a", "b"], call.Headers["x-tags"]);
        Assert.Equal("hi", call.Body.GetProperty("text").GetString());
    }

    [Fact]
    public void An_act_decodes_its_schedules()
    {
        var act = Assert.IsType<Request.Act>(Decode("""{"v":4,"id":3,"op":"act","node":"app","nowNs":"5","action":null,"schedules":{"runtime":{"strategy":"pct","seed":"9","depth":1024,"points":8,"calls":2}}}"""));
        Assert.Equal(new Schedule.Strategy(ScheduleKind.Pct, 9, 1024, 8, 2), act.Schedules.Runtime);
        Assert.Equal(JsonValueKind.Null, act.Action.ValueKind);
        Assert.Null(act.Schedules.Platform);

        var replay = Assert.IsType<Request.Act>(Decode("""{"v":4,"id":3,"op":"act","node":"app","nowNs":"5","action":1,"schedules":{"runtime":{"replay":[{"at":0,"pick":1,"among":["a","b"],"nth":2}]}}}"""));
        var decision = Assert.Single(Assert.IsType<Schedule.Replay>(replay.Schedules.Runtime).Decisions);
        Assert.Equal((0u, 1u, 2u), (decision.At, decision.Pick, decision.Nth));
        Assert.Equal(["a", "b"], decision.Among);
    }

    [Theory]
    [InlineData("""{"v":3,"id":1,"op":"describe"}""")]
    [InlineData("""{"v":4,"id":1,"op":"describe","seed":"1"}""")]
    [InlineData("""{"v":4,"id":1,"op":"close","world":null}""")]
    [InlineData("""{"v":4,"id":1,"op":"wat"}""")]
    [InlineData("""{"v":4,"id":1,"op":"describe","id":2}""")]
    [InlineData("""{"v":4,"id":9007199254740992,"op":"describe"}""")]
    [InlineData("""{"v":4,"id":2,"op":"open","seed":1,"bug":null}""")]
    [InlineData("""{"v":4,"id":2,"op":"open","seed":"1","bug":""}""")]
    [InlineData("""{"v":4,"id":2,"op":"open","seed":"01","nowNs":"0","nodes":[],"urls":{},"dataDir":"","bug":null,"restart":false}""")]
    [InlineData("""{"v":4,"id":2,"op":"open","seed":"0","nowNs":"0","nodes":["app","app"],"urls":{},"dataDir":"","bug":null,"restart":false}""")]
    [InlineData("""{"v":4,"id":2,"op":"open","seed":"0","nowNs":"0","nodes":[],"urls":{},"dataDir":"","test":"","bug":null,"restart":false}""")]
    [InlineData("""{"v":4,"id":2,"op":"open","seed":"0","nowNs":"0","nodes":[],"urls":{},"dataDir":"","bug":null,"restart":false,"sharedDir":null}""")]
    [InlineData("""{"v":4,"id":3,"op":"choices","nowNs":"0"}""")]
    [InlineData("""{"v":4,"id":3,"op":"choices","nowNs":"0","calls":null}""")]
    [InlineData("""{"v":4,"id":3,"op":"choices","nowNs":"01","calls":[]}""")]
    [InlineData("""{"v":4,"id":3,"op":"choices","nowNs":"0","calls":[{"id":"","service":"llm","method":"POST","path":"/","headers":{},"body":null,"started":false}]}""")]
    [InlineData("""{"v":4,"id":3,"op":"choices","nowNs":"0","calls":[{"id":"llm#1","service":"llm","method":"POST","path":"/","headers":{"x":["a"]},"body":null,"started":false}]}""")]
    [InlineData("""{"v":4,"id":3,"op":"choices","nowNs":"0","calls":[{"id":"llm#1","service":"llm","method":"POST","path":"/","headers":{},"body":{"a":-0.0},"started":false}]}""")]
    [InlineData("""{"v":4,"id":3,"op":"act","node":"app","nowNs":"5"}""")]
    [InlineData("""{"v":4,"id":3,"op":"act","node":"","nowNs":"5","action":null,"schedules":{}}""")]
    [InlineData("""{"v":4,"id":3,"op":"act","node":"app","nowNs":"5","action":null}""")]
    [InlineData("""{"v":4,"id":3,"op":"act","node":"app","nowNs":"5","action":null,"schedules":{"db":{"strategy":"chaos","seed":"9"}}}""")]
    [InlineData("""{"v":4,"id":3,"op":"act","node":"app","nowNs":"5","action":null,"schedules":{"db":{"strategy":"pct","seed":"9","depth":1025}}}""")]
    [InlineData("""{"v":4,"id":3,"op":"act","node":"app","nowNs":"5","action":null,"schedules":{"db":{"strategy":"pct","seed":"9","depth":2147483648}}}""")]
    [InlineData("""{"v":4,"id":3,"op":"act","node":"app","nowNs":"5","action":null,"schedules":{"db":{"strategy":"pct","seed":"9","points":0}}}""")]
    [InlineData("""{"v":4,"id":3,"op":"act","node":"app","nowNs":"5","action":null,"schedules":{"io":{}}}""")]
    [InlineData("""{"v":4,"id":4,"op":"turn","node":"app","nowNs":"5","timers":false,"schedules":{}}""")]
    [InlineData("""{"v":4,"id":4,"op":"turn","node":"app","nowNs":"5","deliver":null,"schedules":{}}""")]
    [InlineData("""{"v":4,"id":4,"op":"turn","node":"app","nowNs":"5","schedules":{}}""")]
    [InlineData("""{"v":4,"id":4,"op":"turn","node":"app","nowNs":"5","deliver":{},"timers":true,"schedules":{}}""")]
    [InlineData("""{"v":4,"id":5,"op":"settle","nowNs":"5"}""")]
    [InlineData("""{"v":4,"id":8,"op":"reply","node":"app","nowNs":"5"}""")]
    [InlineData("""{"v":4,"id":7,"op":"check","nowNs":"5"}""")]
    [InlineData("[]")]
    [InlineData("{")]
    public void Requests_outside_the_protocol_are_refused(string line) =>
        Assert.Throws<ProtocolException>(() => Decode(line));

    [Fact]
    public void A_quiet_reply_is_the_exact_envelope() =>
        Assert.Equal("{\"v\":4,\"id\":1,\"ok\":true," + Middle + "}\n", ReplyCodec.Encode(1, new ReplyFrame()));

    [Fact]
    public void A_failure_sits_inside_its_error()
    {
        var failure = new FailureWire("committed-agrees", "1 != 2")
        {
            Expected = Json("2"),
            Observed = Json("1"),
            Pattern = Json("""{"committed":2}"""),
            KnownBug = true,
            Issue = "TICKET-1",
        };
        Assert.Equal(
            """{"v":4,"id":4,"ok":false,"error":{"kind":"assert","message":"committed-agrees: 1 != 2","stack":"at check (test.ts:9:3)","failure":{"name":"committed-agrees","message":"1 != 2","expected":2,"observed":1,"pattern":{"committed":2},"knownBug":true,"issue":"TICKET-1"}},""" + Middle + ",\"state\":{\"committed\":1}}",
            Encode(4, new ReplyFrame
            {
                Error = new ReplyError("assert", "committed-agrees: 1 != 2", "at check (test.ts:9:3)", failure),
                State = Json("""{"committed":1}"""),
            }));
    }

    [Fact]
    public void Commands_come_after_nodes_and_before_state() =>
        Assert.Equal(
            "{\"v\":4,\"id\":5,\"ok\":true," + Middle + ""","commands":[{"serviceReply":{"service":"llm","call":"llm#1","part":{"kind":"end"}}},{"env":{"kind":"advance","by":{"ms":10}}}],"state":{"n":1}}""",
            Encode(5, new ReplyFrame
            {
                Commands = [new Command.ServiceReply("llm", "llm#1", ServiceReply.End().Part), new Command.Env(TearJson.From(Actions.AdvanceCommand(TimeSpan.FromMilliseconds(10))))],
                State = Json("""{"n":1}"""),
            }));

    [Fact]
    public void Events_timers_and_time_are_decimal_strings() =>
        Assert.Equal(
            """{"v":4,"id":6,"ok":true,"idle":true,"out":[],"nextTimerNs":"7","timers":{"client":"7"},"events":[{"node":"client","name":"sent","tNs":"7","data":{"n":1}}],"done":[],""" + Quiet + ""","nodes":[],"nowNs":"9"}""",
            Encode(6, new ReplyFrame
            {
                Node = "client",
                NextTimerNs = 7,
                Events = [new WireEvent("client", "sent", 7, Json("""{"n":1}"""))],
                NowNs = 9,
            }));

    [Fact]
    public void Schedule_labels_sort_by_utf8_bytes()
    {
        var log = new ScheduleLog(
            [new ScheduleDecision(1, ["\U0001F600", "\uE000"])],
            new Dictionary<string, string> { ["\U0001F600"] = "astral", ["\uE000"] = "bmp" },
            3);
        Assert.Contains(
            "\"runtime\":{\"decisions\":[{\"pick\":1,\"runnable\":[\"\U0001F600\",\"\uE000\"]}],\"labels\":{\"\uE000\":\"bmp\",\"\U0001F600\":\"astral\"},\"forced\":3}",
            Encode(1, new ReplyFrame { Runtime = log }));
    }

    [Fact]
    public void Labels_leave_the_default_category_out()
    {
        Assert.EndsWith(
            "\"labels\":[{\"tag\":\"x\"},{\"tag\":\"x\",\"category\":\"phase\"},{\"tag\":\"y\"}]}",
            Encode(1, new ReplyFrame { Labels = [new("x"), new("x", "phase"), new("y", "events")] }));

        Label[][] refused =
        [
            Enumerable.Range(0, 65).Select(i => new Label($"tag-{i}")).ToArray(),
            [new("")],
            [new(new string('a', 1025))],
            [new("x", "")],
            [new("x", new string('c', 257))],
            [new("same"), new("same", "events")],
        ];
        Assert.All(refused, labels => Assert.Throws<JsonException>(() => Encode(1, new ReplyFrame { Labels = labels })));
    }

    [Fact]
    public void A_test_describes_itself_in_wire_order() =>
        Assert.Equal(
            """{"id":"t","description":"d","maxSteps":5,"bug":"b","services":["s"],"hosts":["client"],"concurrency":2,"allowPending":true,"processes":3,"cover":[{"label":"boot","minPercent":5}]}""",
            ReplyCodec.Describe(new TestInfo("t", ["client"])
            {
                Description = "d",
                MaxSteps = 5,
                Bug = "b",
                Services = ["s"],
                Concurrency = 2,
                AllowPending = true,
                Processes = 3,
                Cover = [new Cover("boot", 5)],
            }));

    [Fact]
    public void Choices_are_actions_or_generators() =>
        Assert.Equal(
            """{"choices":[{"weight":3,"action":{"inc":1}},{"name":"note","gen":{"kind":"string","charset":"ascii","maxLen":4}}]}""",
            ReplyCodec.Choices([Choice.Exact(new { inc = 1 }, 3), Choice.Generated("note", Gen.Ascii().MaxLength(4))]));

    [Fact]
    public void A_hello_names_the_host_and_carries_the_token()
    {
        Assert.Equal("{\"v\":4,\"hello\":\"host\",\"name\":\"main\"}\n", HostChannel.Hello(null, null));
        Assert.Equal("{\"v\":4,\"hello\":\"host\",\"name\":\"edge\",\"token\":\"0a1b\"}\n", HostChannel.Hello("edge", "0a1b"));
    }

    [Theory]
    [InlineData("""{"a":1,"a":2}""")]
    [InlineData("""{"__proto__":1}""")]
    [InlineData("-0")]
    [InlineData("-0.0")]
    [InlineData("1e999")]
    [InlineData("\"\\ud800\"")]
    [InlineData("[1,]")]
    [InlineData("1 2")]
    public void Json_no_other_host_accepts_is_refused(string text) =>
        Assert.ThrowsAny<JsonException>(() => TearJson.Parse(text));

    [Fact]
    public void Json_nests_64_deep_and_no_deeper()
    {
        TearJson.Parse(new string('[', 64) + new string(']', 64));
        Assert.ThrowsAny<JsonException>(() => TearJson.Parse(new string('[', 65) + new string(']', 65)));
    }

    [Fact]
    public void A_long_frame_travels_in_chunks()
    {
        var frame = "{\"text\":\"" + new string('é', 5000) + "\"}\n";
        var lines = Chunks.Split(frame, 3, limit: 1024).ToArray();
        Assert.True(lines.Length > 5);
        Assert.All(lines, line => Assert.InRange(line.Length, 1, 1024));

        var reassembler = new Reassembler();
        Assert.All(lines.Skip(1).Reverse(), line => Assert.Null(reassembler.Push(line)));
        Assert.Equal(frame, Encoding.UTF8.GetString(reassembler.Push(lines[0])!));
        reassembler.Finish();
    }

    [Fact]
    public void Broken_chunk_streams_are_refused()
    {
        static byte[] Chunk(string id, int seq, int total, string data = "YQ==") =>
            Encoding.UTF8.GetBytes($$$"""{"v":4,"chunk":{"id":"{{{id}}}","seq":{{{seq}}},"total":{{{total}}},"data":"{{{data}}}"}}""");

        Assert.Throws<ProtocolException>(() => new Reassembler().Push(Chunk("1", 2, 2)));
        Assert.Throws<ProtocolException>(() => new Reassembler().Push(Chunk("1", 0, 4097)));
        Assert.Throws<ProtocolException>(() => new Reassembler().Push(Chunk("01", 0, 2)));
        Assert.Throws<ProtocolException>(() => new Reassembler().Push(Chunk("1", 0, 2, "Y Q=")));
        Assert.Throws<ProtocolException>(() => new Reassembler().Push(Chunk("1", 0, 2, "")));
        Assert.Throws<ProtocolException>(() => new Reassembler(maxBytes: 0).Push(Chunk("1", 0, 2)));

        var repeated = new Reassembler();
        repeated.Push(Chunk("1", 0, 2));
        Assert.Throws<ProtocolException>(() => repeated.Push(Chunk("1", 0, 2)));
        Assert.Throws<ProtocolException>(repeated.Finish);

        var many = new Reassembler();
        for (var i = 0; i < 16; i++)
        {
            many.Push(Chunk($"{i}", 0, 2));
        }

        Assert.Throws<ProtocolException>(() => many.Push(Chunk("16", 0, 2)));
    }

    [Theory]
    [InlineData("127.0.0.1:9000", "127.0.0.1:9000")]
    [InlineData("tcp://localhost:9000", "127.0.0.1:9000")]
    [InlineData("[::1]:9000", "[::1]:9000")]
    [InlineData("tcp://127.0.0.1:9000/", "127.0.0.1:9000")]
    public void Loopback_addresses_are_tcp_targets(string text, string address) =>
        Assert.Equal(address, Assert.IsType<HostTarget.Tcp>(HostTarget.Parse(text)).Address.ToString());

    [Theory]
    [InlineData("/tmp/tear.sock")]
    [InlineData("./a:1")]
    [InlineData("tear.sock")]
    public void Paths_are_unix_targets(string text) => Assert.Equal(new HostTarget.Unix(text), HostTarget.Parse(text));

    [Theory]
    [InlineData("10.0.0.1:9000")]
    [InlineData("example.com:9000")]
    [InlineData("127.0.0.1:99999")]
    [InlineData("tcp://127.0.0.1")]
    [InlineData("127.1:80")]
    public void Other_addresses_are_refused(string text) => Assert.Throws<FormatException>(() => HostTarget.Parse(text));
}
