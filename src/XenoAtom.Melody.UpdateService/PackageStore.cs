// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using XenoAtom.Melody.Packaging;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.UpdateService;

/// <summary>The numbers that are never given twice.</summary>
/// <param name="Format">The version of this description.</param>
/// <param name="LastSet">The highest number of a set so far.</param>
/// <param name="Users">The user of each package that the machine has known, by its id. It stays when the package is removed, because the data of its service belongs to this user.</param>
internal sealed record PackageNumbers(int Format, int LastSet, SortedDictionary<string, int> Users)
{
    /// <summary>The format that this version reads and writes.</summary>
    public const int KnownFormat = 1;

    /// <summary>Gets the numbers of a new machine.</summary>
    public static PackageNumbers Empty => new(KnownFormat, 0, new(StringComparer.Ordinal));

    /// <summary>Gets the user of a package, and gives it the next free one when it has none yet.</summary>
    /// <param name="package">The id of the package.</param>
    /// <returns>The numbers with the user, and the user.</returns>
    /// <exception cref="InvalidOperationException">All users of packages are taken.</exception>
    public (PackageNumbers Numbers, int User) GetUser(string package)
    {
        if (Users.TryGetValue(package, out int user)) return (this, user);
        user = Users.Count == 0 ? PackageEntry.FirstUser : Users.Values.Max() + 1;
        if (user > PackageEntry.LastUser) throw new InvalidOperationException($"The machine has given all {PackageEntry.LastUser - PackageEntry.FirstUser + 1} users of packages, and has none for {package}.");
        return (this with { Users = new(Users, StringComparer.Ordinal) { [package] = user } }, user);
    }
}

/// <summary>
/// The files of <c>melody.update</c> in its state directory, laid out as <see cref="PackageLayout"/> says. Each change replaces a file as a whole, so that a power cut leaves the old state or the new one.
/// </summary>
/// <remarks>Each method waits for the disk, so the service calls them from another thread than its loop.</remarks>
internal sealed class PackageStore
{
    /// <summary>How many sets are kept from the current one back, for <c>undo</c>.</summary>
    public const int KeptSets = 10;

    private const string NumbersFile = "numbers.json", IncomingFolder = "incoming", TemporaryFolder = "tmp", PackageExtension = ".nupkg";

    private readonly string _root;

    /// <summary>Opens the files, and creates the folders that are missing.</summary>
    /// <param name="root">The state directory.</param>
    public PackageStore(string root)
    {
        _root = Path.GetFullPath(root);
        foreach (string folder in new[] { PackageLayout.SetsFolder, PackageLayout.PackagesFolder, IncomingFolder, TemporaryFolder }) Directory.CreateDirectory(Path.Combine(_root, folder));
    }

    /// <summary>Reads the number of the set that runs.</summary>
    /// <returns>The number, or 0 when no package was ever installed.</returns>
    /// <exception cref="InvalidDataException">The file is damaged.</exception>
    public int ReadCurrentNumber()
    {
        string path = Path.Combine(_root, PackageLayout.CurrentFile);
        if (!File.Exists(path)) return 0;
        return PackageLayout.ParseCurrent(File.ReadAllText(path)) is { } number and >= 0 ? number : throw new InvalidDataException($"'{path}' does not have the number of a set.");
    }

    /// <summary>Reads a set.</summary>
    /// <param name="number">Its number. The set 0 has no packages.</param>
    /// <returns>The set.</returns>
    /// <exception cref="FileNotFoundException">The set is not kept.</exception>
    /// <exception cref="InvalidDataException">Its file is damaged.</exception>
    public PackageSet ReadSet(int number)
    {
        if (number == 0) return PackageSet.Empty;
        string path = Path.Combine(_root, PackageLayout.GetSetPath(number));
        PackageSet set = PackageSet.Parse(File.ReadAllBytes(path));
        return set.Number == number ? set : throw new InvalidDataException($"'{path}' has the set {set.Number}.");
    }

    /// <summary>Writes a set. It does not run before <see cref="WriteCurrent"/>.</summary>
    /// <param name="set">The set.</param>
    public void WriteSet(PackageSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        using var folder = new SecureDirectory(Path.Combine(_root, PackageLayout.SetsFolder));
        folder.WriteAtomically(Path.GetFileName(PackageLayout.GetSetPath(set.Number)), set.ToJson());
    }

