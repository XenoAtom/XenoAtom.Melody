// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Probe;

/// <summary>A service that the image trusts with a password. The tests look for its text everywhere else.</summary>
[MelodyContract("test.vault", 1, Json = typeof(ProbeJson))]
public interface IVault
{
    /// <summary>Tells what the process has, without the text of a password.</summary>
    [Idempotent]
    Task<VaultState> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>Has the service change one of its own settings.</summary>
    /// <param name="place">The new value of <c>place</c>.</param>
    /// <param name="id">The id of the change that the caller has chosen, or <see langword="null"/>.</param>
    /// <param name="failure">Why the service cannot use the new value, or <see langword="null"/> when it does.</param>
    /// <param name="cancellationToken">Ends the call. The change goes on.</param>
    /// <returns>What is wrong with the value.</returns>
    Task<SettingProblem[]> MoveAsync(string place, string? id = null, string? failure = null, CancellationToken cancellationToken = default);

    /// <summary>Ends the process while it uses the password. There is no answer.</summary>
    /// <param name="how"><c>crash</c> or <c>throw</c>.</param>
    /// <param name="cancellationToken">Not used, because there is no answer.</param>
    [OneWay]
    Task FailAsync(string how, CancellationToken cancellationToken = default);
}

/// <summary>What the process of the vault has.</summary>
/// <param name="ProcessId">The id of the process.</param>
/// <param name="Account">The account.</param>
/// <param name="Place">Where the vault is.</param>
/// <param name="Password">The SHA-256 of the password in UTF-8, <c>lost</c>, or <see langword="null"/> when there is none.</param>
/// <param name="Networks">The same for each network.</param>
/// <param name="IsSaved">Whether the settings of the process are saved.</param>
public sealed record VaultState(int ProcessId, string Account, string Place, string? Password, Dictionary<string, string?> Networks, bool IsSaved);
