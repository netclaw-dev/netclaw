// -----------------------------------------------------------------------
// <copyright file="SetReminderToolTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Akka.Actor;
using Akka.Hosting;
using Akka.Hosting.TestKit;
using Akka.Persistence.Hosting;
using Akka.TestKit;
using Microsoft.Extensions.Time.Testing;
using Netclaw.Actors.Hosting;
using Netclaw.Actors.Channels;
using Netclaw.Actors.Reminders;
using Netclaw.Actors.Tests.Hosting;
using Netclaw.Channels.Discord;
using Netclaw.Configuration;
using Netclaw.Tools;
using Xunit;
using static Netclaw.Actors.Reminders.ReminderProtocol;

namespace Netclaw.Actors.Tests.Reminders;

public class SetReminderToolTests : TestKit
{
    private readonly FakeTimeProvider _timeProvider = new(
        new DateTimeOffset(2026, 3, 5, 12, 0, 0, TimeSpan.Zero));

    public SetReminderToolTests(ITestOutputHelper output) : base(output: output) { }

    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
    {
        builder
            .WithInMemoryJournal()
            .WithInMemorySnapshotStore()
            .WithNetclawSerialization()
            .WithSerializationVerification();
    }

    /// <summary>
    /// Runs the tool, asserts the save command that reaches the manager probe, and replies with a successful save.
    /// </summary>
    private async Task<string> ExecuteSavingAsync(
        SetReminderTool tool,
        TestProbe probe,
        Dictionary<string, object?> arguments,
        ToolExecutionContext context,
        DateTimeOffset nextFire,
        Action<SaveReminderCommand> assertCommand)
    {
        // The call returns its task at the ask to the manager, so the test needs no second thread.
        var execution = tool.ExecuteAsync(arguments, context, TestContext.Current.CancellationToken);

        var command = await probe.ExpectMsgAsync<SaveReminderCommand>(
            TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
        assertCommand(command);

        probe.Reply(new ReminderSavedResponse(
            command.Definition.Id,
            command.Definition.Title,
            Success: true,
            NextFire: nextFire));

        return await execution;
    }

    [Fact]
    public async Task Schedule_oneshot_relative_time_30m()
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());

