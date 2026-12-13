using System.Buffers.Binary;
using System.IO.Compression;
using System.Diagnostics;
using System.Collections.Concurrent;

namespace Setora.Native;

/// <summary>
/// Reads the PA4X v3.1 sample catalogue and the PCM records it references.
/// The byte arrays are kept intact so unknown fields can be preserved by a writer.
/// </summary>
public sealed class Pa4SampleLibrary
{
    private const int SampleEntrySize = 111;
    private const int DrumEntrySize = 48;
    private const int KeyboardZoneSize = 20;
    private const int MultiSampleEntrySize = 166;

    private Pa4SampleLibrary(KmpDocument kmp, Dictionary<byte, PcmBank> pcmBanks)
    {
        Kmp = kmp;
        PcmBanks = pcmBanks;
        PcmSamplesById = pcmBanks.SelectMany(pair => pair.Value.OrderedSamples.Select((sample, index) =>
                new KeyValuePair<ulong, PcmSampleLocation>(sample.Id, new PcmSampleLocation(pair.Key, sample, index))))
            .GroupBy(pair => pair.Key).ToDictionary(group => group.Key, group => group.First().Value);
    }

    public KmpDocument Kmp { get; }
    public IReadOnlyDictionary<byte, PcmBank> PcmBanks { get; }
    public IReadOnlyDictionary<ulong, PcmSampleLocation> PcmSamplesById { get; }
    public static Action<string>? Diagnostic { get; set; }
    private static readonly Dictionary<string, (string Stamp, Pa4SampleLibrary Library, long Used)> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object CacheLock = new();

    internal static Pa4SampleLibrary LoadCached(KorgSet set)
    {
        var key = Path.GetFullPath(set.Path) + "\n" + set.RootPrefix;
        var stamp = KorgSetMerger.GetDependencyStamp(set, new[] { "MULTISMP", "PCM" });
        lock (CacheLock)
            if (Cache.TryGetValue(key, out var cached) && cached.Stamp == stamp)
            {
                Cache[key] = (stamp, cached.Library, Environment.TickCount64);
                return cached.Library;
            }
        var library = Load(set);
        if (stamp != KorgSetMerger.GetDependencyStamp(set, new[] { "MULTISMP", "PCM" }))
            throw new IOException("Biblioteca de sample-uri s-a schimbat în timpul citirii.");
        StoreCached(set, library);
        return library;
    }

    internal static void StoreCached(KorgSet set, Pa4SampleLibrary library)
    {
        var key = Path.GetFullPath(set.Path) + "\n" + set.RootPrefix;
        var stamp = KorgSetMerger.GetDependencyStamp(set, new[] { "MULTISMP", "PCM" });
        lock (CacheLock)
        {
            Cache[key] = (stamp, library, Environment.TickCount64);
            while (Cache.Count > 2) Cache.Remove(Cache.OrderBy(pair => pair.Value.Used).First().Key);
        }
    }

    internal Pa4SampleLibrary Fork() => new(KmpDocument.Parse(Kmp.Write()), PcmBanks.ToDictionary(pair => pair.Key, pair => pair.Value));
    internal static Pa4SampleLibrary FromParts(KmpDocument kmp, Dictionary<byte, PcmBank> banks) => new(kmp, banks);

    internal static void RelocateCache(string from, string to)
    {
        lock (CacheLock)
        {
            var oldKey = Path.GetFullPath(from) + "\n";
            if (!Cache.Remove(oldKey, out var cached)) return;
            Cache[Path.GetFullPath(to) + "\n"] = cached;
        }
    }

