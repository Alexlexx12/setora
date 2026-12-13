using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Setora.Native;

public static partial class KorgSetMerger
{
    private const string SampleSourceMetadataFile = "SETORA-SAMPLE-SOURCE.json";
    private const string WorkingSetMetadataFile = "SETORA-WORKING.json";
    private static readonly string[] DependencyCategories = { "SOUND", "MULTISMP", "PCM" };
    private static readonly string[] SampleCategories = { "MULTISMP", "PCM" };

    public static bool IsWorkingSet(KorgSet set) => Directory.Exists(set.Path)
        && File.Exists(MetadataPath(set.Path, WorkingSetMetadataFile));

    private static void MarkWorkingSet(string root) =>
        File.WriteAllText(Path.Combine(root, WorkingSetMetadataFile), "{\"format\":1}");

    public static string ExportCompleteSet(KorgSet set, string outputParent)
    {
        outputParent = Path.GetFullPath(outputParent);
        var sourceRoot = Path.GetFullPath(set.Path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Directory.Exists(set.Path) && (outputParent.Equals(sourceRoot, StringComparison.OrdinalIgnoreCase)
            || outputParent.StartsWith(sourceRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Alege un folder în afara SET-ului deschis.");
        Directory.CreateDirectory(outputParent);
        var name = SafeName(set.DisplayName.EndsWith(".SET", StringComparison.OrdinalIgnoreCase) ? set.DisplayName[..^4] : set.DisplayName);
        var output = Path.Combine(outputParent, name + ".SET");
        for (var suffix = 2; Directory.Exists(output) || File.Exists(output); suffix++)
            output = Path.Combine(outputParent, $"{name} ({suffix}).SET");
        var staging = Path.Combine(outputParent, ".setora-export-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopySetTo(set, staging, nativeExport: true);
            VerifySetCopy(set, staging, nativeExport: true);
            PrepareNativeExport(staging);
            _ = KorgSetReader.Load(staging);
            Directory.Move(staging, output);
            // Editor provenance lives on this PC, outside the folder loaded by the keyboard.
            try { RememberExport(set, output); }
            catch { /* The native SET was saved successfully; only the local editing cache is unavailable. */ }
            return output;
        }
        catch
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            throw;
        }
    }

    private static KorgSet ImportKeyboardSets(KorgSet destination, IReadOnlyList<MergeKbdSetRequest> requests)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(requests);
        if (!Directory.Exists(destination.Path)) throw new InvalidOperationException("Importul rapid cere un SET destinație salvat ca folder.");
        if (requests.Count == 0) throw new InvalidOperationException("Coada de import KBD SET este goală.");
        var source = requests[0].SourceSet;
        if (requests.Any(r => !SameSet(r.DestinationSet, destination) || !SameSet(r.SourceSet, source)))
            throw new InvalidOperationException("Importul KBD SET trebuie să aibă aceeași sursă și aceeași destinație.");
        if (requests.Any(r => r.SourceProgram.KbdSetRecord is null))
            throw new InvalidDataException("Unul dintre KBD SET-uri nu are înregistrarea completă verificată.");

        var initializeSounds = !SameSet(source, destination) && !IsKeyboardSetSource(destination, source);
        if (initializeSounds && (destination.SoundBanks.Any(b => b.Programs.Count > 0)
            || (destination.KeyboardSetBanks?.Any(b => b.Programs.Count > 0) ?? false)
            || (destination.StyleBanks?.Any(b => b.Programs.Count > 0) ?? false)))
            return ImportKeyboardSetsAcrossLibraries(destination, requests);

        var changes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var request in requests)
        {
            if (Path.GetFileName(request.DestinationBankFile) != request.DestinationBankFile)
                throw new InvalidDataException("Nume de bancă invalid.");
            var path = Path.Combine(destination.Path, "KEYBOARDSET", request.DestinationBankFile);
            if (!changes.TryGetValue(path, out var current)) current = File.ReadAllBytes(path);
            changes[path] = KorfKeyboardSetWriter.CopyToSlot(current, request.SourceProgram.KbdSetRecord!, request.DestinationSlot, request.DestinationBankFile);
        }

        KorgSet? result = null;
        void Commit()
        {
            var snapshot = destination;
            if (initializeSounds)
            {
                // SOUND files are exact copies of the already-read source.
                // Reuse their parsed records instead of decoding them again.
                snapshot = destination with
                {
                    SoundBanks = source.SoundBanks.Select(bank => bank with
                    {
                        Programs = bank.Programs.Select(p => p with { SetPath = destination.Path }).ToArray()
                    }).ToArray(),
                    LoadWarnings = source.LoadWarnings
                };
                changes[MetadataPath(destination.Path, KbdSourceMetadataFile)] =
                    JsonSerializer.SerializeToUtf8Bytes(CreateSourceMetadata(destination.Path, source, DependencyCategories));
                changes[MetadataPath(destination.Path, SampleSourceMetadataFile)] =
                    JsonSerializer.SerializeToUtf8Bytes(CreateSourceMetadata(destination.Path, source, SampleCategories));
            }
            ApplyFilesAtomically(changes, () =>
            {
                var updated = KorgSetReader.RefreshBanks(snapshot, "KEYBOARDSET", requests.Select(r => r.DestinationBankFile));
                foreach (var request in requests)
                {
                    var actual = updated.KeyboardSetBanks!.First(b => b.FileName.Equals(request.DestinationBankFile, StringComparison.OrdinalIgnoreCase))
                        .Programs.FirstOrDefault(p => p.Slot == request.DestinationSlot)?.KbdSetRecord;
                    if (actual is null || actual.Name != request.SourceProgram.KbdSetRecord!.Name
                        || !actual.CompressedRecord.AsSpan().SequenceEqual(request.SourceProgram.KbdSetRecord.CompressedRecord))
                        throw new InvalidDataException($"KBD SET-ul «{request.SourceProgram.Name}» nu a trecut verificarea după scriere.");
                }
                result = updated;
            });
        }

        if (initializeSounds)
        {
            // A new blank SET already owns its template's sample library.
            // Reuse it when both copies are unchanged, and install SOUND only.
            var categories = HasSampleLibraryFromSource(destination, source) ? new[] { "SOUND" } : DependencyCategories;
            ReplaceCategoriesTransactionally(destination, source, categories, Commit);
        }
        else Commit();
        return result!;
    }

