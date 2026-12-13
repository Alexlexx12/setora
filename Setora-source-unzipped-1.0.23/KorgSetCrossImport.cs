using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Diagnostics;

namespace Setora.Native;

public static partial class KorgSetMerger
{
    private const string ImportedSoundsMetadataFile = "SETORA-IMPORTED-SOUNDS.json";
    private sealed record ImportedSound(string Bank, int Slot, string ParametersHash);
    private sealed record ImportedSoundCache(string DestinationStamp, Dictionary<string, ImportedSound> Sounds);

    private static KorgSet ImportKeyboardSetsAcrossLibraries(KorgSet destination, IReadOnlyList<MergeKbdSetRequest> requests)
    {
        var timer = Stopwatch.StartNew();
        void Trace(string stage) => Pa4SampleLibrary.Diagnostic?.Invoke($"Cross import {stage}: {timer.ElapsedMilliseconds} ms");
        var source = requests[0].SourceSet;
        var sourceStamp = GetDependencyStamp(source, DependencyCategories);
        var destinationStamp = GetDependencyStamp(destination, DependencyCategories);
        var cachePath = MetadataPath(destination.Path, ImportedSoundsMetadataFile);
        var imports = new Dictionary<string, ImportedSound>();
        try
        {
            if (File.Exists(cachePath))
            {
                var previous = JsonSerializer.Deserialize<ImportedSoundCache>(File.ReadAllText(cachePath));
                if (previous?.DestinationStamp == destinationStamp) imports = previous.Sounds;
            }
        }
        catch { /* Missing or stale cache only disables the reuse shortcut. */ }

        var changes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var preparedKeyboards = new Dictionary<(string Bank, int Slot), KbdSetRecord>();
        var soundBanks = destination.SoundBanks.ToDictionary(bank => bank.FileName,
            bank => bank.Programs.ToList(), StringComparer.OrdinalIgnoreCase);
        var sourcePrefix = Path.GetFullPath(source.Path).ToUpperInvariant() + "|" + source.RootPrefix + "|" + sourceStamp + "|";
        var reserved = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var program in (destination.KeyboardSetBanks ?? Array.Empty<SoundBank>()).SelectMany(bank => bank.Programs))
        {
            if (program.KbdSetRecord is null) continue;
            foreach (var selector in Pa4KeyboardSet.Selectors(program.KbdSetRecord))
            {
                if (selector.UserBank is not { } bank) continue;
                if (!reserved.TryGetValue(bank, out var positions)) reserved[bank] = positions = new();
                positions.Add(selector.Slot);
            }
        }
        Trace("reserved");
        Pa4DependencyMerger? dependencies = null;