    public static Pa4SampleLibrary Load(KorgSet set)
    {
        var timer = Stopwatch.StartNew();
        var kmpBytes = ReadSetFile(set, "MULTISMP/RAM.KMP")
            ?? throw new FileNotFoundException($"SET-ul «{set.DisplayName}» nu are MULTISMP/RAM.KMP.");
        var kmp = KmpDocument.Parse(kmpBytes);
        Diagnostic?.Invoke($"{set.DisplayName}: KMP parsed {timer.ElapsedMilliseconds} ms");
        var parsedBanks = new ConcurrentDictionary<byte, PcmBank>();
        var bankNumbers = Enumerable.Range(1, 99).Select(value => (byte)value).ToArray();
        if (Directory.Exists(set.Path))
        {
            // The banks are independent files. Reading and parsing a few at a time
            // avoids making every import wait for all 99 files serially.
            Parallel.ForEach(bankNumbers, new ParallelOptions { MaxDegreeOfParallelism = 4 }, number =>
            {
                var bytes = ReadSetFile(set, $"PCM/RAM{number:00}.PCM");
                if (bytes is not null) parsedBanks[number] = PcmBank.Parse(number, bytes);
            });
        }
        else
        {
            // ZipArchive is not safe for concurrent entry reads.
            foreach (var number in bankNumbers)
            {
                var bytes = ReadSetFile(set, $"PCM/RAM{number:00}.PCM");
                if (bytes is not null) parsedBanks[number] = PcmBank.Parse(number, bytes);
            }
        }
        var banks = parsedBanks.OrderBy(pair => pair.Key).ToDictionary(pair => pair.Key, pair => pair.Value);
        Diagnostic?.Invoke($"{set.DisplayName}: PCM parsed {timer.ElapsedMilliseconds} ms");

        var allPcmIds = banks.Values.SelectMany(bank => bank.Samples.Keys).ToHashSet();
        var missing = kmp.SampleEntries.Where(sample => !allPcmIds.Contains(sample.Id)).ToArray();
        Diagnostic?.Invoke($"{set.DisplayName}: KMP {kmp.SampleEntries.Count} samples, {kmp.MultiSamples.Count} multis; " +
            $"PCM total {banks.Values.Sum(bank => bank.Samples.Count)}; unmatched IDs {missing.Length}; " +
            string.Join(" | ", missing.Take(5).Select(sample => $"{sample.Name}:{sample.Id:X16}")));
        return new Pa4SampleLibrary(kmp, banks);
    }

    public sealed record PcmSampleLocation(byte BankNumber, PcmSample Sample, int RecordIndex);

