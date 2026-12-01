// -----------------------------------------------------------------------
// <copyright file="NetclawConfigurationLayers.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;

namespace Netclaw.Configuration;

/// <summary>The configuration layer that supplies a value.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ConfigValueSource>))]
public enum ConfigValueSource
{
    /// <summary>netclaw.json.</summary>
    File,

    /// <summary>secrets.json.</summary>
    Secrets,

    /// <summary>A <c>NETCLAW_</c> environment variable of the daemon process.</summary>
    Environment,

    /// <summary>A provider that the host adds and Netclaw does not own, such as appsettings.</summary>
    Host,
}

/// <summary>
/// Records which <see cref="IConfigurationProvider"/> instances are the netclaw.json, secrets.json,
/// and <c>NETCLAW_</c> environment layers. The daemon adds netclaw.json as captured bytes, so a
/// file path cannot identify that provider. Thus each Netclaw source records the provider that it
/// builds.
/// </summary>
public sealed class NetclawConfigurationLayers
{
    private readonly Lock _gate = new();
    private readonly List<(IConfigurationProvider Provider, ConfigValueSource Layer)> _providers = [];

    /// <summary>Wraps <paramref name="source"/> so that the provider it builds counts as <paramref name="layer"/>.</summary>
    internal IConfigurationSource Track(IConfigurationSource source, ConfigValueSource layer)
        => new TrackedSource(source, layer, this);

    /// <summary>
    /// The layer of <paramref name="provider"/>. A provider that no Netclaw source built is
    /// <see cref="ConfigValueSource.Host"/>.
    /// </summary>
    public ConfigValueSource Classify(IConfigurationProvider provider)
    {
        lock (_gate)
        {
            foreach (var (candidate, layer) in _providers)
            {
                if (ReferenceEquals(candidate, provider))
                    return layer;
            }
        }

        return ConfigValueSource.Host;
    }

    private void Record(IConfigurationProvider provider, ConfigValueSource layer)
    {
        lock (_gate)
            _providers.Add((provider, layer));
    }

    // The wrapper returns the inner provider unchanged, so the configuration behaves as before.
    private sealed class TrackedSource(IConfigurationSource inner, ConfigValueSource layer, NetclawConfigurationLayers owner)
        : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder)
        {
            var provider = inner.Build(builder);
            owner.Record(provider, layer);
            return provider;
        }
    }
}