    /// <summary>Makes a set the one that runs, also at the next start of the machine.</summary>
    /// <param name="number">The number of the set.</param>
    public void WriteCurrent(int number)
    {
        using var folder = new SecureDirectory(_root);
        folder.WriteAtomically(PackageLayout.CurrentFile, System.Text.Encoding.ASCII.GetBytes(number.ToString(CultureInfo.InvariantCulture) + "\n"));
    }

    /// <summary>Reads the numbers that are never given twice.</summary>
    /// <returns>The numbers.</returns>
    /// <exception cref="InvalidDataException">The file is damaged.</exception>
    public PackageNumbers ReadNumbers()
    {
        string path = Path.Combine(_root, NumbersFile);
        if (!File.Exists(path)) return PackageNumbers.Empty;
        try
        {
            PackageNumbers? numbers = JsonSerializer.Deserialize(File.ReadAllBytes(path), PackageStoreJson.Default.PackageNumbers);
            if (numbers is { Format: PackageNumbers.KnownFormat, Users: not null } && numbers.Users.Values.All(static user => user is >= PackageEntry.FirstUser and <= PackageEntry.LastUser))
                return numbers with { Users = new(numbers.Users, StringComparer.Ordinal) };
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"'{path}' cannot be read: {exception.Message}", exception);
        }
        throw new InvalidDataException($"'{path}' has values that are not possible.");
    }

    /// <summary>Writes the numbers.</summary>
    /// <param name="numbers">The numbers.</param>
    public void WriteNumbers(PackageNumbers numbers)
    {
        ArgumentNullException.ThrowIfNull(numbers);
        using var folder = new SecureDirectory(_root);
        folder.WriteAtomically(NumbersFile, JsonSerializer.SerializeToUtf8Bytes(numbers, PackageStoreJson.Default.PackageNumbers));
    }

    /// <summary>Gets the folder of an extracted package.</summary>
    /// <param name="package">The package.</param>
    /// <returns>The full path.</returns>
    public string GetFolder(PackageEntry package) => Path.GetFullPath(Path.Combine(_root, PackageLayout.GetFolder(package)));

    /// <summary>Creates an empty folder for a package that is extracted.</summary>
    /// <returns>The full path.</returns>
    public string CreateTemporaryFolder()
    {
        string path = Path.Combine(_root, TemporaryFolder, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Moves an extracted package to its place, where it never changes. The disk has it when the method returns.</summary>
    /// <param name="temporary">The folder from <see cref="CreateTemporaryFolder"/>, whose content is on the disk.</param>
    /// <param name="package">The package.</param>
    public void Keep(string temporary, PackageEntry package)
    {
        string folder = GetFolder(package), parent = Path.GetDirectoryName(folder) ?? _root;
        Directory.CreateDirectory(parent);
        if (Directory.Exists(folder)) Directory.Delete(temporary, recursive: true);
        else Directory.Move(temporary, folder);

        // Also when the folder was there: an earlier call could have stopped before its flushes.
        Flush(parent);
        Flush(Path.Combine(_root, PackageLayout.PackagesFolder));
    }

    /// <summary>Gets the path of the copy of a file from the PC.</summary>
    /// <param name="sha256">The SHA-256 of the file.</param>
    /// <returns>The full path. The file may not exist.</returns>
    public string GetIncomingPath(string sha256) => Path.Combine(_root, IncomingFolder, sha256 + PackageExtension);

    /// <summary>Copies a file from the PC and checks its hash. Only the last copy is kept, so that a check and the installation that follows it read the same bytes.</summary>
    /// <param name="source">The file of the PC, open to read.</param>
    /// <param name="sha256">Its SHA-256.</param>
    /// <param name="maxLength">The most bytes that it may have.</param>
    /// <param name="cancellationToken">Stops between two blocks.</param>
    /// <returns>The path of the copy.</returns>
    /// <exception cref="InvalidDataException">The file is too large, or has another hash.</exception>
    public string CopyIncoming(Stream source, string sha256, long maxLength, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        string path = GetIncomingPath(sha256), part = path + ".part";
        foreach (string other in Directory.EnumerateFiles(Path.Combine(_root, IncomingFolder))) File.Delete(other);
        try
        {
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            using (var copy = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[81920];
                long length = 0;
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    length += read;
                    if (length > maxLength) throw new InvalidDataException($"The file has more than {maxLength} bytes, which is the most that a package can have.");
                    hash.AppendData(buffer, 0, read);
                    copy.Write(buffer, 0, read);
                }
                if (Convert.ToHexStringLower(hash.GetHashAndReset()) != sha256) throw new InvalidDataException($"The file of the PC does not have the SHA-256 {sha256}. Send it again.");

                // After a power cut, the name must not stand for a content that the disk does not have: the copy is used again without its hash.
                copy.Flush(flushToDisk: true);
            }
            File.Move(part, path);
        }
        catch
        {
            // A copy that has failed must not keep a full disk full.
            File.Delete(part);
            throw;
        }
        return path;
    }

    /// <summary>Deletes the temporary folders, the copies from the PC, and the files that a replacement as a whole has left behind. Nothing that a set names is among them.</summary>
    /// <param name="keepIncoming">The SHA-256 of a copy from the PC that is used now, or <see langword="null"/>.</param>
    public void CleanTemporary(string? keepIncoming)
    {
        foreach (string temporary in Directory.EnumerateFileSystemEntries(Path.Combine(_root, TemporaryFolder))) Delete(temporary);

        // A file that was replaced as a whole leaves its new content behind when the power goes before the rename.
        foreach (string file in Directory.EnumerateFiles(_root, ".*.tmp.*")) File.Delete(file);
        foreach (string copy in Directory.EnumerateFiles(Path.Combine(_root, IncomingFolder)))
        {
            if (keepIncoming is null || copy != GetIncomingPath(keepIncoming)) File.Delete(copy);
        }
    }

    /// <summary>
    /// Deletes what no kept set needs: the sets before the last <see cref="KeptSets"/>, the folders of packages that no kept set names, and what <see cref="CleanTemporary"/> deletes. Only when System
    /// runs the current set: after a change that it has not answered, it may run another one.
    /// </summary>
    /// <param name="current">The number of the set that runs.</param>
    /// <param name="keepIncoming">The SHA-256 of a copy from the PC that is used now, or <see langword="null"/>.</param>
    /// <exception cref="InvalidDataException">The current set is missing or damaged. Only the temporary files are deleted then.</exception>
    public void Clean(int current, string? keepIncoming)
    {
        CleanTemporary(keepIncoming);
        var kept = new List<PackageSet>();
        for (int number = current; number != 0 && kept.Count < KeptSets;)
        {
            PackageSet set;
            try
            {
                set = ReadSet(number);
            }
            catch (FileNotFoundException)
            {
                break;
            }
            kept.Add(set);
            number = set.Previous;
        }

        // Without the set that runs, nobody knows which folders it needs.
        if (current != 0 && kept.Count == 0) throw new InvalidDataException($"The set {current} that runs is missing, so nothing is deleted.");

        var numbers = kept.Select(static set => set.Number).ToHashSet();
        string sets = Path.Combine(_root, PackageLayout.SetsFolder);
        foreach (string file in Directory.EnumerateFiles(sets))
        {
            if (!int.TryParse(Path.GetFileNameWithoutExtension(file), NumberStyles.None, CultureInfo.InvariantCulture, out int number) || !numbers.Contains(number)) File.Delete(file);
        }

        // A set that the power cut brings back would name a folder that is gone. So the sets are gone first.
        Flush(sets);

        // A folder leaves its place as a whole: a half-deleted one would look like a package that is there.
        string packages = Path.Combine(_root, PackageLayout.PackagesFolder);
        var folders = kept.SelectMany(static set => set.Packages).Select(package => GetFolder(package)).ToHashSet(StringComparer.Ordinal);
        foreach (string package in Directory.EnumerateDirectories(packages))
        {
            bool changed = false;
            foreach (string version in Directory.EnumerateDirectories(package))
            {
                if (folders.Contains(version)) continue;
                Directory.Move(version, Path.Combine(_root, TemporaryFolder, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))));
                changed = true;
            }
            if (!Directory.EnumerateFileSystemEntries(package).Any()) Directory.Delete(package);
            else if (changed) Flush(package);
        }
        Flush(packages);
        foreach (string temporary in Directory.EnumerateFileSystemEntries(Path.Combine(_root, TemporaryFolder))) Delete(temporary);
    }

    private static void Delete(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        else File.Delete(path);
    }

    private static void Flush(string folder)
    {
        using var directory = new SecureDirectory(folder);
        directory.Flush();
    }
}

/// <summary>The types of the files of <see cref="PackageStore"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(PackageNumbers))]
internal sealed partial class PackageStoreJson : JsonSerializerContext;