    public static byte[]? ReadSetFile(KorgSet set, string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/');
        if (Directory.Exists(set.Path))
        {
            var path = Path.Combine(set.Path, normalized.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }

        using var archive = ZipFile.OpenRead(set.Path);
        var prefix = set.RootPrefix.Replace('\\', '/').Trim('/');
        var entryName = prefix.Length == 0 ? normalized : prefix + "/" + normalized;
        var entry = archive.GetEntry(entryName);
        if (entry is null) return null;
        using var input = entry.Open();
        using var output = new MemoryStream(checked((int)entry.Length));
        input.CopyTo(output);
        return output.ToArray();
    }

    public sealed class KmpDocument
    {
        private readonly byte[] _original;
        private readonly int _payloadOffset;
        private readonly int _outerLengthOffset;
        private readonly int _chunkSizeOffset;
        private readonly byte[] _trailer;

        private KmpDocument(byte[] original, int payloadOffset, int outerLengthOffset, int chunkSizeOffset,
            byte[] trailer, ushort version, List<SampleEntry> samples, List<byte[]> drumEntries,
            List<KeyboardZone> zones, List<MultiSampleEntry> multis)
        {
            _original = original;
            _payloadOffset = payloadOffset;
            _outerLengthOffset = outerLengthOffset;
            _chunkSizeOffset = chunkSizeOffset;
            _trailer = trailer;
            Version = version;
            SampleEntries = samples;
            DrumEntries = drumEntries;
            KeyboardZones = zones;
            MultiSamples = multis;
        }

        public ushort Version { get; }
        public List<SampleEntry> SampleEntries { get; }
        public List<byte[]> DrumEntries { get; }
        public List<KeyboardZone> KeyboardZones { get; }
        public List<MultiSampleEntry> MultiSamples { get; }
        public IReadOnlyDictionary<ulong, int> MultiSampleIndexes => MultiSamples
            .Select((entry, index) => (entry.Id, index))
            .GroupBy(pair => pair.Id)
            .ToDictionary(group => group.Key, group => group.First().index);

        public static KmpDocument Parse(byte[] bytes)
        {
            var signature = Find(bytes, "KORF"u8, 0);
            if (signature < 9 || signature + 13 > bytes.Length)
                throw new InvalidDataException("RAM.KMP nu are antet KORF valid.");
            var directoryLength = ReadUInt32(bytes, signature + 9);
            var directoryEnd = checked(signature + 13 + (int)directoryLength);
            if (directoryEnd + 8 > bytes.Length)
                throw new InvalidDataException("Indexul KORF din RAM.KMP depășește fișierul.");

            var chunkId = ReadUInt32(bytes, directoryEnd);
            var chunkSize = ReadUInt32(bytes, directoryEnd + 4);
            if ((chunkId >> 24) != 0x11 || ((chunkId >> 8) & 0xFFFF) != 0x0500
                || (chunkId & 0xFF) != 0x18 || chunkSize > bytes.Length - directoryEnd - 8)
                throw new InvalidDataException("RAM.KMP nu folosește blocul multisample PA4X v5 așteptat.");

            var payloadOffset = directoryEnd + 8;
            var payloadLength = checked((int)chunkSize);
            var payload = bytes.AsSpan(payloadOffset, payloadLength);
            if (payloadLength < 10) throw new InvalidDataException("Blocul RAM.KMP este prea scurt.");
            var version = ReadUInt16(payload, 0);
            if (version != 0x0103)
                throw new InvalidDataException($"Versiunea internă RAM.KMP {version:X4} nu este încă validată pentru merge.");

            var sampleCount = ReadUInt16(payload, 2);
            var drumCount = ReadUInt16(payload, 4);
            var zoneCount = ReadUInt16(payload, 6);
            var multiCount = ReadUInt16(payload, 8);
            var required = checked(10 + sampleCount * SampleEntrySize + drumCount * DrumEntrySize
                + zoneCount * KeyboardZoneSize + multiCount * MultiSampleEntrySize);
            if (required != payloadLength)
                throw new InvalidDataException($"RAM.KMP v1.3 declară {payloadLength} bytes, însă tabelele însumează {required}.");

            var cursor = 10;
            var samples = new List<SampleEntry>(sampleCount);
            for (var i = 0; i < sampleCount; i++, cursor += SampleEntrySize)
                samples.Add(SampleEntry.Parse(payload.Slice(cursor, SampleEntrySize)));

            var drums = new List<byte[]>(drumCount);
            for (var i = 0; i < drumCount; i++, cursor += DrumEntrySize)
                drums.Add(payload.Slice(cursor, DrumEntrySize).ToArray());

            var zones = new List<KeyboardZone>(zoneCount);
            for (var i = 0; i < zoneCount; i++, cursor += KeyboardZoneSize)
                zones.Add(KeyboardZone.Parse(payload.Slice(cursor, KeyboardZoneSize)));

            var multis = new List<MultiSampleEntry>(multiCount);
            for (var i = 0; i < multiCount; i++, cursor += MultiSampleEntrySize)
                multis.Add(MultiSampleEntry.Parse(payload.Slice(cursor, MultiSampleEntrySize)));

            ValidateReferences(samples, zones, multis);
            var trailerStart = payloadOffset + payloadLength;
            if (trailerStart + 28 > bytes.Length || !bytes.AsSpan(trailerStart + 8, 4).SequenceEqual("KBEG"u8)
                || !bytes.AsSpan(trailerStart + 20, 4).SequenceEqual("KEND"u8))
                throw new InvalidDataException("Trailerul offseturilor RAM.KMP nu este în formatul așteptat.");
            var trailer = bytes.AsSpan(trailerStart, bytes.Length - trailerStart).ToArray();
            if (trailer.Length != 28 || ReadUInt32(trailer, 12) != 28 || ReadUInt32(trailer, 16) != 120 || ReadUInt32(trailer, 24) != 2)
                throw new InvalidDataException("Tabelul KBEG/KEND din RAM.KMP nu are un singur obiect multisample.");
            return new KmpDocument(bytes, payloadOffset, 4, directoryEnd + 4, trailer, version,
                samples, drums, zones, multis);
        }

        public byte[] Write()
        {
            if (SampleEntries.Count > ushort.MaxValue || DrumEntries.Count > ushort.MaxValue
                || KeyboardZones.Count > ushort.MaxValue || MultiSamples.Count > ushort.MaxValue)
                throw new InvalidOperationException("SET-ul depășește numărul de intrări RAM.KMP permis de format.");

            using var payloadStream = new MemoryStream();
            payloadStream.WriteUInt16BE(Version);
            payloadStream.WriteUInt16BE((ushort)SampleEntries.Count);
            payloadStream.WriteUInt16BE((ushort)DrumEntries.Count);
            payloadStream.WriteUInt16BE((ushort)KeyboardZones.Count);
            payloadStream.WriteUInt16BE((ushort)MultiSamples.Count);
            foreach (var entry in SampleEntries) payloadStream.Write(entry.Raw);
            foreach (var entry in DrumEntries) payloadStream.Write(entry);
            foreach (var zone in KeyboardZones) payloadStream.Write(zone.Raw);
            foreach (var entry in MultiSamples) payloadStream.Write(entry.Raw);
            var payload = payloadStream.ToArray();

            using var resultStream = new MemoryStream();
            resultStream.Write(_original, 0, _payloadOffset - 4);
            resultStream.WriteUInt32BE((uint)payload.Length);
            resultStream.Write(payload);
            resultStream.Write(_trailer);
            var result = resultStream.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(_outerLengthOffset, 4), checked((uint)result.Length - 8));
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(_chunkSizeOffset, 4), checked((uint)payload.Length));
            return result;
        }

