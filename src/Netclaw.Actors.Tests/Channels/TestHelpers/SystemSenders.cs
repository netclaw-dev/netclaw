// -----------------------------------------------------------------------
// <copyright file="SystemSenders.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Reflection;
using Netclaw.Actors.Jobs;
using Netclaw.Actors.Sessions;
using Netclaw.Channels;
using Netclaw.Channels.Discord;
using Netclaw.Channels.Mattermost;
using Netclaw.Channels.Slack;
using Netclaw.Configuration;
using Netclaw.Daemon.Configuration;
using Xunit;

namespace Netclaw.Actors.Tests.Channels.TestHelpers;

/// <summary>The sender IDs that Netclaw gives to its own turns. A prompt of such a turn has that sender as requester.</summary>
internal static class SystemSenders
{
    private const string ConstantName = "SystemSenderId";

    // One type from each production assembly that can start a turn or post a prompt.
    private static readonly Type[] AssemblyAnchors =
    [
        typeof(BackgroundJobManagerActor), typeof(MattermostActionEndpointExtensions), typeof(IChannel),
        typeof(SlackChannel), typeof(DiscordChannel), typeof(MattermostChannel)
    ];

    /// <summary>
    /// The constants with the name <c>SystemSenderId</c>. This name is the only convention for a system sender in
    /// production code. A new constant with this name joins the tests without a change here.
    /// </summary>
    private static IEnumerable<string> Discovered { get; } =
        [.. AssemblyAnchors
            .SelectMany(static anchor => anchor.Assembly.GetTypes())
            .Select(static type => type.GetField(
                ConstantName,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(static field => field is { IsLiteral: true } && field.FieldType == typeof(string))
            .Select(static field => (string)field!.GetRawConstantValue()!)];

    /// <summary>
    /// The system senders that do not follow the convention. LIMIT: reflection cannot find a sender that production
    /// code writes as a literal, so a new sender of that kind does not join the tests. Add it here by hand.
    /// </summary>
    private static readonly string[] Listed =
    [
        // ReminderExecutionActor writes this literal two times.
        "reminder-system",
        // WebhookExecutionActor writes "webhook:{route name}". The route file is "{route name}.json", and a file name
        // has at most 255 characters, so 250 characters is the longest route name.
        $"webhook:{WebhookRouteName.Create(new string('r', 250)).Value}",
        ChildConsentNotice.Kind
    ];

    public static IReadOnlyList<string> All { get; } = [.. Discovered.Concat(Listed).Distinct(StringComparer.Ordinal)];

    public static TheoryData<string> Rows => [.. All];
}
