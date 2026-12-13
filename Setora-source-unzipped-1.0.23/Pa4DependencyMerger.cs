using System.Buffers.Binary;

namespace Setora.Native;

/// <summary>Copies only the sample dependencies of imported sounds; existing IDs and audio remain intact.</summary>
internal sealed class Pa4DependencyMerger
{
    private const int MaximumSamples = 15048;
    private readonly KorgSet _destinationSet;
    private readonly Pa4SampleLibrary _destination;
    private readonly Dictionary<byte, Pa4SampleLibrary.PcmBank> _banks;
    private readonly Dictionary<byte, List<Pa4SampleLibrary.PcmSample>> _pcmSamples;
    private readonly Dictionary<ulong, Pa4SampleLibrary.PcmSampleLocation> _pcmById;
    private readonly Dictionary<ulong, int> _samples;
    private readonly Dictionary<ulong, int> _multis;
    private readonly Dictionary<ulong, int> _drums;
    private readonly HashSet<byte> _changedBanks = new();
    private readonly HashSet<(Pa4SampleLibrary, ulong)> _checkedMultis = new();
    private readonly HashSet<(Pa4SampleLibrary, ulong)> _checkedDrums = new();
    private bool _kmpChanged;
    private byte? _appendBank;
    private Dictionary<string, byte[]>? _output;

    public Pa4DependencyMerger(KorgSet destinationSet, KorgSet? fallbackSource = null)
    {
        _destinationSet = destinationSet;
        if (Pa4SampleLibrary.ReadSetFile(destinationSet, "MULTISMP/RAM.KMP") is not null)
            _destination = Pa4SampleLibrary.LoadCached(destinationSet).Fork();
        else if (fallbackSource is not null)
        {
            var template = Pa4SampleLibrary.LoadCached(fallbackSource);
            var kmp = Pa4SampleLibrary.KmpDocument.Parse(template.Kmp.Write());
            kmp.SampleEntries.Clear(); kmp.DrumEntries.Clear(); kmp.KeyboardZones.Clear(); kmp.MultiSamples.Clear();
            _destination = Pa4SampleLibrary.FromParts(kmp, new());
            _kmpChanged = true;
        }
        else throw new FileNotFoundException("Lipsește biblioteca MULTISMP/RAM.KMP din destinație.");
        _banks = _destination.PcmBanks.ToDictionary(pair => pair.Key, pair => pair.Value);
        _pcmSamples = _banks.ToDictionary(pair => pair.Key, pair => pair.Value.OrderedSamples.ToList());
        _pcmById = new(_destination.PcmSamplesById);
        _samples = _destination.Kmp.SampleEntries.Select((item, index) => (item.Id, index))
            .GroupBy(item => item.Id).ToDictionary(group => group.Key, group => group.First().index);
        _multis = new(_destination.Kmp.MultiSampleIndexes);
        _drums = DrumIndexes(_destination);
    }

