// -----------------------------------------------------------------------
// <copyright file="McpCommand.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Client;
using Netclaw.Cli.Approvals;
using Netclaw.Cli.Config;
using Netclaw.Cli.Daemon;
using Netclaw.Cli.Json;
using Netclaw.Configuration;
using Netclaw.Configuration.Http;
using Netclaw.Providers.OAuth;
using Netclaw.Tools;

namespace Netclaw.Cli.Mcp;

internal enum McpProbeStatus { Connected, AuthFailed, Unreachable, Disabled, AwaitingAuth }

internal readonly record struct McpProbeResult(
    McpProbeStatus Status, int ToolCount, string? ErrorMessage)
{
    public string FormatStatus() => Status switch
    {
        McpProbeStatus.Connected => $"connected ({ToolCount} tools)",
        McpProbeStatus.AuthFailed => $"auth failed ({ErrorMessage})",
        McpProbeStatus.Unreachable => $"unreachable — {ErrorMessage}",
        McpProbeStatus.Disabled => "disabled",
        McpProbeStatus.AwaitingAuth => "awaiting auth — run: netclaw mcp auth <name>",
        _ => "unknown"
    };
}

/// <summary>
/// Handles <c>netclaw mcp</c> CLI subcommands: add, list, get, remove, enable, disable.
/// </summary>
internal static class McpCommand
{
    public static async Task<int> RunAsync(string[] args, NetclawPaths paths, DaemonApi? daemonApi = null, TextWriter? output = null)
    {
        var writer = output ?? Console.Out;
        var subcommand = args.Length > 1 ? args[1] : "help";

        // `tools` and `permissions` print their own help, and the subcommands that act on an
        // existing server decide in TryReadExistingServerName, because a server may be called
        // "--help". `add` and `list` take free-form arguments after "--", so a help flag before
        // "--" would otherwise be read as a server name or a command.
        if (subcommand is not ("tools" or "permissions" or "auth" or "get" or "remove" or "enable" or "disable")
            && HasHelpFlag(args))
            return WriteHelp(writer);

        return subcommand switch
        {
            "add" => await RunAddAsync(args, paths, writer, daemonApi),
            "auth" => await RunAuthAsync(args, paths, daemonApi, writer),
            "list" => await RunListAsync(paths, daemonApi, writer),
            "get" => RunGet(args, paths, writer),
            "remove" => RunRemove(args, paths, writer),
            "enable" => RunToggle(args, paths, enabled: true, writer),
            "disable" => RunToggle(args, paths, enabled: false, writer),
            "tools" => await RunToolsAsync(args, paths, daemonApi, writer),
            "permissions" => await RunToolsAsync(args, paths, daemonApi, writer),
            "help" or "-h" or "--help" => WriteHelp(writer),
            _ => WriteHelp(writer)
        };
    }

    // Only -h and --help count: a server, command or argument may be called "help".
    private static bool HasHelpFlag(string[] args, int startIndex = 2)
        => CliArgsParser.HasTrailingHelpToken(
            [.. args.TakeWhile(arg => arg != "--")], startIndex, includeBareHelp: false);

    // The same name again replaces the value. A name in another letter case is an error, because only one can be saved.
    private static bool TryAddName(string kind, Dictionary<string, string> values, string name, string value, TextWriter writer)
    {
        var other = values.Keys.FirstOrDefault(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase));
        if (other is not null && other != name)
        {
            writer.WriteLine($"Error: The {kind} names '{other}' and '{name}' differ only in letter case. "
                + "Netclaw reads them as one name. Nothing was changed.");
            return false;
        }

