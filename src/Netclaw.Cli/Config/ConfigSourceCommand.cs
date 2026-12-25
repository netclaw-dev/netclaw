// -----------------------------------------------------------------------
// <copyright file="ConfigSourceCommand.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Net;
using System.Text.Json;
using Netclaw.Cli.Daemon;
using Netclaw.Cli.Json;
using Netclaw.Configuration;

namespace Netclaw.Cli.Config;

/// <summary>
/// <c>netclaw config show</c> and <c>netclaw config get &lt;key&gt;</c>. Both read the source
/// report from the running daemon. The daemon environment can differ from this shell, so the
/// command never reads netclaw.json itself. When the daemon does not answer, the command fails.
/// </summary>
internal static class ConfigSourceCommand
{
    internal const string HiddenPlaceholder = "<hidden>";
    internal const string UnavailableHint = "The daemon must run to report the configuration. Start it with `netclaw daemon start`.";

    /// <summary>A usage error or a daemon failure.</summary>
    internal const int DaemonFailureExitCode = 1;

    /// <summary><c>config get</c>: no layer sets the key.</summary>
    internal const int KeyNotSetExitCode = 2;

    /// <summary>True for the subcommands that this class runs.</summary>
    public static bool Handles(string[] args) => args.Length > 1 && args[1] is ConfigCommand.ShowSubcommand or ConfigCommand.GetSubcommand;

    /// <summary>
    /// Runs <c>show</c> or <c>get</c>. <paramref name="daemonApi"/> is called only after the
    /// arguments parse, so help and usage errors need no daemon and no local configuration.
    /// </summary>
    public static async Task<int> RunAsync(string[] args, Func<DaemonApi> daemonApi, TextWriter output, TextWriter error)
    {
        var subcommand = args[1];
        var json = false;
        string? key = null;
        foreach (var arg in args[2..])
        {
            if (CliArgsParser.IsHelpToken(arg))
                return WriteHelp(output);

            if (arg == "--json")
            {
                json = true;
                continue;
            }

            if (subcommand == ConfigCommand.GetSubcommand && key is null && !arg.StartsWith('-', StringComparison.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(arg))
                {
                    error.WriteLine("config get: the key must not be blank.");
                    WriteUsage(error);
                    return 1;
                }

                key = arg;
                continue;
            }

            error.WriteLine($"config {subcommand}: unexpected argument '{arg}'.");
            WriteUsage(error);
            return 1;
        }

        if (subcommand == ConfigCommand.GetSubcommand && key is null)
        {
            error.WriteLine("config get: missing <key>. Example: netclaw config get Slack:Enabled");
            WriteUsage(error);
            return 1;
        }

        return subcommand == ConfigCommand.ShowSubcommand
            ? await ShowAsync(daemonApi(), json, output, error)
            : await GetAsync(daemonApi(), key!, json, output, error);
    }

    private static async Task<int> ShowAsync(DaemonApi daemonApi, bool json, TextWriter output, TextWriter error)
    {
        ConfigSourceReport.Response? report;
        try
        {
            report = await daemonApi.GetConfigSourceReportAsync();
        }
        catch (Exception ex)
        {
            return ReportUnavailable(daemonApi, ex, error);
        }

        if (report?.Entries is null)
            return ReportUnavailable(daemonApi, new JsonException("empty report"), error);

        if (json)
        {
            output.WriteLine(JsonSerializer.Serialize(report, JsonDefaults.IndentedCamelCase));
            return 0;
        }

        if (report.Entries.Count == 0)
        {
            output.WriteLine("No configuration layer sets a key. The daemon runs with code defaults.");
            return 0;
        }

        WriteTable(report.Entries, output);
        return 0;
    }

    private static async Task<int> GetAsync(DaemonApi daemonApi, string key, bool json, TextWriter output, TextWriter error)
    {
        ConfigSourceReport.Entry? entry;
        try
        {
            entry = await daemonApi.GetConfigSourceEntryAsync(key);
        }
        catch (Exception ex)
        {
            return ReportUnavailable(daemonApi, ex, error);
        }

        if (entry is null)
        {
            error.WriteLine($"'{key}' is not set by netclaw.json, secrets.json, or a NETCLAW_ variable of the daemon.");
            error.WriteLine("The daemon uses the code default for it, if one exists.");
            return KeyNotSetExitCode;
        }

        if (json)
        {
            output.WriteLine(JsonSerializer.Serialize(entry, JsonDefaults.IndentedCamelCase));
            return 0;
        }

        output.WriteLine($"Key:      {entry.Key}");
        output.WriteLine($"Value:    {FormatValue(entry)}");
        output.WriteLine($"Source:   {FormatSource(entry)}");
        if (entry.IsReadOnly)
            output.WriteLine("Note:     An environment variable sets this key. An edit to netclaw.json has no effect.");
        if (entry.ShadowedSources.Count > 0)
            output.WriteLine($"Shadows:  {string.Join(", ", entry.ShadowedSources.Select(FormatLayer))}");
        return 0;
    }

