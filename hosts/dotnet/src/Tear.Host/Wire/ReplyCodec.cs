using System.Text;
using System.Text.Json;

namespace Tear.Host;

/// <summary>Writes replies, with the fields in the order every tear host writes them.</summary>
internal static class ReplyCodec
{
    public static string Encode(ulong id, ReplyFrame reply)
    {
        CheckLabels(reply.Labels);
        var w = new FrameWriter();
        w.Open('{').Next("v").Number(Protocol.Version).Next("id").Number(id).Next("ok").Bool(reply.Error is null);
        if (reply.Error is { } error)
        {
            w.Next("error");
            Error(w, error);
        }
        else if (reply.Result is { } result)
        {
            w.Next("result").Raw(result);
        }

        w.Next("idle").Bool(true).Next("out").Raw("[]").Next("nextTimerNs");
        Timer(w, reply.NextTimerNs);
        w.Next("timers").Open('{');
        if (reply.Node is { } node)
        {
            w.Next(node);
            Timer(w, reply.NextTimerNs);
        }

        w.Close('}').Next("events").Open('[');
        foreach (var item in reply.Events)
        {
            w.Next().Open('{').Next("node").Text(item.Node).Next("name").Text(item.Name).Next("tNs").Decimal(item.TimeNs);
            Optional(w, "data", item.Data);
            w.Close('}');
        }

        w.Close(']').Next("done").Raw("[]").Next("decisions").Open('{').Next("platform");
        Log(w, ScheduleLog.Empty);
        w.Next("runtime");
        Log(w, reply.Runtime);
        w.Close('}').Next("nodes").Raw("[]");
        if (reply.Commands.Count > 0)
        {
            w.Next("commands").Open('[');
            foreach (var command in reply.Commands)
            {
                w.Next();
                Write(w, command);
            }

            w.Close(']');
        }

        if (reply.NowNs is { } now)
        {
            w.Next("nowNs").Decimal(now);
        }

        Optional(w, "state", reply.State);
        if (reply.Labels.Count > 0)
        {
            w.Next("labels").Open('[');
            foreach (var label in reply.Labels)
            {
                w.Next().Open('{').Next("tag").Text(label.Tag);
                if (Category(label) is { } category)
                {
                    w.Next("category").Text(category);
                }

                w.Close('}');
            }

            w.Close(']');
        }

        return w.Close('}').Raw("\n").ToString();
    }

    public static string Describe(IReadOnlyList<TestInfo> tests)
    {
        var w = new FrameWriter();
        w.Open('{').Next("tests").Open('[');
        foreach (var test in tests)
        {
            w.Next().Raw(Describe(test));
        }

        return w.Close(']').Close('}').ToString();
    }

    public static string Describe(TestInfo test)
    {
        var w = new FrameWriter();
        w.Open('{').Next("id").Text(test.Id);
        if (test.Description is { } description)
        {
            w.Next("description").Text(description);
        }

        if (test.MaxSteps is { } maxSteps)
        {
            w.Next("maxSteps").Number((ulong)maxSteps);
        }

        if (test.Bug is { } bug)
        {
            w.Next("bug").Text(bug);
        }

        if (test.Services is { } services)
        {
            w.Next("services");
            Texts(w, services);
        }

        w.Next("hosts");
        Texts(w, test.Hosts);
        if (test.Concurrency is { } concurrency)
        {
            w.Next("concurrency").Number((ulong)concurrency);
        }

        if (test.AllowPending is { } allowPending)
        {
            w.Next("allowPending").Bool(allowPending);
        }

        if (test.Processes is { } processes)
        {
            w.Next("processes").Number((ulong)processes);
        }

        if (test.Cover is { Count: > 0 } cover)
        {
            w.Next("cover").Open('[');
            foreach (var item in cover)
            {
                w.Next().Open('{').Next("label").Text(item.Label).Next("minPercent").Value(TearJson.From(item.MinPercent)).Close('}');
            }

            w.Close(']');
        }

        return w.Close('}').ToString();
    }

