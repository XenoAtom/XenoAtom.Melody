// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using XenoAtom.Logging;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>A new password. Its text stays in the memory until the change ends.</summary>
/// <param name="Path">The setting.</param>
/// <param name="BelongsTo">What it is for, see <see cref="SecretPlace.GetBinding"/>.</param>
/// <param name="Text">The text, which a person has typed.</param>
internal sealed record NewSecret(string Path, string BelongsTo, string Text)
{
    /// <summary>Gets the text as a string of JSON, as the file and the message for the service have it.</summary>
    internal byte[] GetJson() => [(byte)'"', .. JsonEncodedText.Encode(Text).EncodedUtf8Bytes, (byte)'"'];

    // A record would write the text too.
    public override string ToString() => Path;
}

/// <summary>What System remembers of a password. It is not the text.</summary>
/// <param name="Path">The setting.</param>
/// <param name="BelongsTo">What it is for, see <see cref="SecretPlace.GetBinding"/>.</param>
/// <param name="Size">The bytes of the text in the message that the service gets at its start.</param>
internal sealed record StoredSecret(string Path, string BelongsTo, int Size);

/// <summary>The passwords of a group that System can use, by their numbers and without their texts.</summary>
/// <param name="last">The highest number that was ever used for the group.</param>
/// <param name="secrets">The passwords.</param>
/// <param name="problem">Why passwords can be missing, in a sentence for a person, or <see langword="null"/>.</param>
internal sealed class StoredSecrets(int last, IReadOnlyDictionary<int, StoredSecret> secrets, string? problem)
{
    /// <summary>Gets what a group without any password has.</summary>
    internal static StoredSecrets Empty { get; } = new(0, new Dictionary<int, StoredSecret>(), null);

    /// <summary>Gets the highest number that was ever used for the group. A new password gets a higher one, so an earlier version of the settings never names a password that came after it.</summary>
    internal int Last => last;

    /// <summary>Gets why passwords can be missing, or <see langword="null"/>.</summary>
    internal string? Problem => problem;

    /// <summary>Gets the numbers for which System has a text.</summary>
    internal IEnumerable<int> Numbers => secrets.Keys;

    /// <summary>Gets whether System has a text for a setting, whatever number the settings name.</summary>
    /// <param name="path">The setting.</param>
    internal bool HasPath(string path) => secrets.Values.Any(secret => secret.Path == path);

    /// <summary>Adds the passwords of a change that nobody has saved yet.</summary>
    /// <param name="added">The passwords, by their new numbers.</param>
    internal StoredSecrets With(IReadOnlyDictionary<int, NewSecret> added)
    {
        if (added.Count == 0) return this;
        var all = new Dictionary<int, StoredSecret>(secrets);
        foreach ((int number, NewSecret secret) in added) all.Add(number, new StoredSecret(secret.Path, secret.BelongsTo, GetSize(secret.GetJson())));
        return new StoredSecrets(Math.Max(last, added.Keys.Max()), all, problem);
    }

    /// <summary>Tells that nobody gets a password now, although System can have them.</summary>
    /// <param name="reason">Why, in a sentence for a person.</param>
    internal StoredSecrets Withhold(string reason) => new(last, new Dictionary<int, StoredSecret>(), reason);

    /// <summary>Finds a password.</summary>
    internal StoredSecret? Find(int number) => secrets.GetValueOrDefault(number);

    /// <summary>Finds the size of a password in the message for the service, or 0 without it.</summary>
    internal int GetSize(int number) => secrets.GetValueOrDefault(number)?.Size ?? 0;

    /// <summary>Finds out why a password cannot be used where the settings name it.</summary>
    /// <param name="place">Where they name it. Its record has the values that count now.</param>
    /// <returns>The reason in sentences for a person, without a key or a value, or <see langword="null"/> when it can be used.</returns>
    internal string? FindProblem(SecretPlace place)
    {
        if (secrets.GetValueOrDefault(place.Number) is not { } secret || secret.Path != place.Path) return problem ?? "System does not have this password any more. Set it again.";
        return secret.BelongsTo == place.GetBinding() ? null : place.DescribeOtherBinding();
    }

    internal static int GetSize(ReadOnlySpan<byte> json) => JsonEncodedText.Encode(json).EncodedUtf8Bytes.Length;
}

