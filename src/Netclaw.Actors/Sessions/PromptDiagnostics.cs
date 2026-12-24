// -----------------------------------------------------------------------
// <copyright file="PromptDiagnostics.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using Microsoft.Extensions.AI;
using Netclaw.Configuration;

namespace Netclaw.Actors.Sessions;

/// <summary>One actor owns this comparison. Retain only process-local fingerprints and lengths.</summary>
internal sealed class PromptDiagnostics
{
    private readonly record struct Part(string Component, int Fingerprint, long Characters);
    private List<Part>? _previous;

    internal sealed record Sample(Dictionary<string, int> Tokens, int PrefixTokens, string Change);

    internal Sample Measure(IReadOnlyList<ChatMessage> messages, IReadOnlyList<AITool> tools,
        ChatMessage? context)
    {
        var parts = new List<Part>(messages.Count + tools.Count);
        foreach (var tool in tools)
        {
            var schema = tool is AIFunctionDeclaration function && function.JsonSchema.ValueKind != JsonValueKind.Undefined
                ? function.JsonSchema.GetRawText() : string.Empty;
            parts.Add(new Part("tools", HashCode.Combine(tool.Name, tool.Description, schema),
                tool.Name.Length + (tool.Description?.Length ?? 0) + schema.Length));
        }

        var lastUser = -1;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role == ChatRole.User &&
                !messages[i].Text.StartsWith(SessionState.SystemNudgePrefix, StringComparison.Ordinal))
            {
                lastUser = i;
                break;
            }
        }

        var sizes = new Dictionary<string, long>();
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            var component = ReferenceEquals(message, context) ? "context"
                : message.Role == ChatRole.System ? "identity"
                : message.Role == ChatRole.Tool ? "tool_results"
                : i == lastUser ? "user" : "history";
            parts.Add(Describe(message, component));
        }

        long prefix = 0;
        foreach (var part in parts)
            sizes[part.Component] = sizes.GetValueOrDefault(part.Component) + part.Characters;

        var matched = 0;
        foreach (var part in parts)
        {
            // A previous user input becomes history. Its label can change without a content change.
            if (_previous is not null && matched < _previous.Count &&
                part.Fingerprint == _previous[matched].Fingerprint && part.Characters == _previous[matched].Characters)
            {
                prefix += part.Characters;
                matched++;
            }
            else
            {
                break;
            }
        }

        var change = _previous is null ? "first"
            : matched == _previous.Count ? (matched == parts.Count ? "same" : "append")
            : matched == parts.Count ? "truncated"
            : _previous[matched].Component == "tools" ? "tools" : parts[matched].Component;
        _previous = parts;
        return new Sample(sizes.ToDictionary(pair => pair.Key, pair => PromptTokenEstimate.FromCharacters(pair.Value)),
            PromptTokenEstimate.FromCharacters(prefix), change);
    }

    private static Part Describe(ChatMessage message, string component)
    {
        var hash = new HashCode();
        hash.Add(message.Role);
        long characters = 0;
        void Add(string? value)
        {
            hash.Add(value, StringComparer.Ordinal);
            characters += value?.Length ?? 0;
        }

        foreach (var item in message.Contents)
        {
            hash.Add(item.GetType());
            switch (item)
            {
                case TextContent text:
                    Add(text.Text);
                    break;
                case FunctionCallContent call:
                    Add(call.CallId);
                    Add(call.Name);
                    Add(JsonSerializer.Serialize(call.Arguments));
                    break;
                case FunctionResultContent result:
                    Add(result.CallId);
                    Add(result.Result as string ?? JsonSerializer.Serialize(result.Result));
                    break;
                case DataContent media:
                    Add(media.MediaType);
                    hash.AddBytes(media.Data.Span);
                    characters += PromptTokenEstimate.MediaCharacters(media.Data.Length);
                    break;
            }
        }
        return new Part(component, hash.ToHashCode(), characters);
    }
}