    internal static void WriteTable(IReadOnlyList<ConfigSourceReport.Entry> entries, TextWriter output)
    {
        var rows = entries
            .Select(entry => (Key: entry.Key, Value: FormatValue(entry), Source: FormatSource(entry), Shadowed: entry.ShadowedSources.Count > 0))
            .ToList();
        var keyWidth = Math.Max("KEY".Length, rows.Max(row => row.Key.Length));
        var valueWidth = Math.Min(60, Math.Max("VALUE".Length, rows.Max(row => row.Value.Length)));

        output.WriteLine($"{"KEY".PadRight(keyWidth)}  {"VALUE".PadRight(valueWidth)}  SOURCE");
        foreach (var row in rows)
        {
            var marker = row.Shadowed ? " *" : string.Empty;
            output.WriteLine($"{row.Key.PadRight(keyWidth)}  {row.Value.PadRight(valueWidth)}  {row.Source}{marker}");
        }

        if (rows.Any(row => row.Shadowed))
        {
            output.WriteLine();
            output.WriteLine("* A lower layer also sets this key. The source shown wins. Run `netclaw config get <key>` for details.");
        }
    }

    internal static string FormatValue(ConfigSourceReport.Entry entry)
        => entry.IsHidden ? HiddenPlaceholder : entry.Value ?? "(null)";

    internal static string FormatSource(ConfigSourceReport.Entry entry)
        => entry.Source is ConfigValueSource.Environment && entry.EnvironmentVariable is { } variable
            ? $"env ({variable})"
            : FormatLayer(entry.Source);

    private static string FormatLayer(ConfigValueSource source) => source switch
    {
        ConfigValueSource.File => "netclaw.json",
        ConfigValueSource.Secrets => "secrets.json",
        ConfigValueSource.Environment => "env",
        ConfigValueSource.Host => "host",
        _ => source.ToString(),
    };

    private static int ReportUnavailable(DaemonApi daemonApi, Exception ex, TextWriter error)
    {
        var endpoint = daemonApi.Endpoint;
        var (reason, hint) = ex switch
        {
            HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } =>
                ($"the daemon at {endpoint} refused the credentials of this CLI (HTTP 401)",
                    "Pair this CLI again with `netclaw pair`. In a remote exposure mode, a command on the daemon host also needs a paired device."),
            HttpRequestException { StatusCode: HttpStatusCode.Forbidden } =>
                ($"the daemon at {endpoint} refused the request: the source report requires Operator authority (HTTP 403)",
                    "The daemon gave this caller no Operator authority. Check the exposure mode with `netclaw status`."),
            HttpRequestException { StatusCode: HttpStatusCode.NotFound } =>
                ($"the daemon at {endpoint} does not serve /api/config yet",
                    "Restart the daemon so it matches this CLI version."),
            HttpRequestException { StatusCode: { } status } when (int)status >= 500 =>
                ($"the daemon at {endpoint} reported an error (HTTP {(int)status})",
                    "Read the daemon log in <NETCLAW_HOME>/logs on the daemon host."),
            HttpRequestException { StatusCode: { } status } =>
                ($"the daemon at {endpoint} answered HTTP {(int)status}", UnavailableHint),
            HttpRequestException => ($"could not reach the daemon at {endpoint} ({ex.Message})", UnavailableHint),
            OperationCanceledException => ($"the daemon at {endpoint} timed out", UnavailableHint),
            JsonException => ($"the daemon at {endpoint} returned an unreadable report", UnavailableHint),
            // A malformed endpoint or a device token that no longer decrypts fails before any HTTP.
            _ => ($"the daemon request failed ({ex.Message})", UnavailableHint),
        };

        error.WriteLine($"Daemon request failed: {reason}.");
        error.WriteLine(hint);
        return DaemonFailureExitCode;
    }

    private static void WriteUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: netclaw config show [--json]");
        writer.WriteLine("       netclaw config get <key> [--json]");
    }

    private static int WriteHelp(TextWriter writer)
    {
        WriteUsage(writer);
        writer.WriteLine();
        writer.WriteLine("Show where the running daemon gets each configuration value:");
        writer.WriteLine("netclaw.json, secrets.json, or a NETCLAW_ environment variable of the daemon.");
        writer.WriteLine("A later layer wins. The daemon must run; the command does not read local files.");
        writer.WriteLine("A credential, and text that can hold one, shows as <hidden>. Keys are paths with ':' separators, for example Slack:Enabled.");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  --json   Print the report as JSON.");
        writer.WriteLine();
        writer.WriteLine("Exit codes: 0 success, 1 usage error or daemon failure, 2 the key is not set (get only).");
        return 0;
    }
}
