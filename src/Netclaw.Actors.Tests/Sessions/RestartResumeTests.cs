// -----------------------------------------------------------------------
// <copyright file="RestartResumeTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Collections.Immutable;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Sessions;
using Netclaw.Configuration;
using Netclaw.Tools;
using Xunit;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Tests.Sessions;

/// <summary>
/// Specs for <see cref="RestartResume.Decide"/>. A layout lists the stored inputs in admission order. A and B are
/// inputs of two persons. F is a reminder fire, and N is a child result notice of A. C is the continuation input of a
/// stopped reminder turn, and K is the continuation input of a stopped turn of A. Prefix "!" marks a damaged authority
/// (#2576). Suffix "*" marks an input that the running turn selected, "+" a continuation that an earlier reminder
/// authorized, and "?" an input that the replay of an old journal quarantined.
/// </summary>
public sealed class RestartResumeTests
{
    private const long NowMs = 42;
    private static readonly SessionId Session = new("test/restart-resume");
    private static readonly string[] Modes = ["idle", "turn", "approval", "paused", "paused turn", "paused approval"];

    [Theory]
    // An idle session: one turn takes the leading inputs of the first requester, and the rest keep the admission order.
    [InlineData("idle", "", "nothing")]
    [InlineData("idle", "A", "start(A0)")]
    [InlineData("idle", "A A B A", "start(A0 A1) behind(B2 A3)")]
    [InlineData("idle", "A B A", "start(A0) behind(B1 A2)")]
    [InlineData("idle", "A N B", "start(A0 N1) behind(B2)")]
    [InlineData("idle", "F A", "start(F0) behind(A1)")]
    [InlineData("idle", "C", "start(C0)")]
    [InlineData("idle", "A? B", "start(B1)")]
    [InlineData("idle", "A !A", "start(A0) damaged(A1)")]
    [InlineData("idle", "A B !B", "start(A0) behind(B1) damaged(B2)")]
    [InlineData("idle", "A !B B", "start(A0) behind(B2) damaged(B1)")]
    [InlineData("idle", "!A B", "refuse")]
    // A turn runs: the reminder only queues what the turn did not select, and nothing refuses it.
    [InlineData("turn", "A*", "wait")]
    [InlineData("turn", "A* B A", "wait queue(B1 A2)")]
    [InlineData("turn", "!A B", "wait queue(B1) damaged(A0)")]
    [InlineData("paused turn", "A* C", "wait queue(C1)")]
    // An open approval owns the next turn.
    [InlineData("approval", "A !B", "nothing")]
    [InlineData("paused approval", "C A", "nothing")]
    // The child consent pause holds automated input and child notices. It queues and authorizes a held continuation.
    [InlineData("paused", "F N", "nothing")]
    [InlineData("paused", "F A N B", "start(A1) behind(B3)")]
    [InlineData("paused", "K F", "start(K0)")]
    [InlineData("paused", "C A", "start(A1) queue(C0) authorize(C0)")]
    [InlineData("paused", "C+", "nothing queue(C0)")]
    [InlineData("paused", "C*", "nothing")]
    [InlineData("paused", "!A B", "start(B1) damaged(A0)")]
    [InlineData("idle", "C+ A", "start(C0) behind(A1)")]
    public void A_restart_reminder_gets_one_outcome(string mode, string layout, string expected)
        => Assert.Equal(expected, Render(Decide(mode, layout), layout));

    // Every layout of three inputs in every mode. A restart must not lose a valid input, run it twice, or run a damaged
    // one. A valid input that is in no list has one of three owners: the running turn, an open approval, or the pause.
    [Fact]
    public void No_layout_loses_an_input_runs_it_twice_or_mixes_two_requesters()
    {
        string[] tokens = ["A", "B", "F", "N", "C", "K", "!A", "!F"];
        foreach (var mode in Modes)
            foreach (var layout in from a in tokens from b in tokens from c in tokens select $"{a} {b} {c}")
            {
                var inputs = Inputs(layout);
                var decision = Decide(mode, layout);
                var turn = decision.Outcome as RestartResumeOutcome.StartsTurn;
                InputAdmitted[] runs = [.. turn?.Leading ?? [], .. turn?.Behind ?? [], .. decision.Queue];
                var refused = decision.Outcome is RestartResumeOutcome.Refused;
                var approval = !mode.Contains("turn") && mode.Contains("approval");

                Assert.Equal(runs.Distinct(), runs);
                Assert.DoesNotContain(runs, Damaged);
                Assert.True((turn?.Leading ?? []).All(input => input.TurnContext.RequesterSenderId == turn!.Authority.RequesterSenderId), layout);
                Assert.Equal(refused, mode == "idle" && Damaged(inputs[0]));
                foreach (var input in inputs.Except(runs).Where(input => !Damaged(input)))
                    Assert.True(refused || approval || mode == "paused" && layout.Split(' ')[inputs.IndexOf(input)] is "F" or "N",
                        $"{mode} [{layout}] lost {input.InputId}: {Render(decision, layout)}");
            }
    }

