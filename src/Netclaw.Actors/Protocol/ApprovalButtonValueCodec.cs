// -----------------------------------------------------------------------
// <copyright file="ApprovalButtonValueCodec.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Configuration;

namespace Netclaw.Actors.Protocol;

/// <summary>
/// Encodes and decodes the pipe-delimited value embedded in approval button
/// custom IDs / values. Used by both Slack and Discord channel adapters.
/// Format: <c>callId|optionKey|requesterSenderId</c>
/// </summary>
/// <remarks>
/// The call ID is the only field that identifies the prompt, so a value always holds the full call ID. The requester
/// sender ID is information only. No requester check reads it: the binding and the session check the click against the
/// requester that they stored with the prompt.
/// </remarks>
public static class ApprovalButtonValueCodec
{
    /// <summary>Makes the value of one button.</summary>
    /// <param name="callId">The call ID of the prompt.</param>
    /// <param name="optionKey">The option that the button selects.</param>
    /// <param name="requesterSenderId">The requester of the prompt, or <c>null</c> when the value does not hold it.</param>
    /// <param name="maxLength">The longest value that the platform of the channel accepts.</param>
    /// <exception cref="ArgumentException">
    /// The value does not fit <paramref name="maxLength"/>, or a field contains the delimiter. The codec never cuts a
    /// field: a cut call ID matches no open prompt, so the button cannot work.
    /// </exception>
    public static string Encode(string callId, string optionKey, string? requesterSenderId, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(callId);
        ArgumentNullException.ThrowIfNull(optionKey);
        if (callId.Contains('|', StringComparison.Ordinal))
            throw new ArgumentException("callId must not contain the pipe delimiter '|'.", nameof(callId));
        if (optionKey.Contains('|', StringComparison.Ordinal))
            throw new ArgumentException("optionKey must not contain the pipe delimiter '|'.", nameof(optionKey));

        var value = $"{callId}|{optionKey}|{requesterSenderId}";
        if (value.Length > maxLength)
            throw new ArgumentException(
                $"The approval button value for call '{callId}' has {value.Length} characters. The channel permits {maxLength}.",
                nameof(callId));
        return value;
    }

    /// <summary>
    /// Whether <paramref name="approvingSenderId"/> is allowed to approve a request
    /// with the given requester identity. VerifiedAutomation requests can be approved by anyone.
    /// </summary>
    public static bool CanApprove(
        PrincipalClassification? requesterPrincipal,
        string? requesterSenderId,
        string approvingSenderId)
    {
        if (requesterPrincipal is PrincipalClassification.VerifiedAutomation)
            return true;
        if (string.IsNullOrWhiteSpace(requesterSenderId))
            return true;
        return string.Equals(requesterSenderId, approvingSenderId, StringComparison.Ordinal);
    }

    public static bool TryDecode(string? value, out string? callId, out string? selectedKey, out string? requesterSenderId)
    {
        callId = null;
        selectedKey = null;
        requesterSenderId = null;

        if (string.IsNullOrWhiteSpace(value))
            return false;

        var parts = value.Split('|');
        if (parts.Length < 2)
            return false;

        callId = string.IsNullOrWhiteSpace(parts[0]) ? null : parts[0];
        selectedKey = string.IsNullOrWhiteSpace(parts[1]) ? null : parts[1];
        requesterSenderId = parts.Length > 2 && !string.IsNullOrWhiteSpace(parts[2])
            ? parts[2]
            : null;
        return callId is not null && selectedKey is not null;
    }
}
