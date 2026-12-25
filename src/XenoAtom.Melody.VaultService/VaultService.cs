// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using XenoAtom.Melody.Probe;

namespace XenoAtom.Melody.VaultService;

/// <summary>Has a password, as a service that signs in somewhere. Nobody gets the text from it.</summary>
[MelodyService("test.vault")]
[ServiceLimits(MemoryMiB = 128)]
internal sealed class VaultService(VaultSettings settings, ServiceContext context) : IVault
{
    private VaultSettings _settings = settings;

    public Task<VaultState> GetAsync(CancellationToken cancellationToken) => Task.FromResult(new VaultState(Environment.ProcessId, _settings.Account, _settings.Place, Describe(_settings.Password),
        _settings.Networks.ToDictionary(static network => network.Key, static network => Describe(network.Value.Password)), context.SettingsSaved.IsCompletedSuccessfully));

    public Task<SettingProblem[]> MoveAsync(string place, string? id, string? failure, CancellationToken cancellationToken) =>
        context.ChangeSettingsAsync<VaultSettings>(new ServiceSettingsChange(SettingEdit.Set("place", place)) { Id = id, Reason = "The vault moves." }, (changed, _) =>
        {
            if (failure is not null) throw new InvalidOperationException(failure);
            _settings = changed;
            return Task.CompletedTask;
        });

    public Task FailAsync(string how, CancellationToken cancellationToken)
    {
        // The text is in the registers or on the stack of the thread that ends the process.
        string text = _settings.Password?.Reveal() ?? "";
        switch (how)
        {
            case "crash": Marshal.WriteByte(0x7FFF_0000 + text.Length, (byte)text[0]); break;
            case "throw": new Thread(() => throw new InvalidOperationException($"The vault was asked to throw, with a password of {text.Length} characters.")).UnsafeStart(); break; // Nobody catches it.
            default: throw new ArgumentException($"The vault does not know '{how}'.", nameof(how));
        }
        return Task.CompletedTask;
    }

    private static string? Describe(Secret? password) => password is null ? null : password.IsLost ? "lost" : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(password.Reveal())));
}