    public PcgSoundRecord PrepareTone(KorgSet sourceSet, PcgSoundRecord sourceTone)
    {
        if (Path.GetFullPath(sourceSet.Path).Equals(Path.GetFullPath(_destinationSet.Path), StringComparison.OrdinalIgnoreCase)
            && sourceSet.RootPrefix == _destinationSet.RootPrefix) return sourceTone;
        if (!sourceTone.IsValidated) throw new InvalidDataException($"Sunetul «{sourceTone.Name}» are un format nerecunoscut.");
        var source = Pa4SampleLibrary.LoadCached(sourceSet);
        var sourceMultis = source.Kmp.MultiSampleIndexes;
        var sourceDrums = DrumIndexes(source);
        var data = sourceTone.DecompressedParameters.ToArray();
        for (var offset = 0; offset + 8 <= data.Length; offset++)
        {
            var id = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(offset, 8));
            if (id == 0 || id == ulong.MaxValue) continue;
            if (offset + 11 <= data.Length && data[offset + 10] == 1 && sourceMultis.TryGetValue(id, out var index))
            {
                var target = CopyMulti(source, index);
                var number = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + 8, 2));
                // Native sounds contain both zero- and one-based cached numbers.
                // Preserve that convention while keeping the stable multisample ID.
                var baseNumber = number == index ? 0 : 1;
                BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(offset + 8, 2), checked((ushort)(target + baseNumber)));
                offset += 10;
            }
            else if (sourceDrums.TryGetValue(id, out var drumIndex))
            {
                // Drum oscillators identify their RAM drum sample by its stable ID.
                CopyDrum(source, drumIndex);
                offset += 7;
            }
        }
        if (data.AsSpan().SequenceEqual(sourceTone.DecompressedParameters)) return sourceTone;
        byte checksum = 0;
        foreach (var value in data) checksum ^= value;
        return sourceTone with { CompressedRecord = KorfRecordCodec.Rebuild(sourceTone.CompressedRecord, data),
            DecompressedParameters = data, Checksum = checksum };
    }

    private static Dictionary<ulong, int> DrumIndexes(Pa4SampleLibrary library) => library.Kmp.DrumEntries
        .Select((raw, index) => (Id: BinaryPrimitives.ReadUInt64BigEndian(raw.AsSpan(40, 8)), index))
        .Where(item => item.Id != 0 && item.Id != ulong.MaxValue).GroupBy(item => item.Id)
        .ToDictionary(group => group.Key, group => group.First().index);

    private int CopyMulti(Pa4SampleLibrary source, int index)
    {
        var multi = source.Kmp.MultiSamples[index];
        var sourceZones = source.Kmp.KeyboardZones.Skip(multi.KeyZoneBaseIndex).Take(multi.ZoneCount).ToArray();
        if (sourceZones.Length != multi.ZoneCount) throw new InvalidDataException($"Zone incomplete pentru «{multi.Name}».");
        if (_multis.TryGetValue(multi.Id, out var existing))
        {
            if (!_checkedMultis.Add((source, multi.Id))) return existing;
            var other = _destination.Kmp.MultiSamples[existing];
            if (!multi.Raw.AsSpan(0, 26).SequenceEqual(other.Raw.AsSpan(0, 26))
                || !multi.Raw.AsSpan(28).SequenceEqual(other.Raw.AsSpan(28)))
                throw Collision(multi.Name);
            for (var i = 0; i < sourceZones.Length; i++)
            {
                if (other.KeyZoneBaseIndex + i >= _destination.Kmp.KeyboardZones.Count) throw Collision(multi.Name);
                var left = sourceZones[i]; var right = _destination.Kmp.KeyboardZones[other.KeyZoneBaseIndex + i];
                var mapped = left.SampleNumber < 0 ? left.SampleNumber : CopySample(source, left.SampleNumber);
                if (!left.Raw.AsSpan(2).SequenceEqual(right.Raw.AsSpan(2)) || mapped != right.SampleNumber)
                    throw Collision(multi.Name);
            }
            return existing;
        }
        if (_destination.Kmp.KeyboardZones.Count + sourceZones.Length > ushort.MaxValue)
            throw new InvalidOperationException("Biblioteca destinație nu mai are loc pentru zone de multisample.");
        var copy = Pa4SampleLibrary.MultiSampleEntry.Parse(multi.Raw);
        copy.SetKeyZoneBaseIndex(checked((ushort)_destination.Kmp.KeyboardZones.Count));
        foreach (var sourceZone in sourceZones)
        {
            var zone = Pa4SampleLibrary.KeyboardZone.Parse(sourceZone.Raw);
            if (zone.SampleNumber >= 0) zone.SetSampleNumber(checked((short)CopySample(source, zone.SampleNumber)));
            _destination.Kmp.KeyboardZones.Add(zone);
        }
        var result = _destination.Kmp.MultiSamples.Count;
        _destination.Kmp.MultiSamples.Add(copy); _multis.Add(multi.Id, result);
        _checkedMultis.Add((source, multi.Id)); _kmpChanged = true;
        return result;
    }

    private void CopyDrum(Pa4SampleLibrary source, int index)
    {
        var raw = source.Kmp.DrumEntries[index];
        var id = BinaryPrimitives.ReadUInt64BigEndian(raw.AsSpan(40, 8));
        if (!_checkedDrums.Add((source, id))) return;
        var copy = raw.ToArray();
        for (var offset = 0; offset < 8; offset += 2)
        {
            var sample = BinaryPrimitives.ReadInt16BigEndian(raw.AsSpan(offset, 2));
            if (sample >= 0) BinaryPrimitives.WriteInt16BigEndian(copy.AsSpan(offset, 2), checked((short)CopySample(source, sample)));
        }
        if (_drums.TryGetValue(id, out var existing))
        {
            if (!copy.AsSpan().SequenceEqual(_destination.Kmp.DrumEntries[existing])) throw Collision("drum sample");
            return;
        }
        if (_destination.Kmp.DrumEntries.Count >= ushort.MaxValue) throw new InvalidOperationException("Biblioteca de drum samples este plină.");
        _drums.Add(id, _destination.Kmp.DrumEntries.Count); _destination.Kmp.DrumEntries.Add(copy); _kmpChanged = true;
    }

    private int CopySample(Pa4SampleLibrary source, int sourceIndex)
    {
        if (sourceIndex >= source.Kmp.SampleEntries.Count) throw new InvalidDataException("Referință sample invalidă în sursă.");
        var sample = source.Kmp.SampleEntries[sourceIndex];
        if (!source.PcmSamplesById.TryGetValue(sample.Id, out var pcm))
            throw new InvalidDataException($"Sample-ul «{sample.Name}» nu are date PCM în setul sursă.");
        if (_samples.TryGetValue(sample.Id, out var existing))
        {
            if (!_pcmById.TryGetValue(sample.Id, out var targetPcm)
                || !pcm.Sample.Record.AsSpan().SequenceEqual(targetPcm.Sample.Record)
                || !sample.Raw.AsSpan(0, 104).SequenceEqual(_destination.Kmp.SampleEntries[existing].Raw.AsSpan(0, 104))
                || !sample.Raw.AsSpan(106).SequenceEqual(_destination.Kmp.SampleEntries[existing].Raw.AsSpan(106))) throw Collision(sample.Name);
            var targetSample = _destination.Kmp.SampleEntries[existing];
            if (targetSample.BankNumber != targetPcm.BankNumber || targetSample.PcmRecordIndex != targetPcm.RecordIndex)
            {
                targetSample.SetPcmLocation(targetPcm.BankNumber, targetPcm.RecordIndex);
                _kmpChanged = true;
            }
            return existing;
        }
        if (_destination.Kmp.SampleEntries.Count >= MaximumSamples)
            throw new InvalidOperationException($"Biblioteca destinație a ajuns la {MaximumSamples:N0} sample-uri. Nu încape «{sample.Name}»; SET-ul a rămas nemodificat.");
        if (_pcmById.TryGetValue(sample.Id, out var existingPcm))
        {
            if (!pcm.Sample.Record.AsSpan().SequenceEqual(existingPcm.Sample.Record)) throw Collision(sample.Name);
        }
        else
        {
            var bank = AppendBank(source);
            var recordIndex = _pcmSamples[bank].Count;
            _pcmSamples[bank].Add(pcm.Sample); _changedBanks.Add(bank);
            _pcmById.Add(sample.Id, new Pa4SampleLibrary.PcmSampleLocation(bank, pcm.Sample, recordIndex));
        }
        var result = _destination.Kmp.SampleEntries.Count;
        var entry = Pa4SampleLibrary.SampleEntry.Parse(sample.Raw);
        var location = _pcmById[sample.Id];
        entry.SetPcmLocation(location.BankNumber, location.RecordIndex);
        _destination.Kmp.SampleEntries.Add(entry);
        _samples.Add(sample.Id, result); _kmpChanged = true;
        return result;
    }

    private byte AppendBank(Pa4SampleLibrary source)
    {
        if (_appendBank is { } selected && _pcmSamples[selected].Count < 256) return selected;
        var free = Enumerable.Range(1, 99).Select(number => (byte)number).FirstOrDefault(number => !_banks.ContainsKey(number));
        if (free != 0)
        {
            var template = source.PcmBanks.Values.FirstOrDefault()
                ?? throw new InvalidDataException("Sursa nu conține fișiere PCM.");
            _banks.Add(free, Pa4SampleLibrary.PcmBank.Parse(free, template.WriteWithSamples(Array.Empty<Pa4SampleLibrary.PcmSample>())));
            _pcmSamples.Add(free, new());
            return (_appendBank = free).Value;
        }
        var available = _banks.Where(pair => _pcmSamples[pair.Key].Count < 256)
            .OrderBy(pair => pair.Value.Original.Length).FirstOrDefault();
        if (available.Value is null) throw new InvalidOperationException("Nu mai există poziții libere în fișierele PCM.");
        return (_appendBank = available.Key).Value;
    }

    public IReadOnlyDictionary<string, byte[]> GetFilesToWrite(string setRoot)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (_kmpChanged)
        {
            var bytes = _destination.Kmp.Write();
            _ = Pa4SampleLibrary.KmpDocument.Parse(bytes);
            files[Path.Combine(setRoot, "MULTISMP", "RAM.KMP")] = bytes;
        }
        foreach (var number in _changedBanks)
            files[Path.Combine(setRoot, "PCM", $"RAM{number:00}.PCM")] = _banks[number].WriteWithSamples(_pcmSamples[number]);
        _output = files;
        return files;
    }

    public void CommitCache()
    {
        if (_output is null) return;
        foreach (var number in _changedBanks)
            _banks[number] = Pa4SampleLibrary.PcmBank.Parse(number, _output[Path.Combine(_destinationSet.Path, "PCM", $"RAM{number:00}.PCM")]);
        Pa4SampleLibrary.StoreCached(_destinationSet, Pa4SampleLibrary.FromParts(_destination.Kmp, _banks));
    }

    private static InvalidDataException Collision(string name) => new($"«{name}» are același identificator în ambele seturi, dar date diferite. Importul a fost oprit fără modificarea SET-ului.");
}
