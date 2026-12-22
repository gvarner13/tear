using System.Globalization;
using System.Text.Json;

namespace Tear.Host;

/// <summary>
/// Reads one request line. Every op takes exactly its fields: an unknown field, a missing one or
/// one of the wrong type is an error, as in tear's other hosts.
/// </summary>
internal static class RequestCodec
{
    public static (ulong Id, Request Request) Decode(ReadOnlySpan<byte> line)
    {
        JsonElement root;
        try
        {
            root = TearJson.Parse(line);
        }
        catch (JsonException error)
        {
            throw new ProtocolException("invalid request: " + error.Message);
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ProtocolException("invalid request: expected a JSON object");
        }

        if (!root.TryGetProperty("id", out var rawId) || rawId.ValueKind != JsonValueKind.Number || !rawId.TryGetUInt64(out var id) || id > Protocol.MaxId)
        {
            throw new ProtocolException("request: 'id' must be an integer from 0 to 2^53 - 1");
        }

        var at = new Fields(root, "request", id);
        if (!root.TryGetProperty("v", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var v) || v != Protocol.Version)
        {
            throw at.Refuse($"unsupported protocol version (expected {Protocol.Version})");
        }

        var op = at.Text("op", allowEmpty: true);
        at = new Fields(root, op + " request", id);
        Request request = op switch
        {
            "describe" => at.Only<Request>(() => new Request.Describe()),
            "open" => at.Only<Request>(() => Open(at), "seed", "nowNs", "nodes", "urls", "dataDir", "sharedDir", "recordDir", "test", "bug", "restart"),
            "choices" => at.Only<Request>(() => new Request.Choices(at.U64("nowNs"), Calls(at)), "nowNs", "calls"),
            "act" => at.Only<Request>(() => new Request.Act(at.Text("node"), at.U64("nowNs"), at.Get("action"), StepSchedules(at)), "node", "nowNs", "action", "schedules"),
            "turn" => at.Only<Request>(() => Turn(at), "node", "nowNs", "deliver", "timers", "schedules"),
            "settle" => at.Only<Request>(() => new Request.Settle(at.Text("node"), at.U64("nowNs")), "node", "nowNs"),
            "evict" => at.Only<Request>(() => new Request.Evict(at.Text("node"), at.U64("nowNs")), "node", "nowNs"),
            "reply" => at.Only<Request>(() => new Request.Reply(at.Text("node"), at.U64("nowNs"), Calls(at)), "node", "nowNs", "calls"),
            "check" => at.Only<Request>(() => new Request.Check(at.U64("nowNs"), Calls(at)), "nowNs", "calls"),
            "close" => at.Only<Request>(() => new Request.Close()),
            _ => throw at.Refuse($"unknown op \"{op}\""),
        };
        return (id, request);
    }

    private static Request.Open Open(Fields at)
    {
        var nodes = at.Texts("nodes");
        if (nodes.Distinct().Count() != nodes.Length)
        {
            throw at.Refuse("'nodes' has duplicates");
        }

        var urls = new Dictionary<string, string>();
        foreach (var url in at.Object("urls").EnumerateObject())
        {
            urls[url.Name] = url.Value.ValueKind == JsonValueKind.String
                ? url.Value.GetString()!
                : throw at.Refuse("'urls' must be an object of strings");
        }

        return new Request.Open(
            at.U64("seed"),
            at.U64("nowNs"),
            nodes,
            urls,
            at.Text("dataDir", allowEmpty: true),
            at.OptionalText("sharedDir", allowEmpty: true),
            at.OptionalText("recordDir", allowEmpty: true),
            at.OptionalText("test"),
            at.Get("bug").ValueKind == JsonValueKind.Null ? null : at.Text("bug"),
            at.Bool("restart"));
    }

    private static Request.Turn Turn(Fields at)
    {
        var deliver = at.Has("deliver");
        if (deliver == at.Has("timers"))
        {
            throw at.Refuse("a turn has exactly one of 'deliver' and 'timers'");
        }

        if (deliver ? at.Get("deliver").ValueKind == JsonValueKind.Null : !at.Bool("timers"))
        {
            throw at.Refuse(deliver ? "'deliver' must not be null" : "'timers' must be true");
        }

        return new Request.Turn(at.Text("node"), at.U64("nowNs"), deliver ? at.Get("deliver") : null, StepSchedules(at));
    }

    private static List<OpenCall> Calls(Fields at)
    {
        var calls = new List<OpenCall>();
        foreach (var item in at.Array("calls").EnumerateArray())
        {
            var field = at.Inside(item, $"calls[{calls.Count}]");
            var call = field.Only(
                () => new OpenCall(
                    field.Text("id"),
                    field.Text("service"),
                    field.Text("method"),
                    field.Text("path"),
                    Headers(field),
                    field.Get("body"),
                    field.Bool("started")),
                "id", "service", "method", "path", "headers", "body", "started");
            if (calls.Any(other => other.Id == call.Id))
            {
                throw field.Refuse($"open call id \"{call.Id}\" is given twice");
            }

            calls.Add(call);
        }

        return calls;
    }