        Pa4KeyboardSet.Selector Resolve(Pa4KeyboardSet.Selector selector, string part)
        {
            var bankFile = selector.UserBank;
            if (bankFile is null) return selector;
            var original = source.SoundBanks.FirstOrDefault(bank => bank.FileName.Equals(bankFile, StringComparison.OrdinalIgnoreCase))?
                .Programs.FirstOrDefault(program => program.Slot == selector.Slot)?.SoundRecord;
            if (original is null)
                throw new InvalidDataException($"{part} folosește {bankFile}, poziția {selector.Slot}, dar acest sunet lipsește din SET-ul sursă.");
            if (!original.IsValidated) throw new InvalidDataException($"Sunetul «{original.Name}» din {part} nu poate fi citit complet.");
            var key = Hash(Encoding.UTF8.GetBytes(sourcePrefix + bankFile + "|" + selector.Slot + "|" + Hash(original.DecompressedParameters)));
            if (imports.TryGetValue(key, out var cached) && soundBanks.TryGetValue(cached.Bank, out var cachedBank)
                && cachedBank.FirstOrDefault(program => program.Slot == cached.Slot)?.SoundRecord is { } cachedRecord
                && Hash(cachedRecord.DecompressedParameters) == cached.ParametersHash)
                return Pa4KeyboardSet.Selector.ForSlot(cached.Bank, cached.Slot);

            dependencies ??= new Pa4DependencyMerger(destination, source);
            var prepared = dependencies.PrepareTone(source, original);
            var drum = bankFile.StartsWith("USERDK", StringComparison.OrdinalIgnoreCase);
            foreach (var bank in soundBanks.Where(pair => pair.Key.StartsWith("USERDK", StringComparison.OrdinalIgnoreCase) == drum))
            {
                var same = bank.Value.FirstOrDefault(program => program.SoundRecord is { IsValidated: true } record
                    && record.DecompressedParameters.AsSpan().SequenceEqual(prepared.DecompressedParameters));
                if (same is null) continue;
                imports[key] = new ImportedSound(bank.Key, same.Slot, Hash(prepared.DecompressedParameters));
                return Pa4KeyboardSet.Selector.ForSlot(bank.Key, same.Slot);
            }

            var candidates = new[] { bankFile }.Concat(Enumerable.Range(1, drum ? 3 : 6)
                .Select(number => $"USER{(drum ? "DK" : "")}{number:00}.PCG")).Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var candidate in candidates)
            {
                if (!soundBanks.TryGetValue(candidate, out var programs)) programs = new List<ProgramEntry>();
                var occupied = programs.Select(program => program.Slot).ToHashSet();
                if (reserved.TryGetValue(candidate, out var positions)) occupied.UnionWith(positions);
                if (occupied.Count >= 128) continue;
                var path = Path.Combine(destination.Path, "SOUND", candidate);
                if (!changes.TryGetValue(path, out var bytes))
                {
                    bytes = File.Exists(path) ? File.ReadAllBytes(path)
                        : KorfPcgWriter.ClearSoundBank(Pa4SampleLibrary.ReadSetFile(source, "SOUND/" + bankFile)
                            ?? throw new FileNotFoundException($"Lipsește {bankFile} din sursă."));
                }
                var entries = KorgSetReader.ReadPcgSoundRecords(bytes);
                if (entries.Any(record => KorfKeyboardSetWriter.UsesTlv(record.DirectoryEntry)
                    != KorfKeyboardSetWriter.UsesTlv(prepared.DirectoryEntry))) continue;
                occupied.UnionWith(entries.Select(record => record.Slot));
                var slot = Enumerable.Range(1, 128).FirstOrDefault(slot => !occupied.Contains(slot));
                if (slot == 0) continue;
                changes[path] = KorfPcgWriter.CopyToneToSlot(bytes, prepared, slot, candidate);
                var actual = KorgSetReader.ReadPcgSoundRecords(changes[path]).Single(record => record.Slot == slot);
                programs.Add(new ProgramEntry(slot, actual.Name, candidate, destination.Path) { SoundRecord = actual });
                soundBanks[candidate] = programs;
                imports[key] = new ImportedSound(candidate, slot, Hash(actual.DecompressedParameters));
                return Pa4KeyboardSet.Selector.ForSlot(candidate, slot);
            }
            throw new InvalidOperationException($"Nu mai există poziții SOUND libere compatibile pentru «{original.Name}». Eliberează o poziție în destinație.");
        }

        foreach (var request in requests)
        {
            if (Path.GetFileName(request.DestinationBankFile) != request.DestinationBankFile)
                throw new InvalidDataException("Nume de bancă invalid.");
            var remapped = Pa4KeyboardSet.Remap(request.SourceProgram.KbdSetRecord!, Resolve);
            var path = Path.Combine(destination.Path, "KEYBOARDSET", request.DestinationBankFile);
            if (!changes.TryGetValue(path, out var current)) current = File.ReadAllBytes(path);
            changes[path] = KorfKeyboardSetWriter.CopyToSlot(current, remapped, request.DestinationSlot, request.DestinationBankFile);
            preparedKeyboards[(request.DestinationBankFile, request.DestinationSlot)] = remapped;
        }
        Trace("keyboard prepared");
        if (dependencies is not null)
            foreach (var pair in dependencies.GetFilesToWrite(destination.Path)) changes[pair.Key] = pair.Value;
        Trace("files prepared");
        if (sourceStamp != GetDependencyStamp(source, DependencyCategories)
            || destinationStamp != GetDependencyStamp(destination, DependencyCategories))
            throw new IOException("Un SET s-a schimbat în timpul pregătirii importului. Reîncarcă seturile.");

        KorgSet? result = null;
        ApplyFilesAtomically(changes, () =>
        {
            var changedSounds = changes.Keys.Where(path => Path.GetDirectoryName(path)!.Equals(Path.Combine(destination.Path, "SOUND"), StringComparison.OrdinalIgnoreCase))
                .Select(path => Path.GetFileName(path));
            var updated = KorgSetReader.RefreshBanks(destination, "SOUND", changedSounds);
            updated = KorgSetReader.RefreshBanks(updated, "KEYBOARDSET", requests.Select(request => request.DestinationBankFile));
            foreach (var (position, expected) in preparedKeyboards)
            {
                var actual = updated.KeyboardSetBanks!.First(bank => bank.FileName.Equals(position.Bank, StringComparison.OrdinalIgnoreCase))
                    .Programs.FirstOrDefault(program => program.Slot == position.Slot)?.KbdSetRecord;
                if (actual is null || !actual.CompressedRecord.AsSpan().SequenceEqual(expected.CompressedRecord))
                    throw new InvalidDataException($"KBD SET-ul «{expected.Name}» nu a fost scris complet.");
            }
            result = updated;
        });
        Trace("files applied");
        // The transfer is already committed. Failure to save a speed cache must not undo or misreport it.
        try
        {
            dependencies?.CommitCache();
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            File.WriteAllText(cachePath, JsonSerializer.Serialize(new ImportedSoundCache(GetDependencyStamp(result!, DependencyCategories), imports)));
        }
        catch { }
        return result!;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
