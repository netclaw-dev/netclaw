// -----------------------------------------------------------------------
// <copyright file="ConfigV1ToV2Steps.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json.Nodes;

namespace Netclaw.Configuration.Migrations;

/// <summary>
/// Moves the legacy root-level <c>Session.X</c> tuning aliases to
/// <c>Session.Tuning.X</c>.
/// </summary>
/// <remarks>
/// <see cref="SessionConfig"/> reads both keys, and the <c>Tuning</c> key wins
/// when it has a value. So a root alias moves only when <c>Tuning</c> has no
/// value for it. When <c>Tuning</c> has a value, the step drops the root alias.
/// </remarks>
public sealed class SessionTuningAliasStep : IConfigMigrationStep
{
    private const string SessionKey = "Session";
    private const string TuningKey = "Tuning";

    public string Name => "session-tuning-aliases";

    public int FromVersion => 1;

    public IReadOnlyList<string> Apply(JsonObject root)
    {
        var notes = new List<string>();
        var session = ConfigJson.GetObject(root, SessionKey, SessionKey);
        if (session is null)
            return notes;

        var tuning = ConfigJson.GetObject(session, TuningKey, $"{SessionKey}.{TuningKey}");
        foreach (var alias in SessionConfig.LegacyRootTuningAliases)
        {
            if (!ConfigJson.TryGet(session, alias, out var rootName, out var rootValue))
                continue;

            session.Remove(rootName);

            // A JSON null binds as "no value", so a null Tuning key does not
            // win over the root alias. Only a non-null Tuning value wins.
            if (tuning is not null
                && ConfigJson.TryGet(tuning, alias, out var tuningName, out var tuningValue))
            {
                if (tuningValue is not null)
                {
                    notes.Add($"Removed {SessionKey}.{rootName}: {SessionKey}.{TuningKey}.{tuningName} already sets it and wins.");
                    continue;
                }

                tuning.Remove(tuningName);
            }

            if (tuning is null)
            {
                tuning = new JsonObject();
                ConfigJson.Remove(session, TuningKey);
                session[TuningKey] = tuning;
            }

            tuning[alias] = rootValue;
            notes.Add($"Moved {SessionKey}.{rootName} to {SessionKey}.{TuningKey}.{alias}.");
        }

        return notes;
    }
}

/// <summary>
/// Removes <c>Slack.SocketMode</c> when it is <c>true</c>, the default.
/// A <c>false</c> value stays: it makes the Slack channel fail to start, and
/// the migration does not hide that.
/// </summary>
public sealed class SlackSocketModeStep : IConfigMigrationStep
{
    public string Name => "slack-socket-mode";

    public int FromVersion => 1;

    public IReadOnlyList<string> Apply(JsonObject root)
    {
        var slack = ConfigJson.GetObject(root, "Slack", "Slack");
        if (slack is null || !ConfigJson.TryGet(slack, "SocketMode", out var name, out var value))
            return [];

        if (!ConfigJson.ReadBoolean(value, $"Slack.{name}"))
            return ["Kept Slack.SocketMode: false. The Slack channel does not start in that mode."];

        slack.Remove(name);
        return ["Removed Slack.SocketMode: true is the default."];
    }
}

/// <summary>Writes the next configVersion as the first key of the root object.</summary>
public sealed class StampConfigVersionStep(int fromVersion) : IConfigMigrationStep
{
    public string Name => "stamp-config-version";

    public int FromVersion => fromVersion;

    public IReadOnlyList<string> Apply(JsonObject root)
    {
        var next = fromVersion + 1;
        if (ConfigJson.TryGet(root, ConfigShapeVersion.Key, out var name, out _))
        {
            var index = root.IndexOf(name);
            root.RemoveAt(index);
            root.Insert(index, ConfigShapeVersion.Key, next);
        }
        else
        {
            root.Insert(0, ConfigShapeVersion.Key, next);
        }

        return [$"Set {ConfigShapeVersion.Key} to {next}."];
    }
}
