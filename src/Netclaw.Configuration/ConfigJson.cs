// -----------------------------------------------------------------------
// <copyright file="ConfigJson.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Netclaw.Configuration;

/// <summary>Parses netclaw.json and secrets.json for the code that reads or edits the file itself.</summary>
public static class ConfigJson
{
    private static readonly JsonNodeOptions AnyLetterCase = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// Parses a configuration object the way the configuration provider reads it: a key has no letter
    /// case. A write to <c>McpServers</c> thus goes to an existing <c>mcpServers</c>. Two spellings of one
    /// section are joined, and a null or empty value gives way to a value with content. Two values for one
    /// setting are an error, as they are for the provider.
    /// </summary>
    /// <exception cref="JsonException">The text is not a JSON object, or it gives two values to one setting.</exception>
    public static JsonObject Parse(string json, JsonDocumentOptions options = default)
    {
        using var document = JsonDocument.Parse(json, options);
        return Join(document.RootElement, path: null) as JsonObject
            ?? throw new JsonException("The top-level value must be a JSON object.");
    }

    private static JsonNode? Join(JsonElement element, string? path)
    {
        if (element.ValueKind is JsonValueKind.Array)
            return new JsonArray([.. element.EnumerateArray().Select((item, index) => Join(item, $"{path}:{index}"))]);
        if (element.ValueKind is not JsonValueKind.Object)
            return JsonSerializer.SerializeToNode(element);

        var result = new JsonObject(AnyLetterCase);
        foreach (var property in element.EnumerateObject())
        {
            var propertyPath = path is null ? property.Name : $"{path}:{property.Name}";
            Add(result, property.Name, Join(property.Value, propertyPath), propertyPath);
        }

        return result;
    }

    private static void Add(JsonObject target, string key, JsonNode? value, string path)
    {
        if (target.TryAdd(key, value))
            return;

        var current = target[key];
        if (current is JsonObject section && value is JsonObject other)
        {
            foreach (var (childKey, child) in other)
                Add(section, childKey, child?.DeepClone(), $"{path}:{childKey}");
        }
        else if (IsEmpty(current) && IsSection(value))
        {
            target[key] = value;
        }
        else if (!IsEmpty(value) || !IsSection(current))
        {
            throw new JsonException($"A duplicate key '{path}' was found.");
        }
    }

    // An empty object, an empty array and a null hold no setting, so the provider accepts them beside a section.
    private static bool IsEmpty(JsonNode? node) => node is null or JsonObject { Count: 0 } or JsonArray { Count: 0 };

    private static bool IsSection(JsonNode? node) => node is null or JsonObject or JsonArray;
}