        private static void ValidateReferences(List<SampleEntry> samples, List<KeyboardZone> zones, List<MultiSampleEntry> multis)
        {
            foreach (var zone in zones)
                if (zone.SampleNumber < -1 || zone.SampleNumber >= samples.Count)
                    throw new InvalidDataException($"RAM.KMP conține referință de sample invalidă: {zone.SampleNumber} din {samples.Count}.");
            foreach (var multi in multis)
            {
                if (multi.KeyZoneBaseIndex + multi.ZoneCount > zones.Count)
                    throw new InvalidDataException($"Multisample-ul «{multi.Name}» indică zone dincolo de tabela RAM.KMP.");
                if (multi.ZoneCount > 128)
                    throw new InvalidDataException($"Multisample-ul «{multi.Name}» depășește limita de 128 zone.");
            }
        }
    }

    public sealed class SampleEntry
    {
        private SampleEntry(byte[] raw, byte bankNumber, ulong id, string name)
        { Raw = raw; BankNumber = bankNumber; Id = id; Name = name; }
        public byte[] Raw { get; }
        public byte BankNumber { get; private set; }
        public byte PcmRecordIndex => Raw[105];
        public ulong Id { get; }
        public string Name { get; }

        public static SampleEntry Parse(ReadOnlySpan<byte> raw)
        {
            var copy = raw.ToArray();
            return new SampleEntry(copy, copy[104] == 255 ? (byte)0 : (byte)(copy[104] + 1), ReadUInt64(copy, 96), DecodeName(copy.AsSpan(80, 16)));
        }

        public void SetBankNumber(byte number) => SetPcmLocation(number, PcmRecordIndex);
        public void SetPcmLocation(byte bank, int recordIndex)
        {
            if (bank is < 1 or > 99 || recordIndex is < 0 or > 255)
                throw new InvalidDataException("Adresa sample-ului PCM depășește formatul PA4X.");
            BankNumber = bank; Raw[104] = (byte)(bank - 1); Raw[105] = (byte)recordIndex;
        }
        public void SetId(ulong id) { BinaryPrimitives.WriteUInt64BigEndian(Raw.AsSpan(96, 8), id); }
    }

    public sealed class KeyboardZone
    {
        private KeyboardZone(byte[] raw, short sampleNumber) { Raw = raw; SampleNumber = sampleNumber; }
        public byte[] Raw { get; }
        public short SampleNumber { get; private set; }
        public static KeyboardZone Parse(ReadOnlySpan<byte> raw) => new(raw.ToArray(), ReadInt16(raw, 0));
        public void SetSampleNumber(short number) { SampleNumber = number; BinaryPrimitives.WriteInt16BigEndian(Raw.AsSpan(0, 2), number); }
    }

    public sealed class MultiSampleEntry
    {
        private MultiSampleEntry(byte[] raw, string name, ushort keyZoneBaseIndex, byte zoneCount, ulong id)
        { Raw = raw; Name = name; KeyZoneBaseIndex = keyZoneBaseIndex; ZoneCount = zoneCount; Id = id; }
        public byte[] Raw { get; }
        public string Name { get; }
        public ushort KeyZoneBaseIndex { get; private set; }
        public byte ZoneCount { get; }
        public ulong Id { get; }
        public static MultiSampleEntry Parse(ReadOnlySpan<byte> raw) => new(raw.ToArray(), DecodeName(raw.Slice(2, 24)),
            ReadUInt16(raw, 26), raw[156], ReadUInt64(raw, 158));
        public void SetKeyZoneBaseIndex(ushort value) { KeyZoneBaseIndex = value; BinaryPrimitives.WriteUInt16BigEndian(Raw.AsSpan(26, 2), value); }
        public void SetId(ulong id) => BinaryPrimitives.WriteUInt64BigEndian(Raw.AsSpan(158, 8), id);
    }

    public sealed class PcmBank
    {
        private PcmBank(byte number, byte[] original, List<PcmSample> samples)
        { Number = number; Original = original; OrderedSamples = samples; Samples = samples.ToDictionary(sample => sample.Id); }
        public byte Number { get; }
        public byte[] Original { get; }
        public IReadOnlyList<PcmSample> OrderedSamples { get; }
        public IReadOnlyDictionary<ulong, PcmSample> Samples { get; }

        public static PcmBank Parse(byte number, byte[] bytes)
        {
            var signature = Find(bytes, "KORF"u8, 0);
            if (signature < 9 || signature + 13 > bytes.Length)
                throw new InvalidDataException($"RAM{number:00}.PCM nu are antet KORF valid.");
            var directoryLength = ReadUInt32(bytes, signature + 9);
            var directoryStart = signature + 13;
            var directoryEnd = checked(directoryStart + (int)directoryLength);
            if (directoryEnd > bytes.Length) throw new InvalidDataException($"Indexul RAM{number:00}.PCM este trunchiat.");

            var entries = new List<byte[]>();
            for (var cursor = directoryStart; cursor < directoryEnd;)
            {
                if (cursor + 8 > directoryEnd) throw new InvalidDataException("Intrare PCM KORF incompletă.");
                var length = ReadUInt16(bytes, cursor) + 2;
                if (length < 10 || length > directoryEnd - cursor) throw new InvalidDataException("Lungime de index PCM invalidă.");
                var type = ReadUInt16(bytes, cursor + 2);
                var subtype = ReadUInt16(bytes, cursor + 4);
                if (type != 6 || subtype != 2)
                    throw new InvalidDataException("RAM.PCM conține o intrare care nu este sample v3.1.");
                entries.Add(bytes.AsSpan(cursor, length).ToArray());
                cursor += length;
            }

            var samples = new List<PcmSample>(entries.Count);
            var streamEnd = directoryEnd;
            foreach (var entry in entries)
            {
                if (streamEnd + 8 > bytes.Length) throw new InvalidDataException("Record PCM trunchiat.");
                var chunkId = ReadUInt32(bytes, streamEnd);
                var chunkLength = ReadUInt32(bytes, streamEnd + 4);
                if ((chunkId >> 24) != 0x12 || (chunkId & 0xFF) != 0x18 || chunkLength < 8
                    || chunkLength > bytes.Length - streamEnd - 8)
                    throw new InvalidDataException("Record RAM.PCM nu este un sample v3.1 valid.");
                var recordLength = checked((int)chunkLength + 8);
                var record = bytes.AsSpan(streamEnd, recordLength).ToArray();
                var id = ReadUInt64(record, 8);
                var nameLength = ReadUInt16(entry, 6);
                var name = nameLength <= entry.Length - 8 ? DecodeName(entry.AsSpan(8, nameLength)) : string.Empty;
                samples.Add(new PcmSample(entry, record, id, name));
                streamEnd += recordLength;
            }

            var trailerHeader = streamEnd;
            var kbeg = trailerHeader + 8;
            var expectedTrailer = 8 + entries.Count * 4 + 8;
            if (kbeg + expectedTrailer != bytes.Length || !bytes.AsSpan(kbeg, 4).SequenceEqual("KBEG"u8)
                || !bytes.AsSpan(kbeg + 8 + entries.Count * 4, 4).SequenceEqual("KEND"u8)
                || ReadUInt32(bytes, kbeg + 12 + entries.Count * 4) != entries.Count + 1)
                throw new InvalidDataException($"Offseturile KBEG/KEND din RAM{number:00}.PCM nu corespund indexului.");
            for (int i = 0, recordOffset = directoryEnd; i < entries.Count; i++)
            {
                if (ReadUInt32(bytes, kbeg + 8 + i * 4) != recordOffset)
                    throw new InvalidDataException($"Offsetul KBEG al sample-ului {i + 1} din RAM{number:00}.PCM este invalid.");
                recordOffset += samples[i].Record.Length;
            }
            return new PcmBank(number, bytes, samples);
        }

        public byte[] WriteWithSamples(IReadOnlyList<PcmSample> samples)
        {
            var signature = Find(Original, "KORF"u8, 0);
            var directoryStart = signature + 13;
            var oldDirectoryLength = checked((int)ReadUInt32(Original, signature + 9));
            var oldDirectoryEnd = directoryStart + oldDirectoryLength;
            var oldStreamEnd = oldDirectoryEnd + OrderedSamples.Sum(sample => sample.Record.Length);
            var oldKbeg = oldStreamEnd + 8;
            if (oldKbeg + 8 + OrderedSamples.Count * 4 + 8 != Original.Length)
                throw new InvalidDataException($"RAM{Number:00}.PCM nu mai corespunde indexului citit.");

            using var output = new MemoryStream();
            output.Write(Original, 0, signature + 13);
            var directoryLength = 0;
            foreach (var sample in samples)
            {
                output.Write(sample.DirectoryEntry);
                directoryLength = checked(directoryLength + sample.DirectoryEntry.Length);
            }
            var newDirectoryEnd = checked(directoryStart + directoryLength);
            var positions = new List<uint>(samples.Count);
            var recordPosition = newDirectoryEnd;
            foreach (var sample in samples)
            {
                positions.Add(checked((uint)recordPosition));
                output.Write(sample.Record);
                recordPosition = checked(recordPosition + sample.Record.Length);
            }

            var tableHeader = Original.AsSpan(oldStreamEnd, 8).ToArray();
            var tableLength = checked(8 + samples.Count * 4 + 8);
            BinaryPrimitives.WriteUInt32BigEndian(tableHeader.AsSpan(4, 4), checked((uint)tableLength));
            output.Write(tableHeader);
            var kbegHeader = Original.AsSpan(oldKbeg, 8).ToArray();
            var kendHeader = Original.AsSpan(oldKbeg + 8 + OrderedSamples.Count * 4, 8).ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(kbegHeader.AsSpan(4, 4), checked((uint)signature + 5));
            output.Write(kbegHeader);
            foreach (var position in positions) output.WriteUInt32BE(position);
            BinaryPrimitives.WriteUInt32BigEndian(kendHeader.AsSpan(4, 4), checked((uint)samples.Count + 1));
            output.Write(kendHeader);

            var result = output.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(signature + 9, 4), checked((uint)directoryLength));
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(4, 4), checked((uint)result.Length - 8));
            _ = Parse(Number, result);
            return result;
        }
    }

    public sealed record PcmSample(byte[] DirectoryEntry, byte[] Record, ulong Id, string Name);

    private static int Find(byte[] data, ReadOnlySpan<byte> needle, int start)
    {
        for (var i = Math.Max(start, 0); i <= data.Length - needle.Length; i++)
            if (data.AsSpan(i, needle.Length).SequenceEqual(needle)) return i;
        return -1;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
    private static short ReadInt16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt16BigEndian(data.Slice(offset, 2));
    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
    private static ulong ReadUInt64(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt64BigEndian(data.Slice(offset, 8));
    private static string DecodeName(ReadOnlySpan<byte> data) => System.Text.Encoding.Latin1.GetString(data).TrimEnd('\0', ' ');
}

internal static class BigEndianStreamExtensions
{
    public static void WriteUInt16BE(this Stream stream, ushort value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
        stream.Write(bytes);
    }

    public static void WriteUInt32BE(this Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }
}



