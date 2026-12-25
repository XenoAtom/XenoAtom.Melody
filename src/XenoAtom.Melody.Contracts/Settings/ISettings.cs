// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Contracts;

/// <summary>
/// The settings of the services and of the machine itself: which ones there are, what counts now and why, and how to change them. System offers it. A change of settings that can cut the connection or the screen goes back by
/// itself when nobody confirms it.
/// </summary>
/// <remarks>
/// A client chooses the id of a request before it sends it: 128 random bits as 32 hexadecimal digits in lower case. After a lost connection, it sends the same request again, or follows the id.
/// System starts one change only.
/// </remarks>
[MelodyContract("melody.settings", 1, Json = typeof(SettingsJson))]
public interface ISettings
{
    /// <summary>Lists the groups of settings of the machine and of all services, also of those that do not run. It has no values.</summary>
    /// <param name="after">The name of the last group of the page before, or <see langword="null"/> for the first page.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The next groups, sorted by their name. An empty page ends the list.</returns>
    [Idempotent]
    Task<SettingsGroup[]> ListAsync(string? after = null, CancellationToken cancellationToken = default);

    /// <summary>Describes the settings of a group. The call fails with <see cref="JsonRpcErrorCodes.NotFound"/> when no service of the machine has the group.</summary>
    /// <param name="group">The name of the group, such as <c>melody.network</c>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A JSON Schema with the type, the limits, the default and the description of each setting. An old setting has <c>x-replaced-by</c> with the name of the newer one, and only this one can change.</returns>
    [Idempotent]
    Task<string> DescribeAsync(string group, CancellationToken cancellationToken = default);

