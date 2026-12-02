// -----------------------------------------------------------------------
// <copyright file="RemoteChatChannelOptionsBinderTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text;
using Microsoft.Extensions.Configuration;
using Netclaw.Channels;
using Netclaw.Channels.Discord;
using Netclaw.Channels.Mattermost;
using Netclaw.Channels.Slack;
using Xunit;

namespace Netclaw.Daemon.Tests.Configuration.Migrations;

/// <summary>
/// The binder is the one point that reads both channel shapes. These tests
/// assert the effective values that runtime code (ACL policies, resolvers,
/// routing) reads.
/// </summary>
public sealed class RemoteChatChannelOptionsBinderTests
{
    private const string Version1Slack = """
        {
          "Slack": {
            "Enabled": true,
            "DefaultChannelId": "C9",
            "AllowedChannelIds": ["C1", "C2"],
            "AllowDirectMessages": true,
            "AllowedUserIds": ["U1"],
            "ChannelAudiences": { "C1": "personal", "C9": "public", "dm": "personal", "D7": "team" },
            "MentionRequiredInThreadByChannel": { "C2": true }
          }
        }
        """;

    private const string Version2Slack = """
        {
          "Slack": {
            "Enabled": true,
            "AllowDirectMessages": true,
            "AllowedUserIds": ["U1"],
            "Channels": {
              "C1": { "Audience": "personal" },
              "C2": { "Audience": "team", "MentionRequiredInThread": true },
              "C9": { "Audience": "public" }
            },
            "DirectMessages": {
              "Audience": "personal",
              "Conversations": { "D7": { "Audience": "team" } }
            }
          }
        }
        """;

    [Fact]
    public void Version_1_section_binds_exactly_as_the_plain_binder()
    {
        var configuration = Json(Version1Slack);

        var bound = RemoteChatChannelOptionsBinder.Bind<SlackChannelOptions>(configuration.GetSection("Slack"));
        var plain = configuration.GetSection("Slack").Get<SlackChannelOptions>()!;

        Assert.Equal(plain.DefaultChannelId, bound.DefaultChannelId);
        Assert.Equal(plain.AllowedChannelIds, bound.AllowedChannelIds);
        Assert.Equal(plain.AllowedUserIds, bound.AllowedUserIds);
        Assert.Equal(plain.ChannelAudiences.OrderBy(kv => kv.Key, StringComparer.Ordinal), bound.ChannelAudiences.OrderBy(kv => kv.Key, StringComparer.Ordinal));
        Assert.Equal(plain.MentionRequiredInThreadByChannel, bound.MentionRequiredInThreadByChannel);
        Assert.Empty(bound.Channels);
        Assert.Empty(bound.DirectMessages.Conversations);
    }

    [Fact]
    public void Version_2_section_gives_the_effective_values_of_its_version_1_equivalent()
    {
        var v1 = RemoteChatChannelOptionsBinder.Bind<SlackChannelOptions>(Json(Version1Slack).GetSection("Slack"));
        var v2 = RemoteChatChannelOptionsBinder.Bind<SlackChannelOptions>(Json(Version2Slack).GetSection("Slack"));

        // Version 2 has no DefaultChannelId: the default channel is an
        // ordinary admitted channel with an explicit audience.
        Assert.Null(v2.DefaultChannelId);
        Assert.Equal(
            v1.AllowedChannelIds.Append(v1.DefaultChannelId!).Order(StringComparer.Ordinal),
            v2.AllowedChannelIds.Order(StringComparer.Ordinal));
        Assert.Equal(
            new Dictionary<string, string> { ["C1"] = "personal", ["C2"] = "team", ["C9"] = "public", ["dm"] = "personal", ["D7"] = "team" }
                .OrderBy(kv => kv.Key, StringComparer.Ordinal),
            v2.ChannelAudiences.OrderBy(kv => kv.Key, StringComparer.Ordinal));
        Assert.True(v2.MentionRequiredInThreadFor("C2"));
        Assert.False(v2.MentionRequiredInThreadFor("C1"));
        Assert.Equal(v1.AllowedUserIds, v2.AllowedUserIds);
        Assert.Equal(v1.AllowDirectMessages, v2.AllowDirectMessages);

        // A conversation override never admits the conversation as a channel.
        Assert.DoesNotContain("D7", v2.AllowedChannelIds);
        Assert.False(SlackAclPolicy.IsAllowedChannel(new SlackChannelId("D7"), v2, null));
    }

