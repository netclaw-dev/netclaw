// -----------------------------------------------------------------------
// <copyright file="SearchSectionSpec.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Configuration;

namespace Netclaw.Cli.Tui.Config;

/// <summary>
/// Authoritative editor contract for the Search workflow. This is intentionally limited to
/// editor semantics and persisted-file behavior; runtime config loading continues to bind from
/// IConfiguration using the existing netclaw.json + secrets.json + environment overlay.
/// </summary>
internal sealed class SearchSectionSpec
{
    private static readonly string BackendPath = ConfigValueMetadataProvider.Get<SearchConfig>(nameof(SearchConfig.Backend)).Key;
    private static readonly string BraveApiKeyPath = ConfigValueMetadataProvider.Get<SearchConfig>(nameof(SearchConfig.BraveApiKey)).Key;
    private static readonly string SearXngEndpointPath = ConfigValueMetadataProvider.Get<SearchConfig>(nameof(SearchConfig.SearXngEndpoint)).Key;

    internal IReadOnlyList<ProjectedConfigField> Fields { get; } =
    [
        new(
            Path: BackendPath,
            Label: "Backend",
            Widget: ConfigFieldWidget.EnumSelection,
            Placeholder: null),
        new(
            Path: BraveApiKeyPath,
            Label: "Brave API key",
            Widget: ConfigFieldWidget.PasswordInput,
            Placeholder: "Enter Brave Search API key..."),
        new(
            Path: SearXngEndpointPath,
            Label: "SearXng instance URL",
            Widget: ConfigFieldWidget.TextInput,
            Placeholder: "https://search.example.com")
    ];

    internal ProjectedConfigField? GetProviderField(SearchEditorModel model)
        => model.Backend switch
        {
            SearchBackend.Brave => GetField(BraveApiKeyPath),
            SearchBackend.SearXng => GetField(SearXngEndpointPath),
            _ => null,
        };

    internal string GetProviderDescription(string backend)
        => backend switch
        {
            "brave" => "Brave Search requires an API key and is usually more reliable than DuckDuckGo.",
            "searxng" => "SearXNG uses your own endpoint URL and supports self-hosted search.",
            _ => "DuckDuckGo works without setup, but may hit bot detection.",
        };

    internal string GetEntryTitle(ProjectedConfigField field)
        => field.Path switch
        {
            var path when path == BraveApiKeyPath
                => "Brave Search requires an API key.",
            _ => "Enter the base URL of your SearXNG instance.",
        };

    internal string GetEntryHint(ProjectedConfigField field, SearchEditorModel model)
        => field.Path switch
        {
            var path when path == BraveApiKeyPath
                && model.Brave.HasPersistedApiKey
                => "Stored in secrets.json. Leave blank to keep the existing key. Press Enter to validate and save.",
            var path when path == BraveApiKeyPath
                => "Stored in secrets.json. Press Enter to validate and save.",
            _ => "Netclaw will validate the URL and probe it on Enter.",
        };

    internal string GetValidatingMessage(SearchEditorModel model)
        => model.Backend switch
        {
            SearchBackend.Brave => "Probing Brave Search",
            SearchBackend.SearXng => "Probing SearXNG instance",
            _ => "Validating DuckDuckGo configuration",
        };

    internal string GetSavedMessage(SearchEditorModel model)
        => $"✔ {GetBackendLabel(model.Backend)} validated and saved.";

    internal string GetSavedNextStepText()
        => "Press Enter to return to Settings Areas or Esc to review Search backends.";

    internal string GetBackendLabel(SearchBackend backend)
        => backend switch
        {
            SearchBackend.Brave => "Brave",
            SearchBackend.SearXng => "SearXng (self-hosted)",
            _ => "DuckDuckGo",
        };

    private ProjectedConfigField GetField(string path)
        => Fields.First(field => string.Equals(field.Path, path, StringComparison.Ordinal));
}
