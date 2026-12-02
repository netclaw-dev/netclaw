// -----------------------------------------------------------------------
// <copyright file="ConfigCommand.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Configuration;

namespace Netclaw.Cli.Config;

internal static class ConfigCommand
{
    internal const string MissingConfigMessage = "No configuration found. Run `netclaw init` first.";

    // The subcommands that ask the daemon for the source report. ConfigSourceCommand runs them.
    // The names are here because this file owns the netclaw config subcommand names, and
    // CliCommandReferenceTests reads them from this file.
    internal const string ShowSubcommand = "show";
    internal const string GetSubcommand = "get";

    /// <summary>
    /// Runs <c>netclaw config</c> with arguments. Returns false when the caller must open the
    /// dashboard: no argument was given and the install has a config. Any argument is a help
    /// request or a subcommand that this call has already run.
    /// </summary>
    public static bool Handle(string[] args, NetclawPaths paths, out int exitCode, TextWriter? output = null, TextWriter? error = null)
    {
        exitCode = Run(args, paths, output, error);
        return exitCode != 0 || args.Length > 1;
    }

    public static int Run(string[] args, NetclawPaths paths, TextWriter? output = null, TextWriter? error = null)
    {
        var writer = output ?? Console.Out;
        var errorWriter = error ?? Console.Error;

        if (args.Length > 1 && CliArgsParser.IsHelpToken(args[1]))
            return WriteHelp(writer);

        if (args.Length > 1 && args[1] == "retention")
            return RetentionCommand.Run(args[2..], paths, writer, errorWriter);

        if (args.Length > 1)
        {
            writer.WriteLine("Usage: netclaw config");
            writer.WriteLine("Run `netclaw config --help` for details.");
            return 1;
        }

        if (!File.Exists(paths.NetclawConfigPath))
        {
            errorWriter.WriteLine(MissingConfigMessage);
            return 1;
        }

        return 0;
    }

    private static int WriteHelp(TextWriter writer)
    {
        writer.WriteLine("Usage: netclaw config");
        writer.WriteLine("       netclaw config show [--json]");
        writer.WriteLine("       netclaw config get <key> [--json]");
        writer.WriteLine("       netclaw config retention [--logs-days <days>]");
        writer.WriteLine();
        writer.WriteLine("Launch the main post-install settings dashboard.");
        writer.WriteLine("Use `netclaw init` for bootstrap setup on a new install.");
        writer.WriteLine();
        writer.WriteLine("Subcommands:");
        writer.WriteLine("  show        List each key the daemon uses and the layer that sets it. The daemon must run.");
        writer.WriteLine("  get         Show one key and the layer that sets it. The daemon must run.");
        writer.WriteLine("  retention   Show or set how long the daemon keeps data (`netclaw config retention --help`).");
        return 0;
    }
}