    [Theory]
    [InlineData("\"AllowedChannelIds\": [\"C1\"], \"Channels\": { \"C2\": { \"Audience\": \"team\" } }", "AllowedChannelIds", "Channels")]
    [InlineData("\"DefaultChannelId\": \"C1\", \"DirectMessages\": { \"Audience\": \"team\" }", "DefaultChannelId", "DirectMessages")]
    [InlineData("\"ChannelAudiences\": { \"dm\": \"team\" }, \"Channels\": { \"C2\": { \"Audience\": \"team\" } }", "ChannelAudiences", "Channels")]
    [InlineData("\"MentionRequiredInThreadByChannel\": { \"C2\": true }, \"Channels\": { \"C2\": { \"Audience\": \"team\" } }", "MentionRequiredInThreadByChannel", "Channels")]
    public void Mixed_shapes_in_one_section_fail_and_name_the_keys(string body, string v1Key, string v2Key)
    {
        var configuration = Json($$"""{ "Discord": { "Enabled": true, {{body}} } }""");

        var ex = Assert.Throws<RemoteChatChannelConfigurationException>(
            () => RemoteChatChannelOptionsBinder.Bind<DiscordChannelOptions>(configuration.GetSection("Discord")));

        Assert.Contains(v1Key, ex.Message, StringComparison.Ordinal);
        Assert.Contains(v2Key, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Mixed_shapes_across_layers_fail()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonStream(Stream(Version2Slack))
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Slack:ChannelAudiences:dm"] = "team" })
            .Build();

        Assert.Throws<RemoteChatChannelConfigurationException>(
            () => RemoteChatChannelOptionsBinder.Bind<SlackChannelOptions>(configuration.GetSection("Slack")));
    }

    [Fact]
    public void Environment_layer_version_1_keys_still_bind_over_a_version_1_file()
    {
        const string prefix = "NETCLAW_BINDER_TEST_";
        Environment.SetEnvironmentVariable(prefix + "Mattermost__AllowedChannelIds__1", "env-channel");
        Environment.SetEnvironmentVariable(prefix + "Mattermost__ChannelAudiences__env-channel", "personal");
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddJsonStream(Stream("""
                    { "Mattermost": { "Enabled": true, "AllowedChannelIds": ["file-channel"], "ChannelAudiences": { "dm": "team" } } }
                    """))
                .AddEnvironmentVariables(prefix)
                .Build();

            var options = RemoteChatChannelOptionsBinder.Bind<MattermostChannelOptions>(configuration.GetSection("Mattermost"));

            Assert.Equal(["file-channel", "env-channel"], options.AllowedChannelIds);
            Assert.Equal("personal", options.ChannelAudiences["env-channel"]);
            Assert.Equal("team", options.ChannelAudiences["dm"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(prefix + "Mattermost__AllowedChannelIds__1", null);
            Environment.SetEnvironmentVariable(prefix + "Mattermost__ChannelAudiences__env-channel", null);
        }
    }

    [Fact]
    public void Environment_layer_can_override_one_version_2_channel()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonStream(Stream(Version2Slack))
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Slack:Channels:C2:Audience"] = "personal" })
            .Build();

        var options = RemoteChatChannelOptionsBinder.Bind<SlackChannelOptions>(configuration.GetSection("Slack"));

        Assert.Equal("personal", options.ChannelAudiences["C2"]);
        Assert.True(options.MentionRequiredInThreadFor("C2"));
    }

    [Theory]
    [InlineData("\"Channels\": { \"C1\": { \"MentionRequiredInThread\": true } }", "has no Audience")]
    [InlineData("\"Channels\": { \"C1\": { \"Audience\": \"everyone\" } }", "'everyone'")]
    [InlineData("\"Channels\": { \"C1\": { \"Audience\": \"team\", \"MentionRequiredInThread\": \"maybe\" } }", "'maybe'")]
    [InlineData("\"DirectMessages\": { \"Audience\": \"nobody\" }", "'nobody'")]
    [InlineData("\"DirectMessages\": { \"Conversations\": { \"D1\": { } } }", "has no Audience")]
    [InlineData("\"Channels\": { \"C1\": { \"Audience\": \"team\" } }, \"DirectMessages\": { \"Conversations\": { \"c1\": { \"Audience\": \"team\" } } }", "more than once")]
    [InlineData("\"Channels\": { \"C1\": { \"Audience\": \"team\" } }, \"DirectMessages\": { \"Conversations\": { \"C1\": { \"Audience\": \"personal\" } } }", "more than once")]
    [InlineData("\"Channels\": { \"DM\": { \"Audience\": \"team\" } }", "reserved for the direct-message audience")]
    [InlineData("\"Channels\": { \"C1\": { \"Audience\": \"Team\" } }", "(lower case)")]
    [InlineData("\"Channels\": { \"C1\": { \"Audience\": \"team\", \"MentionRequiredInThred\": true } }", "MentionRequiredInThred' is not known")]
    [InlineData("\"DirectMessages\": { \"Conversations\": { \"D1\": { \"Audience\": \"team\", \"Mention\": true } } }", "Mention' is not known")]
    [InlineData("\"DirectMessages\": { \"Audiences\": \"team\" }", "Audiences' is not known")]
    [InlineData("\"DefaultChannelName\": \"general\", \"Channels\": { \"C1\": { \"Audience\": \"team\" } }", "cannot set DefaultChannelName")]
    public void Invalid_version_2_section_fails(string body, string messageFragment)
    {
        var configuration = Json($$"""{ "Slack": { "Enabled": true, {{body}} } }""");

        var ex = Assert.Throws<RemoteChatChannelConfigurationException>(
            () => RemoteChatChannelOptionsBinder.Bind<SlackChannelOptions>(configuration.GetSection("Slack")));

        Assert.Contains(messageFragment, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// <c>doctor --fix</c> can write <c>"AllowedChannelIds": []</c>, and a
    /// JSON <c>null</c> is common. A version 1 key without a value is not a
    /// mixed shape.
    /// </summary>
    [Theory]
    [InlineData("\"AllowedChannelIds\": []")]
    [InlineData("\"DefaultChannelId\": null")]
    [InlineData("\"DefaultChannelId\": \"\"")]
    [InlineData("\"ChannelAudiences\": {}, \"MentionRequiredInThreadByChannel\": {}")]
    public void Empty_version_1_keys_next_to_version_2_keys_bind_as_version_2(string emptyKeys)
    {
        var configuration = Json($$"""{ "Slack": { "Enabled": true, {{emptyKeys}}, "Channels": { "C1": { "Audience": "personal" } } } }""");

        var options = RemoteChatChannelOptionsBinder.Bind<SlackChannelOptions>(configuration.GetSection("Slack"));

        Assert.Equal(["C1"], options.AllowedChannelIds);
        Assert.Equal("personal", options.ChannelAudiences["C1"]);
        Assert.True(string.IsNullOrEmpty(options.DefaultChannelId));
    }

    /// <summary>
    /// A value of the wrong type must fail. The .NET binder ignores it, so a
    /// dropped <c>dm</c> audience would raise a listed sender from Public to
    /// Team, and a dropped mention rule would turn the rule off.
    /// </summary>
    [Theory]
    [InlineData("\"Channels\": \"C1\"", "'Slack:Channels' must be an object")]
    [InlineData("\"Channels\": { \"C1\": \"team\" }", "'Slack:Channels:C1' must be an object")]
    [InlineData("\"Channels\": { \"C1\": { \"Audience\": { \"Value\": \"team\" } } }", "'Slack:Channels:C1:Audience' must be a value")]
    [InlineData("\"Channels\": { \"C1\": { \"Audience\": \"team\", \"MentionRequiredInThread\": { \"On\": true } } }", "'Slack:Channels:C1:MentionRequiredInThread' must be a value")]
    [InlineData("\"Channels\": { \"C1\": { \"Audience\": \"team\", \"MentionRequiredInThread\": 1 } }", "is '1'. Set it to true or false")]
    [InlineData("\"DirectMessages\": \"public\"", "'Slack:DirectMessages' must be an object")]
    [InlineData("\"DirectMessages\": { \"Audience\": { \"Value\": \"public\" } }", "'Slack:DirectMessages:Audience' must be a value")]
    [InlineData("\"DirectMessages\": { \"Conversations\": \"D1\" }", "'Slack:DirectMessages:Conversations' must be an object")]
    [InlineData("\"DirectMessages\": { \"Conversations\": { \"D1\": \"team\" } }", "'Slack:DirectMessages:Conversations:D1' must be an object")]
    [InlineData("\"Channels\": [{ \"Audience\": \"public\" }]", "'Slack:Channels' holds an array")]
    [InlineData("\"DirectMessages\": { \"Conversations\": [{ \"Audience\": \"team\" }, { \"Audience\": \"public\" }] }", "'Slack:DirectMessages:Conversations' holds an array")]
    public void Version_2_value_of_the_wrong_type_fails(string body, string messageFragment)
    {
        var configuration = Json($$"""{ "Slack": { "Enabled": true, "AllowedUserIds": ["U1"], {{body}} } }""");

        var ex = Assert.Throws<RemoteChatChannelConfigurationException>(
            () => RemoteChatChannelOptionsBinder.Bind<SlackChannelOptions>(configuration.GetSection("Slack")));

        Assert.Contains(messageFragment, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The same type errors through an environment-style layer over a JSON
    /// layer, for example <c>NETCLAW_Slack__DirectMessages=public</c>.
    /// </summary>
    [Theory]
    [InlineData("Slack:DirectMessages", "public", "'Slack:DirectMessages' must be an object")]
    [InlineData("Slack:Channels:C1", "personal", "'Slack:Channels:C1' must be an object")]
    [InlineData("Slack:DirectMessages:Conversations", "D1", "'Slack:DirectMessages:Conversations' must be an object")]
    [InlineData("Slack:Channels", "C2", "'Slack:Channels' must be an object")]
    public void Scalar_from_an_upper_layer_over_a_version_2_object_fails(string key, string value, string messageFragment)
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonStream(Stream("""
                { "Slack": { "Enabled": true, "AllowDirectMessages": true, "AllowedUserIds": ["U1"],
                  "Channels": { "C1": { "Audience": "team" } },
                  "DirectMessages": { "Audience": "public", "Conversations": { "D1": { "Audience": "team" } } } } }
                """))
            .AddInMemoryCollection(new Dictionary<string, string?> { [key] = value })
            .Build();

        var ex = Assert.Throws<RemoteChatChannelConfigurationException>(
            () => RemoteChatChannelOptionsBinder.Bind<SlackChannelOptions>(configuration.GetSection("Slack")));

        Assert.Contains(messageFragment, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Scalar_direct_messages_from_an_upper_layer_alone_fails()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonStream(Stream("""{ "Slack": { "Enabled": true, "AllowDirectMessages": true, "AllowedUserIds": ["U1"] } }"""))
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Slack:DirectMessages"] = "public" })
            .Build();

        Assert.Throws<RemoteChatChannelConfigurationException>(
            () => RemoteChatChannelOptionsBinder.Bind<SlackChannelOptions>(configuration.GetSection("Slack")));
    }

    [Theory]
    [InlineData("\"DefaultChannelName\": \" \"")]
    [InlineData("\"DefaultChannelName\": \"\"")]
    [InlineData("\"DefaultChannelName\": null")]
    public void Blank_default_channel_name_in_a_version_2_section_is_ignored(string name)
    {
        var configuration = Json($$"""{ "Slack": { "Enabled": true, {{name}}, "Channels": { "C1": { "Audience": "team" } } } }""");

        var options = RemoteChatChannelOptionsBinder.Bind<SlackChannelOptions>(configuration.GetSection("Slack"));

        Assert.Equal(["C1"], options.AllowedChannelIds);
        Assert.True(string.IsNullOrWhiteSpace(options.DefaultChannelName));
    }

    /// <summary>
    /// Discord channel IDs are numbers, so an object with numeric keys is valid.
    /// Only keys that are exactly 0..n-1 came from an array.
    /// </summary>
    [Fact]
    public void Numeric_channel_ids_are_not_an_array()
    {
        var configuration = Json("""{ "Discord": { "Channels": { "123": { "Audience": "team" }, "456": { "Audience": "public" } } } }""");

        var options = RemoteChatChannelOptionsBinder.Bind<DiscordChannelOptions>(configuration.GetSection("Discord"));

        Assert.Equal(["123", "456"], options.AllowedChannelIds.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Check_shape_reports_an_array_of_channels()
    {
        var error = RemoteChatChannelOptionsBinder.CheckShape(Json("""{ "Mattermost": { "Channels": [{ "Audience": "public" }] } }"""));

        Assert.Contains("'Mattermost:Channels' holds an array", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Absent_section_binds_defaults()
    {
        var options = RemoteChatChannelOptionsBinder.Bind<SlackChannelOptions>(Json("{}").GetSection("Slack"));

        Assert.False(options.Enabled);
        Assert.True(options.SocketMode);
        Assert.Empty(options.AllowedChannelIds);
    }

    private static IConfiguration Json(string json)
        => new ConfigurationBuilder().AddJsonStream(Stream(json)).Build();

    private static MemoryStream Stream(string json) => new(Encoding.UTF8.GetBytes(json));
}
