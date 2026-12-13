using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Setora.Native;

public static partial class KorgSetMerger
{
    private const string KbdSourceMetadataFile = "SETORA-KBD-SOURCE.json";

    public static string MergeKeyboardSetsToNewSet(KorgSet destination, IReadOnlyList<MergeKbdSetRequest> keyboardSets, string outputParent)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(keyboardSets);
        if (keyboardSets.Count == 0) throw new InvalidOperationException("Nu ai pus niciun KBD SET în coada de merge.");
        if (keyboardSets.Any(item => item.SourceProgram.KbdSetRecord is null))
            throw new InvalidDataException("Unul dintre KBD SET-uri nu are înregistrarea completă verificată.");
        var source = keyboardSets[0].SourceSet;
        if (keyboardSets.Any(item => !SameSet(item.SourceSet, source)))
            throw new InvalidOperationException("Mută KBD SET-uri din același SET sursă într-o singură operație, ca să păstrăm corect sunetele și sample-urile folosite.");
        outputParent = Path.GetFullPath(outputParent);
        var destinationPath = Path.GetFullPath(destination.Path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Directory.Exists(destination.Path) && (outputParent.Equals(destinationPath, StringComparison.OrdinalIgnoreCase)
            || outputParent.StartsWith(destinationPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Alege o locație în afara SET-ului original.");
        Directory.CreateDirectory(outputParent);
        var baseName = MergedBaseName(destination.DisplayName);
        var outputRoot = Path.Combine(outputParent, baseName + ".SET");
        for (var suffix = 2; Directory.Exists(outputRoot) || File.Exists(outputRoot); suffix++)
            outputRoot = Path.Combine(outputParent, $"{baseName} ({suffix}).SET");
        var stagingRoot = Path.Combine(outputParent, "." + Path.GetFileName(outputRoot) + ".setora-" + Guid.NewGuid().ToString("N"));

        try
        {
            CopySetTo(destination, stagingRoot);
            VerifySetCopy(destination, stagingRoot);
            WriteKeyboardSetSource(stagingRoot, destination);
            MarkWorkingSet(stagingRoot);
            var working = destination with
            {
                Path = stagingRoot,
                RootPrefix = string.Empty,
                SoundBanks = destination.SoundBanks.Select(bank => bank with
                {
                    Programs = bank.Programs.Select(program => program with { SetPath = stagingRoot }).ToArray()
                }).ToArray()
            };
            _ = ImportKeyboardSets(working, keyboardSets.Select(request => request with { DestinationSet = working }).ToArray());
            Directory.Move(stagingRoot, outputRoot);
            Pa4SampleLibrary.RelocateCache(stagingRoot, outputRoot);
            return outputRoot;
        }
        catch
        {
            if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, true);
            throw;
        }
    }

    public static bool CanAppendKeyboardSetsFromSource(KorgSet destination, KorgSet source) =>
        Directory.Exists(destination.Path);

    public static KorgSet MergeKeyboardSetsIntoExistingSet(KorgSet destination, IReadOnlyList<MergeKbdSetRequest> keyboardSets) =>
        ImportKeyboardSets(destination, keyboardSets);

    private static bool IsKeyboardSetSource(KorgSet destination, KorgSet source)
    {
        try
        {
            var metadataPath = MetadataPath(destination.Path, KbdSourceMetadataFile);
            if (File.Exists(metadataPath))
            {
                var metadata = JsonSerializer.Deserialize<KeyboardSetSourceMetadata>(File.ReadAllText(metadataPath));
                if (metadata is not null && metadata.SourceStamp is not null && metadata.DestinationStamp is not null
                    && Path.GetFullPath(metadata.Path).Equals(Path.GetFullPath(source.Path), StringComparison.OrdinalIgnoreCase)
                    && metadata.RootPrefix.Equals(source.RootPrefix, StringComparison.OrdinalIgnoreCase)
                    && metadata.SourceStamp == GetDependencyStamp(source, DependencyCategories)
                    && metadata.DestinationStamp == GetDependencyStamp(destination, DependencyCategories))
                    return true;
            }

            if (File.Exists(MetadataPath(destination.Path, ImportedSoundsMetadataFile))) return false;

            // Migrate working sets created by earlier Setora versions. Those
            // versions copied the source dependencies but did not record their
            // origin, so verify all three PA4X dependency folders once.
            if (!Directory.Exists(destination.Path) || SameSet(destination, source)
                || !destination.SoundBanks.Any(bank => bank.Programs.Count > 0)
                || !DependencyCategoriesMatch(destination, source)) return false;
            try { WriteKeyboardSetSource(destination.Path, source); }
            catch { /* The verified import can continue even if the marker is read-only. */ }
            return true;
        }
        catch { return false; }
    }

    private static bool DependencyCategoriesMatch(KorgSet destination, KorgSet source)
    {
        var anyFiles = false;
        foreach (var category in new[] { "SOUND", "MULTISMP", "PCM" })
        {
            var destinationFiles = GetCategoryFingerprint(destination, category);
            var sourceFiles = GetCategoryFingerprint(source, category);
            if (destinationFiles.Count != sourceFiles.Count) return false;
            if (sourceFiles.Count > 0) anyFiles = true;
            foreach (var pair in sourceFiles)
                if (!destinationFiles.TryGetValue(pair.Key, out var value) || value != pair.Value)
                    return false;
        }
        return anyFiles;
    }

    private static Dictionary<string, (long Length, string Hash)> GetCategoryFingerprint(KorgSet set, string category)
    {
        var files = new Dictionary<string, (long Length, string Hash)>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(set.Path))
        {
            var categoryPath = Path.Combine(set.Path, category);
            if (!Directory.Exists(categoryPath)) return files;
            foreach (var path in Directory.EnumerateFiles(categoryPath, "*", SearchOption.AllDirectories))
            {
                if (IsInternalFile(Path.GetRelativePath(categoryPath, path))) continue;
                using var stream = File.OpenRead(path);
                files[Path.GetRelativePath(categoryPath, path).Replace('\\', '/')] = (stream.Length, Convert.ToHexString(SHA256.HashData(stream)));
            }
            return files;
        }

        using var archive = ZipFile.OpenRead(set.Path);
        var prefix = set.RootPrefix.Replace('\\', '/').TrimStart('/');
        if (prefix.Length > 0 && !prefix.EndsWith('/')) prefix += "/";
        var categoryPrefix = prefix + category + "/";
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (!name.StartsWith(categoryPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            var relative = name[categoryPrefix.Length..];
            if (relative.Length == 0 || relative.EndsWith('/') || IsInternalFile(relative)) continue;
            using var stream = entry.Open();
            files[relative] = (entry.Length, Convert.ToHexString(SHA256.HashData(stream)));
        }
        return files;
    }

    private static void WriteKeyboardSetSource(string setRoot, KorgSet source)
    {
        var metadata = CreateSourceMetadata(setRoot, source, DependencyCategories);
        File.WriteAllText(MetadataPath(setRoot, KbdSourceMetadataFile), JsonSerializer.Serialize(metadata));
    }

    private sealed record KeyboardSetSourceMetadata(string Path, string RootPrefix, string? SourceStamp = null, string? DestinationStamp = null);

    public static string CreateNewSetFromTemplate(KorgSet template, string outputParent, string setName)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentException.ThrowIfNullOrWhiteSpace(setName);
        outputParent = Path.GetFullPath(outputParent);
        var templatePath = Path.GetFullPath(template.Path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Directory.Exists(template.Path)
            && (outputParent.Equals(templatePath, StringComparison.OrdinalIgnoreCase)
                || outputParent.StartsWith(templatePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Alege o locație în afara SET-ului folosit ca model.");

        Directory.CreateDirectory(outputParent);
        var baseName = SafeName(setName);
        var outputRoot = Path.Combine(outputParent, baseName + ".SET");
        for (var suffix = 2; Directory.Exists(outputRoot) || File.Exists(outputRoot); suffix++)
            outputRoot = Path.Combine(outputParent, $"{baseName} ({suffix}).SET");
        var stagingRoot = Path.Combine(outputParent, "." + Path.GetFileName(outputRoot) + ".setora-" + Guid.NewGuid().ToString("N"));

        try
        {
            CopySetTo(template, stagingRoot);
            VerifySetCopy(template, stagingRoot);
            var soundDirectory = Path.Combine(stagingRoot, "SOUND");
            var soundBanks = Directory.EnumerateFiles(soundDirectory, "USER*.PCG", SearchOption.TopDirectoryOnly).ToArray();
            foreach (var bankPath in soundBanks)
            {
                var original = File.ReadAllBytes(bankPath);
                byte[] cleared;
                try { cleared = KorfPcgWriter.ClearSoundBank(original); }
                catch (InvalidDataException ex)
                {
                    // Some PA4X PCGs have a legacy offset table layout. If the
                    // same SET already has a verified empty bank of the same
                    // type, reuse its native empty-bank structure.
                    var isDrumKit = Path.GetFileName(bankPath).Contains("DK", StringComparison.OrdinalIgnoreCase);
                    var emptyBank = soundBanks.FirstOrDefault(candidate =>
                    {
                        if (Path.GetFileName(candidate).Contains("DK", StringComparison.OrdinalIgnoreCase) != isDrumKit) return false;
                        try { return new FileInfo(candidate).Length <= 128 && KorgSetReader.ReadPcgSoundRecords(File.ReadAllBytes(candidate)).Count == 0; }
                        catch { return false; }
                    });
                    if (emptyBank is null)
                        throw new InvalidDataException($"Nu pot crea o bancă SOUND goală compatibilă pentru {Path.GetFileName(bankPath)}. SET-ul nu conține un PCG gol de același tip și formatul acestui bank nu poate fi rescris în siguranță.", ex);
                    cleared = File.ReadAllBytes(emptyBank);
                }
                File.SetAttributes(bankPath, FileAttributes.Normal);
                File.WriteAllBytes(bankPath, cleared);
            }
            // Keep the STYLE and KBD SET bank files so the new SET shows its
            // empty user banks and can receive complete records by drag/drop.
            var keyboardDirectory = Path.Combine(stagingRoot, "KEYBOARDSET");
            if (Directory.Exists(keyboardDirectory))
            {
                foreach (var bankPath in Directory.EnumerateFiles(keyboardDirectory, "USER*.PRF", SearchOption.TopDirectoryOnly).ToArray())
                {
                    var cleared = KorfKeyboardSetWriter.CreateBlankBank(File.ReadAllBytes(bankPath));
                    File.SetAttributes(bankPath, FileAttributes.Normal);
                    File.WriteAllBytes(bankPath, cleared);
                }
            }
            var styleDirectory = Path.Combine(stagingRoot, "STYLE");
            if (Directory.Exists(styleDirectory))
            {
                foreach (var bankPath in Directory.EnumerateFiles(styleDirectory, "*.STY", SearchOption.TopDirectoryOnly).ToArray())
                {
                    var cleared = KorfKeyboardSetWriter.ClearAllSlots(File.ReadAllBytes(bankPath));
                    File.SetAttributes(bankPath, FileAttributes.Normal);
                    File.WriteAllBytes(bankPath, cleared);
                }
            }
            var padDirectory = Path.Combine(stagingRoot, "PAD");
            if (Directory.Exists(padDirectory))
            {
                foreach (var bankPath in Directory.EnumerateFiles(padDirectory, "USER*.PAD", SearchOption.TopDirectoryOnly).ToArray())
                {
                    var cleared = KorfKeyboardSetWriter.ClearAllSlots(File.ReadAllBytes(bankPath));
                    File.SetAttributes(bankPath, FileAttributes.Normal);
                    File.WriteAllBytes(bankPath, cleared);
                }
            }
            // Keep GLOBAL, MULTISMP and PCM for the PA4X sample infrastructure.
            foreach (var category in new[] { "PERFORM", "SONGBOOK" })
            {
                var categoryPath = Path.Combine(stagingRoot, category);
                if (Directory.Exists(categoryPath)) Directory.Delete(categoryPath, true);
            }
            var blankSet = KorgSetReader.Load(stagingRoot);
            if (blankSet.SoundBanks.Any(bank => bank.Programs.Count > 0)
                || blankSet.StyleBanks?.Any(bank => bank.Programs.Count > 0) == true
                || blankSet.KeyboardSetBanks?.Any(bank => bank.Programs.Count > 0) == true
                || blankSet.PadBanks?.Any(bank => bank.Programs.Count > 0) == true)
                throw new InvalidDataException("Verificarea categoriilor goale pentru SET-ul nou a eșuat.");
            // A blank SOUND bank cannot inherit a completed KBD import marker.
            var importedSource = Path.Combine(stagingRoot, KbdSourceMetadataFile);
            if (File.Exists(importedSource)) File.Delete(importedSource);
            File.WriteAllText(Path.Combine(stagingRoot, SampleSourceMetadataFile),
                JsonSerializer.Serialize(CreateSourceMetadata(stagingRoot, template, SampleCategories)));
            MarkWorkingSet(stagingRoot);
            Directory.Move(stagingRoot, outputRoot);
            return outputRoot;
        }
        catch
        {
            if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, true);
            throw;
        }
    }

    public static string MergeToNewSet(KorgSet destination, IReadOnlyList<MergeToneRequest> tones, string outputParent)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(tones);
        if (tones.Count == 0) throw new InvalidOperationException("Nu ai pus niciun ton în coada de merge.");
        if (tones.Any(t => t.SourceProgram.SoundRecord is null || !t.SourceProgram.SoundRecord.IsValidated))
            throw new InvalidDataException("Unul dintre tonuri nu are blocul PCG verificat.");
        outputParent = Path.GetFullPath(outputParent);
        var destinationPath = Path.GetFullPath(destination.Path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Directory.Exists(destination.Path)
            && (outputParent.Equals(destinationPath, StringComparison.OrdinalIgnoreCase)
                || outputParent.StartsWith(destinationPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Alege o locație în afara SET-ului original.");
        Pa4DependencyMerger? dependencies = tones.Any(request => !SameSet(request.SourceSet, destination))
            ? new Pa4DependencyMerger(destination)
            : null;
        var preparedTones = tones.Select(request => dependencies?.PrepareTone(request.SourceSet, request.SourceProgram.SoundRecord!)
            ?? request.SourceProgram.SoundRecord!).ToArray();
        Directory.CreateDirectory(outputParent);
        var baseName = MergedBaseName(destination.DisplayName);
        var outputRoot = Path.Combine(outputParent, baseName + ".SET");
        for (var suffix = 2; Directory.Exists(outputRoot) || File.Exists(outputRoot); suffix++)
            outputRoot = Path.Combine(outputParent, $"{baseName} ({suffix}).SET");
        var stagingRoot = Path.Combine(outputParent, "." + Path.GetFileName(outputRoot) + ".setora-" + Guid.NewGuid().ToString("N"));

        try
        {
            CopySetTo(destination, stagingRoot);
            VerifySetCopy(destination, stagingRoot);
            var bankBytes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < tones.Count; index++)
            {
                var request = tones[index];
                var bankPath = Path.Combine(stagingRoot, "SOUND", request.DestinationBankFile);
                if (!File.Exists(bankPath))
                    throw new FileNotFoundException($"Banca destinație {request.DestinationBankFile} nu există în SET-ul ales.");
                if (!bankBytes.TryGetValue(bankPath, out var current))
                    current = File.ReadAllBytes(bankPath);
                var updated = KorfPcgWriter.CopyToneToSlot(current, preparedTones[index], request.DestinationSlot, request.DestinationBankFile);
                bankBytes[bankPath] = updated;
            }
            foreach (var pair in bankBytes)
            {
                var temp = pair.Key + ".setora.tmp";
                File.WriteAllBytes(temp, pair.Value);
                File.SetAttributes(pair.Key, FileAttributes.Normal);
                File.Move(temp, pair.Key, true);
            }
            if (dependencies is not null)
                foreach (var dependency in dependencies.GetFilesToWrite(stagingRoot))
                {
                    var temp = dependency.Key + ".setora.tmp";
                    File.WriteAllBytes(temp, dependency.Value);
                    if (File.Exists(dependency.Key)) File.SetAttributes(dependency.Key, FileAttributes.Normal);
                    File.Move(temp, dependency.Key, true);
                }
            MarkWorkingSet(stagingRoot);
            Directory.Move(stagingRoot, outputRoot);
            return outputRoot;
        }
        catch
        {
            if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, true);
            throw;
        }
    }

    public static KorgSet MergeTonesIntoExistingSet(KorgSet destination, IReadOnlyList<MergeToneRequest> tones)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(tones);
        if (!Directory.Exists(destination.Path))
            throw new InvalidOperationException("Importul rapid cere un SET destinație salvat ca folder.");
        if (tones.Count == 0) throw new InvalidOperationException("Nu ai pus niciun ton în coada de merge.");
        if (tones.Any(request => !SameSet(request.DestinationSet, destination)))
            throw new InvalidOperationException("Tonurile din coadă nu au același SET destinație.");
        if (tones.Any(request => request.SourceProgram.SoundRecord is not { IsValidated: true }))
            throw new InvalidDataException("Unul dintre tonuri nu are blocul PCG verificat.");

        Pa4DependencyMerger? dependencies = tones.Any(request => !SameSet(request.SourceSet, destination))
            ? new Pa4DependencyMerger(destination)
            : null;
        var prepared = tones.Select(request => dependencies?.PrepareTone(request.SourceSet, request.SourceProgram.SoundRecord!)
            ?? request.SourceProgram.SoundRecord!).ToArray();
        var changes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < tones.Count; index++)
        {
            var request = tones[index];
            var bankPath = Path.Combine(destination.Path, "SOUND", request.DestinationBankFile);
            if (!File.Exists(bankPath)) throw new FileNotFoundException($"Banca destinație {request.DestinationBankFile} nu există.");
            if (!changes.TryGetValue(bankPath, out var current)) current = File.ReadAllBytes(bankPath);
            changes[bankPath] = KorfPcgWriter.CopyToneToSlot(current, prepared[index], request.DestinationSlot, request.DestinationBankFile);
        }
        if (dependencies is not null)
            foreach (var pair in dependencies.GetFilesToWrite(destination.Path)) changes[pair.Key] = pair.Value;

        KorgSet? updated = null;
        ApplyFilesAtomically(changes, () =>
        {
            var reread = KorgSetReader.RefreshBanks(destination, "SOUND", tones.Select(t => t.DestinationBankFile));
            for (var index = 0; index < tones.Count; index++)
            {
                var request = tones[index];
                var found = reread.SoundBanks.FirstOrDefault(bank => bank.FileName.Equals(request.DestinationBankFile, StringComparison.OrdinalIgnoreCase))?
                    .Programs.FirstOrDefault(program => program.Slot == request.DestinationSlot);
                var record = found?.SoundRecord;
                if (record is null || !record.IsValidated
                    || !record.CompressedRecord.AsSpan().SequenceEqual(prepared[index].CompressedRecord))
                    throw new InvalidDataException($"Tonul «{request.SourceProgram.Name}» nu a trecut verificarea după scriere.");
            }
            updated = reread;
        });
        return updated!;
    }