    private static bool HasSampleLibraryFromSource(KorgSet destination, KorgSet source)
    {
        try
        {
            var path = MetadataPath(destination.Path, SampleSourceMetadataFile);
            if (!File.Exists(path)) return false;
            var metadata = JsonSerializer.Deserialize<KeyboardSetSourceMetadata>(File.ReadAllText(path));
            return metadata is not null
                && Path.GetFullPath(metadata.Path).Equals(Path.GetFullPath(source.Path), StringComparison.OrdinalIgnoreCase)
                && metadata.RootPrefix.Equals(source.RootPrefix, StringComparison.OrdinalIgnoreCase)
                && metadata.SourceStamp == GetDependencyStamp(source, SampleCategories)
                && metadata.DestinationStamp == GetDependencyStamp(destination, SampleCategories);
        }
        catch { return false; }
    }

    private static KeyboardSetSourceMetadata CreateSourceMetadata(string setRoot, KorgSet source, string[] categories) =>
        new(Path.GetFullPath(source.Path), source.RootPrefix, GetDependencyStamp(source, categories),
            GetDependencyStamp(new KorgSet(setRoot, "", Array.Empty<SoundBank>()), categories));

    internal static string GetDependencyStamp(KorgSet set, string[] categories)
    {
        var stamp = new StringBuilder();
        if (!Directory.Exists(set.Path))
        {
            var archive = new FileInfo(set.Path);
            if (!archive.Exists) throw new FileNotFoundException("Arhiva SET nu mai există.", set.Path);
            stamp.Append(set.RootPrefix).Append('|').Append(archive.Length).Append('|').Append(archive.LastWriteTimeUtc.Ticks);
        }
        else
        {
            foreach (var category in categories)
            {
                stamp.Append(category).Append('\n');
                var directory = Path.Combine(set.Path, category);
                if (!Directory.Exists(directory)) { stamp.Append("missing\n"); continue; }
                foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    if (IsInternalFile(Path.GetRelativePath(set.Path, path))) continue;
                    var file = new FileInfo(path);
                    stamp.Append(Path.GetRelativePath(set.Path, path).ToUpperInvariant()).Append('|')
                        .Append(file.Length).Append('|').Append(file.LastWriteTimeUtc.Ticks).Append('\n');
                }
            }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp.ToString())));
    }

    private static void ReplaceCategoriesTransactionally(KorgSet destination, KorgSet source, string[] categories, Action commit)
    {
        var root = Path.Combine(Path.GetFullPath(destination.Path), ".setora-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var movedOriginals = new List<string>();
        var installed = new List<string>();
        var canClean = true;
        try
        {
            var sourceStamp = GetDependencyStamp(source, DependencyCategories);
            foreach (var category in categories)
                CopyCategoryFromSet(source, category, Path.Combine(root, "new", category));
            if (sourceStamp != GetDependencyStamp(source, DependencyCategories))
                throw new IOException("Setul sursă s-a schimbat în timpul copierii. Reîncarcă-l și repetă importul.");

            Directory.CreateDirectory(Path.Combine(root, "backup"));
            foreach (var category in categories)
            {
                var target = Path.Combine(destination.Path, category);
                if (Directory.Exists(target))
                {
                    Directory.Move(target, Path.Combine(root, "backup", category));
                    movedOriginals.Add(category);
                }
                Directory.Move(Path.Combine(root, "new", category), target);
                installed.Add(category);
            }
            commit();
        }
        catch (Exception failure)
        {
            try
            {
                foreach (var category in installed.AsEnumerable().Reverse())
                    Directory.Move(Path.Combine(destination.Path, category), Path.Combine(root, "new", category));
                foreach (var category in movedOriginals.AsEnumerable().Reverse())
                    Directory.Move(Path.Combine(root, "backup", category), Path.Combine(destination.Path, category));
            }
            catch (Exception rollbackFailure)
            {
                canClean = false;
                throw new IOException($"Importul a fost oprit. Copiile de recuperare sunt păstrate în {root}.", new AggregateException(failure, rollbackFailure));
            }
            throw;
        }
        finally
        {
            if (canClean)
                try { Directory.Delete(root, true); }
                catch { /* Completed imports remain valid if cleanup is delayed. */ }
        }
    }
}
