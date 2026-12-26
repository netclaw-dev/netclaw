// -----------------------------------------------------------------------
// <copyright file="ConfigJson.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace Netclaw.Configuration;

/// <summary>Netclaw refused a change of a configuration file, and the file is as it was.</summary>
/// <remarks>It is an <see cref="IOException"/>, because each screen shows that as a failed save.</remarks>
public sealed class ConfigWriteRefusedException(string message) : IOException(message);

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

    /// <summary>
    /// Parses secrets.json for an edit, with each provider and webhook in the nested form. An older
    /// <c>netclaw secrets set</c> wrote <c>"Providers:my:ApiKey"</c>. The daemon reads both forms as one setting, so
    /// an edit of the provider <c>my</c> must change, move, or delete that key too. The root sections with names of
    /// their own, such as the OAuth tokens of the MCP servers, stay as they are.
    /// </summary>
    /// <exception cref="JsonException">The text is not a JSON object, or it gives two values to one setting.</exception>
    public static JsonObject ParseSecrets(string json, JsonDocumentOptions options = default)
        => Nest(Nest(Parse(json, options), "Providers"), "Notifications");

    private static JsonObject Nest(JsonObject root, string section)
    {
        var element = JsonSerializer.SerializeToElement(root);
        if (FindColonKey(element, [section], insideValue: true) is null)
            return root;

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in element.EnumerateObject())
            {
                var names = property.Name.Split(':');
                if (names[0].Equals(section, StringComparison.OrdinalIgnoreCase))
                    WriteNested(writer, property, names);
                else
                    property.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        try
        {
            // The writer repeats a section for each key with a colon, and the parser joins them.
            return Parse(Encoding.UTF8.GetString(stream.ToArray()));
        }
        catch (JsonException)
        {
            // One setting has a value in both forms, or a key such as "Webhooks:0" stands beside the list "Webhooks".
            // The caller repairs the file or refuses it.
            return root;
        }
    }

    private static void WriteNested(Utf8JsonWriter writer, JsonProperty property, string[] names)
    {
        foreach (var section in names[..^1])
            writer.WriteStartObject(section);

        writer.WritePropertyName(names[^1]);
        if (property.Value.ValueKind is JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var child in property.Value.EnumerateObject())
            {
                // In "lab:a100": {...}, the full text is the name of a provider, and the commands find it by that name.
                WriteNested(writer, child, child.Value.ValueKind is JsonValueKind.Object ? [child.Name] : child.Name.Split(':'));
            }

            writer.WriteEndObject();
        }
        else
        {
            property.Value.WriteTo(writer);
        }

        foreach (var _ in names[..^1])
            writer.WriteEndObject();
    }

    /// <summary>Reads a text the way the daemon reads the file.</summary>
    public static IConfiguration Load(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return new ConfigurationBuilder().AddJsonStream(stream).Build();
    }

    /// <summary>The reason why the daemon cannot load a text, or null when it can.</summary>
    public static string? FindLoadError(string json)
    {
        try
        {
            Load(json);
            return null;
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or JsonException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Refuses a new text that the daemon cannot load. The daemon also reads a key with a colon, such as
    /// <c>"Daemon:Port"</c>, and a nested value beside it is a duplicate.
    /// </summary>
    public static void RequireLoads(string json, string fileName)
    {
        if (FindLoadError(json) is { } error)
            throw new ConfigWriteRefusedException($"The new {fileName} would not load: {error} The file is unchanged.");
    }

    /// <summary>
    /// Finds a key with a colon that sets the value at <paramref name="path"/> or a value below it, such as
    /// <c>"AllowedChannelIds:0"</c> for the list <c>AllowedChannelIds</c>. An edit of the nested value does not
    /// change it, so the daemon would keep the old value. A key inside the nested value at the path counts only
    /// with <paramref name="insideValue"/>.
    /// </summary>
    public static string? FindColonKey(JsonElement root, IReadOnlyList<string> path, bool insideValue = false)
        => FindColonKey(root, path, 0, colonKey: null, insideValue);

    private static string? FindColonKey(JsonElement value, IReadOnlyList<string> path, int depth, string? colonKey, bool insideValue)
    {
        if (depth >= path.Count && (colonKey is not null || !insideValue))
            return colonKey;
        if (value.ValueKind is JsonValueKind.Array)
            return value.EnumerateArray().Select(item => FindColonKey(item, path, depth + 1, colonKey, insideValue)).FirstOrDefault(static key => key is not null);
        if (value.ValueKind is not JsonValueKind.Object)
            return null;

        foreach (var property in value.EnumerateObject())
        {
            var names = property.Name.Split(':');
            if (names.Zip(path.Skip(depth)).Any(static pair => !pair.First.Equals(pair.Second, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (FindColonKey(property.Value, path, depth + names.Length, names.Length > 1 ? property.Name : colonKey, insideValue) is { } found)
                return found;
        }

        return null;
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

    // An empty object, an empty array, an empty text and a null hold no setting, so the provider accepts them beside a section.
    private static bool IsEmpty(JsonNode? node)
        => node is null or JsonObject { Count: 0 } or JsonArray { Count: 0 }
           || (node.GetValueKind() is JsonValueKind.String && node.GetValue<string>().Length == 0);

    private static bool IsSection(JsonNode? node) => node is null or JsonObject or JsonArray;
}
