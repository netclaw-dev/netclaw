// -----------------------------------------------------------------------
// <copyright file="DaemonConfigurationSources.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;

namespace Netclaw.Configuration;

/// <summary>The configuration sources the daemon and the CLI both read, and how a failure to read them is worded.</summary>
public static class DaemonConfigurationSources
{
    /// <summary>
    /// Adds the daemon configuration sources. A later source overrides an earlier source:
    /// netclaw.json, then secrets.json, then <c>NETCLAW_*</c> environment variables.
    /// </summary>
    public static IConfigurationBuilder AddNetclawDaemonSources(this IConfigurationBuilder builder, NetclawPaths paths)
        => AddNetclawDaemonSources(builder, paths, new NetclawConfigurationLayers());

    /// <summary>
    /// Adds the daemon configuration sources and records their providers in <paramref name="layers"/>.
    /// </summary>
    public static IConfigurationBuilder AddNetclawDaemonSources(
        this IConfigurationBuilder builder, NetclawPaths paths, NetclawConfigurationLayers layers)
        => AddOverlays(
            builder.Add(layers.Track(CreateJsonFileSource(paths.NetclawConfigPath), ConfigValueSource.File)),
            paths,
            layers);

    /// <summary>
    /// Adds captured netclaw.json bytes, then the canonical overlays. A null stream means the optional file is absent.
    /// ConfigurationManager consumes the stream immediately; other builders need it until Build completes.
    /// </summary>
    public static IConfigurationBuilder AddNetclawDaemonSources(
        this IConfigurationBuilder builder, NetclawPaths paths, Stream? netclawJson)
        => AddNetclawDaemonSources(builder, paths, netclawJson, new NetclawConfigurationLayers());

    /// <summary>
    /// Adds captured netclaw.json bytes and the canonical overlays, and records their providers in
    /// <paramref name="layers"/>.
    /// </summary>
    public static IConfigurationBuilder AddNetclawDaemonSources(
        this IConfigurationBuilder builder, NetclawPaths paths, Stream? netclawJson, NetclawConfigurationLayers layers)
    {
        if (netclawJson is not null)
        {
            try
            {
                builder.Add(layers.Track(new JsonStreamConfigurationSource { Stream = netclawJson }, ConfigValueSource.File));
            }
            catch (Exception ex) when (ex is FormatException or JsonException)
            {
                throw new InvalidDataException($"Failed to load configuration from file '{paths.NetclawConfigPath}'.", ex);
            }
        }

        return AddOverlays(builder, paths, layers);
    }

    private static IConfigurationBuilder AddOverlays(IConfigurationBuilder builder, NetclawPaths paths, NetclawConfigurationLayers layers) =>
        builder
            .Add(layers.Track(CreateJsonFileSource(paths.SecretsPath), ConfigValueSource.Secrets))
            .Add(layers.Track(
                new EnvironmentVariablesConfigurationSource { Prefix = NetclawEnvironmentVariables.Prefix },
                ConfigValueSource.Environment));

    /// <summary>Adds an optional file but rejects a link with a missing target.</summary>
    public static IConfigurationBuilder AddNetclawJsonFile(this IConfigurationBuilder builder, string file)
        => builder.Add(CreateJsonFileSource(file));

    // The same source that AddJsonFile creates. A link with a missing target is not optional.
    private static JsonConfigurationSource CreateJsonFileSource(string file)
    {
        var source = new JsonConfigurationSource
        {
            Path = file,
            Optional = new FileInfo(file).LinkTarget is null,
            ReloadOnChange = false,
        };
        source.ResolveFileProvider();
        return source;
    }

    /// <summary>
    /// One line for a netclaw.json or secrets.json that the JSON provider could not load:
    /// <c>Couldn't read &lt;file&gt;: &lt;reason&gt;</c>. The provider wraps the cause in
    /// <see cref="InvalidDataException"/> and <see cref="FormatException"/>; the innermost message
    /// says what is wrong, with line and position for a parse error.
    /// </summary>
    public static string DescribeLoadFailure(Exception ex)
    {
        var file = "netclaw.json or secrets.json";
        for (var e = ex; e is not null; e = e.InnerException)
        {
            const string prefix = "Failed to load configuration from file '";
            if (e is InvalidDataException && e.Message.StartsWith(prefix, StringComparison.Ordinal)
                && e.Message.IndexOf('\'', prefix.Length, StringComparison.Ordinal) is var end and > 0)
            {
                file = Path.GetFileName(e.Message[prefix.Length..end]);
                break;
            }
        }

        return DescribeLoadFailure(file, ex);
    }

    public static string DescribeLoadFailure(string file, Exception ex)
    {
        while (ex is InvalidDataException or FormatException && ex.InnerException is { } inner)
            ex = inner;

        var reason = ex.Message;
        var lineEnd = reason.IndexOfAny(['\r', '\n']);
        return $"Couldn't read {file}: {(lineEnd < 0 ? reason : reason[..lineEnd])}";
    }
}