    public static string Choices(IEnumerable<Choice> choices)
    {
        var w = new FrameWriter();
        w.Open('{').Next("choices").Open('[');
        foreach (var choice in choices)
        {
            w.Next().Open('{');
            if (choice.Weight != 1)
            {
                w.Next("weight").Number((ulong)choice.Weight);
            }

            if (choice.Generator is { } generator)
            {
                w.Next("name").Text(choice.Name!).Next("gen").Value(generator.Json);
            }
            else
            {
                w.Next("action").Value(choice.Action);
            }

            w.Close('}');
        }

        return w.Close(']').Close('}').ToString();
    }

    private static void Error(FrameWriter w, ReplyError error)
    {
        w.Open('{').Next("kind").Text(error.Kind).Next("message").Text(Clean(error.Message));
        if (error.Stack is { } stack)
        {
            w.Next("stack").Text(Clean(stack));
        }

        if (error.Failure is { } failure)
        {
            w.Next("failure").Open('{');
            if (failure.Name is { } name)
            {
                w.Next("name").Text(name);
            }

            w.Next("message").Text(Clean(failure.Message));
            Optional(w, "expected", failure.Expected);
            Optional(w, "observed", failure.Observed);
            Optional(w, "pattern", failure.Pattern);
            if (failure.KnownBug)
            {
                w.Next("knownBug").Bool(true);
            }

            if (failure.Issue is { } issue)
            {
                w.Next("issue").Text(issue);
            }

            w.Close('}');
        }

        w.Close('}');
    }

    /// <summary>An error's text may quote anything; an unpaired surrogate in it must not hide the error.</summary>
    private static string Clean(string text) => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));

    private static void Write(FrameWriter w, Command command)
    {
        w.Open('{');
        switch (command)
        {
            case Command.ServiceReply reply:
                w.Next("serviceReply").Open('{').Next("service").Text(reply.Service).Next("call").Text(reply.Call)
                    .Next("part").Value(reply.Part).Close('}');
                break;
            case Command.Env env:
                w.Next("env").Value(env.Action);
                break;
        }

        w.Close('}');
    }

    private static void Log(FrameWriter w, ScheduleLog log)
    {
        w.Open('{').Next("decisions").Open('[');
        foreach (var decision in log.Decisions)
        {
            w.Next().Open('{').Next("pick").Number((ulong)decision.Pick).Next("runnable");
            Texts(w, decision.Runnable);
            w.Close('}');
        }

        w.Close(']');
        if (log.Labels.Count > 0)
        {
            w.Next("labels").Open('{');
            foreach (var (task, label) in log.Labels.OrderBy(entry => entry.Key, StepScheduler.Utf8Order.Instance))
            {
                w.Next(task).Text(label);
            }

            w.Close('}');
        }

        w.Next("forced").Number(log.Forced).Close('}');
    }

    private static void Timer(FrameWriter w, ulong? timer)
    {
        if (timer is { } at)
        {
            w.Decimal(at);
        }
        else
        {
            w.Null();
        }
    }

    private static void Texts(FrameWriter w, IEnumerable<string> items)
    {
        w.Open('[');
        foreach (var item in items)
        {
            w.Next().Text(item);
        }

        w.Close(']');
    }

    private static void Optional(FrameWriter w, string name, JsonElement? value)
    {
        if (value is { } present)
        {
            w.Next(name).Value(present);
        }
    }

    private static string? Category(Label label) => label.Category is null or "events" ? null : label.Category;

    private static void CheckLabels(IReadOnlyList<Label> labels)
    {
        if (labels.Count > 64)
        {
            throw new JsonException("a check reports more than 64 labels");
        }

        foreach (var label in labels)
        {
            if (label.Tag.Length == 0 || Encoding.UTF8.GetByteCount(label.Tag) > 1024)
            {
                throw new JsonException("a label is 1 to 1024 bytes long");
            }

            if (Category(label) is { } category && (category.Length == 0 || Encoding.UTF8.GetByteCount(category) > 256))
            {
                throw new JsonException("a label's category is 1 to 256 bytes long");
            }
        }

        if (labels.DistinctBy(label => (label.Tag, Category(label))).Count() != labels.Count)
        {
            throw new JsonException("a label is given twice");
        }
    }
}