    private static Dictionary<string, IReadOnlyList<string>> Headers(Fields call)
    {
        var headers = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var header in call.Object("headers").EnumerateObject())
        {
            if (header.Name.Length == 0)
            {
                throw call.Refuse("a header's name must not be empty");
            }

            headers[header.Name] = header.Value.ValueKind switch
            {
                JsonValueKind.String => [header.Value.GetString()!],
                JsonValueKind.Array when header.Value.GetArrayLength() >= 2
                    && header.Value.EnumerateArray().All(value => value.ValueKind == JsonValueKind.String) =>
                    header.Value.EnumerateArray().Select(value => value.GetString()!).ToArray(),
                _ => throw call.Refuse("a header's value is a string or an array of two or more strings"),
            };
        }

        return headers;
    }

    private static Schedules StepSchedules(Fields at)
    {
        var field = at.Inside(at.Get("schedules"), "schedules");
        return field.Only(
            () => new Schedules(StreamSchedule(field, "platform"), StreamSchedule(field, "runtime"), StreamSchedule(field, "db")),
            "platform", "runtime", "db");
    }

    private static Schedule? StreamSchedule(Fields streams, string stream)
    {
        if (!streams.Has(stream) || streams.Get(stream).ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var at = streams.Inside(streams.Get(stream), "schedules." + stream);
        if (at.Has("strategy") == at.Has("replay"))
        {
            throw at.Refuse("give exactly one of 'strategy' and 'replay'");
        }

        if (at.Has("replay"))
        {
            return at.Only(
                () => new Schedule.Replay(
                    at.Array("replay").EnumerateArray().Select((item, i) => Decision(at.Inside(item, $"replay[{i}]"))).ToArray(),
                    at.Count("calls")),
                "replay", "calls");
        }

        return at.Only(
            () =>
            {
                var kind = at.Text("strategy", allowEmpty: true) switch
                {
                    "random" => ScheduleKind.Random,
                    "pct" => ScheduleKind.Pct,
                    _ => throw at.Refuse("'strategy' must be \"random\" or \"pct\""),
                };
                return new Schedule.Strategy(kind, at.U64("seed"), at.Count("depth", Schedule.MaxDepth), at.Count("points"), at.Count("calls"));
            },
            "strategy", "seed", "depth", "points", "calls");
    }

    private static ReplayDecision Decision(Fields at) => at.Only(
        () => new ReplayDecision(
            at.U32("at"),
            at.U32("pick"),
            at.Has("among") ? at.Texts("among") : null,
            at.Has("nth") ? at.Count("nth") ?? throw at.Refuse("'nth' must be at least 1") : null),
        "at", "pick", "among", "nth");

    /// <summary>One JSON object being read, with the place to name in its errors.</summary>
    private sealed class Fields(JsonElement value, string where, ulong id)
    {
        public ProtocolException Refuse(string message) => new($"{where}: {message}", id);

        public Fields Inside(JsonElement inner, string name) => inner.ValueKind == JsonValueKind.Object
            ? new Fields(inner, $"{where}: {name}", id)
            : throw Refuse($"'{name}' must be an object");

        public T Only<T>(Func<T> read, params string[] allowed)
        {
            foreach (var property in value.EnumerateObject())
            {
                var envelope = where.EndsWith("request", StringComparison.Ordinal) && property.Name is "v" or "id" or "op";
                if (!envelope && !allowed.Contains(property.Name))
                {
                    throw Refuse($"unknown field '{property.Name}'");
                }
            }

            return read();
        }

        public bool Has(string name) => value.TryGetProperty(name, out _);

        public JsonElement Get(string name) =>
            value.TryGetProperty(name, out var field) ? field : throw Refuse($"missing field '{name}'");

        public string Text(string name, bool allowEmpty = false)
        {
            var field = Get(name);
            if (field.ValueKind != JsonValueKind.String)
            {
                throw Refuse($"'{name}' must be a string");
            }

            var text = field.GetString()!;
            return text.Length > 0 || allowEmpty ? text : throw Refuse($"'{name}' must not be empty");
        }

        public string? OptionalText(string name, bool allowEmpty = false) => Has(name) ? Text(name, allowEmpty) : null;

        public string[] Texts(string name)
        {
            var items = Array(name);
            return items.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String)
                ? items.EnumerateArray().Select(item => item.GetString()!).ToArray()
                : throw Refuse($"'{name}' must be an array of strings");
        }

        public JsonElement Array(string name) => Kind(name, JsonValueKind.Array, "an array");

        public JsonElement Object(string name) => Kind(name, JsonValueKind.Object, "an object");

        public bool Bool(string name) => Get(name).ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Refuse($"'{name}' must be a boolean"),
        };

        public ulong U64(string name) => ParseU64(Text(name)) ?? throw Refuse($"'{name}' must be a decimal string");

        public uint U32(string name)
        {
            var field = Get(name);
            return field.ValueKind == JsonValueKind.Number && field.TryGetUInt32(out var number)
                ? number
                : throw Refuse($"'{name}' must be a non-negative integer");
        }

        public uint? Count(string name, uint max = uint.MaxValue)
        {
            if (!Has(name) || Get(name).ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            var count = U32(name);
            return count >= 1 && count <= max ? count : throw Refuse($"'{name}' must be from 1 to {max}");
        }

        private JsonElement Kind(string name, JsonValueKind kind, string what)
        {
            var field = Get(name);
            return field.ValueKind == kind ? field : throw Refuse($"'{name}' must be {what}");
        }
    }

    /// <summary>A canonical decimal u64: digits only, and no leading zero.</summary>
    public static ulong? ParseU64(string text) =>
        ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
        && value.ToString(CultureInfo.InvariantCulture) == text
            ? value
            : null;
}
