// -----------------------------------------------------------------------
// <copyright file="SecretsCommand.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json.Nodes;
using Netclaw.Cli.Config;
using Netclaw.Cli.Json;
using Netclaw.Configuration;
using Netclaw.Configuration.Secrets;

namespace Netclaw.Cli.Secrets;

/// <summary>
/// Handles <c>netclaw secrets set &lt;key&gt; &lt;value&gt;</c>.
/// Values are encrypted on write, except the provider token expiry that
/// <see cref="SecretsFileWriter.IsPlaintextLeaf"/> names.
/// </summary>
internal static class SecretsCommand
{
    public static int Run(string[] args, NetclawPaths paths, TextWriter? output = null)
    {
        var writer = output ?? Console.Out;
        var subcommand = args.Length > 1 ? args[1] : "help";

        // The value operand is free text and a key may be called "help", so only a help flag
        // in the key slot asks for help.
        if (CliArgsParser.HasTrailingHelpToken(args[..Math.Min(args.Length, 3)], startIndex: 2, includeBareHelp: false))
            return RunHelp(writer);

        return subcommand switch
        {
            "set" or "add" => RunSet(args, paths, writer),
            _ => RunHelp(writer),
        };
    }

    /// <summary>
    /// <c>netclaw secrets set Slack.BotToken xoxb-...</c>
    /// Accepts a dotted or colon-delimited key path (e.g. <c>Providers.ollama.ApiKey</c>),
    /// upserts the value into secrets.json, encrypts all leaves, and
    /// writes with hardened permissions.
    /// </summary>
    private static int RunSet(string[] args, NetclawPaths paths, TextWriter writer)
    {
        if (args.Length < 4)
        {
            writer.WriteLine("Usage: netclaw secrets set <key> <value>");
            writer.WriteLine();
            writer.WriteLine("Examples:");
            writer.WriteLine("  netclaw secrets set Slack.BotToken xoxb-...");
            writer.WriteLine("  netclaw secrets set Discord:BotToken <token>");
            writer.WriteLine("  netclaw secrets set Providers.ollama.ApiKey sk-...");
            writer.WriteLine("  netclaw secrets set Search.BraveApiKey BSAL...");
            return 1;
        }

        var keyPath = args[2];
        var value = args[3];

        // Load existing secrets or start fresh
        JsonObject root;
        if (File.Exists(paths.SecretsPath))
        {
            var existing = File.ReadAllText(paths.SecretsPath);
            root = ConfigFileHelper.ParseNode(existing);
        }
        else
        {
            root = [];
        }

        string[] segments;
        try
        {
            segments = SecretsJsonUpdater.ParseKeyPath(keyPath);
        }
        catch (InvalidOperationException ex)
        {
            writer.WriteLine(ex.Message);
            return 1;
        }

        // The expiry stays unencrypted so the daemon binder can read it as a date. Reject a
        // value the binder cannot parse before anything is written.
        var isPlaintextLeaf = SecretsFileWriter.IsPlaintextLeaf(segments);
        if (isPlaintextLeaf && !OAuthTokenExpiryStorage.TryParse(value, out _))
        {
            writer.WriteLine($"Error: {string.Join('.', segments)} must be an ISO 8601 date, for example 2026-06-01T01:00:00+00:00.");
            return 1;
        }

        SecretsJsonUpdater.UpsertValue(root, segments, value);

        // Write with encryption — the protector encrypts all plaintext leaves
        var protector = SecretsProtection.CreateProtector(paths);
        var json = root.ToJsonString(JsonDefaults.Indented);
        SecretsFileWriter.Write(paths.SecretsPath, json, protector);

        writer.WriteLine(isPlaintextLeaf
            ? $"Set {string.Join('.', segments)} (not encrypted: the token expiry is not a secret)."
            : $"Set {string.Join('.', segments)} (encrypted).");
        return 0;
    }

    private static int RunHelp(TextWriter writer)
    {
        writer.WriteLine("Usage: netclaw secrets <subcommand>");
        writer.WriteLine();
        writer.WriteLine("Subcommands:");
        writer.WriteLine("  set <key> <value>   Store an encrypted secret (e.g. Slack.BotToken xoxb-...)");
        writer.WriteLine("  add <key> <value>   Alias for set");
        return 0;
    }
}