// The passwords. The file of a group has only their numbers, see SecretReference. The texts are in the file with the same name below the folder "secrets", which is beside the one for the settings.
//
// A new password is on the disk before the group names it, and an old one goes only when the disk has confirmed a group that does not name it. So a power cut never leaves a group with a number
// whose text is missing. It can leave a text that nobody names, and the next start of the service deletes it.
internal sealed partial class SettingsStore
{
    /// <summary>The name of the folder with the passwords.</summary>
    internal const string SecretsFolder = "secrets";

    /// <summary>The most bytes of a file with passwords. During a change, it has the old ones and the new ones.</summary>
    internal const int MaxSecretsLength = 256 * 1024;

    private const int SecretsFormat = 1;

    private string State => Path.GetDirectoryName(root)!;

    /// <summary>Reads which passwords the disk has for a group. A damaged file is only a problem in the result.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="group">The name of the group.</param>
    /// <param name="owner">Who vouches for the service, see <see cref="ServiceRule.Signer"/>.</param>
    /// <param name="texts">Gets the texts of all passwords in the result, by their numbers, or is <see langword="null"/>.</param>
    /// <exception cref="ArgumentException">The group cannot belong to the service.</exception>
    internal StoredSecrets LoadSecrets(string service, string group, string owner, Dictionary<int, string>? texts = null)
    {
        string name = GetFileName(service, group);
        string? problem = null;
        try
        {
            SecretsFile? file = null;
            try
            {
                using SecureDirectory? folder = OpenSecrets(service);
                if (folder is not null && File.Exists(Path.Combine(folder.AccessPath, name + ".json")))
                {
                    file = ReadSecrets(folder, name, service, group);
                    if (file.Owner != owner)
                    {
                        file.Clear();
                        problem = $"The passwords that this machine has under this name belong to a service from '{file.Owner}'.";
                    }
                }
            }
            catch (NewerSettingsException exception)
            {
                problem = $"This version of Melody cannot use the passwords of this machine: {exception.Message}";
            }
            catch (Exception exception) when (IsFailure(exception))
            {
                problem = $"The file with the passwords cannot be used, so they are lost: {exception.Message} Set them again.";
            }

            // The number of a password that is gone must not come back for another one.
            int last = file?.Last ?? FindHighestNumber(service, name);
            using (file)
            {
                foreach ((int number, SavedSecret secret) in texts is null ? [] : file?.Secrets ?? []) texts!.Add(number, secret.Read());
                return new StoredSecrets(last, file?.Secrets.ToDictionary(static item => item.Key, static item => new StoredSecret(item.Value.Path, item.Value.BelongsTo, StoredSecrets.GetSize(item.Value.Text.Span))) ?? [], problem);
            }
        }
        catch (Exception exception) when (IsFailure(exception))
        {
            return new StoredSecrets(SecretReference.MaxNumber, new Dictionary<int, StoredSecret>(), $"The passwords of this machine cannot be read, so they do not count: {exception.Message}");
        }
    }

    /// <summary>
    /// Deletes the passwords that the group does not name: a power cut can leave new ones before the group has them, and old ones after it. Nothing happens while it is not certain what the group has. Then the
    /// passwords can still be those of a version that comes back.
    /// </summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="group">The name of the group.</param>
    /// <exception cref="ArgumentException">The group cannot belong to the service.</exception>
    internal void CollectSecrets(string service, string group)
    {
        string name = GetFileName(service, group);
        if (_uncertain.Contains(group) || !Directory.Exists(Path.Combine(State, SecretsFolder, service))) return;
        try
        {
            Found found = new(FileState.Missing, null, null, 0, null);
            if (Directory.Exists(Path.Combine(root, service)))
            {
                using var all = new SecureDirectory(root);
                using SecureDirectory folder = all.OpenDirectory(service);

                // The owner makes no difference here: a password stays as long as the file names it, whoever the service comes from now.
                found = Read(folder, name, service, group, ServiceRule.ImageSigner);

                // System can have started again without the machine, before the disk has confirmed this version.
                Flush(folder);
            }
            if (found is { State: FileState.Good, Content: { } content }) ForgetSecrets(service, group, name, GetNumbers(StoredRevision.Parse(content, service, group).Values));
            else if (found is { State: FileState.Missing, Problem: null }) ForgetSecrets(service, group, name, []);
        }
        catch (Exception exception) when (IsFailure(exception))
        {
            Log.Warn(exception, $"Old passwords of {group} cannot be deleted.");
        }
    }