        var expectedFire = _timeProvider.GetUtcNow().AddMinutes(30);
        await ExecuteSavingAsync(tool, probe, new Dictionary<string, object?>
        {
            ["Id"] = "test-reminder",
            ["Name"] = "test-reminder",
            ["Prompt"] = "Check the server",
            ["ScheduleType"] = "once",
            ["Schedule"] = "30m",
            ["DeliveryKind"] = "none"
        }, TestToolExecutionContext.CreateUnbound(), expectedFire, cmd =>
        {
            Assert.Equal("test-reminder", cmd.Definition.Id.Value);
            Assert.Equal("Check the server", cmd.Definition.Instructions);
            Assert.Equal(ReminderScheduleType.OneShot, cmd.Definition.Schedule.Type);
            Assert.Equal(ReminderWriteMode.Upsert, cmd.WriteMode);

            Assert.NotNull(cmd.Definition.Schedule.FireAt);
            Assert.Equal(expectedFire, cmd.Definition.Schedule.FireAt.Value, TimeSpan.FromSeconds(1));
        });
    }

    [Fact]
    public async Task Schedule_interval_2h()
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());

        await ExecuteSavingAsync(tool, probe, new Dictionary<string, object?>
        {
            ["Id"] = "interval-check",
            ["Name"] = "interval-check",
            ["Prompt"] = "Run diagnostics",
            ["ScheduleType"] = "interval",
            ["Schedule"] = "2h",
            ["DeliveryKind"] = "none"
        }, TestToolExecutionContext.CreateUnbound(), _timeProvider.GetUtcNow().AddHours(2), cmd =>
        {
            Assert.Equal("interval-check", cmd.Definition.Id.Value);
            Assert.Equal(ReminderScheduleType.Interval, cmd.Definition.Schedule.Type);
            Assert.Equal(TimeSpan.FromHours(2), cmd.Definition.Schedule.Interval);
            Assert.Equal(ReminderWriteMode.Upsert, cmd.WriteMode);
        });
    }

    [Fact]
    public async Task Schedule_cron_every_6_hours()
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());

        await ExecuteSavingAsync(tool, probe, new Dictionary<string, object?>
        {
            ["Id"] = "cron-check",
            ["Name"] = "cron-check",
            ["Prompt"] = "Periodic scan",
            ["ScheduleType"] = "cron",
            ["Schedule"] = "0 */6 * * *",
            ["DeliveryKind"] = "none"
        }, TestToolExecutionContext.CreateUnbound(), new DateTimeOffset(2026, 3, 5, 18, 0, 0, TimeSpan.Zero), cmd =>
        {
            Assert.Equal("cron-check", cmd.Definition.Id.Value);
            Assert.Equal(ReminderScheduleType.Cron, cmd.Definition.Schedule.Type);
            Assert.Equal("0 */6 * * *", cmd.Definition.Schedule.CronExpression);
            Assert.Equal(ReminderWriteMode.Upsert, cmd.WriteMode);
        });
    }

    [Fact]
    public async Task Schedule_cron_with_cron_tz_prefix_preserves_expression()
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());

        await ExecuteSavingAsync(tool, probe, new Dictionary<string, object?>
        {
            ["Id"] = "cron-tz-check",
            ["Name"] = "cron-tz-check",
            ["Prompt"] = "Daily local-time check",
            ["ScheduleType"] = "cron",
            ["Schedule"] = "CRON_TZ=Europe/Brussels 0 9 * * *",
            ["DeliveryKind"] = "none"
        }, TestToolExecutionContext.CreateUnbound(), new DateTimeOffset(2026, 8, 7, 7, 0, 0, TimeSpan.Zero), cmd =>
        {
            Assert.Equal(ReminderScheduleType.Cron, cmd.Definition.Schedule.Type);
            // The full prefixed expression is stored as-is so re-scheduling keeps the zone
            Assert.Equal("CRON_TZ=Europe/Brussels 0 9 * * *", cmd.Definition.Schedule.CronExpression);
        });
    }

    [Fact]
    public async Task Rejects_cron_with_unknown_cron_tz_zone()
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());

        var result = await tool.ExecuteAsync(new Dictionary<string, object?>
        {
            ["Id"] = "bad-tz",
            ["Name"] = "bad-tz",
            ["Prompt"] = "Test",
            ["ScheduleType"] = "cron",
            ["Schedule"] = "CRON_TZ=Not/AZone 0 9 * * *",
            ["DeliveryKind"] = "none"
        }, TestToolExecutionContext.CreateUnbound(), TestContext.Current.CancellationToken);

        Assert.Contains("Error:", result);
        Assert.Contains("Unknown time zone 'Not/AZone'.", result);
        Assert.DoesNotContain("Invalid cron expression", result);
        await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Rejects_invalid_cron_expression()
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());

        var result = await tool.ExecuteAsync(new Dictionary<string, object?>
        {
            ["Id"] = "bad-cron",
            ["Name"] = "bad-cron",
            ["Prompt"] = "Test",
            ["ScheduleType"] = "cron",
            ["Schedule"] = "not valid cron",
            ["DeliveryKind"] = "none"
        }, TestToolExecutionContext.CreateUnbound(), TestContext.Current.CancellationToken);

        Assert.Contains("Error:", result);
        Assert.Contains("Invalid cron expression", result);
        await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("bad-type", "weekly", "1h", "Unknown schedule type", TestDisplayName = "Rejects_unknown_schedule_type")]
    [InlineData("too-fast", "interval", "10s", "Minimum interval", TestDisplayName = "Rejects_interval_under_60_seconds")]
    public async Task Rejects_bad_schedule(string id, string scheduleType, string schedule, string expectedError)
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());

        var result = await tool.ExecuteAsync(new Dictionary<string, object?>
        {
            ["Id"] = id,
            ["Name"] = id,
            ["Prompt"] = "Test",
            ["ScheduleType"] = scheduleType,
            ["Schedule"] = schedule,
            ["DeliveryKind"] = "none"
        }, TestToolExecutionContext.CreateUnbound(), TestContext.Current.CancellationToken);

        Assert.Contains("Error:", result);
        Assert.Contains(expectedError, result);
    }

    [Fact]
    public async Task Mode_B_self_targeting_persists_session_and_origin_channel_type()
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());
        var context = TestToolExecutionContext.CreateBound("C0123ABC/1234567890.123456", null, new TestToolExecutionContextOptions
        {
            Audience = TrustAudience.Team,
            Boundary = TrustBoundary.TrustedInstance,
            ChannelType = "slack"
        });

        await ExecuteSavingAsync(tool, probe, new Dictionary<string, object?>
        {
            ["Id"] = "self-target",
            ["Name"] = "self-target",
            ["Prompt"] = "Check weather",
            ["ScheduleType"] = "once",
            ["Schedule"] = "5m",
            ["DeliveryKind"] = "current_session"
        }, context, _timeProvider.GetUtcNow().AddMinutes(5), cmd =>
        {
            Assert.Equal("self-target", cmd.Definition.Id.Value);
            // CurrentSession delivery: SessionId + OriginChannelType populated in Delivery struct.
            Assert.Equal(DeliveryKind.CurrentSession, cmd.Definition.Delivery.Kind);
            Assert.Equal("C0123ABC/1234567890.123456", cmd.Definition.Delivery.SessionId);
            Assert.Equal(ChannelType.Slack, cmd.Definition.Delivery.OriginChannelType);
            Assert.Null(cmd.Definition.Delivery.Address);
            Assert.Equal(TrustAudience.Team, cmd.Authorization?.SourceAudience);
            Assert.Equal(TrustBoundary.TrustedInstance, cmd.Definition.Boundary);
            Assert.Equal(ReminderWriteMode.Upsert, cmd.WriteMode);
        });
    }

    [Theory]
    [InlineData("discord", ChannelType.Discord, "129847561203948576/130111223344556677")]
    [InlineData("mattermost", ChannelType.Mattermost, "abcdefghijklmnopqrstuvwxyz/zyxwvutsrqponmlkjihgfedcba")]
    [InlineData("Mattermost", ChannelType.Mattermost, "abcdefghijklmnopqrstuvwxyz/zyxwvutsrqponmlkjihgfedcba")]
    public async Task Mode_B_remote_session_persists_session_and_origin_channel_type(
        string channelType, ChannelType expectedChannelType, string sessionId)
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());
        var context = TestToolExecutionContext.CreateBound(sessionId, null, new TestToolExecutionContextOptions
        {
            Audience = TrustAudience.Team,
            Boundary = TrustBoundary.TrustedInstance,
            ChannelType = channelType
        });

        var result = await ExecuteSavingAsync(tool, probe, new Dictionary<string, object?>
        {
            ["Id"] = "remote-self-target",
            ["Name"] = "remote-self-target",
            ["Prompt"] = "Check weather",
            ["ScheduleType"] = "once",
            ["Schedule"] = "5m",
            ["DeliveryKind"] = "current_session"
        }, context, _timeProvider.GetUtcNow().AddMinutes(5), cmd =>
        {
            Assert.Equal(DeliveryKind.CurrentSession, cmd.Definition.Delivery.Kind);
            Assert.Equal(sessionId, cmd.Definition.Delivery.SessionId);
            Assert.Equal(expectedChannelType, cmd.Definition.Delivery.OriginChannelType);
            Assert.Null(cmd.Definition.Delivery.Transport);
            Assert.Null(cmd.Definition.Delivery.Address);
            Assert.Equal(TrustAudience.Team, cmd.Authorization?.SourceAudience);
            Assert.Equal(TrustBoundary.TrustedInstance, cmd.Definition.Boundary);
        });

        Assert.DoesNotContain("Error:", result);
    }

    [Fact]
    public async Task Mode_B_rejected_for_unsupported_origin_channel_type()
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());
        var context = TestToolExecutionContext.CreateBound("webhook/delivery-1", null, new TestToolExecutionContextOptions
        {
            Audience = TrustAudience.Personal,
            ChannelType = "webhook"
        });

        var result = await tool.ExecuteAsync(new Dictionary<string, object?>
        {
            ["Id"] = "mode-b-bad-channel",
            ["Name"] = "mode-b-bad-channel",
            ["Prompt"] = "Check weather",
            ["ScheduleType"] = "once",
            ["Schedule"] = "5m",
            ["DeliveryKind"] = "current_session"
        }, context, TestContext.Current.CancellationToken);

        Assert.Contains("Error:", result);
        Assert.Contains("current_session delivery requires a channel with a gateway", result);
        await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Mode_B_rejected_when_channel_type_missing_from_context()
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());
        // Session id present but ChannelType is null — pre-v0.16 context
        // shape or an unusual caller. Fail loud, do not silently persist a
        // headless reminder that would drop on the floor at fire time.
        var context = TestToolExecutionContext.CreateBound("C0123ABC/1234567890.123456", null, TrustAudience.Personal);

        var result = await tool.ExecuteAsync(new Dictionary<string, object?>
        {
            ["Id"] = "mode-b-no-channel",
            ["Name"] = "mode-b-no-channel",
            ["Prompt"] = "check",
            ["ScheduleType"] = "once",
            ["Schedule"] = "5m",
            ["DeliveryKind"] = "current_session"
        }, context, TestContext.Current.CancellationToken);

        Assert.Contains("Error:", result);
        Assert.Contains("current_session delivery requires a channel with a gateway", result);
        await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Headless_reminder_with_no_session_and_no_target_persists_with_both_null()
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig(), targetResolvers: null);

        await ExecuteSavingAsync(tool, probe, new Dictionary<string, object?>
        {
            ["Id"] = "headless-task",
            ["Name"] = "headless-task",
            ["Prompt"] = "Run the scan",
            ["ScheduleType"] = "once",
            ["Schedule"] = "10m",
            ["DeliveryKind"] = "none"
        }, TestToolExecutionContext.CreateUnbound(), _timeProvider.GetUtcNow().AddMinutes(10), cmd =>
        {
            Assert.Null(cmd.Definition.Delivery.SessionId);
            Assert.Null(cmd.Definition.Delivery.OriginChannelType);
            Assert.Null(cmd.Definition.Delivery.Address);
            // Boundary is now required non-nullable (#994): when no source context is present,
            // the tool fills it with the fail-closed PublicBoundary default.
            Assert.Equal(TrustBoundary.Public, cmd.Definition.Boundary);
        });
    }

    [Fact]
    public async Task Normalizes_id_to_kebab_case()
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());

        await ExecuteSavingAsync(tool, probe, new Dictionary<string, object?>
        {
            ["Id"] = "RAM Price Tracking",
            ["Name"] = "RAM Price Tracking",
            ["Prompt"] = "Check prices",
            ["ScheduleType"] = "interval",
            ["Schedule"] = "24h",
            ["DeliveryKind"] = "none"
        }, TestToolExecutionContext.CreateUnbound(), _timeProvider.GetUtcNow().AddHours(24), cmd =>
        {
            Assert.Equal("ram-price-tracking", cmd.Definition.Id.Value);
            Assert.Equal("RAM Price Tracking", cmd.Definition.Title);
            Assert.Equal(ReminderWriteMode.Upsert, cmd.WriteMode);
        });
    }

    [Fact]
    public async Task Sets_audience_when_provided()
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());
        var context = TestToolExecutionContext.CreateBound("slack/thread-1", null, new TestToolExecutionContextOptions
        {
            Audience = TrustAudience.Personal,
            ChannelType = "slack"
        });

        await ExecuteSavingAsync(tool, probe, new Dictionary<string, object?>
        {
            ["Id"] = "audience-test",
            ["Name"] = "audience-test",
            ["Prompt"] = "Search the web",
            ["ScheduleType"] = "once",
            ["Schedule"] = "30m",
            ["Audience"] = "personal",
            ["DeliveryKind"] = "current_session"
        }, context, _timeProvider.GetUtcNow().AddMinutes(30), cmd =>
        {
            Assert.Equal(TrustAudience.Personal, cmd.Definition.Audience);
            Assert.Equal(TrustAudience.Personal, cmd.Authorization?.SourceAudience);
        });
    }

    [Fact]
    public async Task Downscoped_audience_rewrites_boundary_to_requested_audience_scope()
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());
        var context = TestToolExecutionContext.CreateBound("signalr/thread-1", null, new TestToolExecutionContextOptions
        {
            Audience = TrustAudience.Personal,
            Boundary = TrustBoundary.TrustedInstance,
            ChannelType = "signalr"
        });

        await ExecuteSavingAsync(tool, probe, new Dictionary<string, object?>
        {
            ["Id"] = "downscope-boundary",
            ["Name"] = "downscope-boundary",
            ["Prompt"] = "check status",
            ["ScheduleType"] = "once",
            ["Schedule"] = "30m",
            ["Audience"] = "public",
            ["DeliveryKind"] = "none"
        }, context, _timeProvider.GetUtcNow().AddMinutes(30), cmd =>
        {
            Assert.Equal(TrustAudience.Public, cmd.Definition.Audience);
            Assert.Equal(TrustBoundary.Public, cmd.Definition.Boundary);
        });
    }

    [Fact]
    public async Task Rejects_invalid_audience()
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());

        var result = await tool.ExecuteAsync(new Dictionary<string, object?>
        {
            ["Id"] = "bad-audience",
            ["Name"] = "bad-audience",
            ["Prompt"] = "Test",
            ["ScheduleType"] = "once",
            ["Schedule"] = "30m",
            ["Audience"] = "superadmin",
            ["DeliveryKind"] = "none"
        }, TestToolExecutionContext.CreateUnbound(), TestContext.Current.CancellationToken);

        Assert.Contains("Error:", result);
        Assert.Contains("Invalid audience", result);
        await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Omitted_audience_inherits_source_audience()
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());
        var context = TestToolExecutionContext.CreateBound("slack/thread-1", null, new TestToolExecutionContextOptions
        {
            Audience = TrustAudience.Team,
            ChannelType = "slack"
        });

        await ExecuteSavingAsync(tool, probe, new Dictionary<string, object?>
        {
            ["Id"] = "no-audience",
            ["Name"] = "no-audience",
            ["Prompt"] = "Check something",
            ["ScheduleType"] = "once",
            ["Schedule"] = "1h",
            ["DeliveryKind"] = "current_session"
        }, context, _timeProvider.GetUtcNow().AddHours(1), cmd =>
        {
            // Audience is now required non-nullable (#994): when not specified in tool args,
            // the tool fills it from the source context audience before sending the command.
            Assert.Equal(TrustAudience.Team, cmd.Definition.Audience);
            Assert.Equal(TrustAudience.Team, cmd.Authorization?.SourceAudience);
        });
    }

    // Rejects_invalid_source_audience_context was deleted: source audience is now a parsed
    // TrustAudience? on ToolExecutionContext — wire-string parse failure is rejected upstream,
    // so there is no "invalid source audience" path reachable inside SetReminderTool.

    [Theory]
    [InlineData("manager-validation-failure", "slack/thread-1", "slack", TrustAudience.Team, "personal",
        "Requested audience 'personal' exceeds creator authority 'team' (team).",
        TestDisplayName = "Manager_validation_failure_returns_error_prefix")]
    [InlineData("discord-manager-validation-failure", "129847561203948576/130111223344556677", "discord", TrustAudience.Public, "team",
        "Requested audience 'team' exceeds creator authority '129847561203948576/130111223344556677' (public).",
        TestDisplayName = "Manager_validation_failure_returns_error_prefix_for_discord_source")]
    public async Task Manager_validation_failure_is_returned_as_an_error(
        string id, string sessionId, string channelType, TrustAudience sourceAudience, string requestedAudience, string managerError)
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());
        var context = TestToolExecutionContext.CreateBound(sessionId, null, new TestToolExecutionContextOptions
        {
            Audience = sourceAudience,
            ChannelType = channelType
        });

        var execution = Task.Run(async () =>
        {
            var result = await tool.ExecuteAsync(new Dictionary<string, object?>
            {
                ["Id"] = id,
                ["Name"] = id,
                ["Prompt"] = "Check something",
                ["ScheduleType"] = "once",
                ["Schedule"] = "1h",
                ["Audience"] = requestedAudience,
                ["DeliveryKind"] = "current_session"
            }, context);
            return result;
        });

        var cmd = await probe.ExpectMsgAsync<SaveReminderCommand>(TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(sourceAudience, cmd.Authorization?.SourceAudience);

        probe.Reply(new ReminderSavedResponse(
            cmd.Definition.Id,
            cmd.Definition.Title,
            Success: false,
            NextFire: null,
            Error: ReminderSaveError.Validation,
            ErrorMessage: managerError));

        var result = await execution;
        Assert.StartsWith("Error:", result);
        Assert.Contains("exceeds creator authority", result);
    }

    [Theory]
    [InlineData("channel-name-resolve", "Post status", "30m", 30, "#general", "C0123ABC", ReminderTargetKind.Channel, "destination",
        TestDisplayName = "Resolves_hash_channel_name_to_canonical_id")]
    [InlineData("user-target", "Send results", "15m", 15, "@aaron", "U0456XYZ", ReminderTargetKind.User, "direct_message",
        TestDisplayName = "Resolves_user_target_to_direct_message_delivery_target")]
    public async Task Resolves_slack_target_to_delivery_target(
        string id, string prompt, string schedule, int fireInMinutes,
        string address, string resolvedId, ReminderTargetKind resolvedKind, string destinationKind)
    {
        var probe = CreateTestProbe();
        var resolver = new TestResolver
        {
            ResultFor = (input) => input == address
                ? new ReminderTargetResolution(true, resolvedId, resolvedKind, null)
                : new ReminderTargetResolution(false, null, ReminderTargetKind.Unknown, $"unexpected target {input}")
        };
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig(), [resolver]);

        await ExecuteSavingAsync(tool, probe, new Dictionary<string, object?>
        {
            ["Id"] = id,
            ["Name"] = id,
            ["Prompt"] = prompt,
            ["ScheduleType"] = "once",
            ["Schedule"] = schedule,
            ["DeliveryKind"] = "channel",
            ["DeliveryTransport"] = "slack",
            ["DeliveryAddress"] = address
        }, TestToolExecutionContext.CreateUnbound(), _timeProvider.GetUtcNow().AddMinutes(fireInMinutes), cmd =>
        {
            Assert.Equal(DeliveryKind.Channel, cmd.Definition.Delivery.Kind);
            Assert.Equal(resolvedId, cmd.Definition.Delivery.Address);
            Assert.NotNull(cmd.Definition.Delivery.Target);
            Assert.Equal("slack", cmd.Definition.Delivery.Target.ChannelKey);
            Assert.Equal(destinationKind, cmd.Definition.Delivery.Target.DestinationKind);
            Assert.Equal(resolvedId, cmd.Definition.Delivery.Target.DestinationId);
            Assert.Equal(1, resolver.CallCount);
        });
    }

    [Fact]
    public async Task Rejects_channel_delivery_with_blank_address_with_the_tool_error()
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig(), []);

        var result = await tool.ExecuteAsync(new Dictionary<string, object?>
        {
            ["Id"] = "blank-address",
            ["Name"] = "blank-address",
            ["Prompt"] = "Post status",
            ["ScheduleType"] = "once",
            ["Schedule"] = "30m",
            ["DeliveryKind"] = "channel",
            ["DeliveryTransport"] = "slack",
            ["DeliveryAddress"] = ""
        }, TestToolExecutionContext.CreateUnbound(), TestContext.Current.CancellationToken);

        Assert.StartsWith("Error: delivery_address is required for channel delivery", result);
        await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Rejects_invalid_report_to_channel_when_resolver_fails()
    {
        var probe = CreateTestProbe();
        var resolver = new TestResolver
        {
            ResultFor = (_) => new ReminderTargetResolution(
                false,
                null,
                ReminderTargetKind.Unknown,
                "Could not resolve Slack target '#nope'. Use #channel, @user, or a Slack ID (C..., G..., U...).")
        };
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig(), [resolver]);

        var result = await tool.ExecuteAsync(new Dictionary<string, object?>
        {
            ["Id"] = "bad-channel",
            ["Name"] = "bad-channel",
            ["Prompt"] = "Post status",
            ["ScheduleType"] = "once",
            ["Schedule"] = "30m",
            ["DeliveryKind"] = "channel",
            ["DeliveryTransport"] = "slack",
            ["DeliveryAddress"] = "#nope"
        }, TestToolExecutionContext.CreateUnbound(), TestContext.Current.CancellationToken);

        Assert.StartsWith("Error: Could not resolve delivery_address '#nope'", result);
        Assert.Contains("Could not resolve Slack target", result);
        Assert.Equal(1, resolver.CallCount);
        await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Rejects_report_to_channel_when_no_resolver_registered()
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig(), targetResolvers: null);

        var result = await tool.ExecuteAsync(new Dictionary<string, object?>
        {
            ["Id"] = "no-resolver",
            ["Name"] = "no-resolver",
            ["Prompt"] = "Post status",
            ["ScheduleType"] = "once",
            ["Schedule"] = "30m",
            ["DeliveryKind"] = "channel",
            ["DeliveryTransport"] = "slack",
            ["DeliveryAddress"] = "C0123ABC"
        }, TestToolExecutionContext.CreateUnbound(), TestContext.Current.CancellationToken);

        Assert.StartsWith("Error: Unknown transport 'slack'", result);
        await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Rejects_channel_delivery_for_signalr_transport_with_actionable_error()
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig(), targetResolvers: null);

        var result = await tool.ExecuteAsync(new Dictionary<string, object?>
        {
            ["Id"] = "signalr-channel-delivery",
            ["Name"] = "signalr-channel-delivery",
            ["Prompt"] = "Post status",
            ["ScheduleType"] = "once",
            ["Schedule"] = "30m",
            ["DeliveryKind"] = "channel",
            ["DeliveryTransport"] = "signalr",
            ["DeliveryAddress"] = "signalr/ops"
        }, TestToolExecutionContext.CreateUnbound(), TestContext.Current.CancellationToken);

        Assert.Equal("Error: Transport 'signalr' does not support channel delivery. Use current_session instead.", result);
        await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Mode_B_session_reentry_skips_resolver()
    {
        var probe = CreateTestProbe();
        var resolver = new TestResolver
        {
            ResultFor = (_) => throw new InvalidOperationException("resolver must not be invoked for Mode B session re-entry")
        };
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig(), [resolver]);
        var context = TestToolExecutionContext.CreateBound("C0123ABC/1234567890.123456", null, new TestToolExecutionContextOptions
        {
            Audience = TrustAudience.Team,
            ChannelType = "slack"
        });

        await ExecuteSavingAsync(tool, probe, new Dictionary<string, object?>
        {
            ["Id"] = "mode-b-resolver-skip",
            ["Name"] = "mode-b-resolver-skip",
            ["Prompt"] = "Check something",
            ["ScheduleType"] = "once",
            ["Schedule"] = "5m",
            ["DeliveryKind"] = "current_session"
        }, context, _timeProvider.GetUtcNow().AddMinutes(5), cmd =>
        {
            Assert.Equal(DeliveryKind.CurrentSession, cmd.Definition.Delivery.Kind);
            Assert.Equal("C0123ABC/1234567890.123456", cmd.Definition.Delivery.SessionId);
            Assert.Equal(ChannelType.Slack, cmd.Definition.Delivery.OriginChannelType);
            Assert.Null(cmd.Definition.Delivery.Address);
            Assert.Equal(0, resolver.CallCount);
        });
    }

    [Fact]
    public async Task Resolves_discord_user_target_to_direct_message_delivery_target()
    {
        var probe = CreateTestProbe();
        var resolver = new TestResolver
        {
            Transport = "discord",
            ResultFor = (input) => input == "<@129847561203948576>"
                ? new ReminderTargetResolution(true, "129847561203948576", ReminderTargetKind.User, null)
                : new ReminderTargetResolution(false, null, ReminderTargetKind.Unknown, $"unexpected target {input}")
        };
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig(), [resolver]);

        var result = await ExecuteSavingAsync(tool, probe, new Dictionary<string, object?>
        {
            ["Id"] = "discord-user-target",
            ["Name"] = "discord-user-target",
            ["Prompt"] = "Send results",
            ["ScheduleType"] = "once",
            ["Schedule"] = "15m",
            ["DeliveryKind"] = "channel",
            ["DeliveryTransport"] = "discord",
            ["DeliveryAddress"] = "<@129847561203948576>"
        }, TestToolExecutionContext.CreateUnbound(), _timeProvider.GetUtcNow().AddMinutes(15), cmd =>
        {
            Assert.Equal(DeliveryKind.Channel, cmd.Definition.Delivery.Kind);
            Assert.Equal("discord", cmd.Definition.Delivery.Transport);
            Assert.Equal("129847561203948576", cmd.Definition.Delivery.Address);
            Assert.NotNull(cmd.Definition.Delivery.Target);
            Assert.Equal("discord", cmd.Definition.Delivery.Target!.ChannelKey);
            Assert.Equal("direct_message", cmd.Definition.Delivery.Target.DestinationKind);
            Assert.Equal("129847561203948576", cmd.Definition.Delivery.Target.DestinationId);
            Assert.Equal("129847561203948576", cmd.Definition.Delivery.Target.DestinationDisplayName);
            Assert.Equal(1, resolver.CallCount);
        });
        Assert.StartsWith("Reminder 'discord-user-target' scheduled.", result);
    }

    [Theory]
    [InlineData("discord-dm-disabled", false, new string[0], "direct messages are disabled",
        TestDisplayName = "Rejects_discord_direct_message_reminder_when_direct_messages_are_disabled")]
    [InlineData("discord-dm-disallowed", true, new[] { "130111223344556677" }, "allowed users",
        TestDisplayName = "Rejects_discord_direct_message_reminder_when_user_is_not_allowlisted")]
    public async Task Rejects_discord_direct_message_reminder_that_policy_denies(
        string id, bool allowDirectMessages, string[] allowedUserIds, string expectedError)
    {
        var probe = CreateTestProbe();
        var resolver = new DiscordReminderTargetResolver(new DiscordChannelOptions
        {
            AllowDirectMessages = allowDirectMessages,
            AllowedUserIds = allowedUserIds
        });
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig(), [resolver]);

        var result = await tool.ExecuteAsync(new Dictionary<string, object?>
        {
            ["Id"] = id,
            ["Name"] = id,
            ["Prompt"] = "Send results",
            ["ScheduleType"] = "once",
            ["Schedule"] = "15m",
            ["DeliveryKind"] = "channel",
            ["DeliveryTransport"] = "discord",
            ["DeliveryAddress"] = "dm:129847561203948576"
        }, TestToolExecutionContext.CreateUnbound(), TestContext.Current.CancellationToken);

        Assert.StartsWith("Error: Could not resolve delivery_address", result);
        Assert.Contains(expectedError, result, StringComparison.OrdinalIgnoreCase);
        await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Rejects_resolver_success_with_empty_resolved_id()
    {
        var probe = CreateTestProbe();
        var resolver = new TestResolver
        {
            ResultFor = (_) => new ReminderTargetResolution(true, null, ReminderTargetKind.Channel, null)
        };
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig(), [resolver]);

        var result = await tool.ExecuteAsync(new Dictionary<string, object?>
        {
            ["Id"] = "empty-target-id",
            ["Name"] = "empty-target-id",
            ["Prompt"] = "Send status",
            ["ScheduleType"] = "once",
            ["Schedule"] = "30m",
            ["DeliveryKind"] = "channel",
            ["DeliveryTransport"] = "slack",
            ["DeliveryAddress"] = "#general"
        }, TestToolExecutionContext.CreateUnbound(), TestContext.Current.CancellationToken);

        Assert.Contains("resolver returned an empty canonical target ID", result);
        Assert.Equal(1, resolver.CallCount);
        await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
    }

    private sealed class TestResolver : IReminderTargetResolver
    {
        public required Func<string, ReminderTargetResolution> ResultFor { get; init; }
        public string Transport { get; init; } = "slack";
        public int CallCount { get; private set; }

        public Task<ReminderTargetResolution> ResolveAsync(string target, CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(ResultFor(target));
        }
    }

    [Fact]
    public async Task ExpiresIn_sets_expiration_on_interval_reminder()
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());

        var result = await ExecuteSavingAsync(tool, probe, new Dictionary<string, object?>
        {
            ["Id"] = "expiring-check",
            ["Name"] = "expiring-check",
            ["Prompt"] = "Check status",
            ["ScheduleType"] = "interval",
            ["Schedule"] = "30m",
            ["DeliveryKind"] = "none",
            ["ExpiresIn"] = "24h"
        }, TestToolExecutionContext.CreateUnbound(), _timeProvider.GetUtcNow().AddMinutes(30), cmd =>
        {
            Assert.NotNull(cmd.Definition.ExpiresAt);
            var expectedExpires = _timeProvider.GetUtcNow().AddHours(24);
            Assert.Equal(expectedExpires, cmd.Definition.ExpiresAt.Value, TimeSpan.FromSeconds(1));
        });
        Assert.Contains("Expires:", result);
    }

    [Theory]
    [InlineData("oneshot-no-expire", "Check once", "once", "30m", "24h", "not applicable to one-shot",
        TestDisplayName = "ExpiresIn_rejects_on_oneshot_reminder")]
    [InlineData("bad-expires", "Check status", "interval", "1h", "next tuesday", "Cannot parse expires_in",
        TestDisplayName = "ExpiresIn_rejects_unparseable_duration")]
    public async Task ExpiresIn_rejects_bad_input(
        string id, string prompt, string scheduleType, string schedule, string expiresIn, string expectedError)
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());

        var result = await tool.ExecuteAsync(new Dictionary<string, object?>
        {
            ["Id"] = id,
            ["Name"] = id,
            ["Prompt"] = prompt,
            ["ScheduleType"] = scheduleType,
            ["Schedule"] = schedule,
            ["DeliveryKind"] = "none",
            ["ExpiresIn"] = expiresIn
        }, TestToolExecutionContext.CreateUnbound(), TestContext.Current.CancellationToken);

        Assert.Contains(expectedError, result);
        await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("once", "30m", true)]
    [InlineData("interval", "2h", false)]
    public async Task Reply_tells_a_oneshot_that_it_deletes_itself_and_a_recurring_reminder_nothing_of_the_sort(
        string scheduleType, string schedule, bool oneShot)
    {
        var probe = CreateTestProbe();
        var tool = new SetReminderTool(probe, _timeProvider, new SchedulingConfig());

        var execution = tool.ExecuteAsync(new Dictionary<string, object?>
        {
            ["Id"] = "reply-text",
            ["Name"] = "reply-text",
            ["Prompt"] = "Check the server",
            ["ScheduleType"] = scheduleType,
            ["Schedule"] = schedule,
            ["DeliveryKind"] = "none"
        }, TestToolExecutionContext.CreateUnbound(), TestContext.Current.CancellationToken);
        var cmd = await probe.ExpectMsgAsync<SaveReminderCommand>(
            TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
        probe.Reply(new ReminderSavedResponse(
            cmd.Definition.Id, cmd.Definition.Title, Success: true, NextFire: _timeProvider.GetUtcNow().AddMinutes(30)));
        var result = await execution;

        const string Promise = "The reminder deletes itself after it runs or after you cancel it.";
        Assert.Equal(oneShot, result.Contains(Promise, StringComparison.Ordinal));
    }

}
