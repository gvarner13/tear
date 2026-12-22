namespace Tear.Host.Tests;

/// <summary>Generators, assertions, service replies and the clock.</summary>
public class ApiTests
{
    [Fact]
    public void Generators_describe_themselves()
    {
        Assert.Equal(
            """{"kind":"object","fields":{"sku":{"kind":"element","values":["tea","mug"]},"quantity":{"kind":"int","min":1,"max":3}}}""",
            TearJson.Write(Gen.Object(("sku", Gen.Element("tea", "mug")), ("quantity", Gen.Int(1, 3))).Json));
        Assert.Equal(
            """{"kind":"object","fields":{"b":{"kind":"bool"},"1":{"kind":"bool"}},"order":["b","1"]}""",
            TearJson.Write(Gen.Object(("b", Gen.Bool()), ("1", Gen.Bool())).Json));
        Assert.Equal(
            """{"kind":"frequency","of":[{"weight":2,"gen":{"kind":"option","of":{"kind":"bool"}}}]}""",
            TearJson.Write(Gen.Frequency((2, Gen.Option(Gen.Bool()))).Json));
        Assert.Throws<ArgumentException>(() => Gen.Element());
        Assert.Throws<InvalidOperationException>(() => Gen.Bool().MaxLength(1));
        Assert.ThrowsAny<ArgumentException>(() => Gen.Int(2, 1));
    }

    [Fact]
    public void Assertions_carry_both_sides()
    {
        Expect.That(new { a = 1, b = 2.0 }, "same").ToEqual(new { b = 2, a = 1 });
        Expect.That(new { a = 1, b = new[] { 1 } }, "part").ToMatch(new { b = new[] { 1 } });

        var unequal = Assert.Throws<TearAssertException>(() => Expect.That(1, "one").ToEqual(2));
        Assert.Equal("one: 1 != 2", unequal.Message);
        Assert.Equal((2, 1), (unequal.Failure.Expected!.Value.GetInt32(), unequal.Failure.Observed!.Value.GetInt32()));

        var unmatched = Assert.Throws<TearAssertException>(() => Expect.That(new { a = 1 }, "part").ToMatch(new { b = 1 }));
        Assert.NotNull(unmatched.Failure.Pattern);
        Assert.Equal("part", Assert.Throws<TearAssertException>(() => Expect.True(false, "part")).Name);
        Assert.True(Expect.KnownBug("slow", "T-1").Failure.KnownBug);
    }

    [Fact]
    public void Service_replies_are_the_bytes_a_server_sends()
    {
        Assert.Equal(
            """{"kind":"respond","text":"HTTP/1.1 200 OK\r\ncontent-type: application/json\r\nContent-Length: 13\r\nConnection: close\r\n\r\n{\"name\":\"é\"}"}""",
            TearJson.Write(ServiceReply.Json(200, new { name = "é" }).Part));
        Assert.Equal("""{"kind":"send","text":"2\r\né\r\n"}""", TearJson.Write(ServiceReply.Chunk("é").Part));
        Assert.Equal("""{"kind":"cut"}""", TearJson.Write(ServiceReply.Cut().Part));
        Assert.Throws<ArgumentException>(() => ServiceReply.Text(200, "", ("x", "a\r\nb: c")));
    }

    [Fact]
    public void Timers_fire_in_due_order_at_their_own_time()
    {
        var clock = new VirtualTimeProvider(0);
        var fired = new List<string>();
        void Note(object? name) => fired.Add($"{name}@{clock.NowNs / 1_000_000}");
        using var late = clock.CreateTimer(Note, "late", TimeSpan.FromMilliseconds(30), Timeout.InfiniteTimeSpan);
        using var every = clock.CreateTimer(Note, "every", TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10));
        using var stopped = clock.CreateTimer(Note, "stopped", TimeSpan.FromMilliseconds(5), Timeout.InfiniteTimeSpan);
        stopped.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        while (clock.FireNext(30_000_000))
        {
        }

        Assert.Equal(["every@10", "every@20", "late@30", "every@30"], fired);
        Assert.Equal(40_000_000UL, clock.NextTimerNs);
    }
}