    /// <summary>Writes new passwords beside those that the group on the disk still needs.</summary>
    /// <param name="states">The folder of all states.</param>
    /// <param name="service">The id of the service.</param>
    /// <param name="group">The name of the group.</param>
    /// <param name="name">The name of its file, without the extension.</param>
    /// <param name="owner">Who vouches for the service.</param>
    /// <param name="named">The numbers that the group on the disk has now.</param>
    /// <param name="added">The new passwords.</param>
    /// <param name="last">The highest new number, including passwords lost during installation.</param>
    private void AddSecrets(SecureDirectory states, string service, string group, string name, string owner, HashSet<int> named, IReadOnlyDictionary<int, NewSecret> added, int last)
    {
        onStep?.Invoke(SettingsSaveStep.Secrets);
        using SecureDirectory all = states.CreateDirectory(SecretsFolder, isPrivate: true);
        using SecureDirectory folder = all.CreateDirectory(service, isPrivate: true);
        SecretsFile? before = null;
        try
        {
            if (File.Exists(Path.Combine(folder.AccessPath, name + ".json"))) before = ReadSecrets(folder, name, service, group);
        }
        catch (InvalidDataException exception)
        {
            // Nobody can use it any more, and a copy of it would be a password that nobody deletes.
            Log.Warn($"The file with the passwords of {group} is replaced: {exception.Message}");
        }
        using (before)
        {
            // The group on the disk can still name them. But nobody except the image has passwords, so another owner has none to lose.
            if (before is not null && before.Owner != owner) before.Clear();
            if (added.Keys.Append(last).Min() <= Math.Max(before?.Last ?? 0, named.Append(0).Max())) throw new InvalidDataException("The file with the passwords has changed since System read it. Read the settings again before changing them.");
            var secrets = new SortedDictionary<int, SavedSecret>();
            foreach ((int number, SavedSecret secret) in before?.Secrets ?? [])
            {
                if (named.Contains(number)) secrets.Add(number, secret);
            }
            foreach ((int number, NewSecret secret) in added) secrets.Add(number, new SavedSecret(secret.Path, secret.BelongsTo, secret.GetJson()));
            WriteSecrets(folder, name, service, group, owner, last, secrets);
        }
    }

    /// <summary>Deletes the passwords that the group does not name any more. The settings are saved, so a failure is only a message in the log, and the next start of the service tries it again.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="group">The name of the group.</param>
    /// <param name="name">The name of its file, without the extension.</param>
    /// <param name="named">The numbers that the group has. The disk has confirmed them.</param>
    private void ForgetSecrets(string service, string group, string name, HashSet<int> named)
    {
        try
        {
            using SecureDirectory? folder = OpenSecrets(service);
            if (folder is null) return;
            onStep?.Invoke(SettingsSaveStep.Forget);
            foreach (string left in Directory.GetFiles(folder.AccessPath, $".{name}.json.*")) File.Delete(left);
            if (!File.Exists(Path.Combine(folder.AccessPath, name + ".json"))) return;
            using SecretsFile file = ReadSecrets(folder, name, service, group);
            if (file.Secrets.Keys.All(named.Contains)) return;
            var secrets = new SortedDictionary<int, SavedSecret>(file.Secrets.Where(item => named.Contains(item.Key)).ToDictionary());

            // The file stays without a password too, because it has the last number.
            WriteSecrets(folder, name, service, group, file.Owner, file.Last, secrets);
        }
        catch (Exception exception) when (IsFailure(exception))
        {
            Log.Warn($"Old passwords of {group} cannot be deleted: {exception.Message}");
        }
    }

