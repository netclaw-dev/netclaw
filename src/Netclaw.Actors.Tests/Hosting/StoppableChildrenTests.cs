// -----------------------------------------------------------------------
// <copyright file="StoppableChildrenTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Akka.Actor;
using Akka.Cluster.Sharding;
using Akka.Hosting;
using Akka.Hosting.TestKit;
using Netclaw.Actors.Hosting;
using Xunit;

namespace Netclaw.Actors.Tests.Hosting;

/// <summary>
/// Drives <see cref="StoppableChildren"/> through the actor that uses it for sessions. The child reports each message to
/// the test, and the test plays the decision of the child.
/// </summary>
public sealed class StoppableChildrenTests(ITestOutputHelper output) : TestKit(output: output)
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider) { }

    [Fact]
    public async Task Held_messages_go_to_a_new_child_in_order_with_their_senders()
    {
        var parent = StartParent();
        var first = await SendAsync(parent, "a", "one");
        await RequestStopAsync(parent, first);
        var sender = CreateTestProbe();

        parent.Tell(new Envelope("a", "two"), sender);
        parent.Tell(new Envelope("a", "three"), sender);
        await ExpectNothingForAsync(parent, "a");
        Sys.Stop(first);

        var second = await ExpectMsgAsync<Received>(cancellationToken: Cancellation);
        var third = await ExpectMsgAsync<Received>(cancellationToken: Cancellation);
        Assert.Equal(["two", "three"], [second.Text, third.Text]);
        Assert.All([second, third], received => Assert.Equal(sender.Ref, received.Sender));
        Assert.NotEqual(first, second.Child);
        Assert.Equal(second.Child, third.Child);
    }

    [Fact]
    public async Task Held_messages_go_to_the_same_child_after_it_withdraws()
    {
        var parent = StartParent();
        var child = await SendAsync(parent, "a", "one");
        await RequestStopAsync(parent, child);
        parent.Tell(new Envelope("a", "two"));
        await ExpectNothingForAsync(parent, "a");

        parent.Tell(StopWithdrawn.Instance, child);

        var received = await ExpectMsgAsync<Received>(cancellationToken: Cancellation);
        Assert.Equal(("two", child), (received.Text, received.Child));
        Assert.Equal(child, await SendAsync(parent, "a", "three"));
    }

    [Fact]
    public async Task A_stop_holds_no_message_of_another_child()
    {
        var parent = StartParent();
        await RequestStopAsync(parent, await SendAsync(parent, "a", "one"));

        await SendAsync(parent, "b", "one");
    }

    /// <summary>The parent creates no child when no message waits, so an idle entity stays stopped.</summary>
    [Fact]
    public async Task A_child_that_stops_with_no_held_message_is_not_created_again()
    {
        var parent = StartParent();
        var child = await SendAsync(parent, "a", "one");
        await RequestStopAsync(parent, child);
        Sys.Stop(child);

        await AwaitAssertAsync(async () => Assert.Empty((await parent.Ask<ActiveEntityIds>(
            GetActiveEntityIds.Instance, TimeSpan.FromSeconds(3), Cancellation)).EntityIds), cancellationToken: Cancellation);
        Assert.NotEqual(child, await SendAsync(parent, "a", "two"));
    }

    /// <summary>
    /// A restart drops the message that failed. When that message is the grant, the new instance of the child does not
    /// know of the hold, and nothing ends it. The parent therefore stops a child that fails during a hold.
    /// </summary>
    [Fact]
    public async Task A_child_that_fails_on_its_stop_grant_stops_and_a_new_child_gets_the_held_message()
    {
        var parent = StartParent(failsOnGrant: true);
        var first = await SendAsync(parent, "a", "one");

        parent.Tell(StopRequest.Instance, first);
        parent.Tell(new Envelope("a", "two"));

        var second = await ExpectMsgAsync<Received>(cancellationToken: Cancellation);
        Assert.Equal("two", second.Text);
        Assert.NotEqual(first, second.Child);
    }

    private IActorRef StartParent(bool failsOnGrant = false)
    {
        var report = TestActor;
        return Sys.ActorOf(GenericChildPerEntityParent.CreateProps(
            new EnvelopeExtractor(), _ => Props.Create(() => new ReportingChild(report, failsOnGrant))));
    }

    private async Task<IActorRef> SendAsync(IActorRef parent, string id, string text)
    {
        parent.Tell(new Envelope(id, text));
        var received = await ExpectMsgAsync<Received>(cancellationToken: Cancellation);
        Assert.Equal(text, received.Text);
        return received.Child;
    }

    // The parent sends the grant after it starts to hold messages.
    private async Task RequestStopAsync(IActorRef parent, IActorRef child)
    {
        parent.Tell(StopRequest.Instance, child);
        Assert.Equal(nameof(StopGranted), (await ExpectMsgAsync<Received>(cancellationToken: Cancellation)).Text);
    }

    // The parent handled each earlier message when it answers the query, and the child handled each forwarded one when it
    // answers the identity request.
    private async Task ExpectNothingForAsync(IActorRef parent, string id)
    {
        await parent.Ask<ActiveEntityIds>(GetActiveEntityIds.Instance, TimeSpan.FromSeconds(3), Cancellation);
        var identity = await Sys.ActorSelection(parent.Path / id).Ask<ActorIdentity>(
            new Identify(id), TimeSpan.FromSeconds(3), Cancellation);
        Assert.NotNull(identity.Subject);
        await ExpectNoMsgAsync(TimeSpan.Zero, Cancellation);
    }

    private sealed record Envelope(string Id, string Text);

    private sealed record Received(string Text, IActorRef Child, IActorRef Sender);

    private sealed class EnvelopeExtractor : HashCodeMessageExtractor
    {
        public EnvelopeExtractor() : base(1) { }

        public override string? EntityId(object message) => (message as Envelope)?.Id;
    }

    private sealed class ReportingChild : ReceiveActor
    {
        public ReportingChild(IActorRef report, bool failsOnGrant)
        {
            Receive<Envelope>(message => report.Tell(new Received(message.Text, Self, Sender)));
            Receive<StopGranted>(_ =>
            {
                if (failsOnGrant)
                    throw new InvalidOperationException("The child failed on its stop grant.");
                report.Tell(new Received(nameof(StopGranted), Self, Sender));
            });
        }
    }
}
