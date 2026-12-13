using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Setora.Native;

public static partial class KorgSetMerger
{
    private static bool IsInternalFile(string relative)
    {
        var parts = relative.Replace('\\', '/').Split('/');
        return parts.Any(part => part.StartsWith(".setora-", StringComparison.OrdinalIgnoreCase)
            || part.Contains(".setora-", StringComparison.OrdinalIgnoreCase)
            || part.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)
            || part.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsPaExportFile(string relative) => !IsInternalFile(relative)
        && !relative.Replace('\\', '/').Split('/').Any(part => part.StartsWith("SETORA-", StringComparison.OrdinalIgnoreCase));

    private static string ExportMetadataDirectory(string root) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Setora", "WorkingSets",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(root).TrimEnd('\\', '/').ToUpperInvariant()))));

    private static string MetadataPath(string root, string file) =>
        File.Exists(Path.Combine(ExportMetadataDirectory(root), WorkingSetMetadataFile))
            ? Path.Combine(ExportMetadataDirectory(root), file) : Path.Combine(root, file);

    private static void RememberExport(KorgSet source, string output)
    {
        var directory = ExportMetadataDirectory(output);
        Directory.CreateDirectory(directory);
        foreach (var (file, categories) in new[] { (KbdSourceMetadataFile, DependencyCategories), (SampleSourceMetadataFile, SampleCategories) })
        {
            var path = MetadataPath(source.Path, file);
            if (!File.Exists(path)) continue;
            var metadata = JsonSerializer.Deserialize<KeyboardSetSourceMetadata>(File.ReadAllText(path));
            if (metadata is null || metadata.DestinationStamp != GetDependencyStamp(source, categories)) continue;
            var exported = new KorgSet(output, "", Array.Empty<SoundBank>());
            metadata = metadata with { DestinationStamp = GetDependencyStamp(exported, categories) };
            File.WriteAllText(Path.Combine(directory, file), JsonSerializer.Serialize(metadata));
        }
        var importsPath = MetadataPath(source.Path, ImportedSoundsMetadataFile);
        if (File.Exists(importsPath))
        {
            var imports = JsonSerializer.Deserialize<ImportedSoundCache>(File.ReadAllText(importsPath));
            if (imports?.DestinationStamp == GetDependencyStamp(source, DependencyCategories))
                File.WriteAllText(Path.Combine(directory, ImportedSoundsMetadataFile), JsonSerializer.Serialize(imports with
                {
                    DestinationStamp = GetDependencyStamp(new KorgSet(output, "", Array.Empty<SoundBank>()), DependencyCategories)
                }));
        }
        File.WriteAllText(Path.Combine(directory, WorkingSetMetadataFile), "{\"format\":2}");
    }

    private static void PrepareNativeExport(string root)
    {
        foreach (var category in new[] { "KEYBOARDSET", "STYLE", "PAD", "SOUND", "MULTISMP", "PCM" })
        {
            var folder = Path.Combine(root, category);
            if (!Directory.Exists(folder)) continue;
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly))
            {
                var extension = Path.GetExtension(file).ToUpperInvariant();
                if (extension is not (".PRF" or ".STY" or ".PAD" or ".PCG" or ".KMP" or ".PCM")) continue;
                var bytes = File.ReadAllBytes(file);
                byte[] normalized;
                try
                {
                    normalized = extension is ".PRF" or ".STY" or ".PAD"
                        ? KorfKeyboardSetWriter.NormalizeForExport(bytes, Path.GetFileName(file))
                        : KorfContainer.NormalizeIndex(bytes);
                }
                catch (InvalidDataException ex) { throw new InvalidDataException($"{category}/{Path.GetFileName(file)}: {ex.Message}", ex); }
                if (!normalized.AsSpan().SequenceEqual(bytes))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                    File.WriteAllBytes(file, normalized);
                }
            }
        }
        if (File.Exists(Path.Combine(root, "MULTISMP", "RAM.KMP")))
        {
            var library = Pa4SampleLibrary.Load(new KorgSet(root, Path.GetFileName(root), Array.Empty<SoundBank>()));
            var missing = library.Kmp.SampleEntries.Where(sample => !library.PcmSamplesById.ContainsKey(sample.Id)).ToArray();
            if (missing.Length != 0)
                throw new InvalidDataException($"Lipsesc datele PCM pentru {missing.Length} sample-uri: {string.Join(", ", missing.Take(5).Select(sample => sample.Name))}. Verifică SET-ul sursă complet.");
            var locationsChanged = false;
            foreach (var sample in library.Kmp.SampleEntries)
            {
                var location = library.PcmSamplesById[sample.Id];
                if (sample.BankNumber == location.BankNumber && sample.PcmRecordIndex == location.RecordIndex) continue;
                sample.SetPcmLocation(location.BankNumber, location.RecordIndex);
                locationsChanged = true;
            }
            if (locationsChanged) File.WriteAllBytes(Path.Combine(root, "MULTISMP", "RAM.KMP"), library.Kmp.Write());
        }
    }
}