    private static void ApplyFilesAtomically(IReadOnlyDictionary<string, byte[]> changes, Action verify)
    {
        var transaction = Guid.NewGuid().ToString("N");
        var files = changes.Select(pair => (Target: pair.Key, Temp: pair.Key + ".setora-" + transaction + ".tmp",
            Backup: pair.Key + ".setora-" + transaction + ".bak", HadOriginal: File.Exists(pair.Key))).ToArray();
        try
        {
            foreach (var file in files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
                File.WriteAllBytes(file.Temp, changes[file.Target]);
            }
            foreach (var file in files)
            {
                if (file.HadOriginal)
                {
                    File.SetAttributes(file.Target, FileAttributes.Normal);
                    File.Move(file.Target, file.Backup);
                }
                File.Move(file.Temp, file.Target);
            }
            verify();
        }
        catch
        {
            foreach (var file in files.Reverse())
            {
                if (File.Exists(file.Backup))
                {
                    if (File.Exists(file.Target)) File.Delete(file.Target);
                    File.Move(file.Backup, file.Target, true);
                }
                else if (!file.HadOriginal && File.Exists(file.Target)) File.Delete(file.Target);
                if (File.Exists(file.Temp)) File.Delete(file.Temp);
            }
            throw;
        }
        foreach (var file in files)
            try { if (File.Exists(file.Backup)) File.Delete(file.Backup); }
            catch { /* The verified SET is valid; a leftover backup is harmless. */ }
    }

