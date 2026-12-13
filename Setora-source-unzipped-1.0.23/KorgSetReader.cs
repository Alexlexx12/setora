using System.IO.Compression;
using System.Buffers.Binary;
using System.Text;

namespace Setora.Native;

public static class KorgSetReader
{
    private static readonly Encoding NameEncoding = Encoding.Latin1;

    public static byte[] ReadRecordParameters(byte[] record)
    {
        if (record.Length < 17 || ReadUInt32BigEndian(record, 4) != record.Length - 8)
            throw new InvalidDataException("Lungimea înregistrării nu corespunde antetului.");
        return Oc31.Decompress(record.AsSpan(8)).Parameters;
    }

    private static ushort ReadUInt16BigEndian(byte[] data, int offset) =>
        BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, sizeof(ushort)));

    public static KorgSet Load(string path)
    {
        if (Directory.Exists(path))
            return LoadDirectory(path);

        if (File.Exists(path) && Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            return LoadZip(path);

        throw new InvalidDataException("Alege folderul unui set .SET sau o arhivă .ZIP.");
    }

    public static IReadOnlyList<string> GetZipSetRoots(string zipPath)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        return archive.Entries.Select(entry => entry.FullName.Replace('\\', '/'))
            .Where(name => name.EndsWith(".SET/", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static KorgSet LoadZipSet(string zipPath, string rootPrefix) => LoadZip(zipPath, rootPrefix);

    // Re-read only committed banks. The remaining records and bank names in
    // this immutable snapshot stay intact, including their slot positions.
    public static KorgSet RefreshBanks(KorgSet set, string category, IEnumerable<string> bankFiles)
    {
        if (!Directory.Exists(set.Path)) throw new InvalidOperationException("Actualizarea cere un SET salvat ca folder.");
        var existing = category switch
        {
            "SOUND" => set.SoundBanks,
            "KEYBOARDSET" => set.KeyboardSetBanks ?? Array.Empty<SoundBank>(),
            _ => throw new ArgumentOutOfRangeException(nameof(category))
        };
        var banks = existing.ToList();
        foreach (var fileName in bankFiles.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Path.GetFileName(fileName) != fileName) throw new InvalidDataException("Nume de bancă invalid.");
            var bytes = File.ReadAllBytes(Path.Combine(set.Path, category, fileName));
            var bank = category == "SOUND" ? ReadBank(bytes, fileName, set.Path)
                : ReadNamedBank(bytes, fileName, set.Path, false);
            var index = banks.FindIndex(item => item.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) banks[index] = bank;
            else banks.Add(bank);
        }
        return category == "SOUND" ? set with { SoundBanks = banks.ToArray() }
            : set with { KeyboardSetBanks = banks.ToArray() };
    }

    private static KorgSet LoadDirectory(string selectedPath)
    {
        var root = FindSetRoot(selectedPath);
        var soundDirectory = Path.Combine(root, "SOUND");
        if (!Directory.Exists(soundDirectory))
            throw new InvalidDataException("Folderul ales nu conține un folder SOUND.");

        var warnings = new List<string>();
        var banks = Directory.EnumerateFiles(soundDirectory, "*.PCG", SearchOption.TopDirectoryOnly)
            .Where(file => Path.GetFileName(file).StartsWith("USER", StringComparison.OrdinalIgnoreCase))
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Select(file => TryReadBank(File.ReadAllBytes(file), Path.GetFileName(file)!, root, warnings)
                ?? new SoundBank(Path.GetFileName(file)!, Path.GetFileName(file)!.Contains("DK", StringComparison.OrdinalIgnoreCase), Array.Empty<ProgramEntry>()))
            .Select(bank => bank!)
            .ToArray();

        if (banks.Length == 0)
            throw new InvalidDataException("Nu am găsit programe cu nume lizibile în SOUND/*.PCG.");

        var favoriteBanks = ReadFavoriteBanks(Directory.Exists(Path.Combine(root, "STYLE"))
            ? Directory.EnumerateFiles(Path.Combine(root, "STYLE"), "FAVORITE*.STY", SearchOption.TopDirectoryOnly).Select(Path.GetFileNameWithoutExtension)
            : Array.Empty<string?>());
        var styleBanks = LoadNamedBanksFromDirectory(root, "STYLE", ".STY", name =>
            name.StartsWith("USER", StringComparison.OrdinalIgnoreCase) || name.StartsWith("FAVORITE", StringComparison.OrdinalIgnoreCase), true);
        var keyboardSetBanks = LoadNamedBanksFromDirectory(root, "KEYBOARDSET", ".PRF", name => name.StartsWith("USER", StringComparison.OrdinalIgnoreCase));
        var padBanks = LoadNamedBanksFromDirectory(root, "PAD", ".PAD", name => name.StartsWith("USER", StringComparison.OrdinalIgnoreCase));
        var setupPath = Path.Combine(root, "GLOBAL", "SETUP.GBL");
        var styleUserBankNames = File.Exists(setupPath) ? ReadGlobalBankNames(File.ReadAllBytes(setupPath), "Style User Bank Names") : Array.Empty<string>();
        var keyboardSetBankNames = File.Exists(setupPath) ? ReadGlobalBankNames(File.ReadAllBytes(setupPath), "Keyboard Set User Bank Names") : Array.Empty<string>();
        var padUserBankNames = File.Exists(setupPath) ? ReadGlobalBankNames(File.ReadAllBytes(setupPath), "Pad Preset User Bank Names") : Array.Empty<string>();
        return new KorgSet(root, Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), banks,
            LoadWarnings: warnings, FavoriteBanks: favoriteBanks, StyleBanks: styleBanks, KeyboardSetBanks: keyboardSetBanks, PadBanks: padBanks,
            StyleUserBankNames: styleUserBankNames, KeyboardSetBankNames: keyboardSetBankNames, PadUserBankNames: padUserBankNames);
    }

    private static KorgSet LoadZip(string zipPath, string? selectedRoot = null)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var entries = archive.Entries;
        var rootPrefix = selectedRoot ?? FindZipSetPrefix(entries.Select(entry => entry.FullName));
        var soundPrefix = rootPrefix + "SOUND/";
        var bankEntries = entries
            .Where(entry => entry.FullName.StartsWith(soundPrefix, StringComparison.OrdinalIgnoreCase)
                && entry.FullName.EndsWith(".PCG", StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(entry.FullName).StartsWith("USER", StringComparison.OrdinalIgnoreCase)
                && !entry.FullName.EndsWith('/'))
            .OrderBy(entry => Path.GetFileName(entry.FullName), StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var banks = new List<SoundBank>();
        var warnings = new List<string>();
        foreach (var entry in bankEntries)
        {
            using var stream = entry.Open();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            var fileName = Path.GetFileName(entry.FullName);
            var bank = TryReadBank(memory.ToArray(), fileName, zipPath, warnings)
                ?? new SoundBank(fileName, fileName.Contains("DK", StringComparison.OrdinalIgnoreCase), Array.Empty<ProgramEntry>());
            banks.Add(bank);
        }

        if (banks.Count == 0)
            throw new InvalidDataException("Nu am găsit programe cu nume lizibile în SOUND/*.PCG.");

        var displayName = rootPrefix.TrimEnd('/');
        if (displayName.Length == 0)
            displayName = Path.GetFileNameWithoutExtension(zipPath);
        else
            displayName = Path.GetFileName(displayName);

        var favoritePrefix = rootPrefix + "STYLE/";
        var favoriteBanks = ReadFavoriteBanks(entries
            .Where(entry => entry.FullName.StartsWith(favoritePrefix, StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(entry.FullName).StartsWith("FAVORITE", StringComparison.OrdinalIgnoreCase)
                && Path.GetExtension(entry.FullName).Equals(".STY", StringComparison.OrdinalIgnoreCase))
            .Select(entry => Path.GetFileNameWithoutExtension(entry.FullName)));
        var styleBanks = LoadNamedBanksFromZip(entries, rootPrefix, "STYLE", ".STY", name =>
            name.StartsWith("USER", StringComparison.OrdinalIgnoreCase) || name.StartsWith("FAVORITE", StringComparison.OrdinalIgnoreCase), true, zipPath);
        var keyboardSetBanks = LoadNamedBanksFromZip(entries, rootPrefix, "KEYBOARDSET", ".PRF", name => name.StartsWith("USER", StringComparison.OrdinalIgnoreCase), false, zipPath);
        var padBanks = LoadNamedBanksFromZip(entries, rootPrefix, "PAD", ".PAD", name => name.StartsWith("USER", StringComparison.OrdinalIgnoreCase), false, zipPath);
        var setupEntry = entries.FirstOrDefault(entry => entry.FullName.Equals(rootPrefix + "GLOBAL/SETUP.GBL", StringComparison.OrdinalIgnoreCase));
        var styleUserBankNames = setupEntry is null ? Array.Empty<string>() : ReadGlobalBankNames(ReadZipEntry(setupEntry), "Style User Bank Names");
        var keyboardSetBankNames = setupEntry is null ? Array.Empty<string>() : ReadGlobalBankNames(ReadZipEntry(setupEntry), "Keyboard Set User Bank Names");
        var padUserBankNames = setupEntry is null ? Array.Empty<string>() : ReadGlobalBankNames(ReadZipEntry(setupEntry), "Pad Preset User Bank Names");
        return new KorgSet(zipPath, displayName, banks, rootPrefix, warnings, favoriteBanks, styleBanks, keyboardSetBanks, padBanks,
            styleUserBankNames, keyboardSetBankNames, padUserBankNames);
    }

    private static IReadOnlyList<SoundBank> LoadNamedBanksFromDirectory(string root, string relativeDirectory, string extension,
        Func<string, bool> include, bool collapseAdjacentStyleParts = false)
    {
        var directory = Path.Combine(root, relativeDirectory);
        if (!Directory.Exists(directory)) return Array.Empty<SoundBank>();
        return Directory.EnumerateFiles(directory, "*" + extension, SearchOption.TopDirectoryOnly)
            .Where(file => include(Path.GetFileName(file)))
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Select(file => ReadNamedBank(File.ReadAllBytes(file), Path.GetFileName(file), root, collapseAdjacentStyleParts))
            .ToArray();
    }

    private static IReadOnlyList<SoundBank> LoadNamedBanksFromZip(IEnumerable<ZipArchiveEntry> entries, string rootPrefix, string relativeDirectory,
        string extension, Func<string, bool> include, bool collapseAdjacentStyleParts, string zipPath)
    {
        var prefix = rootPrefix + relativeDirectory + "/";
        var result = new List<SoundBank>();
        foreach (var entry in entries.Where(entry => entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                     && Path.GetExtension(entry.FullName).Equals(extension, StringComparison.OrdinalIgnoreCase)
                     && include(Path.GetFileName(entry.FullName)))
                 .OrderBy(entry => Path.GetFileName(entry.FullName), StringComparer.OrdinalIgnoreCase))
        {
            using var input = entry.Open();
            using var memory = new MemoryStream();
            input.CopyTo(memory);
            result.Add(ReadNamedBank(memory.ToArray(), Path.GetFileName(entry.FullName), zipPath, collapseAdjacentStyleParts));
        }
        return result;
    }

    private static byte[] ReadZipEntry(ZipArchiveEntry entry)
    {
        using var input = entry.Open();
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    private static IReadOnlyList<string> ReadGlobalBankNames(byte[] data, string recordName)
    {
        var signature = FindSignature(data, "KORF"u8);
        if (signature < 0 || signature + 13 > data.Length) return Array.Empty<string>();
        var sectionLength = ReadUInt32BigEndian(data, signature + 9);
        var sectionStart = signature + 13;
        if (sectionLength > data.Length - sectionStart) return Array.Empty<string>();

        KorfDirectory directory;
        try { directory = ReadKorfDirectory(data, sectionStart, (int)sectionLength); }
        catch (InvalidDataException) { return Array.Empty<string>(); }

        var offset = sectionStart + (int)sectionLength;
        foreach (var entry in directory.Entries.Where(entry => entry.Subtype == 2 && entry.Type is 3 or 4 or 5))
        {
            if (offset + 8 > data.Length) return Array.Empty<string>();
            var recordLength = ReadUInt32BigEndian(data, offset + 4);
            if (recordLength > int.MaxValue || recordLength > data.Length - offset - 8) return Array.Empty<string>();
            if (entry.Name.Equals(recordName, StringComparison.OrdinalIgnoreCase))
                return ParseGlobalBankNameRecord(data.AsSpan(offset + 8, (int)recordLength));
            offset += 8 + (int)recordLength;
        }
        return Array.Empty<string>();
    }

    private static IReadOnlyList<string> ParseGlobalBankNameRecord(ReadOnlySpan<byte> payload)
    {
        // SETUP.GBL stores these records as a small typed header followed by
        // a byte count, a bank count, and a NUL-separated name table.
        if (payload.Length < 12) return Array.Empty<string>();
        var nameBytes = ReadUInt32BigEndian(payload, 4);
        var nameCount = ReadUInt32BigEndian(payload, 8);
        if (nameBytes < 4 || nameBytes > payload.Length - 8 || nameCount > 64) return Array.Empty<string>();
        var names = new List<string>((int)nameCount);
        var table = payload.Slice(12, (int)nameBytes - 4);
        var start = 0;
        for (var i = 0; i < nameCount; i++)
        {
            var end = table[start..].IndexOf((byte)0);
            if (end < 0) end = table.Length - start;
            var name = NameEncoding.GetString(table.Slice(start, end)).Trim();
            names.Add(name);
            start += end + 1;
            if (start > table.Length) return Array.Empty<string>();
        }
        return names;
    }

    private static SoundBank ReadNamedBank(byte[] bytes, string fileName, string setPath, bool collapseAdjacentStyleParts)
    {
        if (Path.GetExtension(fileName).Equals(".PRF", StringComparison.OrdinalIgnoreCase))
        {
            var records = KorfKeyboardSetWriter.ReadRecords(bytes, fileName);
            return new SoundBank(fileName, false, records.Where(record => !string.IsNullOrWhiteSpace(record.Name))
                .Select(record => new ProgramEntry(record.Slot, record.Name, fileName, setPath) { KbdSetRecord = record }).ToArray());
        }
        var signature = FindSignature(bytes, "KORF"u8);
        if (signature < 0 || signature + 13 > bytes.Length)
            return new SoundBank(fileName, false, Array.Empty<ProgramEntry>());
        var sectionLength = ReadUInt32BigEndian(bytes, signature + 9);
        var sectionStart = signature + 13;
        if (sectionLength > bytes.Length - sectionStart)
            return new SoundBank(fileName, false, Array.Empty<ProgramEntry>());
        // Korg uses subtype 2 for names in its TLV indexes. Fixed 24-byte
        // STYLE/FAVORITE indexes instead mark the primary named slots with
        // type 2 (followed by type 7 mirror records). Keep the primary entries
        // in file order: that is the custom order chosen by the set creator.
        var allEntries = ReadKorfDirectory(bytes, sectionStart, (int)sectionLength).Entries;
        var entries = allEntries
            .Where(entry => (entry.Subtype == 2 || entry.Type == 2) && !string.IsNullOrWhiteSpace(entry.Name)
                && (!collapseAdjacentStyleParts || KorfKeyboardSetWriter.NativeType(entry.Raw) != 7));
        var items = new List<ProgramEntry>();
        foreach (var entry in entries)
        {
            var slot = KorfKeyboardSetWriter.NativeSlot(entry.Raw) ?? items.Count + 1;
            items.Add(new ProgramEntry(slot, entry.Name, fileName, setPath));
        }
        return new SoundBank(fileName, false, items);
    }

    private static IReadOnlyList<string> ReadFavoriteBanks(IEnumerable<string?> names) => names
        .Where(name => !string.IsNullOrWhiteSpace(name)
            && name!.StartsWith("FAVORITE", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(name.AsSpan("FAVORITE".Length), out _))
        .Select(name => name!)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(name => int.Parse(name.AsSpan("FAVORITE".Length)))
        .ToArray();

    private static SoundBank? TryReadBank(byte[] bytes, string fileName, string setPath, List<string> warnings)
    {
        try { return ReadBank(bytes, fileName, setPath); }
        catch (InvalidDataException ex)
        {
            warnings.Add($"{fileName}: banca ignorată — {ex.Message}");
            return null;
        }
    }

    private static SoundBank ReadBank(byte[] bytes, string fileName, string setPath)
    {
        var programs = KorfProgramDirectory.Read(bytes, fileName, setPath);
        var records = ReadPcgSoundRecords(bytes).ToDictionary(record => record.Slot);
        programs = programs.Select(program => records.TryGetValue(program.Slot, out var record)
            ? program with { SoundRecord = record }
            : program).ToArray();
        return new SoundBank(fileName, fileName.Contains("DK", StringComparison.OrdinalIgnoreCase), programs);
    }

    private static string FindSetRoot(string selectedPath)
    {
        var path = Path.GetFullPath(selectedPath);
        if (Directory.Exists(Path.Combine(path, "SOUND")))
            return path;

        var nested = Directory.EnumerateDirectories(path, "*.SET", SearchOption.TopDirectoryOnly)
            .FirstOrDefault(candidate => Directory.Exists(Path.Combine(candidate, "SOUND")));
        return nested ?? path;
    }

    private static string FindZipSetPrefix(IEnumerable<string> names)
    {
        var normalized = names.Select(name => name.Replace('\\', '/')).ToArray();
        var directory = normalized.FirstOrDefault(name => name.EndsWith(".SET/", StringComparison.OrdinalIgnoreCase));
        if (directory is not null)
            return directory;

        var bank = normalized.FirstOrDefault(name => name.Contains("/SOUND/", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".PCG", StringComparison.OrdinalIgnoreCase));
        if (bank is null)
            return string.Empty;
        return bank[..(bank.IndexOf("SOUND/", StringComparison.OrdinalIgnoreCase))];
    }

    private static class KorfProgramDirectory
    {
        private const int MaxPrograms = 128;

        public static IReadOnlyList<ProgramEntry> Read(byte[] data, string bankFile, string setPath)
        {
            var signature = FindSignature(data, "KORF"u8);
            if (signature < 0 || signature + 13 > data.Length)
                return Array.Empty<ProgramEntry>();

            var sectionLength = ReadUInt32BigEndian(data, signature + 9);
            var sectionStart = signature + 13;
            if (sectionLength > data.Length - sectionStart)
                return Array.Empty<ProgramEntry>();

            var directory = ReadKorfDirectory(data, sectionStart, (int)sectionLength);
            return directory.Entries
                .Where(entry => entry.IsSound && !string.IsNullOrWhiteSpace(entry.Name))
                .Take(MaxPrograms)
                .Select(entry => new ProgramEntry(entry.Slot, entry.Name, bankFile, setPath))
                .ToArray();
        }

        private static int FindSignature(byte[] data, ReadOnlySpan<byte> signature)
        {
            var limit = Math.Min(data.Length - signature.Length, 128);
            for (var index = 0; index <= limit; index++)
                if (data.AsSpan(index, signature.Length).SequenceEqual(signature))
                    return index;
            return -1;
        }

        private static ushort ReadUInt16BigEndian(byte[] data, int offset) =>
            BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, sizeof(ushort)));

        private static uint ReadUInt32BigEndian(byte[] data, int offset) =>
            ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16)
            | ((uint)data[offset + 2] << 8) | data[offset + 3];
    }

    /// <summary>Reads the indexed, individually OC31-compressed sound records in a Korg PCG bank.</summary>
    public static IReadOnlyList<PcgSoundRecord> ReadPcgSoundRecords(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var signature = FindSignature(data, "KORF"u8);
        if (signature < 0 || signature + 13 > data.Length)
            throw new InvalidDataException("Fișierul PCG nu conține un antet KORF valid.");

        var sectionLength = ReadUInt32BigEndian(data, signature + 9);
        var sectionStart = signature + 13;
        if (sectionLength > data.Length - sectionStart)
            throw new InvalidDataException("Lungimea indexului KORF depășește fișierul PCG.");

        var directory = ReadKorfDirectory(data, sectionStart, (int)sectionLength);
        var sounds = directory.Entries.Where(item => item.IsSound).ToArray();
        var records = new List<PcgSoundRecord>(sounds.Length);
        var offset = checked(sectionStart + (int)sectionLength);
        for (var i = 0; i < sounds.Length; i++)
        {
            // The Pa4X writer has been observed to store the same record family
            // with different high-byte flags (for example 0x0038 and 0x0338).
            if (offset + 12 > data.Length)
                throw new InvalidDataException($"Lipsește blocul comprimat pentru tonul {i + 1} ({sounds[i].Name}).");
            var compressedSize = ReadUInt32BigEndian(data, offset + 4);
            if (compressedSize < 9 || compressedSize > int.MaxValue || compressedSize > data.Length - (offset + 8))
                throw new InvalidDataException($"Lungime OC31 invalidă pentru tonul {i + 1} ({sounds[i].Name}).");
            var recordLength = checked((int)compressedSize + 8);
            var raw = data.AsSpan(offset, recordLength).ToArray();
            if (data[offset + 3] == 0x38 && IsOc31OrOc32(raw.AsSpan(8)))
            {
                var decoded = Oc31.Decompress(raw.AsSpan(8));
                records.Add(new PcgSoundRecord(sounds[i].Slot, sounds[i].Name, sounds[i].Type, sounds[i].Subtype,
                    sounds[i].Raw, raw, decoded.Parameters, decoded.Checksum));
            }
            else
            {
                // Preserve unfamiliar record families for display, but never offer them
                // for a merge until their sound/sample references can be verified.
                records.Add(new PcgSoundRecord(sounds[i].Slot, sounds[i].Name, sounds[i].Type, sounds[i].Subtype,
                    sounds[i].Raw, raw, Array.Empty<byte>(), 0) { IsValidated = false });
            }
            offset += recordLength;
        }
        return records;
    }

    private sealed record KorfDirectoryEntry(ushort Type, ushort Subtype, int Slot, string Name, byte[] Raw, bool IsSound);
    private sealed record KorfDirectory(IReadOnlyList<KorfDirectoryEntry> Entries, bool IsFixed24);

    private static KorfDirectory ReadKorfDirectory(byte[] data, int start, int length)
    {
        var end = checked(start + length);
        var entries = new List<KorfDirectoryEntry>();
        var offset = start;
        var validTlv = true;
        var slot = 0;
        while (offset + 8 <= end)
        {
            var payloadLength = ReadUInt16BigEndian(data, offset);
            var totalLength = payloadLength + 2;
            if (payloadLength < 8 || totalLength > end - offset)
            {
                validTlv = false;
                break;
            }
            var type = ReadUInt16BigEndian(data, offset + 2);
            var subtype = ReadUInt16BigEndian(data, offset + 4);
            var nameLength = ReadUInt16BigEndian(data, offset + 6);
            if (nameLength > payloadLength - 8)
            {
                validTlv = false;
                break;
            }
            var name = NameEncoding.GetString(data, offset + 8, nameLength).TrimEnd('\0', ' ');
            var raw = data.AsSpan(offset, totalLength).ToArray();
            var sound = subtype == 2 && KorfKeyboardSetWriter.NativeType(raw) == 4;
            if (sound) slot++;
            entries.Add(new KorfDirectoryEntry(type, subtype, sound ? KorfKeyboardSetWriter.NativeSlot(raw) ?? slot : 0, name,
                raw, sound));
            offset += totalLength;
        }
        if (validTlv && offset == end)
            return new KorfDirectory(entries, false);

        if (length == 0 || length % 24 != 0)
            throw new InvalidDataException("Indexul KORF nu este nici TLV valid, nici o listă fixă de intrări PCG de 24 de octeți.");

        entries.Clear();
        var count = length / 24;
        for (var i = 0; i < count; i++)
        {
            offset = start + i * 24;
            var packedType = ReadUInt16BigEndian(data, offset + 18);
            // STYLE/USER and STYLE/FAVORITE use a different fixed-record
            // layout: the high byte is the record type (2 = named slot,
            // 7 = mirror) and the low byte is the slot category (0x11/0x14).
            // PCG records instead use a 16-bit type and subtype at +21.
            var styleRecord = (packedType >> 8) is 2 or 7;
            var type = styleRecord ? (ushort)(packedType >> 8) : packedType;
            var subtype = styleRecord ? (byte)packedType : data[offset + 21];
            var name = NameEncoding.GetString(data, offset, 16).TrimEnd('\0', ' ');
            var sound = !styleRecord && (packedType >> 8) == 4 && subtype == 2;
            entries.Add(new KorfDirectoryEntry(type, subtype, sound ? data[offset + 20] + 1 : 0,
                name, data.AsSpan(offset, 24).ToArray(), sound));
        }
        return new KorfDirectory(entries, true);
    }

    private static bool IsOc31OrOc32(ReadOnlySpan<byte> payload) =>
        payload.Length >= 4 && (payload[..4].SequenceEqual("OC31"u8) || payload[..4].SequenceEqual("OC32"u8));

    private static int FindSignature(byte[] data, ReadOnlySpan<byte> signature)
    {
        var limit = Math.Min(data.Length - signature.Length, 128);
        for (var index = 0; index <= limit; index++)
            if (data.AsSpan(index, signature.Length).SequenceEqual(signature))
                return index;
        return -1;
    }

    private static uint ReadUInt32BigEndian(byte[] data, int offset) =>
        ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16)
        | ((uint)data[offset + 2] << 8) | data[offset + 3];

    private static uint ReadUInt32BigEndian(ReadOnlySpan<byte> data, int offset) =>
        ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16)
        | ((uint)data[offset + 2] << 8) | data[offset + 3];

    private static class Oc31
    {
        public static (byte[] Parameters, byte Checksum) Decompress(ReadOnlySpan<byte> recordPayload)
        {
            if (recordPayload.Length < 9
                || !(recordPayload[..4].SequenceEqual("OC31"u8) || recordPayload[..4].SequenceEqual("OC32"u8)))
                throw new InvalidDataException("Blocul de sunet nu are antet OC31/OC32.");
            var declaredSize = BinaryPrimitives.ReadUInt32LittleEndian(recordPayload.Slice(4, 4));
            if (declaredSize > int.MaxValue)
                throw new InvalidDataException("Dimensiunea decomprimată OC31 este prea mare.");
            var checksum = recordPayload[^1];
            var input = recordPayload.Slice(8, recordPayload.Length - 9);
            var output = new List<byte>((int)declaredSize);
            var p = 0;
            while (p < input.Length && output.Count < declaredSize)
            {
                var flag = input[p++];
                if (flag >= 0x40)
                {
                    Need(input, p, 1);
                    var token = (flag << 8) | input[p++];
                    CopyBack(output, (token >> 2) & 0x7ff, (token >> 13) + 1);
                    CopyLiterals(input, ref p, output, token & 3);
                }
                else if (flag >= 0x20)
                {
                    var kind = flag & 0x1f;
                    int length, distance, extra;
                    if (kind == 0)
                    {
                        Need(input, p, 3);
                        length = input[p++] + 0x22;
                        var packed = (input[p++] << 8) | input[p++];
                        distance = packed >> 2; extra = packed & 3;
                    }
                    else if (kind == 1)
                    {
                        Need(input, p, 4);
                        length = (input[p] << 8) | input[p + 1]; p += 2;
                        var packed = (input[p] << 8) | input[p + 1]; p += 2;
                        distance = packed >> 2; extra = packed & 3;
                    }
                    else
                    {
                        Need(input, p, 2);
                        length = kind + 2;
                        var packed = (input[p++] << 8) | input[p++];
                        distance = packed >> 2; extra = packed & 3;
                    }
                    CopyBack(output, distance, length);
                    CopyLiterals(input, ref p, output, extra);
                }
                else if (flag >= 0x10)
                {
                    var kind = flag & 7;
                    int length, distance, extra;
                    var adjustment = 0x4000 + ((flag & 8) != 0 ? 0x4000 : 0);
                    if (kind == 0)
                    {
                        Need(input, p, 3);
                        length = input[p++] + 0x0a;
                        var packed = (input[p++] << 8) | input[p++];
                        distance = (packed >> 2) + adjustment; extra = packed & 3;
                    }
                    else if (kind == 1)
                    {
                        Need(input, p, 4);
                        length = (input[p] << 8) | input[p + 1]; p += 2;
                        var packed = (input[p] << 8) | input[p + 1]; p += 2;
                        distance = (packed >> 2) + adjustment; extra = packed & 3;
                    }
                    else
                    {
                        Need(input, p, 2);
                        length = kind + 2;
                        var packed = (input[p++] << 8) | input[p++];
                        distance = (packed >> 2) + adjustment; extra = packed & 3;
                    }
                    CopyBack(output, distance, length);
                    CopyLiterals(input, ref p, output, extra);
                }
                else if (flag >= 2)
                {
                    CopyLiterals(input, ref p, output, flag + 2);
                }
                else if (flag == 0)
                {
                    Need(input, p, 1);
                    CopyLiterals(input, ref p, output, input[p++] + 0x12);
                }
                else
                {
                    Need(input, p, 2);
                    var count = (input[p] << 8) | input[p + 1]; p += 2;
                    if (count == 0)
                    {
                        if (output.Count == declaredSize) break;
                        throw new InvalidDataException("Terminator OC31 înainte de dimensiunea declarată.");
                    }
                    CopyLiterals(input, ref p, output, count);
                }
                if (output.Count > declaredSize)
                    throw new InvalidDataException("Blocul OC31 depășește dimensiunea decomprimată declarată.");
            }
            if (output.Count != declaredSize)
                throw new InvalidDataException($"OC31 a produs {output.Count} bytes; antetul declară {declaredSize}.");
            byte calculated = 0;
            foreach (var b in output) calculated ^= b;
            if (calculated != checksum)
                throw new InvalidDataException($"Checksum OC31 invalid (așteptat {checksum}, calculat {calculated}).");
            return (output.ToArray(), checksum);
        }

        private static void Need(ReadOnlySpan<byte> input, int offset, int count)
        {
            if (count < 0 || offset < 0 || count > input.Length - offset)
                throw new InvalidDataException("Date OC31 trunchiate.");
        }

        private static void CopyLiterals(ReadOnlySpan<byte> input, ref int p, List<byte> output, int count)
        {
            Need(input, p, count);
            for (var i = 0; i < count; i++) output.Add(input[p++]);
        }

        private static void CopyBack(List<byte> output, int distance, int count)
        {
            if (distance < 0 || distance >= output.Count || count < 0)
                throw new InvalidDataException("Referință OC31 în afara datelor deja decomprimate.");
            var source = output.Count - distance - 1;
            for (var i = 0; i < count; i++) output.Add(output[source + i]);
        }
    }
}
