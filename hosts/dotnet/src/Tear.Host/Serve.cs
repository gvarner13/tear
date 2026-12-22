using System.Text.Json;

namespace Tear.Host;

/// <summary>
/// Reads one request at a time, drives the open trial, and writes one reply for each. Every hook
/// runs on the thread that calls <see cref="Run"/>.
/// </summary>
internal sealed class ServeLoop(IReadOnlyList<TearTest> tests, Func<byte[]?> read, Action<byte[]> write)
{
    private readonly IReadOnlyList<TestInfo> _infos = Describe(tests);
    private readonly Reassembler _reassembler = new();
    private Session? _session;
    private ulong _stream;

    /// <summary>Serves until the input ends.</summary>
    /// <exception cref="ProtocolException">tear sent something that isn't the protocol.</exception>
    public void Run()
    {
        try
        {
            while (read() is { } line)
            {
                if (_reassembler.Push(line) is not { } frame)
                {
                    continue;
                }

                try
                {
                    var (id, request) = RequestCodec.Decode(frame);
                    Handle(id, request);
                }
                catch (ProtocolException error) when (error.RequestId is { } id)
                {
                    Refuse(id, HostException.ProtocolError, error.Message);
                    throw;
                }
            }

            _reassembler.Finish();
        }
        finally
        {
            _session?.Trial.Close();
            _session = null;
        }
    }

    private static TestInfo[] Describe(IReadOnlyList<TearTest> tests)
    {
        if (tests.Count == 0)
        {
            throw new ArgumentException("serve at least one test", nameof(tests));
        }

        var infos = tests.Select(test => test.Describe()).ToArray();
        return infos.GroupBy(info => info.Id).FirstOrDefault(group => group.Count() > 1) is { } twice
            ? throw new ArgumentException($"two tests share the id \"{twice.Key}\"", nameof(tests))
            : infos;
    }

    private void Handle(ulong id, Request request)
    {
        if (request is Request.Describe)
        {
            Send(ReplyCodec.Encode(id, new ReplyFrame { Result = ReplyCodec.Describe(_infos) }));
            return;
        }

        if (request is Request.Open open)
        {
            Open(id, open);
            return;
        }

        if (_session is not { } session)
        {
            Refuse(id, HostException.NotOpen, $"a trial starts with 'open' (got {request.Op} id {id})");
            return;
        }

        if (request.Target is { } node && node != session.Node)
        {
            Refuse(id, HostException.UnknownNode, $"no node '{node}' on this host (it holds '{session.Node}')");
            return;
        }

        if (request is not Request.Act && session.Round.Count > 0)
        {
            var message = $"a round of {session.RoundSize} acts got only {session.Round.Count} before {request.Op}";
            session.Round.Clear();
            if (request is Request.Close)
            {
                _session = null;
                session.Trial.Close();
            }

            Refuse(id, HostException.ProtocolError, message);
            return;
        }

        switch (request)
        {
            case Request.Act act:
                Act(id, session, act);
                break;
            case Request.Choices choices:
                session.Calls = choices.Calls;
                var opening = session.BeginChoices(choices.NowNs);
                Answer(id, session, () => new ReplyFrame { Result = ReplyCodec.Choices(session.Trial.ReadChoices(opening)) });
                break;
            case Request.Turn { Deliver: not null }:
                Refuse(id, HostException.ProtocolError, "a single-node host takes no messages");
                break;
            case Request.Turn turn:
                Answer(
                    id,
                    session,
                    () =>
                    {
                        session.Trial.Turn(session.At(turn.NowNs), turn.Schedules.Runtime);
                        return new ReplyFrame();
                    },
                    defectKind: HostException.NoQuiet);
                break;
            case Request.Settle settle:
                Answer(id, session, () => new ReplyFrame { Result = TearJson.Write(session.Trial.Settle(session.At(settle.NowNs))) });
                break;
            case Request.Reply reply:
                session.Calls = reply.Calls;
                Answer(id, session, () =>
                {
                    session.Trial.DeliverReplies(session.At(reply.NowNs));
                    return new ReplyFrame();
                });
                break;
            case Request.Check check:
                session.Calls = check.Calls;
                Answer(id, session, () =>
                {
                    session.Trial.Check(session.At(check.NowNs));
                    return new ReplyFrame { Labels = session.Trial.Labels };
                });
                break;
            case Request.Evict:
                Refuse(id, HostException.ProtocolError, "a single-node host's node isn't evicted");
                break;
            case Request.Close:
                _session = null;
                Answer(id, session, () => new ReplyFrame());
                session.Trial.Close();
                break;
        }
    }

    private void Open(ulong id, Request.Open open)
    {
        if (_session is not null)
        {
            Refuse(id, HostException.ProtocolError, "the trial is already open");
            return;
        }

        if (open.Nodes.Count != 1)
        {
            Refuse(id, HostException.UnknownNode, $"a single-node host holds one node, but open names {open.Nodes.Count}");
            return;
        }

        var names = string.Join(", ", _infos.Select(info => info.Id));
        var test = string.IsNullOrEmpty(open.Test)
            ? tests.Count == 1 ? tests[0] : null
            : tests.FirstOrDefault(test => test.Id == open.Test);
        if (test is null)
        {
            Refuse(id, HostException.ProtocolError, string.IsNullOrEmpty(open.Test)
                ? $"the host serves {tests.Count} tests: open must name one with 'test' ({names})"
                : $"no test named '{open.Test}' (this host serves: {names})");
            return;
        }

        Trial trial;
        try
        {
            trial = test.Open(open);
        }
        catch (Exception error)
        {
            Send(ReplyCodec.Encode(id, new ReplyFrame { Error = Failed(error), NowNs = open.NowNs }));
            return;
        }

        var session = _session = new Session(trial, open.Nodes[0]);
        Answer(id, session, () => new ReplyFrame { Labels = trial.Labels });
    }

