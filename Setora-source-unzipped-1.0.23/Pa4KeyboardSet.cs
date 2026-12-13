using System.Buffers.Binary;

namespace Setora.Native;

/// <summary>The four keyboard-track selectors in native PRF parameter chunks.</summary>
internal static class Pa4KeyboardSet
{
    internal readonly record struct Selector(byte Msb, byte Lsb, ushort Program)
    {
        public string? UserBank => Msb == 121 && Lsb is >= 64 and <= 69 ? $"USER{Lsb - 63:00}.PCG"
            : Msb == 120 && Lsb is >= 64 and <= 66 ? $"USERDK{Lsb - 63:00}.PCG" : null;
        public int Slot => Program + 1;
        public static Selector ForSlot(string bank, int slot)
        {
            var drum = bank.StartsWith("USERDK", StringComparison.OrdinalIgnoreCase);
            var number = int.Parse(Path.GetFileNameWithoutExtension(bank).AsSpan(drum ? 6 : 4));
            return new Selector((byte)(drum ? 120 : 121), checked((byte)(number + 63)), checked((ushort)(slot - 1)));
        }
    }

    private sealed record Part(int Index, int Offset, Selector Sound);

    internal static IReadOnlyList<Selector> Selectors(KbdSetRecord record) =>
        ReadParts(KorgSetReader.ReadRecordParameters(record.CompressedRecord)).Select(part => part.Sound).ToArray();

    internal static byte SoundBankAddress(string bank) => Path.GetFileNameWithoutExtension(bank).ToUpperInvariant() switch
    {
        "USER01" => 9, "USER02" => 10, "USER03" => 12, "USER04" => 13, "USER05" => 24, "USER06" => 25,
        "USERDK01" => 11, "USERDK02" => 20, "USERDK03" => 26,
        _ => throw new InvalidDataException($"Bancă SOUND necunoscută: {bank}.")
    };

    internal static KbdSetRecord Remap(KbdSetRecord source, Func<Selector, string, Selector> resolve)
    {
        var data = KorgSetReader.ReadRecordParameters(source.CompressedRecord);
        var parts = ReadParts(data);
        var changed = false;
        foreach (var part in parts)
        {
            var sound = resolve(part.Sound, part.Index == 0 ? "Lower" : $"Upper {part.Index}");
            if (sound == part.Sound) continue;
            data[part.Offset] = sound.Msb;
            data[part.Offset + 1] = sound.Lsb;
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(part.Offset + 2, 2), sound.Program);
            changed = true;
        }
        return changed ? source with { CompressedRecord = KorfRecordCodec.Rebuild(source.CompressedRecord, data) } : source;
    }

    private static IReadOnlyList<Part> ReadParts(byte[] data)
    {
        var parts = new List<Part>();
        Walk(0, data.Length, false, false, 0);
        if (parts.Count != 4 || parts.Select(part => part.Index).Order().SequenceEqual(new[] { 0, 1, 2, 3 }) == false)
            throw new InvalidDataException($"KBD SET-ul nu conține cele patru părți în formatul PA4X recunoscut (găsite {parts.Count}).");
        return parts;

        void Walk(int start, int end, bool keyboardSection, bool tracks, int depth)
        {
            if (depth > 20) throw new InvalidDataException("Structură KBD SET prea adâncă.");
            for (var cursor = start; cursor < end;)
            {
                if (end - cursor < 8) throw new InvalidDataException("Bloc KBD SET trunchiat.");
                var type = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(cursor, 4));
                var size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(cursor + 4, 4));
                if (size > end - cursor - 8) throw new InvalidDataException("Lungime de bloc KBD SET invalidă.");
                var payload = cursor + 8;
                var limit = payload + (int)size;
                if ((type & 255) == 0)
                    Walk(payload, limit, keyboardSection || type == 0x03000000,
                        tracks || (keyboardSection && type is 0x0a010000 or 0x0a000000), depth + 1);
                else if (tracks && (type >> 24) == 9)
                {
                    if (!((type == 0x09010108 && size == 382) || (type == 0x09000008 && size == 242)))
                        throw new InvalidDataException($"Versiune de parte KBD SET nerecunoscută: {type:X8}/{size}.");
                    var index = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(payload, 4));
                    if (index > 3) throw new InvalidDataException("Număr de parte KBD SET invalid.");
                    var offset = payload + 12;
                    var selector = new Selector(data[offset], data[offset + 1], BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + 2, 2)));
                    if (selector.Program > 127) throw new InvalidDataException("Poziție de sunet KBD SET invalidă.");
                    parts.Add(new Part((int)index, offset, selector));
                }
                cursor = limit;
            }
        }
    }
}

internal static class KorfRecordCodec
{
    internal static byte[] Rebuild(byte[] sourceRecord, byte[] parameters)
    {
        using var output = new MemoryStream();
        output.Write(sourceRecord.AsSpan(0, 8));
        output.Write("OC31"u8);
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(size, checked((uint)parameters.Length));
        output.Write(size);
        for (var offset = 0; offset < parameters.Length;)
        {
            var count = Math.Min(ushort.MaxValue, parameters.Length - offset);
            output.WriteByte(1);
            output.WriteUInt16BE((ushort)count);
            output.Write(parameters, offset, count);
            offset += count;
        }
        byte checksum = 0;
        foreach (var value in parameters) checksum ^= value;
        output.WriteByte(checksum);
        var result = output.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(4, 4), checked((uint)result.Length - 8));
        if (!KorgSetReader.ReadRecordParameters(result).AsSpan().SequenceEqual(parameters))
            throw new InvalidDataException("Înregistrarea comprimată nu păstrează parametrii tonului.");
        return result;
    }
}