    /// <summary>Finds settings by words of their name or of their description. What fits to an old setting finds the newer one that replaces it. It has no values.</summary>
    /// <param name="words">The words, with spaces between them. A setting has to have all of them, also as parts of other words.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>At most 20 settings, the best ones first.</returns>
    [Idempotent]
    Task<SettingMatch[]> SearchAsync(string words, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives the values of a group now, then again each time something of it changes. A slow reader misses some states, but never the last one. The stream fails with
    /// <see cref="JsonRpcErrorCodes.NotFound"/> when no service of the machine has the group, and with <see cref="SettingsErrorCodes.OldRevision"/> when the group belongs to another owner than at the
    /// beginning, for example after the installation of a package with the same name.
    /// </summary>
    /// <param name="group">The name of the group.</param>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The states.</returns>
    [Idempotent]
    [RequiresPermission("read", PermissionLevel.Sensitive)]
    IAsyncEnumerable<SettingsState> WatchAsync(string group, CancellationToken cancellationToken = default);

    /// <summary>Gives the versions of what this machine sets for a group, the current one first.</summary>
    /// <param name="group">The name of the group.</param>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The current version and at most ten earlier ones, without their values.</returns>
    [RequiresPermission("read", PermissionLevel.Sensitive)]
    IAsyncEnumerable<SettingsRevision> GetHistoryAsync(string group, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks a change without making it. A service that runs checks the values too. The call fails with <see cref="SettingsErrorCodes.Hidden"/> when the kernel command line would hide the change, and
    /// with <see cref="SettingsErrorCodes.Busy"/> while the service still checks other values.
    /// </summary>
    /// <param name="group">The name of the group.</param>
    /// <param name="edits">The change: at most 64 edits, which count together.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What is wrong with it, or nothing.</returns>
    [Idempotent]
    [RequiresPermission("read", PermissionLevel.Sensitive)]
    Task<SettingProblem[]> CheckAsync(string group, SettingEdit[] edits, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes what this machine sets for a group. System checks the change, answers, and then tries the new values in the service. It saves them only when they work, and after
    /// <see cref="ConfirmAsync"/> when the group needs that. <see cref="WatchChangeAsync"/> follows the change. It goes on without the connection of the caller.
    /// </summary>
    /// <remarks>
    /// The call also needs the permission <c>melody.settings/read</c>. It fails with <see cref="SettingsErrorCodes.OldRevision"/> when <see cref="SettingsRequest.View"/> is not the latest one, with
    /// <see cref="SettingsErrorCodes.Busy"/> while System changes something else, with <see cref="SettingsErrorCodes.Hidden"/> when the kernel command line would hide the change, with
    /// <see cref="SettingsErrorCodes.NeedsPerson"/> when only a person can allow it, and with <see cref="JsonRpcErrorCodes.WrongState"/> when the machine cannot try or save it now.
    /// </remarks>
    /// <param name="request">The change.</param>
    /// <param name="cancellationToken">Stops to wait for the answer. The change goes on.</param>
    /// <returns>What is wrong with the change. Then nothing has happened. An empty answer means that the change has begun, and not that it is saved.</returns>
    [RequiresPermission("change", PermissionLevel.Restricted)]
    Task<SettingProblem[]> ChangeAsync(SettingsRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets passwords that a person has just typed, together with other edits of the same group. No other method accepts the text of a password, and none gives it. It works and fails as <see cref="ChangeAsync"/>, and with
    /// <see cref="JsonRpcErrorCodes.WrongState"/> when the service cannot have a password now, or the caller runs with the diagnostics of .NET, so that others can read its memory.
    /// </summary>
    /// <remarks>
    /// System saves the text, and gives it only to the service, at its start. Everybody else sees whether there is one. A program must not send a password that it has from anywhere else than from a person, and must not
    /// repeat the text in a message, in a log or in its own files.
    /// </remarks>
    /// <param name="request">The change.</param>
    /// <param name="cancellationToken">Stops to wait for the answer. The change goes on.</param>
    /// <returns>What is wrong with the change, without the text of a password. Then nothing has happened.</returns>
    [RequiresPermission("change", PermissionLevel.Restricted)]
    Task<SettingProblem[]> SetPasswordsAsync(PasswordsRequest request, CancellationToken cancellationToken = default);

    /// <summary>Brings all that this machine has set in an earlier version back, as a new change. It works and fails as <see cref="ChangeAsync"/>.</summary>
    /// <param name="request">The version.</param>
    /// <param name="cancellationToken">Stops to wait for the answer. The change goes on.</param>
    /// <returns>What is wrong with the earlier values now. Then nothing has happened.</returns>
    [RequiresPermission("change", PermissionLevel.Restricted)]
    Task<SettingProblem[]> UndoAsync(UndoRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces all that this machine sets for a group, for example with what another machine has set. It works and fails as <see cref="ChangeAsync"/>. Unlike an edit, it can also bring the old name of a setting back.
    /// </summary>
    /// <param name="request">All that this machine sets then.</param>
    /// <param name="cancellationToken">Stops to wait for the answer. The change goes on.</param>
    /// <returns>What is wrong with the values. Then nothing has happened.</returns>
    [RequiresPermission("change", PermissionLevel.Restricted)]
    Task<SettingProblem[]> ApplyAsync(ApplyRequest request, CancellationToken cancellationToken = default);

    /// <summary>Shows what <see cref="ApplyAsync"/> would change without starting a trial. A running service checks the values. A preview needs only read permission and does not reserve the change.</summary>
    /// <exception cref="XenoAtom.JsonRpc.JsonRpcException">The group is missing, on trial, unavailable for changes or changed during the preview. The caller may also lack read permission.</exception>
    /// <param name="group">The name of the group.</param>
    /// <param name="overrides">All that this machine would set, as in <see cref="ApplyRequest.Overrides"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What would change, or what is wrong with the values.</returns>
    [Idempotent]
    [RequiresPermission("read", PermissionLevel.Sensitive)]
    Task<SettingsPreview> PreviewAsync(string group, string overrides, CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks a person to allow a change. Nothing changes before that. The call also needs the permission <c>melody.settings/read</c>. It fails as <see cref="ChangeAsync"/>, and with
    /// <see cref="JsonRpcErrorCodes.Exhausted"/> when the caller has an open question already, or when too many wait.
    /// </summary>
    /// <param name="request">The change. Its id lets the caller follow the question and what comes of it, but not confirm it.</param>
    /// <param name="cancellationToken">Stops to wait for the answer. The question stays.</param>
    /// <returns>What is wrong with the change. Then nobody is asked.</returns>
    [RequiresPermission("propose", PermissionLevel.Sensitive)]
    Task<SettingProblem[]> ProposeAsync(SettingsRequest request, CancellationToken cancellationToken = default);

    /// <summary>Asks a person to allow the return to an earlier version. It works and fails as <see cref="ProposeAsync"/>.</summary>
    /// <param name="request">The version.</param>
    /// <param name="cancellationToken">Stops to wait for the answer. The question stays.</param>
    /// <returns>What is wrong with the earlier values now. Then nobody is asked.</returns>
    [RequiresPermission("propose", PermissionLevel.Sensitive)]
    Task<SettingProblem[]> ProposeUndoAsync(UndoRequest request, CancellationToken cancellationToken = default);

    /// <summary>Asks a person to allow the replacement of all that this machine sets for a group. It works and fails as <see cref="ProposeAsync"/>.</summary>
    /// <param name="request">All that this machine sets then.</param>
    /// <param name="cancellationToken">Stops to wait for the answer. The question stays.</param>
    /// <returns>What is wrong with the values. Then nobody is asked.</returns>
    [RequiresPermission("propose", PermissionLevel.Sensitive)]
    Task<SettingProblem[]> ProposeApplyAsync(ApplyRequest request, CancellationToken cancellationToken = default);

    /// <summary>Gives the open questions now, then again each time one comes or goes. The call also needs the permission <c>melody.settings/read</c>.</summary>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>All open questions each time, the oldest first.</returns>
    [Idempotent]
    [RequiresPermission("change", PermissionLevel.Restricted)]
    IAsyncEnumerable<SettingsProposal[]> WatchProposalsAsync(CancellationToken cancellationToken = default);

    /// <summary>Gets a question with everything that a person needs to decide. The call also needs the permission <c>melody.settings/read</c>. It fails with <see cref="JsonRpcErrorCodes.NotFound"/> when the question is not open any more.</summary>
    /// <param name="proposal">The number of the question.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The question. System has written all of it, except <see cref="SettingsQuestion.Reason"/>.</returns>
    [Idempotent]
    [RequiresPermission("change", PermissionLevel.Restricted)]
    Task<SettingsQuestion> GetProposalAsync(int proposal, CancellationToken cancellationToken = default);

    /// <summary>
    /// Allows a change after a person has seen the question. Then the change runs as after <see cref="ChangeAsync"/>, and the caller confirms it. The call also needs the permission
    /// <c>melody.settings/read</c>. Nobody can allow a change that the same program, or the same paired PC, has asked for: this fails with <see cref="JsonRpcErrorCodes.Denied"/>.
    /// </summary>
    /// <param name="proposal">The number of the question.</param>
    /// <param name="view"><see cref="SettingsQuestion.View"/> of the question that the person has seen.</param>
    /// <param name="id">A new id for this change, as <see cref="SettingsRequest.Id"/>.</param>
    /// <param name="cancellationToken">Stops to wait for the answer. The change goes on.</param>
    /// <returns>What is wrong with the change. Then nothing has happened.</returns>
    [RequiresPermission("change", PermissionLevel.Restricted)]
    Task<SettingProblem[]> AllowAsync(int proposal, string view, string id, CancellationToken cancellationToken = default);

    /// <summary>Refuses a change after a person has seen the question. It needs and fails as <see cref="AllowAsync"/>.</summary>
    /// <param name="proposal">The number of the question.</param>
    /// <param name="view"><see cref="SettingsQuestion.View"/> of the question that the person has seen.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the question is closed.</returns>
    [RequiresPermission("change", PermissionLevel.Restricted)]
    Task RefuseAsync(int proposal, string view, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives the state of a change or of a question now, then each time it changes, and ends with it. It can be called again after a lost connection, also after the end. Only the client that has sent the
    /// request can follow it, with the permissions that the request needed. For everybody else, and when System does not know the id, the stream fails with <see cref="JsonRpcErrorCodes.NotFound"/>.
    /// A change that a service makes in its own settings is the only exception: whoever knows its id can follow and confirm it, without a permission.
    /// </summary>
    /// <param name="id">The id of the request.</param>
    /// <param name="cancellationToken">Ends the stream. The change goes on.</param>
    /// <returns>The states. The last one has another <see cref="SettingsChange.Result"/> than <see cref="SettingsResult.Running"/>.</returns>
    [Idempotent]
    IAsyncEnumerable<SettingsChange> WatchChangeAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Tells System that the new values work: the client reaches the machine over a new connection, or a person sees the screen. Then System saves them. Only the client that has started or allowed the
    /// change can do it. A second call does nothing. The call fails with <see cref="JsonRpcErrorCodes.NotFound"/> as <see cref="WatchChangeAsync"/>, with <see cref="JsonRpcErrorCodes.WrongState"/>
    /// while <see cref="SettingsChange.NeedsConfirmation"/> is not true yet, and with <see cref="SettingsErrorCodes.Undone"/> when it comes too late.
    /// </summary>
    /// <param name="id">The id of the change.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when System knows it. <see cref="WatchChangeAsync"/> tells when the values are saved.</returns>
    Task ConfirmAsync(string id, CancellationToken cancellationToken = default);
}

/// <summary>The codes of <see cref="JsonRpcException.Code"/> that <see cref="ISettings"/> has besides those of <see cref="JsonRpcErrorCodes"/>.</summary>
public static class SettingsErrorCodes
{
    /// <summary>System changes something else now. The message tells what.</summary>
    public const int Busy = 1;

    /// <summary>The values are not those that the client has read. It has to read them again.</summary>
    public const int OldRevision = 2;

    /// <summary>The kernel command line sets the same, so the change would have no effect until a start without it.</summary>
    public const int Hidden = 3;

    /// <summary>The change makes the machine less safe. Only a person can allow it, after <see cref="ISettings.ProposeAsync"/>.</summary>
    public const int NeedsPerson = 4;

    /// <summary>The change is undone already.</summary>
    public const int Undone = 5;
}

/// <summary>The values of <see cref="SettingsChange.Result"/>. Later versions can have others.</summary>
public static class SettingsResult
{
    /// <summary>It has not ended.</summary>
    public const string Running = "running";

    /// <summary>The new values are saved.</summary>
    public const string Saved = "saved";

    /// <summary>The saved values from before count again. <see cref="SettingsChange.Error"/> says why, and also when the service does not work with them any more.</summary>
    public const string Undone = "undone";

    /// <summary>A person has refused it.</summary>
    public const string Refused = "refused";

    /// <summary>The question has ended without an answer.</summary>
    public const string Expired = "expired";
}

/// <summary>A change of a group.</summary>
/// <param name="Id">The id that the client has chosen, see <see cref="ISettings"/>.</param>
/// <param name="Group">The name of the group.</param>
/// <param name="View"><see cref="SettingsState.View"/> of the values that the client has read.</param>
/// <param name="Edits">The change: at most 64 edits, which count together.</param>
/// <param name="Reason">Why, for the history: one line of at most 200 characters, or <see langword="null"/>.</param>
public sealed record SettingsRequest(string Id, string Group, string View, SettingEdit[] Edits, string? Reason = null);

/// <summary>A change of a group with passwords that a person has typed.</summary>
/// <param name="Id">The id that the client has chosen, see <see cref="ISettings"/>. A request with another text needs another id: System does not compare the texts.</param>
/// <param name="Group">The name of the group.</param>
/// <param name="View"><see cref="SettingsState.View"/> of the values that the client has read.</param>
/// <param name="Edits">What else changes, such as the other members of a new entry. It can be empty. They have no password.</param>
/// <param name="Passwords">The passwords, at least one. They count after the edits. Together, there are at most 64.</param>
/// <param name="Reason">Why, for the history: one line of at most 200 characters, or <see langword="null"/>.</param>
public sealed record PasswordsRequest(string Id, string Group, string View, SettingEdit[] Edits, SettingPassword[] Passwords, string? Reason = null);

/// <summary>The text of a password, on its way to System.</summary>
/// <param name="Path">The setting, such as <c>password</c>, or <c>networks/home/password</c> for a member of an entry.</param>
/// <param name="Text">The text, which has at least one character.</param>
public sealed record SettingPassword(string Path, string Text)
{
    /// <summary>Gets the path. The text is not in the result, so a message or a log does not have it by mistake.</summary>
    /// <returns>The path.</returns>
    public override string ToString() => Path;
}

/// <summary>The return to an earlier version of what this machine sets.</summary>
/// <param name="Id">The id that the client has chosen, see <see cref="ISettings"/>.</param>
/// <param name="Group">The name of the group.</param>
/// <param name="View"><see cref="SettingsState.View"/> of the values that the client has read.</param>
/// <param name="Earlier"><see cref="SettingsRevision.Revision"/> of the earlier version.</param>
/// <param name="Reason">Why, for the history: one line of at most 200 characters, or <see langword="null"/>.</param>
public sealed record UndoRequest(string Id, string Group, string View, int Earlier, string? Reason = null);

/// <summary>The replacement of all that this machine sets for a group.</summary>
/// <param name="Id">The id that the client has chosen, see <see cref="ISettings"/>.</param>
/// <param name="Group">The name of the group.</param>
/// <param name="View"><see cref="SettingsState.View"/> of the values that the client has read.</param>
/// <param name="Overrides">All that this machine sets then, as a JSON object like <see cref="SettingsState.Overrides"/>. What it does not have is reset. <c>{ "$secret": true }</c> says that the present password stays. This is
/// only possible as long as it belongs to the same values. A new password needs <see cref="ISettings.SetPasswordsAsync"/>.</param>
/// <param name="Reason">Why, for the history: one line of at most 200 characters, or <see langword="null"/>.</param>
public sealed record ApplyRequest(string Id, string Group, string View, string Overrides, string? Reason = null);

/// <summary>What <see cref="ISettings.ApplyAsync"/> would do.</summary>
/// <param name="Problems">What is wrong with the values. Then nothing would change.</param>
/// <param name="Changes">What would change. It is empty when this machine sets the same already.</param>
public sealed record SettingsPreview(SettingProblem[] Problems, SettingDifference[] Changes);

/// <summary>A group of settings: what is checked, tried and undone together.</summary>
/// <param name="Name">Its name: the id of the service, or this id and one more word.</param>
/// <param name="Service">The id of the service that has it. The group <c>melody.machine</c> belongs to System, and has its own name here.</param>
/// <param name="Description">What it is for.</param>
/// <param name="Risk">What a wrong value can break, as the name of a <see cref="SettingRisk"/>, such as <c>LosesConnection</c>. Later versions can have others.</param>
/// <param name="IsLive">Whether a change needs no restart of the service.</param>
public sealed record SettingsGroup(string Name, string Service, string Description, string Risk, bool IsLive);

/// <summary>A setting that <see cref="ISettings.SearchAsync"/> has found.</summary>
/// <param name="Group">The name of its group.</param>
/// <param name="Path">Its path. A <c>*</c> stands for the key of an entry, as in <c>cards/*/address</c>.</param>
/// <param name="Description">What it is for. When the words fit to an old setting, it also names this one.</param>
public sealed record SettingMatch(string Group, string Path, string Description);

/// <summary>What counts for a group now.</summary>
/// <param name="Group">The name of the group.</param>
/// <param name="Revision">The saved version of what this machine sets, or 0 when it has saved nothing.</param>
/// <param name="View">The name of this state, for a change. It has another one as soon as something changes, and after a restart of System.</param>
/// <param name="Overrides">What this machine has saved, as a JSON object. An entry that it removes is <see langword="null"/>. It can have more than what counts, such as a value of another version of the service.
/// A password is <c>{ "$secret": true }</c>, or <c>{ "$secret": false }</c> when it was set and cannot be used any more. Nobody can read its text.</param>
/// <param name="Values">Each value that counts, also the defaults. An old setting is not among them. The newer one that replaces it has the converted value and the source of the old one, and is missing until the service has converted this.</param>
/// <param name="Problems">What somebody has set and what does not count, with the reason. An empty path is about the whole group.</param>
/// <param name="Trial">The change that is tried now, or <see langword="null"/>. <paramref name="Overrides"/> still has what is saved. <paramref name="Values"/> has the values on trial, and the saved ones again as soon as the change is undone.</param>
/// <param name="Notice">Something else that a person has to know, such as why nothing can be changed now, or that a value comes from an old setting. <see langword="null"/> when there is nothing.</param>
/// <param name="IsUncertain">Whether this machine can have saved something else than <paramref name="Overrides"/>, for example because its file is damaged and an earlier version counts. <paramref name="Problems"/> tells why. It is <see langword="false"/> when the values are known and only do not count.</param>
/// <param name="IsReadOnly">Whether System refuses each new value now, so a client need not ask a person for one. <paramref name="Notice"/> or <paramref name="Problems"/> tells why. In the rescue mode, a reset is still possible.
/// A group with the risk <c>WeakensSecurity</c> is not read-only, because a person can allow a change of it. Nor is a group that is uncertain after a failure of the disk: the next change that somebody tries reads the disk again.</param>
/// <param name="NoPasswords">Why the service of the group cannot have a password, although the group has a setting for one, or <see langword="null"/>.</param>
public sealed record SettingsState(string Group, int Revision, string View, string Overrides, SettingValue[] Values, SettingProblem[] Problems, SettingsTrial? Trial = null, string? Notice = null, bool IsUncertain = false,
    bool IsReadOnly = false, string? NoPasswords = null);

/// <summary>A value of a setting.</summary>
/// <param name="Path">The path, such as <c>nameServers</c>, or <c>cards/52:54:00:12:34:56/address</c> for a member of an entry.</param>
/// <param name="Value">The value in JSON. A password is there as in <see cref="SettingsState.Overrides"/>.</param>
/// <param name="Source">
/// Who sets it: <c>default</c> is the service itself, <c>image</c> the image, <c>machine</c> a change on this machine, and <c>command-line</c> the kernel parameter <c>melody.set</c>. The later one of
/// these wins. Later versions can have others.
/// </param>
public sealed record SettingValue(string Path, string Value, string Source);

/// <summary>A change that is tried now.</summary>
/// <param name="By">The service that has asked for it, such as <c>melody.devlink</c>.</param>
/// <param name="For">For whom it has asked, such as the name of a PC, or <see langword="null"/>.</param>
/// <param name="Reason">The reason in the words of the one who has asked, or <see langword="null"/>.</param>
/// <param name="SecondsLeft">After how many seconds the present step ends at the latest. Without a confirmation, the old values then come back.</param>
public sealed record SettingsTrial(string By, string? For, string? Reason, int SecondsLeft);

/// <summary>An open question to a person, in short.</summary>
/// <param name="Number">Its number. System uses each one only once until its next start.</param>
/// <param name="By">The service that asks.</param>
/// <param name="For">For whom it asks, such as the name of a PC, or <see langword="null"/>.</param>
/// <param name="Group">The name of the group.</param>
/// <param name="Risk">What a wrong value can break, as in <see cref="SettingsGroup.Risk"/>.</param>
public sealed record SettingsProposal(int Number, string By, string? For, string Group, string Risk);

/// <summary>An open question to a person, with everything that would change.</summary>
/// <param name="Proposal">Who asks for what.</param>
/// <param name="View">The name of what the person sees, for the answer.</param>
/// <param name="Reason">The reason in the words of the one who asks, or <see langword="null"/>. System has not checked it.</param>
/// <param name="Changes">What would change.</param>
public sealed record SettingsQuestion(SettingsProposal Proposal, string View, string? Reason, SettingDifference[] Changes);

/// <summary>What a change does to one setting.</summary>
/// <param name="Path">The path of the setting, or of an entry.</param>
/// <param name="Description">What the setting is for, in the words of its service.</param>
/// <param name="Action"><c>set</c>, <c>remove</c> or <c>reset</c>, as the names of <see cref="SettingEditKind"/>.</param>
/// <param name="Before">What counts now, or <see langword="null"/> when there is nothing.</param>
/// <param name="After">What would count then, or <see langword="null"/> when there would be nothing.</param>
/// <param name="OverrideBefore">What this machine sets now in JSON, or <see langword="null"/> when it sets nothing.</param>
/// <param name="OverrideAfter">What this machine would set then in JSON, or <see langword="null"/> when it would set nothing.</param>
public sealed record SettingDifference(string Path, string Description, string Action, SettingValue? Before, SettingValue? After, string? OverrideBefore, string? OverrideAfter);

/// <summary>The state of a change or of a question.</summary>
/// <param name="Result">How it ended: a value of <see cref="SettingsResult"/>.</param>
/// <param name="Step">What System does now, or did last, for people, such as <c>starting</c>. Later versions can have others.</param>
/// <param name="NeedsConfirmation">Whether System waits for <see cref="ISettings.ConfirmAsync"/> now.</param>
/// <param name="SecondsLeft">After how many seconds this step ends at the latest, or <see langword="null"/>.</param>
/// <param name="Revision">The version that is saved, after the end.</param>
/// <param name="Proposal">The number of the question, or <see langword="null"/> for a change without one.</param>
/// <param name="Error">Why the change is undone, also when the old values do not work any more, or <see langword="null"/>.</param>
/// <param name="Notice">Something else that a person has to know, such as when a value counts later, or <see langword="null"/>.</param>
public sealed record SettingsChange(string Result, string Step, bool NeedsConfirmation = false, int? SecondsLeft = null, int? Revision = null, int? Proposal = null, string? Error = null, string? Notice = null);

/// <summary>A version of what this machine sets for a group.</summary>
/// <param name="Revision">Its number, for <see cref="UndoRequest.Earlier"/>. The version 0 is from before the first change.</param>
/// <param name="Time">When it was saved.</param>
/// <param name="By">The service that has asked for it.</param>
/// <param name="For">For whom it has asked, such as the name of a PC, or <see langword="null"/>.</param>
/// <param name="Reason">The reason in the words of the one who has asked, or <see langword="null"/>.</param>
/// <param name="Changed">The paths that are different from the version before it. When there are many, only the names of the settings. The oldest version has none, because the one before it is gone.</param>
/// <param name="AllowedBy">Who has allowed it for a person, or <see langword="null"/> when nobody was asked.</param>
public sealed record SettingsRevision(int Revision, DateTimeOffset Time, string By, string? For, string? Reason, string[] Changed, string? AllowedBy = null);

/// <summary>The types of <see cref="ISettings"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(SettingsGroup[]))]
[JsonSerializable(typeof(SettingMatch[]))]
[JsonSerializable(typeof(SettingsState))]
[JsonSerializable(typeof(SettingsRevision))]
[JsonSerializable(typeof(SettingEdit[]))]
[JsonSerializable(typeof(SettingProblem[]))]
[JsonSerializable(typeof(SettingsRequest))]
[JsonSerializable(typeof(PasswordsRequest))]
[JsonSerializable(typeof(UndoRequest))]
[JsonSerializable(typeof(ApplyRequest))]
[JsonSerializable(typeof(SettingsPreview))]
[JsonSerializable(typeof(SettingsProposal[]))]
[JsonSerializable(typeof(SettingsQuestion))]
[JsonSerializable(typeof(SettingsChange))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
public sealed partial class SettingsJson : JsonSerializerContext;