    private static bool SameSet(KorgSet left, KorgSet right) =>
        Path.GetFullPath(left.Path).Equals(Path.GetFullPath(right.Path), StringComparison.OrdinalIgnoreCase)
        && left.RootPrefix.Equals(right.RootPrefix, StringComparison.OrdinalIgnoreCase);

    private static bool IsExcluded(string relativePath, IReadOnlySet<string>? categories) =>
        categories?.Contains(relativePath.Replace('\\', '/').Split('/')[0]) == true;

    private static void CopySetTo(KorgSet set, string outputRoot, IReadOnlySet<string>? excludedCategories = null, bool nativeExport = false)
    {
        Directory.CreateDirectory(outputRoot);
        if (Directory.Exists(set.Path))
        {
            foreach (var directory in Directory.EnumerateDirectories(set.Path, "*", SearchOption.AllDirectories))
                if (!IsExcluded(Path.GetRelativePath(set.Path, directory), excludedCategories)
                    && !IsInternalFile(Path.GetRelativePath(set.Path, directory)))
                    Directory.CreateDirectory(Path.Combine(outputRoot, Path.GetRelativePath(set.Path, directory)));
            foreach (var file in Directory.EnumerateFiles(set.Path, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(set.Path, file);
                if (IsExcluded(relative, excludedCategories) || IsInternalFile(relative) || (nativeExport && !IsPaExportFile(relative))) continue;
                var target = Path.Combine(outputRoot, Path.GetRelativePath(set.Path, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
            return;
        }

        using var archive = ZipFile.OpenRead(set.Path);
        var prefix = set.RootPrefix.Replace('\\', '/');
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (prefix.Length > 0)
            {
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                name = name[prefix.Length..];
            }
            if (string.IsNullOrWhiteSpace(name) || IsExcluded(name, excludedCategories) || IsInternalFile(name)
                || (nativeExport && !IsPaExportFile(name))) continue;
            var target = Path.GetFullPath(Path.Combine(outputRoot, name.Replace('/', Path.DirectorySeparatorChar)));
            var normalizedRoot = Path.GetFullPath(outputRoot) + Path.DirectorySeparatorChar;
            if (!target.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Arhiva SET conține o cale invalidă.");
            if (name.EndsWith('/') || string.IsNullOrEmpty(Path.GetFileName(name))) { Directory.CreateDirectory(target); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = entry.Open();
            using var output = File.Create(target);
            input.CopyTo(output);
        }
    }

    private static void CopyCategoryFromSet(KorgSet set, string category, string destinationPath)
    {
        if (Directory.Exists(destinationPath)) Directory.Delete(destinationPath, true);
        Directory.CreateDirectory(destinationPath);
        if (Directory.Exists(set.Path))
        {
            var sourcePath = Path.Combine(set.Path, category);
            if (!Directory.Exists(sourcePath)) return;
            foreach (var directory in Directory.EnumerateDirectories(sourcePath, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destinationPath, Path.GetRelativePath(sourcePath, directory)));
            foreach (var file in Directory.EnumerateFiles(sourcePath, "*", SearchOption.AllDirectories))
            {
                if (IsInternalFile(Path.GetRelativePath(sourcePath, file))) continue;
                var target = Path.Combine(destinationPath, Path.GetRelativePath(sourcePath, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
                if (new FileInfo(target).Length != new FileInfo(file).Length)
                    throw new IOException($"Copiere incompletă: {category}/{Path.GetRelativePath(sourcePath, file)}");
            }
            return;
        }

        using var archive = ZipFile.OpenRead(set.Path);
        var prefix = set.RootPrefix.Replace('\\', '/');
        var categoryPrefix = prefix + category + "/";
        foreach (var entry in archive.Entries.Where(item => item.FullName.Replace('\\', '/').StartsWith(categoryPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            var normalized = entry.FullName.Replace('\\', '/');
            var relative = normalized[categoryPrefix.Length..];
            if (string.IsNullOrEmpty(relative) || IsInternalFile(relative)) continue;
            var target = Path.GetFullPath(Path.Combine(destinationPath, relative.Replace('/', Path.DirectorySeparatorChar)));
            var normalizedRoot = Path.GetFullPath(destinationPath) + Path.DirectorySeparatorChar;
            if (!target.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Arhiva SET conține o cale invalidă.");
            if (relative.EndsWith('/')) { Directory.CreateDirectory(target); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = entry.Open();
            using var output = File.Create(target);
            input.CopyTo(output);
            if (output.Length != entry.Length) throw new IOException($"Copiere incompletă: {category}/{relative}");
        }
    }

    private static void VerifySetCopy(KorgSet set, string copiedRoot, IReadOnlySet<string>? excludedCategories = null, bool nativeExport = false)
    {
        var checkedFiles = 0;
        if (Directory.Exists(set.Path))
        {
            foreach (var source in Directory.EnumerateFiles(set.Path, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(set.Path, source);
                if (IsExcluded(relative, excludedCategories) || IsInternalFile(relative) || (nativeExport && !IsPaExportFile(relative))) continue;
                var copied = Path.Combine(copiedRoot, Path.GetRelativePath(set.Path, source));
                if (!File.Exists(copied) || new FileInfo(source).Length != new FileInfo(copied).Length)
                    throw new IOException($"Copiere incompletă pentru fișierul SET: {Path.GetRelativePath(set.Path, source)}");
                checkedFiles++;
            }
        }
        else
        {
            using var archive = ZipFile.OpenRead(set.Path);
            var prefix = set.RootPrefix.Replace('\\', '/');
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                if (prefix.Length > 0)
                {
                    if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    name = name[prefix.Length..];
                }
                if (string.IsNullOrWhiteSpace(name) || name.EndsWith('/') || string.IsNullOrEmpty(Path.GetFileName(name))
                    || IsExcluded(name, excludedCategories) || IsInternalFile(name) || (nativeExport && !IsPaExportFile(name))) continue;
                var copied = Path.Combine(copiedRoot, name.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(copied) || new FileInfo(copied).Length != entry.Length)
                    throw new IOException($"Copiere incompletă pentru fișierul SET: {name}");
                checkedFiles++;
            }
        }
        if (checkedFiles == 0)
            throw new InvalidDataException("Nu a fost copiat niciun fișier din SET-ul destinație.");
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        return string.IsNullOrWhiteSpace(cleaned) ? "KorgSet" : cleaned;
    }

    private static string MergedBaseName(string name)
    {
        var cleaned = SafeName(name);
        var suffixStart = cleaned.LastIndexOf(" (", StringComparison.Ordinal);
        if (suffixStart >= 0 && cleaned.EndsWith(')')
            && int.TryParse(cleaned.AsSpan(suffixStart + 2, cleaned.Length - suffixStart - 3), out _))
            cleaned = cleaned[..suffixStart];
        if (cleaned.EndsWith("-Merged", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[..^7].TrimEnd();
        return SafeName(cleaned) + "-Merged";
    }

}
