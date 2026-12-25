// -----------------------------------------------------------------------
// <copyright file="ChildConsentPause.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Actors.Channels;
using Netclaw.Actors.Sessions.Handlers;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Sessions;

/// <summary>
/// The one rule that decides which input the child consent pause holds (durable-child-consent-wait, design D5).
/// The drain path and the recovery path use it.
/// </summary>
internal static class ChildConsentPause
{
    // <child-consent-predicate>
    // Security boundary (child consent pause, design D5). While the pause applies, it holds automated input and child
    // result notices. It never holds a person input or an UntrustedExternal input. It never holds an approval notice,
    // because the notice tells the model the state of the pause. A webhook that names the notice kind is not a notice
    // (TurnContext.IsChildConsentNotice), so the pause holds it as automation. The caller parses the recorded
    // authority first, and an input with a damaged authority never comes here.
    public static bool Holds(TurnContext authority, bool isChildNotice)
        => isChildNotice
           || (SessionToolWorkflow.IsAutomation(authority.RequesterPrincipal) && !authority.IsChildConsentNotice);
    // </child-consent-predicate>

    /// <summary>
    /// The one pause filter of the recovery queue and the restart resume. An input with a damaged authority record is in
    /// neither list. The caller logs it, and it stays pending.
    /// </summary>
    public static (IReadOnlyList<InputAdmitted> Held, IReadOnlyList<InputAdmitted> Free, IReadOnlyList<InputAdmitted> Damaged)
        Split(IEnumerable<InputAdmitted> inputs)
    {
        var (valid, damaged) = SessionInputFlow.SplitByAuthority(inputs);
        var held = valid.ToLookup(static pair => Holds(pair.Authority, isChildNotice: pair.Input.ChildNotice is not null),
            static pair => pair.Input);
        return ([.. held[true]], [.. held[false]], damaged);
    }
}