    [Fact]
    public void An_authorization_names_the_session_and_the_time_of_the_reminder()
        => Assert.Equal(new ContinuationAuthorized { SessionId = Session, InputId = new InputId("C0"), AuthorizedAtMs = NowMs },
            Assert.Single(Decide("paused", "C").Events));

    private static RestartResumeDecision Decide(string mode, string layout)
    {
        var inputs = Inputs(layout);
        IReadOnlyList<InputId> Marked(char mark)
            => [.. inputs.Where((_, index) => layout.Split(' ')[index].EndsWith(mark)).Select(input => input.InputId)];
        var state = SessionState.Empty with
        {
            PendingInputs = inputs,
            LegacyCoordinationEvidence = [new LegacyCoordinationEvidence
            {
                Manifest = "old", Payload = [], InputIds = Marked('?'),
                Disposition = LegacyCoordinationDisposition.QuarantinedInvalidAdoption
            }]
        };
        return RestartResume.Decide(state, new ResumeAfterRestart(
            Session, mode.Contains("turn"), mode.Contains("approval"), mode.Contains("paused"), Marked('*'), Marked('+'), NowMs));
    }

    private static string Render(RestartResumeDecision decision, string layout)
    {
        var turn = decision.Outcome as RestartResumeOutcome.StartsTurn;
        var outcome = decision.Outcome switch
        {
            RestartResumeOutcome.StartsTurn => "",
            RestartResumeOutcome.WaitsForTurn => "wait",
            RestartResumeOutcome.NothingToResume => "nothing",
            RestartResumeOutcome.Refused => "refuse"
        };
        return string.Join(' ', new[]
        {
            outcome, List("start", turn?.Leading.Select(input => input.InputId)), List("behind", turn?.Behind.Select(input => input.InputId)),
            List("queue", decision.Queue.Select(input => input.InputId)), List("authorize", decision.Events.Select(evt => evt.InputId)),
            List("damaged", decision.Damaged.Select(input => input.InputId))
        }.Where(part => part.Length > 0));

        static string List(string name, IEnumerable<InputId>? ids)
            => ids?.Any() == true ? $"{name}({string.Join(' ', ids.Select(id => id.Value))})" : "";
    }

    private static bool Damaged(InputAdmitted input) => input.TurnContext.TurnId.Length == 0;

    private static ImmutableList<InputAdmitted> Inputs(string layout)
        => [.. layout.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select((token, index) => Input(token[0] == '!', token.Trim('!', '*', '+', '?'), index))];

    private static InputAdmitted Input(bool damaged, string kind, int index) => new()
    {
        SessionId = Session,
        InputId = new InputId($"{kind}{index}"),
        UserMessage = new SerializableChatMessage { Role = Netclaw.Actors.Protocol.ChatRole.User, Content = $"{kind}{index}" },
        ContinuesStoppedTurn = kind is "C" or "K",
        ChildNotice = kind == "N" ? new ChildNotice(new SubAgentRunId("run"), null) : null,
        TurnContext = new TurnContextRecord
        {
            SessionId = Session,
            TurnId = damaged ? "" : $"turn-{index}",
            Audience = TrustAudience.Personal,
            Boundary = TrustBoundary.Personal,
            ChannelType = "signalr",
            RequesterSenderId = new SenderId(kind switch { "F" or "C" => "reminder-system", "B" => "bob", _ => "alice" }),
            RequesterPrincipal = kind is "F" or "C" ? PrincipalClassification.VerifiedAutomation : PrincipalClassification.Operator
        },
        AdmittedAtMs = index
    };
}