        values[name] = value;
        return true;
    }

    internal static async Task<int> RunAddAsync(
        string[] args,
        NetclawPaths paths,
        TextWriter writer,
        DaemonApi? daemonApi = null)
    {
        // Parse the add options and positional server data.
        string? transport = null;
        string? oauthClientId = null;
        string? oauthClientSecret = null;
        string? oauthScope = null;
        // The daemon reads these names without letter case and refuses a file with "Path" and "PATH".
        var envVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var grantAll = false;
        var runAuth = false;
        string? commandOrUrl = null;
        string[]? commandArgs = null;

        var positional = new List<string>();
        var afterDash = false;
        var dashArgs = new List<string>();

        for (var i = 2; i < args.Length; i++)
        {
            if (afterDash)
            {
                dashArgs.Add(args[i]);
                continue;
            }

            if (args[i] == "--")
            {
                afterDash = true;
                continue;
            }

            if (args[i] == "--grant-all")
            {
                grantAll = true;
                continue;
            }

            if (args[i] == "--auth")
            {
                runAuth = true;
                continue;
            }

            if (args[i] is "--transport" or "-t" && i + 1 < args.Length)
            {
                transport = args[++i];
                continue;
            }

            if (args[i] == "--client-id" && i + 1 < args.Length)
            {
                oauthClientId = args[++i];
                continue;
            }

            if (args[i] == "--client-secret" && i + 1 < args.Length)
            {
                oauthClientSecret = args[++i];
                continue;
            }

            if (args[i] == "--scope" && i + 1 < args.Length)
            {
                oauthScope = args[++i];
                continue;
            }

            if (args[i] == "--env" && i + 1 < args.Length)
            {
                var kv = args[++i];
                var eqIdx = kv.IndexOf('=', StringComparison.Ordinal);
                if (eqIdx > 0 && !TryAddName("environment variable", envVars, kv[..eqIdx], kv[(eqIdx + 1)..], writer))
                    return 1;
                continue;
            }

            if (args[i] == "--header" && i + 1 < args.Length)
            {
                var hv = args[++i];
                var colonIdx = hv.IndexOf(':', StringComparison.Ordinal);
                if (colonIdx > 0 && !TryAddName("header", headers, hv[..colonIdx].Trim(), hv[(colonIdx + 1)..].Trim(), writer))
                    return 1;
                continue;
            }

            positional.Add(args[i]);
        }

        if (oauthClientSecret is not null && string.IsNullOrWhiteSpace(oauthClientSecret))
        {
            writer.WriteLine("Error: --client-secret requires a non-empty value.");
            return 1;
        }

        if (oauthClientSecret is not null && string.IsNullOrWhiteSpace(oauthClientId))
        {
            writer.WriteLine("Error: --client-secret requires --client-id.");
            return 1;
        }

        if (positional.Count < 1)
        {
            writer.WriteLine("Usage: netclaw mcp add [--transport stdio|http|sse] [--env KEY=VALUE] <name> [command|url] [-- args...]");
            return 1;
        }

        if (!TryReadNewServerName(positional[0], writer, out var serverName))
            return 1;

        transport ??= "stdio";

        if (transport is "stdio")
        {
            if (afterDash && dashArgs.Count > 0)
            {
                // netclaw mcp add --transport stdio memorizer -- npx -y @memorizer/mcp-server
                commandOrUrl = dashArgs[0];
                commandArgs = [.. dashArgs.Skip(1)];
            }
            else if (positional.Count >= 2)
            {
                // netclaw mcp add --transport stdio memorizer npx
                commandOrUrl = positional[1];
                commandArgs = [.. positional.Skip(2)];
            }

            if (string.IsNullOrWhiteSpace(commandOrUrl))
            {
                writer.WriteLine("Error: stdio transport requires a command. Usage: netclaw mcp add --transport stdio <name> -- <command> [args...]");
                return 1;
            }
        }
        else
        {
            // http/sse — positional[1] is the URL
            if (positional.Count >= 2)
                commandOrUrl = positional[1];

            if (string.IsNullOrWhiteSpace(commandOrUrl))
            {
                writer.WriteLine($"Error: {transport} transport requires a URL. Usage: netclaw mcp add --transport {transport} <name> <url>");
                return 1;
            }
        }

        // Build entry for netclaw.json (non-secret parts)
        var entry = new McpServerEntry
        {
            Transport = transport,
            Enabled = true,
            OAuthClientId = oauthClientId,
            OAuthScope = oauthScope,
        };

        if (transport is "stdio")
        {
            entry.Command = commandOrUrl;
            entry.Arguments = commandArgs is { Length: > 0 } ? commandArgs : null;
        }
        else
        {
            entry.Url = commandOrUrl;
        }

        // Non-sensitive env vars go to netclaw.json; all env vars also go to secrets.json for security
        // Headers always go to secrets.json (they may contain auth tokens)
        var (config, secretsBefore) = LoadConfigFiles(paths);

        var mcpServers = GetOrCreateSection(config, "McpServers");

        // Configuration keys are case-insensitive, so "Git" beside "git" would make the next
        // load fail on a duplicate key. A name that differs only by case is the same server.
        serverName = new McpServerName(ConfigFileHelper.ResolveName(mcpServers.Keys, serverName.Value));

        // Re-running add on an existing name replaces the connection definition only. The
        // audience grants, approval modes and allow-lists belong to the operator, so only a
        // new server gets the secure defaults.
        var isNewServer = !mcpServers.TryGetValue(serverName.Value, out var existingEntry);
        var replaced = new List<string>();
        var dropped = new List<string>();
        if (!isNewServer)
        {
            var existing = ConfigFileHelper.DeserializeSection<JsonElement>(existingEntry!);
            if (!TryReadEnabled(existing, out var enabled))
            {
                writer.WriteLine($"Error: The 'Enabled' value of MCP server '{serverName.Value}' in netclaw.json is not true or false. "
                    + "Fix it by hand, then run the command again. Nothing was changed.");
                return 1;
            }

            // A disabled server stays disabled, and keeps its grant category, when its URL or
            // secret is rotated.
            entry.Enabled = enabled;
            entry.GrantCategory = ReadString(existing, "GrantCategory");

            var existingSecrets = GetSectionOrNull(secretsBefore, "McpServers") is { } secretServers
                && secretServers.TryGetValue(serverName.Value, out var rawSecrets)
                    ? ConfigFileHelper.DeserializeSection<JsonElement>(rawSecrets)
                    : default;
            CollectConnectionChanges(existing, entry, existingSecrets, envVars.Count > 0, headers.Count > 0,
                oauthClientSecret is not null, replaced, dropped);
        }

        mcpServers[serverName.Value] = SerializeEntry(entry);

        if (isNewServer)
            ApplySecureDefaultsForNewServer(config, serverName, grantAll);

        var configBefore = File.Exists(paths.NetclawConfigPath)
            ? File.ReadAllText(paths.NetclawConfigPath)
            : null;
        WriteConfigFile(paths.NetclawConfigPath, config);

        try
        {
            // Replace this profile's sensitive values in secrets.json.
            var hasServerSecrets = envVars.Count > 0 || headers.Count > 0 || oauthClientSecret is not null;
            ConfigFileHelper.UpdateSecretsFile(paths, (secrets, fileExisted) =>
            {
                if (!fileExisted && !hasServerSecrets)
                    return false;

                var secretMcp = GetOrCreateSection(secrets, "McpServers");
                if (!hasServerSecrets)
                    return secretMcp.Remove(serverName.Value);

                var serverSecrets = new Dictionary<string, object>();

                if (envVars.Count > 0)
                    serverSecrets["EnvironmentVariables"] = envVars;
                if (headers.Count > 0)
                    serverSecrets["Headers"] = headers;
                if (oauthClientSecret is not null)
                    serverSecrets["OAuthClientSecret"] = oauthClientSecret;

                secretMcp[serverName.Value] = JsonSerializer.SerializeToElement(serverSecrets);
                return true;
            });
        }
        catch (Exception secretError)
        {
            try
            {
                if (configBefore is null)
                    File.Delete(paths.NetclawConfigPath);
                else
                    AtomicFile.WriteThroughLink(paths.NetclawConfigPath, file => AtomicFile.WriteAllText(file, configBefore, temp => AtomicFile.CopyUnixMode(file, temp)));
            }
            catch (Exception rollbackError)
            {
                throw new AggregateException(
                    "The MCP secret update and configuration rollback both failed.",
                    secretError,
                    rollbackError);
            }

            throw new IOException(
                $"The MCP secret update failed. Netclaw restored the prior configuration. {secretError.Message}",
                secretError);
        }

        if (!isNewServer)
        {
            writer.WriteLine($"Updated MCP server '{serverName.Value}' ({transport})");
            writer.WriteLine();
            writer.WriteLine("Audience grants, approval modes and allow-lists are unchanged.");
            writer.WriteLine(replaced.Count + dropped.Count == 0
                ? "Connection settings are unchanged."
                : "Connection settings: "
                    + string.Join("; ", new[]
                    {
                        replaced.Count > 0 ? $"replaced {string.Join(", ", replaced)}" : null,
                        dropped.Count > 0 ? $"dropped {string.Join(", ", dropped)} (pass the option again to keep it)" : null,
                    }.Where(part => part is not null)) + ".");
            if (!entry.Enabled)
                writer.WriteLine($"The server stays disabled. Run `netclaw mcp enable {serverName.Value}` to turn it on.");
            if (grantAll)
                writer.WriteLine("--grant-all ignored: it applies only when a server is first added.");
        }
        else
        {
            writer.WriteLine($"Added MCP server '{serverName.Value}' ({transport})");
            writer.WriteLine();
            if (grantAll)
            {
                writer.WriteLine("Security: all tools are reachable for any audience that allows this server");
                writer.WriteLine("          (legacy null-grants behavior — you passed --grant-all).");
            }
            else
            {
                writer.WriteLine("Security: Personal grants all tools (auto-approved). Team/Public grant 0 tools");
                writer.WriteLine("          until you opt in via `netclaw mcp permissions`.");
            }
            writer.WriteLine("Approval defaults: Personal=Auto, Team=Approval, Public=Deny");
        }

        // The daemon owns OAuth discovery (RFC 9728/8414, via McpOAuthClientRegistrar).
        // The CLI does not probe the endpoint, so it cannot know in advance whether a
        // given HTTP/SSE server requires OAuth. Print the hint unconditionally for any
        // HTTP/SSE server that has no explicit Authorization header: stdio servers run
        // local commands and never use OAuth, and a server with a static Authorization
        // header is already using its own credentials.
        var hasAuthorizationHeader = headers.Keys.Any(
            key => string.Equals(key, "Authorization", StringComparison.OrdinalIgnoreCase));
        var showOAuthHint = transport is not "stdio" && !hasAuthorizationHeader;

        if (showOAuthHint)
        {
            writer.WriteLine();
            writer.WriteLine("Next steps:");
            writer.WriteLine($"  - If this server requires OAuth, authorize first: netclaw mcp auth {serverName.Value}");
            writer.WriteLine("  - Then grant tools: netclaw mcp permissions");
        }
        else
        {
            writer.WriteLine($"Next: run `netclaw mcp permissions` to grant tools and adjust approvals for '{serverName.Value}'.");
        }

        if (runAuth && transport is not "stdio")
        {
            if (daemonApi is null)
            {
                writer.WriteLine();
                writer.WriteLine("--auth: daemon API not available. Run `netclaw mcp auth "
                    + $"{serverName.Value}` once the daemon is running.");
            }
            else
            {
                writer.WriteLine();
                return await RunAuthAsync(["mcp", "auth", serverName.Value], paths, daemonApi, writer);
            }
        }
        else if (runAuth && transport is "stdio")
        {
            writer.WriteLine();
            writer.WriteLine("--auth ignored: OAuth is only for HTTP/SSE servers.");
        }

        return 0;
    }

    /// <summary>
    /// Writes secure defaults for a newly added MCP server across all audience
    /// profiles. Personal gets <c>Auto</c> approval and no per-tool grants
    /// (all tools pass). Team/Public get empty <c>McpServerToolGrants[serverName]</c>
    /// lists (skipped when <paramref name="grantAll"/> is true) and
    /// <c>ApprovalPolicy.McpServerDefaults[serverName]</c> entries
    /// (Team=Approval, Public=Deny). The <c>ApprovalPolicy</c> section is
    /// created if missing.
    /// </summary>
    private static void ApplySecureDefaultsForNewServer(
        Dictionary<string, object> config, McpServerName serverName, bool grantAll)
    {
        var toolsSection = GetOrCreateSection(config, "Tools");
        var profilesSection = GetOrCreateSection(toolsSection, "AudienceProfiles");

        (TrustAudience audience, ToolApprovalMode approvalMode)[] audiences =
        [
            (TrustAudience.Personal, ToolApprovalMode.Auto),
            (TrustAudience.Team, ToolApprovalMode.Approval),
            (TrustAudience.Public, ToolApprovalMode.Deny),
        ];

        foreach (var (audience, approvalMode) in audiences)
        {
            var audienceName = audience.ToString();
            ConfigFileHelper.RequireNoColonKey(config, "Tools", "AudienceProfiles", audienceName, "McpServerToolGrants", serverName.Value);
            ConfigFileHelper.RequireNoColonKey(config, "Tools", "AudienceProfiles", audienceName, "ApprovalPolicy", "McpServerDefaults", serverName.Value);
            var audienceSection = GetOrCreateSection(profilesSection, audienceName);

            if (!grantAll && audience != TrustAudience.Personal)
            {
                var grants = GetOrCreateSection(audienceSection, "McpServerToolGrants");
                ApprovalOverrideKeys.Set(grants, serverName.Value, new List<string>());
            }

            var approvalPolicy = GetOrCreateSection(audienceSection, "ApprovalPolicy");
            var serverDefaults = GetOrCreateSection(approvalPolicy, "McpServerDefaults");
            ApprovalOverrideKeys.Set(serverDefaults, serverName.Value, approvalMode.ToString());
        }
    }

    private static async Task<int> RunAuthAsync(string[] args, NetclawPaths paths, DaemonApi? daemonApi, TextWriter writer)
    {
        var servers = LoadMcpServers(paths);
        if (!TryReadExistingServerName(args, "Usage: netclaw mcp auth <name>", servers.Keys, writer, out var serverName, out var exitCode))
            return exitCode;

        if (daemonApi is null)
        {
            writer.WriteLine("Error: DaemonApi not available. Is the daemon configured?");
            return 1;
        }

        if (!servers.TryGetValue(serverName.Value, out var entry))
        {
            writer.WriteLine($"MCP server '{serverName.Value}' not found.");
            return 1;
        }

        if (entry.Transport is "stdio" || string.IsNullOrWhiteSpace(entry.Url))
        {
            writer.WriteLine($"MCP server '{serverName.Value}' uses stdio transport. OAuth is only for HTTP/SSE servers.");
            return 1;
        }

        // 1. Start the OAuth flow via daemon
        writer.WriteLine($"Starting OAuth authorization for '{serverName.Value}'...");

        HttpResponseMessage startResponse;
        try
        {
            startResponse = await daemonApi.StartMcpOAuthAsync(serverName.Value);
        }
        catch (HttpRequestException)
        {
            writer.WriteLine("Error: Could not reach the daemon. Is it running? (netclaw daemon start)");
            return 1;
        }

        if (!startResponse.IsSuccessStatusCode)
        {
            writer.WriteLine($"Error: {await ReadMcpErrorAsync(startResponse)}");
            return 1;
        }

        var startResult = await startResponse.Content.ReadFromJsonAsync<JsonElement>();
        var authUrl = startResult.GetProperty("authorizationUrl").GetString()!;
        var flowState = startResult.GetProperty("state").GetString()!;
        // Wait until the deadline the daemon reports rather than assume the flow lifetime.
        // A client that gives up first tells the operator the attempt timed out while the
        // daemon is still ready to accept their callback.
        // A daemon older than this CLI does not report the deadline. The CLI and the
        // daemon swap separately during an upgrade, so a newer CLI against an older
        // daemon is a normal window rather than a broken install, and crashing here
        // would take out `netclaw mcp auth` for the length of it. Fall back to the
        // lifetime that daemon enforces.
        var deadline = startResult.TryGetProperty("expiresAt", out var expiresAt)
            ? expiresAt.GetDateTimeOffset()
            : DateTimeOffset.UtcNow.AddMinutes(5);

        // 2. Open browser (detect headless first)
        var canOpenBrowser = BrowserDetection.CanOpenBrowser();
        writer.WriteLine();

        if (canOpenBrowser)
        {
            writer.WriteLine("Opening browser for authorization...");
            try
            {
                Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });
            }
            catch
            {
                canOpenBrowser = false;
            }
        }

        if (!canOpenBrowser)
        {
            writer.WriteLine("Could not open browser automatically (headless environment detected).");
        }

        writer.WriteLine();
        writer.WriteLine($"Authorization URL: {authUrl}");
        if (TryEmitOsc52Copy(writer, authUrl))
            writer.WriteLine("Copied authorization URL to clipboard via OSC 52.");
        writer.WriteLine();
        // A provider rejects a pre-registered client when the redirect URI does not match its
        // registered value exactly, and it usually shows only a generic error page. The daemon
        // builds this URI, so read it back from the authorization URL instead of rebuilding it.
        if (TryReadRedirectUri(authUrl, out var redirectUri))
        {
            writer.WriteLine($"Redirect URI: {redirectUri}");
            writer.WriteLine("  A pre-registered OAuth client must list this exact URI at the provider.");
            writer.WriteLine();
        }
        writer.WriteLine("Complete the authorization in your browser, then either:");
        writer.WriteLine("  1. Wait for the callback to be received automatically");
        writer.WriteLine("  2. Paste the redirect URL below if the callback can't reach this machine");
        writer.WriteLine();

        // 3. Start polling + listen for paste concurrently
        writer.Write("Waiting for authorization");
        var remaining = deadline - DateTimeOffset.UtcNow;
        using var cts = new CancellationTokenSource(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        var pollTask = PollMcpOAuthStatusAsync(daemonApi, flowState, writer, cts.Token);
        var pasteTask = ReadPasteRedirectAsync(daemonApi, writer, cts.Token);

        var completedTask = await Task.WhenAny(pollTask, pasteTask);
        cts.Cancel();

        if (completedTask == pollTask)
        {
            var pollResult = await pollTask;
            if (pollResult)
            {
                writer.WriteLine($"Authorization complete for '{serverName.Value}'.");
                return 0;
            }
        }
        else if (completedTask == pasteTask)
        {
            var pasteResult = await pasteTask;
            if (pasteResult)
            {
                writer.WriteLine($"Authorization complete for '{serverName.Value}'.");
                return 0;
            }
        }

        writer.WriteLine($"Authorization failed or timed out for '{serverName.Value}'.");
        writer.WriteLine("Try again with: netclaw mcp auth " + serverName.Value);
        return 1;
    }

    internal static bool TryReadRedirectUri(string authorizationUrl, out string redirectUri)
    {
        redirectUri = "";
        if (!Uri.TryCreate(authorizationUrl, UriKind.Absolute, out var uri))
            return false;

        var value = System.Web.HttpUtility.ParseQueryString(uri.Query)["redirect_uri"];
        if (string.IsNullOrEmpty(value))
            return false;

        redirectUri = value;
        return true;
    }

    private static async Task<bool> PollMcpOAuthStatusAsync(
        DaemonApi daemonApi, string state, TextWriter writer, CancellationToken ct)
    {
        var pollInterval = TimeSpan.FromSeconds(2);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(pollInterval, ct);
                writer.Write(".");

                var statusResponse = await daemonApi.GetMcpOAuthStatusByStateAsync(state, ct);
                var status = statusResponse.GetProperty("status").GetString();

                if (status is "Completed")
                {
                    writer.WriteLine();
                    return true;
                }

                if (status is "Failed")
                {
                    writer.WriteLine();
                    if (statusResponse.TryGetProperty("error", out var error)
                        && error.ValueKind is JsonValueKind.Object
                        && error.TryGetProperty("error", out var message)
                        && !string.IsNullOrWhiteSpace(message.GetString()))
                        writer.WriteLine($"Error: {message.GetString()}");
                    return false;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                writer.Write("!"); // transient poll error — keep trying
            }
        }

        writer.WriteLine();
        return false;
    }

    private static async Task<bool> ReadPasteRedirectAsync(
        DaemonApi daemonApi, TextWriter writer, CancellationToken ct)
    {
        // Skip paste fallback when stdin is redirected (CI, piped input)
        if (Console.IsInputRedirected)
            return await WaitUntilCancelledAsync(ct);

        return await ReadPasteRedirectAsync(
            writer,
            token => Task.Run(Console.ReadLine, token),
            (code, state, iss, token) => daemonApi.McpOAuthCallbackAsync(code, state, iss, token),
            ct);
    }

    internal static async Task<bool> ReadPasteRedirectAsync(
        TextWriter writer,
        Func<CancellationToken, Task<string?>> readLineAsync,
        Func<string, string, string?, CancellationToken, Task<HttpResponseMessage>> submitRedirectAsync,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await readLineAsync(ct);
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            // End-of-input means paste fallback is unavailable; keep polling alive.
            if (line is null)
                return await WaitUntilCancelledAsync(ct);

            if (string.IsNullOrWhiteSpace(line))
                continue;

            if (!OAuthRedirectParser.TryParse(line, out var code, out var state, out var iss, out var error))
            {
                writer.WriteLine($"Invalid redirect URL: {error}");
                continue;
            }

            try
            {
                using var response = await submitRedirectAsync(code, state, iss, ct);
                if (response.IsSuccessStatusCode)
                    return true;

                writer.WriteLine($"Redirect URL was rejected: {await ReadMcpErrorAsync(response)}");
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                writer.WriteLine($"Failed to submit redirect URL: {ex.Message}");
            }
        }

        return false;
    }

    internal static async Task<string> ReadMcpErrorAsync(HttpResponseMessage response)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync();
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind is JsonValueKind.Object
                    && document.RootElement.TryGetProperty("error", out var error)
                    && error.ValueKind is JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(error.GetString()))
                    return error.GetString()!;
            }
        }
        catch (JsonException)
        {
            return FormatHttpError(response);
        }

        return FormatHttpError(response);
    }

    private static string FormatHttpError(HttpResponseMessage response)
    {
        var reason = string.IsNullOrWhiteSpace(response.ReasonPhrase)
            ? response.StatusCode.ToString()
            : response.ReasonPhrase;
        return $"HTTP {(int)response.StatusCode} {reason}";
    }

    private static async Task<bool> WaitUntilCancelledAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        return false;
    }

    internal static bool TryEmitOsc52Copy(TextWriter writer, string text)
    {
        if (string.IsNullOrEmpty(text)
            || !ReferenceEquals(writer, Console.Out)
            || Console.IsOutputRedirected)
            return false;

        var term = Environment.GetEnvironmentVariable("TERM");
        if (string.IsNullOrWhiteSpace(term)
            || string.Equals(term, "dumb", StringComparison.OrdinalIgnoreCase))
            return false;

        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        writer.Write($"\u001b]52;c;{payload}\u0007");
        return true;
    }

    private static async Task<int> RunListAsync(NetclawPaths paths, DaemonApi? daemonApi, TextWriter writer)
    {
        var servers = LoadMcpServers(paths);

        if (servers.Count == 0)
        {
            writer.WriteLine("No MCP servers configured.");
            writer.WriteLine("Run `netclaw mcp add` to add one.");
            return 0;
        }

        JsonElement? daemonStatuses = null;
        string? daemonError = null;

        if (daemonApi is null)
        {
            daemonError = "daemon API not configured";
        }
        else
        {
            try
            {
                daemonStatuses = await daemonApi.GetMcpServerStatusesAsync();
            }
            catch (HttpRequestException)
            {
                daemonError = $"could not reach daemon at {daemonApi.Endpoint}";
            }
            catch (OperationCanceledException)
            {
                daemonError = $"daemon timed out at {daemonApi.Endpoint}";
            }
            catch (Exception ex)
            {
                daemonError = $"daemon status request failed: {ex.Message}";
            }
        }

        if (daemonError is not null)
        {
            writer.WriteLine($"Live MCP status unavailable: {daemonError}");
            writer.WriteLine("Start the daemon with `netclaw daemon start`.");
            writer.WriteLine();
        }

        writer.WriteLine($"{"Name",-20} {"Transport",-10} {"Enabled",-8} {"Status"}");
        foreach (var (name, entry) in servers)
        {
            var serverName = new McpServerName(name);
            var enabled = entry.Enabled ? "yes" : "no";
            var statusText = !entry.Enabled
                ? "disabled"
                : daemonStatuses is not null
                    ? FormatDaemonStatus(daemonStatuses, serverName)
                        ?? "status unavailable — restart daemon to load this config"
                    : "status unavailable — daemon unavailable";

            writer.WriteLine($"{name,-20} {entry.Transport,-10} {enabled,-8} {statusText}");
        }

        return daemonError is null ? 0 : 1;
    }

    private static string? FormatDaemonStatus(JsonElement? daemonStatuses, McpServerName serverName)
    {
        if (daemonStatuses is null)
            return null;

        if (!daemonStatuses.Value.TryGetProperty(serverName.Value, out var entry))
            return null;

        var state = entry.GetProperty("state").GetString();
        var toolCount = entry.GetProperty("toolCount").GetInt32();
        var error = entry.TryGetProperty("error", out var errProp) ? errProp.GetString() : null;

        return state switch
        {
            "Connected" => McpDaemonStatusText.FormatConnected(entry, toolCount, error),
            "AwaitingAuth" => "awaiting auth — run: netclaw mcp auth " + serverName.Value,
            "AuthFailed" => $"auth failed ({error ?? "authentication rejected"})",
            "Unreachable" => $"unreachable — {error ?? "connection failed"}",
            "Disabled" => "disabled",
            _ => state,
        };
    }

    private static int RunGet(string[] args, NetclawPaths paths, TextWriter writer)
    {
        var servers = LoadMcpServers(paths);
        if (!TryReadExistingServerName(args, "Usage: netclaw mcp get <name>", servers.Keys, writer, out var serverName, out var exitCode))
            return exitCode;

        if (!servers.TryGetValue(serverName.Value, out var entry))
        {
            writer.WriteLine($"MCP server '{serverName.Value}' not found.");
            return 1;
        }

        writer.WriteLine($"Name:       {serverName.Value}");
        writer.WriteLine($"Transport:  {entry.Transport}");

        if (entry.Command is not null)
        {
            var cmdLine = entry.Arguments is { Length: > 0 }
                ? $"{entry.Command} {string.Join(' ', entry.Arguments)}"
                : entry.Command;
            writer.WriteLine($"Command:    {cmdLine}");
        }

        if (entry.Url is not null)
            writer.WriteLine($"URL:        {entry.Url}");

        writer.WriteLine($"Enabled:    {(entry.Enabled ? "yes" : "no")}");

        if (entry.OAuthClientId is not null)
            writer.WriteLine($"Client ID:  {entry.OAuthClientId}");
        if (entry.OAuthClientSecret is not null)
            writer.WriteLine("Client secret: configured");
        if (entry.OAuthScope is not null)
            writer.WriteLine($"Scope:      {entry.OAuthScope}");

        if (entry.EnvironmentVariables is { Count: > 0 })
        {
            writer.WriteLine("Env vars:");
            foreach (var (k, _) in entry.EnvironmentVariables)
                writer.WriteLine($"  {k}=***REDACTED***");
        }

        if (entry.Headers is { Count: > 0 })
        {
            writer.WriteLine("Headers:");
            foreach (var (k, _) in entry.Headers)
                writer.WriteLine($"  {k}: ***REDACTED***");
        }

        return 0;
    }

    private static int RunRemove(string[] args, NetclawPaths paths, TextWriter writer)
    {
        var (config, _) = LoadConfigFiles(paths);
        var configured = ConfiguredServerNames(config);
        if (!TryReadExistingServerName(args, "Usage: netclaw mcp remove <name>", configured, writer, out var serverName, out var exitCode))
            return exitCode;

        // Check the approval store before changing anything, so a store that cannot be read
        // does not leave the server half removed.
        var savedApprovals = FindSavedApprovals(paths, serverName, configured, out var store);
        if (savedApprovals is null)
        {
            writer.WriteLine($"Error: The approval store is unavailable, so nothing was removed for '{serverName.Value}'. "
                + "Fix or restore the store (see `netclaw approvals list`), then run `netclaw mcp remove "
                + $"{serverName.Value}` again.");
            return 1;
        }

        // Everything keyed by the server name goes with it. A name that survives in an
        // audience profile, the token store or the approval store would be inherited by
        // the next server added under that name.
        var removed = GetSectionOrNull(config, "McpServers")?.Remove(serverName.Value) == true;
        removed |= RemoveServerFromAudienceProfiles(config, serverName, configured);
        if (removed)
            WriteConfigFile(paths.NetclawConfigPath, config);

        removed |= ConfigFileHelper.UpdateSecretsFile(paths, (secrets, _) =>
        {
            var removedSecret = GetSectionOrNull(secrets, "McpServers")?.Remove(serverName.Value) == true;
            removedSecret |= GetSectionOrNull(secrets, McpOAuthTokenSet.SecretsSectionKey)?.Remove(serverName.Value) == true;
            return (removedSecret, removedSecret);
        });

        foreach (var (audience, tool) in savedApprovals)
        {
            if (store!.TryRemoveAllForTool(audience, tool) is ApprovalStoreChangeResult.Completed completed)
            {
                removed |= completed.ChangeCount > 0;
                continue;
            }

            writer.WriteLine($"Error: Could not revoke the saved approvals for '{tool}'. The server's configuration and secrets "
                + $"are already removed. Run `netclaw mcp remove {serverName.Value}` again to finish.");
            return 1;
        }

        if (removed)
        {
            writer.WriteLine($"Removed MCP server '{serverName.Value}'");
            return 0;
        }

        writer.WriteLine($"MCP server '{serverName.Value}' not found.");
        return 1;
    }

    /// <summary>
    /// Whether a tool key (<c>server/tool</c> or the <c>server__tool</c> alias) belongs to
    /// <paramref name="serverName"/>. Server names may contain <c>/</c> and <c>__</c>, so a key
    /// that starts with <c>git__</c> can belong to the configured server <c>git__x</c>: the
    /// longest configured server name that prefixes the key owns it.
    /// </summary>
    private static bool IsToolOfServer(string key, McpServerName serverName, IEnumerable<string> configuredServers)
        => StartsWithServer(key, serverName.Value)
           && !configuredServers.Any(other => other.Length > serverName.Value.Length && StartsWithServer(key, other));

    private static bool StartsWithServer(string key, string server)
        => key.StartsWith(server + "/", StringComparison.OrdinalIgnoreCase)
           || key.StartsWith(server + "__", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Removes the server's entries from every audience profile: the allow-list, the tool
    /// grants, the approval default, and the per-tool approval overrides. Entries that another
    /// configured server uses are kept. Returns <c>true</c> when anything was removed.
    /// </summary>
    private static bool RemoveServerFromAudienceProfiles(
        Dictionary<string, object> config, McpServerName serverName, string[] configured)
    {
        var profiles = GetSectionOrNull(config, "Tools") is { } tools
            ? GetSectionOrNull(tools, "AudienceProfiles")
            : null;
        if (profiles is null)
            return false;

        var removed = false;
        foreach (var audience in TrustAudiences.All)
        {
            if (GetSectionOrNull(profiles, audience.ToString()) is not { } profile)
                continue;

            // The runtime compares AllowedMcpServers ignoring case, so an entry that differs
            // only by case still names this server, unless another configured server owns it.
            if (profile.TryGetValue("AllowedMcpServers", out var rawAllowed)
                && ConfigFileHelper.DeserializeSection<List<string>>(rawAllowed) is { } allowed
                && allowed.RemoveAll(name => name.Equals(serverName.Value, StringComparison.OrdinalIgnoreCase)
                    && !configured.Any(other => other != serverName.Value
                        && other.Equals(name, StringComparison.OrdinalIgnoreCase))) > 0)
            {
                profile["AllowedMcpServers"] = allowed;
                removed = true;
            }

            removed |= GetSectionOrNull(profile, "McpServerToolGrants") is { } grants
                && ApprovalOverrideKeys.Remove(grants, serverName.Value);

            if (GetSectionOrNull(profile, "ApprovalPolicy") is not { } approvalPolicy)
                continue;

            removed |= GetSectionOrNull(approvalPolicy, "McpServerDefaults") is { } serverDefaults
                && ApprovalOverrideKeys.Remove(serverDefaults, serverName.Value);

            if (GetSectionOrNull(approvalPolicy, "ToolOverrides") is { } toolOverrides)
            {
                var staleKeys = toolOverrides.Keys
                    .Where(key => IsToolOfServer(key, serverName, configured))
                    .ToList();
                foreach (var key in staleKeys)
                    ApprovalOverrideKeys.Remove(toolOverrides, key);

                removed |= staleKeys.Count > 0;
            }
        }

        return removed;
    }

    /// <summary>
    /// Lists the persistent approvals saved for the server's tools in every audience. An
    /// approval is keyed by tool name alone, so it would otherwise authorize whichever server
    /// is later added under the same name. Reading goes through <see cref="ToolApprovalStore"/>,
    /// which also takes the store's lock, so a store that is malformed or locked returns
    /// <c>null</c>. Revoking is left to the caller.
    /// </summary>
    private static List<(TrustAudience Audience, string Tool)>? FindSavedApprovals(
        NetclawPaths paths, McpServerName serverName, string[] configured, out ToolApprovalStore? store)
    {
        store = null;
        if (!File.Exists(paths.ToolApprovalsPath))
            return [];

        store = ApprovalsCommand.CreateStore(paths, TimeProvider.System);
        if (store.TryLoad() is not ApprovalStoreLoadResult.Ready ready)
            return null;

        var found = new List<(TrustAudience, string)>();
        foreach (var audience in TrustAudiences.All)
        {
            if (!ready.Data.Audiences.TryGetValue(audience.ToWireValue(), out var tools))
                continue;

            found.AddRange(tools.Keys
                .Where(tool => IsToolOfServer(tool, serverName, configured))
                .Select(tool => (audience, tool)));
        }

        return found;
    }

    // Only a new name is restricted: 0.27.1 could create servers named "--help", "-x" or
    // "help", and those must stay reachable by the commands that act on an existing server.
    private static bool TryReadNewServerName(string raw, TextWriter writer, out McpServerName serverName)
    {
        serverName = default;
        if (raw.StartsWith('-', StringComparison.Ordinal) || raw == "help")
        {
            writer.WriteLine($"Error: '{raw}' is not a valid server name. A name must not start with '-' and must not be 'help'. "
                + "Run `netclaw mcp --help` for usage.");
            return false;
        }

        // The daemon reads "github:work" as a setting with the name "work" in the server "github".
        if (raw.Contains(':', StringComparison.Ordinal))
        {
            writer.WriteLine($"Error: '{raw}' is not a valid server name. A name must not have a colon.");
            return false;
        }

        serverName = new McpServerName(raw);
        return true;
    }

    /// <summary>
    /// Reads the server name for a subcommand that acts on a configured server. A name that
    /// exists is always honoured, even when it looks like a help flag. Otherwise a help flag
    /// prints usage; <c>--</c> ends the flags so <c>mcp remove -- -x</c> names a server "-x".
    /// Returns <c>false</c> with <paramref name="exitCode"/> set when the caller must stop.
    /// </summary>
    private static bool TryReadExistingServerName(
        string[] args,
        string usage,
        IReadOnlyCollection<string> configuredServers,
        TextWriter writer,
        out McpServerName serverName,
        out int exitCode)
    {
        serverName = default;
        exitCode = 1;
        var nameIndex = args.Length > 2 && args[2] == "--" ? 3 : 2;
        if (args.Length <= nameIndex)
        {
            writer.WriteLine(usage);
            return false;
        }

        var exists = configuredServers.Contains(args[nameIndex], StringComparer.Ordinal);
        if (nameIndex == 2 && HasHelpFlag(args, startIndex: exists ? 3 : 2))
        {
            exitCode = WriteHelp(writer);
            return false;
        }

        serverName = new McpServerName(ConfigFileHelper.ResolveName(configuredServers, args[nameIndex]));
        return true;
    }

    private static string[] ConfiguredServerNames(Dictionary<string, object> config)
        => GetSectionOrNull(config, "McpServers")?.Keys.ToArray() ?? [];

    private static string? ReadString(JsonElement entry, string property)
        => entry.ValueKind is JsonValueKind.Object
           && entry.TryGetKey(property, out var value)
           && value.ValueKind is JsonValueKind.String
            ? value.GetString()
            : null;

    // Reads Enabled the way the configuration binder does: a bool, or text that parses as one.
    private static bool TryReadEnabled(JsonElement entry, out bool enabled)
    {
        enabled = true;
        if (entry.ValueKind is not JsonValueKind.Object || !entry.TryGetKey("Enabled", out var value))
            return true;

        switch (value.ValueKind)
        {
            case JsonValueKind.True:
            case JsonValueKind.False:
                enabled = value.GetBoolean();
                return true;
            case JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed):
                enabled = parsed;
                return true;
            default:
                return false;
        }
    }

    // Re-adding replaces the connection definition and the server's secrets as a whole, so
    // every field the old definition had and the new command line lacks is dropped.
    private static void CollectConnectionChanges(
        JsonElement existing,
        McpServerEntry entry,
        JsonElement existingSecrets,
        bool hasEnv,
        bool hasHeaders,
        bool hasClientSecret,
        List<string> replaced,
        List<string> dropped)
    {
        var current = JsonSerializer.SerializeToElement(entry);
        void Compare(string label, string property)
        {
            // An entry from an older version can spell an absent field as null.
            if (existing.ValueKind is not JsonValueKind.Object
                || !existing.TryGetKey(property, out var before)
                || before.ValueKind is JsonValueKind.Null)
                return;

            if (!current.TryGetProperty(property, out var after) || after.ValueKind is JsonValueKind.Null)
                dropped.Add(label);
            else if (before.GetRawText() != after.GetRawText())
                replaced.Add(label);
        }

        Compare("transport", "Transport");
        Compare("command", "Command");
        Compare("arguments", "Arguments");
        Compare("url", "Url");
        Compare("OAuth client id", "OAuthClientId");
        Compare("OAuth scope", "OAuthScope");

        foreach (var (label, property, supplied) in new[]
                 {
                     ("environment variables", "EnvironmentVariables", hasEnv),
                     ("headers", "Headers", hasHeaders),
                     ("OAuth client secret", "OAuthClientSecret", hasClientSecret),
                 })
        {
            if (existingSecrets.ValueKind is JsonValueKind.Object && existingSecrets.TryGetKey(property, out _))
            {
                if (supplied)
                    replaced.Add(label);
                else
                    dropped.Add(label);
            }
        }
    }

    private static int RunToggle(string[] args, NetclawPaths paths, bool enabled, TextWriter writer)
    {
        var (config, _) = LoadConfigFiles(paths);
        if (!TryReadExistingServerName(
                args,
                $"Usage: netclaw mcp {(enabled ? "enable" : "disable")} <name>",
                ConfiguredServerNames(config),
                writer,
                out var serverName,
                out var exitCode))
            return exitCode;

        var mcpServers = GetSectionOrNull(config, "McpServers");
        if (mcpServers is null || !mcpServers.ContainsKey(serverName.Value))
        {
            writer.WriteLine($"MCP server '{serverName.Value}' not found.");
            return 1;
        }

        // Change only the Enabled key. A rewrite of the whole entry adds a line for each unset field.
        GetOrCreateSection(mcpServers, serverName.Value)[nameof(McpServerEntry.Enabled)] = enabled;

        WriteConfigFile(paths.NetclawConfigPath, config);
        writer.WriteLine($"{(enabled ? "Enabled" : "Disabled")} MCP server '{serverName.Value}'");
        return 0;
    }

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);

    internal static async Task<McpProbeResult> ProbeServerAsync(
        McpServerName serverName, McpServerEntry entry, CancellationToken ct = default)
    {
        if (!entry.Enabled)
            return new McpProbeResult(McpProbeStatus.Disabled, 0, null);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ProbeTimeout);

        try
        {
            await using var client = await CreateOneOffClientAsync(serverName, entry);
            var tools = await client.ListToolsAsync(cancellationToken: timeoutCts.Token);
            return new McpProbeResult(McpProbeStatus.Connected, tools.Count, null);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Unauthorized
            or System.Net.HttpStatusCode.Forbidden)
        {
            // If the server has OAuth config hints, report AwaitingAuth instead of AuthFailed
            if (!string.IsNullOrWhiteSpace(entry.OAuthClientId) || !string.IsNullOrWhiteSpace(entry.OAuthScope))
                return new McpProbeResult(McpProbeStatus.AwaitingAuth, 0, null);

            var statusText = ex.StatusCode switch
            {
                System.Net.HttpStatusCode.Unauthorized => "401 Unauthorized",
                System.Net.HttpStatusCode.Forbidden => "403 Forbidden",
                _ => ex.StatusCode.ToString()
            };
            return new McpProbeResult(McpProbeStatus.AuthFailed, 0, statusText);
        }
        catch (HttpRequestException ex)
        {
            var status = ex.StatusCode is null
                ? "connection failed"
                : $"HTTP {(int)ex.StatusCode.Value} {ex.StatusCode.Value}";
            return new McpProbeResult(McpProbeStatus.Unreachable, 0, status);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new McpProbeResult(McpProbeStatus.Unreachable, 0, "connection timed out");
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            return new McpProbeResult(McpProbeStatus.Unreachable, 0, "connection failed");
        }
    }

    internal static async Task<McpClient> CreateOneOffClientAsync(McpServerName serverName, McpServerEntry entry)
    {
        IClientTransport transport;

        if (entry.Transport is "stdio")
        {
            transport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Command = entry.Command!,
                Arguments = entry.Arguments ?? [],
                EnvironmentVariables = entry.EnvironmentVariables.ToRawNullableValues(StringComparer.OrdinalIgnoreCase),
                Name = serverName.Value,
                ShutdownTimeout = TimeSpan.FromSeconds(10),
            });
        }
        else
        {
            var headers = entry.Headers.ToRawValues(StringComparer.OrdinalIgnoreCase)
                ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!headers.ContainsKey("User-Agent"))
                headers["User-Agent"] = NetclawUserAgent.Value;
            if (!headers.ContainsKey(NetclawUserAgent.ComponentHeader))
                headers[NetclawUserAgent.ComponentHeader] = "mcp-probe";

            var options = new HttpClientTransportOptions
            {
                Endpoint = new Uri(entry.Url!),
                Name = serverName.Value,
                AdditionalHeaders = headers,
                TransportMode = entry.Transport is "sse"
                    ? HttpTransportMode.Sse : HttpTransportMode.AutoDetect,
            };
            transport = new HttpClientTransport(options, McpHttpClientFactory.Shared);
        }

        return await McpClient.CreateAsync(transport, new McpClientOptions
        {
            ClientInfo = new()
            {
                Name = "netclaw",
                Title = "Netclaw",
                Version = BuildInfo.Version,
                WebsiteUrl = "https://netclaw.dev",
                Description = "Open-source autonomous operations agent built on Akka.NET",
            },
        });
    }

    // ── Config file helpers (delegated to ConfigFileHelper) ──

    private static (Dictionary<string, object> config, Dictionary<string, object> secrets)
        LoadConfigFiles(NetclawPaths paths) => ConfigFileHelper.LoadConfigFiles(paths);

    private static Dictionary<string, object> GetOrCreateSection(
        Dictionary<string, object> dict, string key) => ConfigFileHelper.GetOrCreateSection(dict, key);

    private static Dictionary<string, object>? GetSectionOrNull(
        Dictionary<string, object> dict, string key) => ConfigFileHelper.GetSectionOrNull(dict, key);

    private static void WriteConfigFile(string path, Dictionary<string, object> data)
        => ConfigFileHelper.WriteConfigFile(path, data);

    internal static Dictionary<string, McpServerEntry> LoadMcpServers(NetclawPaths paths)
    {
        // Merge netclaw.json and secrets.json McpServers sections
        var result = new Dictionary<string, McpServerEntry>(StringComparer.OrdinalIgnoreCase);
        var config = ConfigFileHelper.LoadJsonDict(paths.NetclawConfigPath, readOnly: true);
        foreach (var (name, raw) in GetSectionOrNull(config, "McpServers") ?? [])
            result[name] = ConfigFileHelper.DeserializeSection<McpServerEntry>(raw) ?? new McpServerEntry();

        // Merge secrets on top
        var secrets = ConfigFileHelper.LoadJsonDict(paths.SecretsPath, readOnly: true);
        if (GetSectionOrNull(secrets, "McpServers") is { } secretServers)
        {
            foreach (var (name, raw) in secretServers)
            {
                if (!result.TryGetValue(name, out var entry))
                    continue;

                var secret = ConfigFileHelper.DeserializeSection<JsonElement>(raw);

                if (secret.TryGetKey("EnvironmentVariables", out var envVars))
                {
                    entry.EnvironmentVariables ??= [];
                    foreach (var ev in envVars.EnumerateObject())
                    {
                        var decrypted = ConfigFileHelper.DecryptIfEncrypted(paths, ev.Value.GetString());
                        entry.EnvironmentVariables[ev.Name] = new SensitiveString(decrypted);
                    }
                }

                if (secret.TryGetKey("Headers", out var hdrs))
                {
                    entry.Headers ??= [];
                    foreach (var h in hdrs.EnumerateObject())
                    {
                        var decrypted = ConfigFileHelper.DecryptIfEncrypted(paths, h.Value.GetString());
                        entry.Headers[h.Name] = new SensitiveString(decrypted);
                    }
                }

                if (secret.TryGetKey("OAuthClientSecret", out var clientSecret))
                {
                    var storedSecret = clientSecret.GetString()
                        ?? throw new InvalidDataException(
                            $"MCP server '{name}' has an invalid OAuthClientSecret value.");
                    var decrypted = ConfigFileHelper.DecryptIfEncrypted(paths, storedSecret);
                    entry.OAuthClientSecret = new SensitiveString(decrypted);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// The netclaw.json form of an MCP server: the fields that have a value. Transport and Enabled
    /// always have one, and Enabled must stay in the file. The Browser Automation editor reads an
    /// entry without it as disabled.
    /// </summary>
    internal static JsonElement SerializeEntry(McpServerEntry entry)
        => JsonSerializer.SerializeToElement(entry, JsonDefaults.IndentedOmitNull);

    private static async Task<int> RunToolsAsync(string[] args, NetclawPaths paths, DaemonApi? daemonApi, TextWriter writer)
    {
        // Parse: netclaw mcp tools <server> [--snapshot] [--audience <name>] [--grant t1,t2] [--revoke t1,t2]
        string? serverNameRaw = null;
        string? audienceFilter = null;
        var snapshot = false;
        List<string>? grantTools = null;
        List<string>? revokeTools = null;

        for (var i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--snapshot":
                    snapshot = true;
                    break;
                case "--audience" when i + 1 < args.Length:
                    audienceFilter = args[++i];
                    break;
                case "--grant" when i + 1 < args.Length:
                    grantTools = [.. args[++i].Split(',').Select(t => t.Trim()).Where(t => t.Length > 0)];
                    break;
                case "--revoke" when i + 1 < args.Length:
                    revokeTools = [.. args[++i].Split(',').Select(t => t.Trim()).Where(t => t.Length > 0)];
                    break;
                case "--help" or "-h":
                    WriteToolsHelp(writer);
                    return 0;
                default:
                    if (serverNameRaw is null && !args[i].StartsWith('-', StringComparison.Ordinal))
                        serverNameRaw = args[i];
                    break;
            }
        }

        if (serverNameRaw is null)
        {
            WriteToolsHelp(writer);
            return 1;
        }

        var serverName = new McpServerName(serverNameRaw);

        // Validate audience name if provided
        TrustAudience? targetAudience = null;
        if (audienceFilter is not null)
        {
            if (!SecurityPolicyDefaults.TryParseAudience(audienceFilter, out var parsed))
            {
                writer.WriteLine($"Error: unknown audience '{audienceFilter}'. Use public, team, or personal.");
                return 1;
            }

            targetAudience = parsed;
        }

        if (daemonApi is null)
        {
            writer.WriteLine("Error: daemon API not available. Is the daemon running?");
            return 1;
        }

        // Get discovered tools from daemon
        List<string> discoveredTools;
        try
        {
            discoveredTools = await daemonApi.GetMcpToolNamesAsync(serverName.Value, CancellationToken.None);
        }
        catch (HttpRequestException)
        {
            writer.WriteLine("Error: could not reach daemon. Is it running?");
            return 1;
        }
        catch (Exception ex)
        {
            writer.WriteLine($"Error: {ex.Message}");
            return 1;
        }

        if (discoveredTools.Count == 0)
        {
            writer.WriteLine($"No tools discovered for server '{serverName.Value}'.");
            writer.WriteLine("The server may be disconnected or have no tools. Check `netclaw mcp list`.");
            return 1;
        }

        // Load audience profiles for grant status. An invalid Tools section stops the command:
        // default profiles here would show, and then save, grants that the daemon does not use.
        ToolAudienceProfiles profiles;
        try
        {
            profiles = ConfigFileHelper.LoadToolConfig(paths).AudienceProfiles;
        }
        catch (Exception ex)
        {
            writer.WriteLine($"Error: could not load the Tools configuration: {ex.Message}");
            return 1;
        }

        // Surgical grant/revoke
        if (grantTools is not null || revokeTools is not null)
        {
            if (targetAudience is null)
            {
                writer.WriteLine("Error: --grant and --revoke require --audience.");
                return 1;
            }

            return RunToolsGrantRevoke(serverName, targetAudience.Value, discoveredTools,
                grantTools, revokeTools, profiles, paths, writer);
        }

        if (snapshot)
            return RunToolsSnapshot(serverName, targetAudience, discoveredTools, profiles, paths, writer);

        return RunToolsList(serverName, targetAudience, discoveredTools, profiles, writer);
    }

    private static void WriteToolsHelp(TextWriter writer)
    {
        writer.WriteLine("Usage: netclaw mcp tools <server> [options]");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  --audience <name>     Filter to a specific audience (public, team, personal)");
        writer.WriteLine("  --snapshot            Populate McpServerToolGrants from currently discovered tools");
        writer.WriteLine("  --grant <tools>       Grant comma-separated tools (requires --audience); also allows the server for that audience");
        writer.WriteLine("  --revoke <tools>      Revoke comma-separated tools (requires --audience)");
        writer.WriteLine();
        writer.WriteLine("Examples:");
        writer.WriteLine("  netclaw mcp tools memorizer                             Show all tools and grants");
        writer.WriteLine("  netclaw mcp tools memorizer --audience team             Show Team grants only");
        writer.WriteLine("  netclaw mcp tools memorizer --snapshot                  Baseline all audiences");
        writer.WriteLine("  netclaw mcp tools memorizer --snapshot --audience team  Baseline Team only");
        writer.WriteLine("  netclaw mcp tools memorizer --grant search_memories,get --audience team");
        writer.WriteLine("  netclaw mcp tools memorizer --revoke delete,archive_memory --audience personal");
    }

    private static int RunToolsList(
        McpServerName serverName, TrustAudience? audienceFilter, List<string> discoveredTools,
        ToolAudienceProfiles profiles, TextWriter writer)
    {
        writer.WriteLine($"Tools for server '{serverName.Value}' ({discoveredTools.Count} discovered):");
        writer.WriteLine();

        var maxNameLen = Math.Max(discoveredTools.Max(t => t.Length), 4);

        if (audienceFilter is { } single)
        {
            // Single audience view
            var profile = ResolveProfile(single, profiles);
            var label = single.ToString();
            writer.Write("  ");
            writer.Write("Tool".PadRight(maxNameLen + 2));
            writer.WriteLine(label);
            writer.Write("  ");
            writer.WriteLine(new string('\u2500', maxNameLen + 2 + label.Length));

            foreach (var tool in discoveredTools)
            {
                var toolName = new ToolName(tool);
                writer.Write("  ");
                writer.Write(tool.PadRight(maxNameLen + 2));
                writer.WriteLine(FormatGrantStatus(serverName, toolName, profile).TrimEnd());
            }
        }
        else
        {
            // All audiences view
            writer.Write("  ");
            writer.Write("Tool".PadRight(maxNameLen + 2));
            writer.Write("Public   Team     Personal");
            writer.WriteLine();
            writer.Write("  ");
            writer.WriteLine(new string('\u2500', maxNameLen + 2 + 26));

            foreach (var tool in discoveredTools)
            {
                var toolName = new ToolName(tool);
                writer.Write("  ");
                writer.Write(tool.PadRight(maxNameLen + 2));
                writer.Write(FormatGrantStatus(serverName, toolName, profiles.Public));
                writer.Write(FormatGrantStatus(serverName, toolName, profiles.Team));
                writer.Write(FormatGrantStatus(serverName, toolName, profiles.Personal));
                writer.WriteLine();
            }
        }

        writer.WriteLine();
        writer.WriteLine("Edit interactively: netclaw mcp permissions");
        return 0;
    }

    private static string FormatGrantStatus(McpServerName serverName, ToolName toolName, ToolAudienceProfile profile)
    {
        if (profile.McpServersMode == ToolProfileMode.All)
        {
            var mode = profile.ApprovalPolicy?.GetEffectiveMode($"{serverName.Value}/{toolName.Value}")
                ?? ToolApprovalMode.Auto;
            return mode == ToolApprovalMode.Deny
                ? "-        "
                : "✱        ";
        }

        if (profile.McpServerToolGrants is null)
            return "\u2731        "; // ✱ = all (no grants configured)

        if (!profile.McpServerToolGrants.TryGetValue(serverName.Value, out var allowedTools))
            return "\u2731        "; // ✱ = server not in grants, all tools pass

        return allowedTools.Contains(toolName.Value, StringComparer.Ordinal)
            ? "\u2713        " // ✓ = granted
            : "-        ";    // - = blocked
    }

    private static int RunToolsSnapshot(
        McpServerName serverName, TrustAudience? targetAudience, List<string> discoveredTools,
        ToolAudienceProfiles profiles, NetclawPaths paths, TextWriter writer)
    {
        var (config, _) = LoadConfigFiles(paths);
        var toolsSection = GetOrCreateSection(config, "Tools");
        var profilesSection = GetOrCreateSection(toolsSection, "AudienceProfiles");

        var audienceNames = targetAudience switch
        {
            TrustAudience.Public => new[] { "Public" },
            TrustAudience.Team => ["Team"],
            TrustAudience.Personal => ["Personal"],
            _ => ["Public", "Team", "Personal"]
        };

        var updated = 0;
        foreach (var audienceName in audienceNames)
        {
            var profile = audienceName switch
            {
                "Public" => profiles.Public,
                "Team" => profiles.Team,
                _ => profiles.Personal
            };

            if (profile.McpServersMode == ToolProfileMode.All)
            {
                if (targetAudience is not null)
                {
                    writer.WriteLine($"The {audienceName} audience uses the All MCP server mode, which does not use tool grants.");
                    writer.WriteLine($"Use `netclaw mcp tools {serverName.Value} --revoke <tools> --audience {audienceName.ToLowerInvariant()}` to disable specific tools.");
                    return 1;
                }

                continue;
            }

            var serverAllowed = profile.AllowedMcpServers.Contains(serverName.Value, StringComparer.OrdinalIgnoreCase);

            if (!serverAllowed)
            {
                if (targetAudience is not null)
                {
                    writer.WriteLine($"Server '{serverName.Value}' is not allowed by the {audienceName} audience profile.");
                    return 1;
                }

                continue;
            }

            ConfigFileHelper.RequireNoColonKey(config, "Tools", "AudienceProfiles", audienceName, "McpServerToolGrants", serverName.Value);
            var audienceSection = GetOrCreateSection(profilesSection, audienceName);
            GetOrCreateSection(audienceSection, "McpServerToolGrants")[serverName.Value] = discoveredTools;
            updated++;
        }

        if (updated == 0)
        {
            writer.WriteLine($"No Allowlist audience permits server '{serverName.Value}'. Nothing to snapshot.");
            return 1;
        }

        WriteConfigFile(paths.NetclawConfigPath, config);
        writer.WriteLine($"Snapshot complete: {discoveredTools.Count} tools from '{serverName.Value}' written to McpServerToolGrants for {updated} audience profile(s).");
        writer.WriteLine("New tools stay hidden from these Allowlist audiences until you update the grants.");
        return 0;
    }

    private static int RunToolsGrantRevoke(
        McpServerName serverName, TrustAudience audience, List<string> discoveredTools,
        List<string>? grantTools, List<string>? revokeTools,
        ToolAudienceProfiles profiles, NetclawPaths paths, TextWriter writer)
    {
        var audienceName = audience switch
        {
            TrustAudience.Public => "Public",
            TrustAudience.Team => "Team",
            _ => "Personal"
        };

        var profile = ResolveProfile(audience, profiles);

        // Validate tool names exist on the server
        var unknownGrants = grantTools?.Except(discoveredTools, StringComparer.Ordinal).ToList() ?? [];
        var unknownRevokes = revokeTools?.Except(discoveredTools, StringComparer.Ordinal).ToList() ?? [];
        if (unknownGrants.Count > 0 || unknownRevokes.Count > 0)
        {
            var unknown = unknownGrants.Concat(unknownRevokes).Distinct().ToList();
            writer.WriteLine($"Error: tool(s) not found on server '{serverName.Value}': {string.Join(", ", unknown)}");
            writer.WriteLine("Use `netclaw mcp tools <server>` to see available tools.");
            return 1;
        }

        if (profile.McpServersMode == ToolProfileMode.All)
        {
            var (allConfig, _) = LoadConfigFiles(paths);
            foreach (var tool in (grantTools ?? []).Concat(revokeTools ?? []))
            {
                ConfigFileHelper.RequireNameWithoutColon(tool, ConfigFileHelper.ToolWithColonAdvice);
                ConfigFileHelper.RequireNoColonKey(allConfig, "Tools", "AudienceProfiles", audienceName, "ApprovalPolicy", "ToolOverrides", $"{serverName.Value}/{tool}");
                ConfigFileHelper.RequireNoColonKey(allConfig, "Tools", "AudienceProfiles", audienceName, "ApprovalPolicy", "ToolOverrides", $"{serverName.Value}__{tool}");
            }

            var allToolsSection = GetOrCreateSection(allConfig, "Tools");
            var allProfilesSection = GetOrCreateSection(allToolsSection, "AudienceProfiles");
            var allAudienceSection = GetOrCreateSection(allProfilesSection, audienceName);
            var approvalPolicy = GetOrCreateSection(allAudienceSection, "ApprovalPolicy");
            var toolOverrides = GetOrCreateSection(approvalPolicy, "ToolOverrides");

            var serverDefaultIsDeny = InheritedServerMode(profile, serverName.Value) == ToolApprovalMode.Deny;

            if (grantTools is not null)
                foreach (var tool in grantTools)
                {
                    var key = $"{serverName.Value}/{tool}";
                    var aliasKey = $"{serverName.Value}__{tool}";
                    if (TryGetExactMcpOverride(profile.ApprovalPolicy, serverName.Value, tool, out var currentMode)
                        && currentMode != ToolApprovalMode.Deny)
                        continue;

                    if (serverDefaultIsDeny)
                        ApprovalOverrideKeys.Set(toolOverrides, key, ToolApprovalMode.Approval.ToString());
                    else
                        ApprovalOverrideKeys.Remove(toolOverrides, key);

                    ApprovalOverrideKeys.Remove(toolOverrides, aliasKey);
                }

            if (revokeTools is not null)
                foreach (var tool in revokeTools)
                {
                    ApprovalOverrideKeys.Set(toolOverrides, $"{serverName.Value}/{tool}", ToolApprovalMode.Deny.ToString());
                    ApprovalOverrideKeys.Remove(toolOverrides, $"{serverName.Value}__{tool}");
                }

            WriteConfigFile(paths.NetclawConfigPath, allConfig);

            var allChanges = new List<string>();
            if (grantTools is { Count: > 0 })
                allChanges.Add($"enabled {grantTools.Count}");
            if (revokeTools is { Count: > 0 })
                allChanges.Add($"disabled {revokeTools.Count}");

            writer.WriteLine(
                $"Updated {audienceName} profile for '{serverName.Value}': {string.Join(", ", allChanges)} tool(s). " +
                "Disabled tools carry a Deny approval override; every other tool inherits the server default.");
            return 0;
        }

        var serverAllowed = profile.AllowedMcpServers.Contains(serverName.Value, StringComparer.OrdinalIgnoreCase);
        var granting = grantTools is { Count: > 0 };

        // A tool grant has no effect while the server is missing from the audience allow-list.
        // --grant allows the server; --revoke never changes the allow-list, so on a server the
        // audience does not allow it has nothing to act on.
        if (!serverAllowed && !granting)
        {
            writer.WriteLine($"Server '{serverName.Value}' is not allowed by the {audienceName} audience profile. Nothing changed.");
            return 1;
        }

        var allowServer = granting && !serverAllowed;

        // Once the server is allowed, an entry that was written while it was not allowed becomes live.
        // The result of the command that allows the server is exactly the tools it names.
        HashSet<string> currentTools;
        List<string> droppedTools = [];
        if (allowServer)
        {
            currentTools = new HashSet<string>(StringComparer.Ordinal);
            if (profile.McpServerToolGrants is { } stale && stale.TryGetValue(serverName.Value, out var staleList))
                droppedTools = staleList.Except(grantTools!, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        }
        else if (profile.McpServerToolGrants is { } existing
            && existing.TryGetValue(serverName.Value, out var currentList))
        {
            currentTools = new HashSet<string>(currentList, StringComparer.Ordinal);
        }
        else
        {
            // A server without a grants entry exposes every tool, so start from all of them.
            currentTools = new HashSet<string>(discoveredTools, StringComparer.Ordinal);
        }

        if (grantTools is not null)
            foreach (var tool in grantTools)
                currentTools.Add(tool);

        if (revokeTools is not null)
            foreach (var tool in revokeTools)
                currentTools.Remove(tool);

        var (config, _) = LoadConfigFiles(paths);
        ConfigFileHelper.RequireNoColonKey(config, "Tools", "AudienceProfiles", audienceName, "McpServerToolGrants", serverName.Value);
        if (allowServer)
            ConfigFileHelper.RequireNoColonKey(config, "Tools", "AudienceProfiles", audienceName, "AllowedMcpServers");

        var toolsSection = GetOrCreateSection(config, "Tools");
        var profilesSection = GetOrCreateSection(toolsSection, "AudienceProfiles");
        var audienceSection = GetOrCreateSection(profilesSection, audienceName);
        var grants = GetOrCreateSection(audienceSection, "McpServerToolGrants");

        grants[serverName.Value] = currentTools.Order(StringComparer.Ordinal).ToList();

        if (allowServer)
            audienceSection["AllowedMcpServers"] =
                new List<string>(profile.AllowedMcpServers) { serverName.Value };

        WriteConfigFile(paths.NetclawConfigPath, config);

        var changes = new List<string>();
        if (granting)
            changes.Add($"granted {grantTools!.Count}");
        if (revokeTools is { Count: > 0 })
            changes.Add($"revoked {revokeTools.Count}");

        writer.WriteLine($"Updated {audienceName} profile for '{serverName.Value}': {string.Join(", ", changes)} tool(s). {currentTools.Count} total granted.");
        if (allowServer)
            writer.WriteLine($"Also allowed server '{serverName.Value}' for {audienceName}.");
        if (droppedTools.Count > 0)
            writer.WriteLine($"Dropped stale grants from before the server was allowed: {string.Join(", ", droppedTools)}.");

        if (granting)
            WriteGrantEffect(serverName, audienceName, grantTools!.Where(currentTools.Contains).Distinct().ToList(), profile.ApprovalPolicy, writer);
        else if (currentTools.Count == 0)
            writer.WriteLine($"No tools remain granted. Server '{serverName.Value}' stays in the {audienceName} AllowedMcpServers list.");
        return 0;
    }

    /// <summary>
    /// Says which of the granted tools the audience can call and how each runs, using the
    /// approval resolution that the authorizer uses. A tool whose mode is Deny stays granted
    /// but is not callable, and the line names the setting to change.
    /// </summary>
    private static void WriteGrantEffect(
        McpServerName serverName, string audienceName, List<string> tools,
        ToolApprovalConfig? policy, TextWriter writer)
    {
        var callable = new List<string>();
        var denied = new List<string>();
        foreach (var tool in tools.Order(StringComparer.Ordinal))
        {
            var mode = policy?.GetEffectiveMode($"{serverName.Value}/{tool}") ?? ToolApprovalMode.Auto;
            if (mode == ToolApprovalMode.Deny)
                denied.Add(tool);
            else
                callable.Add($"{tool} (mode: {mode})");
        }

        if (callable.Count > 0)
            writer.WriteLine($"{audienceName} can now call: {string.Join(", ", callable)}");
        if (denied.Count > 0)
            writer.WriteLine(
                $"Granted, but the {audienceName} approval policy denies {string.Join(", ", denied)}, so it cannot be called. " +
                $"Change ApprovalPolicy.McpServerDefaults.{serverName.Value} (or the tool's ToolOverrides entry) to Approval or Auto.");
    }

    private static ToolAudienceProfile ResolveProfile(TrustAudience audience, ToolAudienceProfiles profiles)
    {
        return audience switch
        {
            TrustAudience.Public => profiles.Public,
            TrustAudience.Team => profiles.Team,
            _ => profiles.Personal
        };
    }

    private static ToolApprovalMode InheritedServerMode(ToolAudienceProfile profile, string serverName)
    {
        var approvalPolicy = profile.ApprovalPolicy;
        if (approvalPolicy is null)
            return ToolApprovalMode.Auto;

        return ApprovalOverrideKeys.TryGetMode(approvalPolicy.McpServerDefaults, serverName, out var serverDefault)
            ? serverDefault
            : approvalPolicy.DefaultMode;
    }

    private static bool TryGetExactMcpOverride(
        ToolApprovalConfig? policy,
        string serverName,
        string toolName,
        out ToolApprovalMode mode)
    {
        if (policy is not null
            && (ApprovalOverrideKeys.TryGetMode(policy.ToolOverrides, $"{serverName}/{toolName}", out mode)
                || ApprovalOverrideKeys.TryGetMode(policy.ToolOverrides, $"{serverName}__{toolName}", out mode)))
            return true;

        mode = default;
        return false;
    }

    private static int WriteHelp(TextWriter writer)
    {
        writer.WriteLine("Usage: netclaw mcp <subcommand>");
        writer.WriteLine();
        writer.WriteLine("Subcommands:");
        writer.WriteLine("  add          Add an MCP server profile (fail-closed by default)");
        writer.WriteLine("  auth         Authorize an OAuth-enabled MCP server");
        writer.WriteLine("  list         List configured MCP servers with daemon-reported status");
        writer.WriteLine("  get          Show details for an MCP server");
        writer.WriteLine("  remove       Remove an MCP server profile");
        writer.WriteLine("  enable       Enable a disabled MCP server");
        writer.WriteLine("  disable      Disable an MCP server without removing it");
        writer.WriteLine("  permissions  Interactively edit per-audience tool grants and approval modes (recommended)");
        writer.WriteLine("  tools        Show or edit per-audience tool grants from the CLI (--snapshot, --grant, --revoke)");
        writer.WriteLine();
        writer.WriteLine("Flags for 'add':");
        writer.WriteLine("  --grant-all  CI escape hatch. Skip the empty-grants writes and leave tool");
        writer.WriteLine("               grants null (legacy \"all pass\" behavior). Approval defaults");
        writer.WriteLine("               (Personal=Auto, Team=Approval, Public=Deny) are still written.");
        writer.WriteLine("  --auth       Start the OAuth flow immediately after adding (HTTP/SSE only).");
        writer.WriteLine("  --client-id  Pre-registered OAuth client ID for servers that do not support");
        writer.WriteLine("               dynamic client registration.");
        writer.WriteLine("  --client-secret  Secret for a pre-registered confidential OAuth client.");
        writer.WriteLine("                   The CLI stores this value in encrypted configuration.");
        writer.WriteLine("                   This option requires --client-id.");
        writer.WriteLine("                   Caution: shell history and process inspection can expose");
        writer.WriteLine("                   this value. Use this option only on a trusted host.");
        writer.WriteLine("  --scope      Space-separated OAuth scopes to request instead of the server default.");
        writer.WriteLine("  --header     HTTP header for HTTP/SSE servers (\"Name: value\"). Repeatable.");
        writer.WriteLine("  --env        Environment variable for stdio servers (KEY=VALUE). Repeatable.");
        writer.WriteLine();
        writer.WriteLine("On add, HTTP/SSE servers without an Authorization header print a hint to run");
        writer.WriteLine("`netclaw mcp auth` first. The daemon detects OAuth requirements at auth time.");
        writer.WriteLine();
        writer.WriteLine("OAuth redirect URI:");
        writer.WriteLine("  The daemon receives the OAuth callback at this URI:");
        writer.WriteLine("    http://127.0.0.1:<Daemon.Port>/api/mcp/oauth/callback   (default port 5199)");
        writer.WriteLine("  A pre-registered client (--client-id) must list this exact URI at the provider.");
        writer.WriteLine("  Use 127.0.0.1, not localhost. `netclaw mcp auth` prints the URI that it sends.");
        writer.WriteLine("  On a remote host, the browser cannot load the callback. Copy the URL from the");
        writer.WriteLine("  address bar and paste it at the `netclaw mcp auth` prompt.");
        writer.WriteLine();
        writer.WriteLine("Examples:");
        writer.WriteLine("  netclaw mcp add --transport stdio memorizer -- npx -y @memorizer/mcp-server");
        writer.WriteLine("  netclaw mcp add --transport http --header \"Authorization: Bearer tok-...\" myapi https://api.example.com/mcp");
        writer.WriteLine("  netclaw mcp add --transport http --client-id CLIENT_ID --client-secret CLIENT_SECRET confidential https://mcp.example.com");
        writer.WriteLine("  netclaw mcp add --transport http textforge https://textforge.net/mcp");
        writer.WriteLine("  netclaw mcp add --grant-all --transport stdio trusted -- /usr/local/bin/trusted");
        writer.WriteLine("  netclaw mcp auth forge");
        writer.WriteLine("  netclaw mcp list");
        writer.WriteLine("  netclaw mcp permissions                                    # interactive TUI editor");
        writer.WriteLine("  netclaw mcp tools memorizer                                # read-only CLI view");
        writer.WriteLine("  netclaw mcp tools memorizer --snapshot --audience team");
        writer.WriteLine("  netclaw mcp tools memorizer --grant search_memories,get --audience team");
        return 0;
    }
}