    /// <summary>Gets all numbers of passwords among the values of a group. The schema makes no difference: another version of the service can have more of them.</summary>
    internal static HashSet<int> GetNumbers(JsonNode? values)
    {
        var numbers = new HashSet<int>();
        Add(values);
        return numbers;

        void Add(JsonNode? value)
        {
            if (SecretReference.GetNumber(value) is > 0 and var number) numbers.Add(number);
            else if (value is JsonObject members)
            {
                foreach ((_, JsonNode? member) in members) Add(member);
            }
            else if (value is JsonArray items)
            {
                foreach (JsonNode? item in items) Add(item);
            }
        }
    }

    /// <summary>Gives each password among the values of a group another number.</summary>
    /// <param name="values">The values. They are changed.</param>
    /// <param name="numbers">The new number for each of <see cref="GetNumbers"/>.</param>
    internal static void ReplaceNumbers(JsonNode? values, IReadOnlyDictionary<int, int> numbers)
    {
        if (values is JsonObject members)
        {
            foreach ((string name, JsonNode? member) in members.ToArray())
            {
                if (SecretReference.GetNumber(member) is > 0 and var number) members[name] = SecretReference.Create(numbers[number]);
                else ReplaceNumbers(member, numbers);
            }
        }
        else if (values is JsonArray items)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (SecretReference.GetNumber(items[i]) is > 0 and var number) items[i] = SecretReference.Create(numbers[number]);
                else ReplaceNumbers(items[i], numbers);
            }
        }
    }

    /// <summary>Finds the highest number in all versions of a group, for a file with passwords that is gone.</summary>
    private int FindHighestNumber(string service, string name)
    {
        if (!Directory.Exists(Path.Combine(root, service))) return 0;
        using var all = new SecureDirectory(root);
        using SecureDirectory folder = all.OpenDirectory(service);
        int highest = GetHighest(folder, name + ".json");
        if (!Directory.Exists(Path.Combine(folder.AccessPath, EarlierFolder))) return highest;
        using SecureDirectory earlier = folder.OpenDirectory(EarlierFolder);
        return FindEarlier(earlier, name).Select(version => GetHighest(earlier, version.File)).Append(highest).Max();

        static int GetHighest(SecureDirectory folder, string file)
        {
            if (!File.Exists(Path.Combine(folder.AccessPath, file))) return 0;
            try
            {
                return GetNumbers(JsonNode.Parse(ReadFile(folder, file), documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false })).Append(0).Max();
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException || IsFailure(exception))
            {
                // A damaged file names nothing that somebody could still use.
                return 0;
            }
        }
    }

    private SecureDirectory? OpenSecrets(string service)
    {
        if (!Directory.Exists(Path.Combine(State, SecretsFolder, service))) return null;
        using var all = new SecureDirectory(Path.Combine(State, SecretsFolder));
        return all.OpenDirectory(service);
    }

    private static SecretsFile ReadSecrets(SecureDirectory folder, string name, string service, string group)
    {
        using FileStream file = folder.OpenRead(name + ".json");
        byte[] content = ReadFile(file, MaxSecretsLength);
        try
        {
            return SecretsFile.Parse(content, service, group);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(content);
            throw;
        }
    }

    private static void WriteSecrets(SecureDirectory folder, string name, string service, string group, string owner, int last, SortedDictionary<int, SavedSecret> secrets)
    {
        var buffer = new ArrayBufferWriter<byte>(MaxSecretsLength / 8);
        try
        {
            using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
            {
                json.WriteStartObject();
                json.WriteNumber("format", SecretsFormat);
                json.WriteString("service", service);
                json.WriteString("group", group);
                json.WriteString("owner", owner);
                json.WriteNumber("last", last);
                json.WriteStartObject("secrets");
                foreach ((int number, SavedSecret secret) in secrets)
                {
                    json.WriteStartObject(number.ToString(CultureInfo.InvariantCulture));
                    json.WriteString("path", secret.Path);
                    json.WritePropertyName("belongsTo");
                    json.WriteRawValue(secret.BelongsTo);
                    json.WritePropertyName("text");
                    json.WriteRawValue(secret.Text.Span);
                    json.WriteEndObject();
                }
                json.WriteEndObject();
                json.WriteEndObject();
            }
            if (buffer.WrittenCount > MaxSecretsLength) throw new InvalidDataException($"The passwords of {group} would have {buffer.WrittenCount} bytes, and at most {MaxSecretsLength} are possible.");
            folder.WriteAtomically(name + ".json", buffer.WrittenSpan, isPrivate: true);
        }
        finally
        {
            buffer.Clear();
        }
    }

    /// <summary>A password as the file has it.</summary>
    /// <param name="Path">The setting.</param>
    /// <param name="BelongsTo">What it is for, as JSON.</param>
    /// <param name="Text">The text as a string of JSON. It is a part of the content of the file, and no copy.</param>
    private sealed record SavedSecret(string Path, string BelongsTo, ReadOnlyMemory<byte> Text)
    {
        internal string Read()
        {
            var reader = new Utf8JsonReader(Text.Span);
            reader.Read();
            return reader.GetString()!;
        }

        // A record would write the text too.
        public override string ToString() => Path;
    }

    /// <summary>The content of a file with passwords, which goes away with this object.</summary>
    private sealed class SecretsFile(byte[] content, string owner, int last) : IDisposable
    {
        internal string Owner => owner;

        internal int Last => last;

        internal SortedDictionary<int, SavedSecret> Secrets { get; } = [];

        internal void Clear() => Secrets.Clear();

        public void Dispose() => CryptographicOperations.ZeroMemory(content);

        /// <exception cref="NewerSettingsException">The file has a newer format.</exception>
        /// <exception cref="InvalidDataException">The content cannot be used. The message has nothing of it.</exception>
        internal static SecretsFile Parse(byte[] content, string service, string group)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(content.AsMemory(), new JsonDocumentOptions { AllowDuplicateProperties = false });
                JsonElement json = document.RootElement;
                if (json.ValueKind != JsonValueKind.Object || !TryGetNumber(json, "format", out int format)) throw new InvalidDataException("It has no format.");
                if (format > SecretsFormat) throw new NewerSettingsException($"It has the format {format}, and this version of Melody reads the format {SecretsFormat}.");
                if (GetText(json, "service") != service || GetText(json, "group") != group) throw new InvalidDataException("It belongs to another service or group.");
                if (!TryGetNumber(json, "last", out int last)) throw new InvalidDataException("It has no last number.");
                var file = new SecretsFile(content, GetText(json, "owner"), last);
                foreach (JsonProperty item in json.GetProperty("secrets").EnumerateObject())
                {
                    if (!int.TryParse(item.Name, NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number < 1 || number > last) throw new InvalidDataException("It has a number that no password has.");
                    if (file.Secrets.ContainsKey(number)) throw new InvalidDataException("It has the same password number twice.");
                    JsonElement text = item.Value.GetProperty("text"), belongsTo = item.Value.GetProperty("belongsTo");
                    if (text.ValueKind != JsonValueKind.String || belongsTo.ValueKind != JsonValueKind.Object) throw new InvalidDataException("It is not the JSON that System writes.");
                    ReadOnlySpan<byte> raw = JsonMarshal.GetRawUtf8Value(text);
                    CheckText(raw);
                    content.AsSpan().Overlaps(raw, out int start);
                    file.Secrets.Add(number, new SavedSecret(GetText(item.Value, "path"), belongsTo.GetRawText(), content.AsMemory(start, raw.Length)));
                }
                return file;
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                // Its message can have a part of the content.
                throw new InvalidDataException("It is not the JSON that System writes.");
            }
        }

        // A JSON string can have an incomplete character. Check it now, not only when the process starts.
        private static void CheckText(ReadOnlySpan<byte> raw)
        {
            Span<char> text = stackalloc char[2 * SettingsChecker.MaxSecretLength];
            try
            {
                var reader = new Utf8JsonReader(raw);
                reader.Read();
                int length = reader.CopyString(text);
                if (SettingsChecker.FindSecretProblem(null, text[..length]) is not null) throw new InvalidDataException("It has an invalid password.");
            }
            catch (ArgumentException)
            {
                // The text does not fit.
                throw new InvalidDataException("It has an invalid password.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(text));
            }
        }

        private static bool TryGetNumber(JsonElement json, string name, out int number)
        {
            number = 0;
            return json.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out number) && number is > 0 and <= SecretReference.MaxNumber;
        }

        private static string GetText(JsonElement json, string name) => json.GetProperty(name) is { ValueKind: JsonValueKind.String } value ? value.GetString()! : throw new InvalidDataException("It is not the JSON that System writes.");
    }
}
