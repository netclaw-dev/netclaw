// -----------------------------------------------------------------------
// <copyright file="AdoptedContextRecoveryTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Actors.Channels;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Sessions;
using Xunit;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Tests.Sessions;

/// <summary>
/// Executable spec: a session that recovers from its journal alone keeps the adopted-context audit record.
/// <para>
/// An open approval blocks every snapshot, so the restart must read the record from the journal. The answer then ends
/// the turn, and the session writes its first snapshot. That snapshot shows the state that replay restored.
/// </para>
/// </summary>
public sealed class AdoptedContextRecoveryTests : ApprovalWaitTestBase
{
    private const string AuthorizedMessageId = "1700000000.000200";
    private const string Projection = "[adopted-context] U-observer: the build is red";

    public AdoptedContextRecoveryTests(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task Journal_replay_restores_the_adopted_context_record()
    {
        // Arrange: a turn adopts context, then waits for an approval. No snapshot covers the record.
        var sessionId = new SessionId("test-channel/adopted-context-recovery");
        await ParkApprovalAsync(sessionId, RequesterSource(Requester) with
        {
            MessageId = AuthorizedMessageId,
            HasThirdPartyAdoptedContext = true,
            AdoptedSpeakerIds = ["U-observer"],
            AdoptedContextProjection = Projection
        });
        Assert.Single(await ReadJournalAsync(sessionId), entry => entry.Payload is AdoptedContextRecorded);
        Assert.Null(await LatestSnapshotAsync(sessionId));

        // Act
        await StopSessionAsync(sessionId);
        var subscriber = await JoinNewSubscriberAsync(sessionId);
        Answer(sessionId, approve: true);
        await ExpectTurnsAsync(subscriber, 1);

        // Assert: only replay can give the record to the recovered session.
        await AssertNoInputStaysPendingAsync(sessionId);
        var snapshot = Assert.IsType<SessionSnapshot>((await LatestSnapshotAsync(sessionId))?.Snapshot);
        var record = Assert.Single(snapshot.AdoptedContextRecords);
        Assert.Equal(AuthorizedMessageId, record.AuthorizedMessageId);
        Assert.Equal(Projection, record.Projection);
        Assert.Equal(["U-observer"], record.AdoptedSpeakerIds);
    }

    // The compiler checks replay and serialization only for the closed family. An event that implements the marker
    // directly would leave the family and lose that check.
    [Fact]
    public void Every_session_event_belongs_to_the_closed_family()
        => Assert.All(
            typeof(ISessionEvent).Assembly.GetTypes()
                .Where(type => type.IsClass && typeof(ISessionEvent).IsAssignableFrom(type)),
            type => Assert.True(typeof(SessionEvent).IsAssignableFrom(type), $"{type} must derive from SessionEvent."));
}