    private void Act(ulong id, Session session, Request.Act act)
    {
        var schedule = act.Schedules.Runtime;
        if (session.Round.Count == 0)
        {
            var size = Math.Max(schedule?.Calls ?? 1, 1);
            var most = (uint)(session.Trial.Info.Concurrency ?? 1);
            if (size > most)
            {
                Refuse(id, HostException.ProtocolError, $"a round of {size} acts exceeds test \"{session.Trial.Info.Id}\"'s concurrency: {most}");
                return;
            }

            session.RoundSize = size;
            session.RoundSchedule = schedule;
        }

        session.Round.Add((id, act.Action));
        if (session.Round.Count < session.RoundSize)
        {
            return;
        }

        var round = session.Round.ToArray();
        session.Round.Clear();
        var at = session.BeginAct(act.NowNs);
        IReadOnlyList<ActOutcome>? outcomes = null;
        Exception? failure = null;
        try
        {
            outcomes = session.Trial.Act(at, round.Select(item => item.Action).ToArray(), session.RoundSchedule);
        }
        catch (Exception error)
        {
            failure = error;
        }

        for (var i = 0; i < round.Length; i++)
        {
            var outcome = outcomes?[i];
            Answer(
                round[i].Id,
                session,
                () => failure is null
                    ? new ReplyFrame { Result = TearJson.Write(outcome!.Result), Commands = outcome.Commands }
                    : new ReplyFrame { Error = Failed(failure) });
        }
    }

    /// <summary>
    /// Runs a request and answers it. A reply also carries the trial's state, events, next timer
    /// and scheduling decisions; when one of those can't be read, the reply fails.
    /// </summary>
    private void Answer(ulong id, Session session, Func<ReplyFrame> run, string defectKind = HostException.Defect)
    {
        ReplyFrame reply;
        try
        {
            reply = run();
        }
        catch (Exception error)
        {
            reply = new ReplyFrame { Error = Failed(error, defectKind) };
        }

        var trial = session.Trial;
        reply = reply with
        {
            Node = session.Node,
            NowNs = trial.NowNs,
            NextTimerNs = trial.NextTimerNs,
            Events = trial.TakeEvents().Select(item => new WireEvent(session.Node, item.Name, trial.NowNs, item.Data)).ToArray(),
            Runtime = trial.TakeSchedule(),
        };
        try
        {
            reply = reply with { State = trial.State() };
            Send(ReplyCodec.Encode(id, reply));
        }
        catch (TearAssertException error)
        {
            Send(ReplyCodec.Encode(id, reply with { Error = reply.Error ?? Failed(error), Result = null, Labels = [], Commands = [] }));
        }
        catch (Exception error) when (error is JsonException or ProtocolException)
        {
            Send(ReplyCodec.Encode(id, new ReplyFrame
            {
                Error = new ReplyError(HostException.ProtocolError, "the reply couldn't be encoded: " + error.Message),
                Node = session.Node,
                NowNs = trial.NowNs,
            }));
        }
    }

    private void Refuse(ulong id, string kind, string message) =>
        Send(ReplyCodec.Encode(id, new ReplyFrame { Error = new ReplyError(kind, message) }));

    private void Send(string frame)
    {
        foreach (var line in Chunks.Split(frame, ++_stream))
        {
            write(line);
        }
    }

    private static ReplyError Failed(Exception error, string defectKind = HostException.Defect) => error switch
    {
        TearAssertException assertion => new ReplyError(HostException.Assert, assertion.Message, Failure: assertion.Failure),
        NoQuietException => new ReplyError(HostException.NoQuiet, error.Message),
        HostException host => new ReplyError(host.Kind, host.Message),
        _ => new ReplyError(defectKind, error.Message.Length > 0 ? error.Message : error.GetType().Name, error.ToString()),
    };

    /// <summary>The open trial: its step, and the round being gathered.</summary>
    private sealed class Session(Trial trial, string node)
    {
        private int _step;
        private bool _choicesRead;

        public Trial Trial => trial;

        public string Node => node;

        public IReadOnlyList<OpenCall> Calls { get; set; } = [];

        public List<(ulong Id, JsonElement Action)> Round { get; } = [];

        public uint RoundSize { get; set; }

        public Schedule? RoundSchedule { get; set; }

        public Moment At(ulong nowNs) => new(_step, BeginsStep: false, nowNs, Calls);

        /// <summary>Reading choices opens the step that the next act belongs to.</summary>
        public Moment BeginChoices(ulong nowNs) => Begin(nowNs, choices: true);

        public Moment BeginAct(ulong nowNs) => Begin(nowNs, choices: false);

        private Moment Begin(ulong nowNs, bool choices)
        {
            var begins = !_choicesRead;
            _step += begins ? 1 : 0;
            _choicesRead = choices;
            return new Moment(_step, begins, nowNs, Calls);
        }
    }
}
