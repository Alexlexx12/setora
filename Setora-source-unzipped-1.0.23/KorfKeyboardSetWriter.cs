using System.Buffers.Binary;
using System.Text;

namespace Setora.Native;

/// <summary>Edits sparse native banks. Empty UI positions are not serialized as records.</summary>
public static class KorfKeyboardSetWriter
{
    private static readonly Encoding Names = Encoding.Latin1;

    public static byte[] CreateBlankBank(byte[] bank, int slotCount = 48)
    {
        if (slotCount is < 1 or > 48) throw new ArgumentOutOfRangeException(nameof(slotCount));
        return ClearAllSlots(bank);
    }

    public static byte[] ClearAllSlots(byte[] bank) => Rebuild(Parse(bank), Array.Empty<BankItem>());

    public static byte[] CopyToSlot(byte[] bank, KbdSetRecord source, int targetSlot, string? destinationBankFile = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (targetSlot is < 1 or > 48) throw new ArgumentOutOfRangeException(nameof(targetSlot));
        var parsed = Parse(bank);
        var items = KeyboardItems(parsed, destinationBankFile);
        var sourceRecord = ReadPayload(source.CompressedRecord, source.Name);
        var targetBank = BankNumber(destinationBankFile) ?? items.Select(item => Address(item.Entry)?.Bank).FirstOrDefault()
            ?? Address(source.DirectoryEntry)?.Bank ?? throw new InvalidDataException("Banca KBD SET nu are adresă nativă.");
        var entry = SetAddress(SetName(source.DirectoryEntry, source.Name), 1, targetBank, targetSlot - 1);
        items.RemoveAll(item => item.Slot == targetSlot);
        items.Add(new BankItem(entry, source.Name, sourceRecord, targetSlot));
        return Rebuild(parsed, items.OrderBy(item => item.Slot).ToArray());
    }

    public static byte[] RenameSlot(byte[] bank, int slot, string name, string? bankFile = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var parsed = Parse(bank);
        var items = KeyboardItems(parsed, bankFile);
        var index = items.FindIndex(item => item.Slot == slot);
        if (index < 0) throw new InvalidOperationException("Poziția selectată este goală.");
        items[index] = items[index] with { Entry = SetName(items[index].Entry, name), Name = name };
        return Rebuild(parsed, items);
    }

    public static byte[] ClearSlot(byte[] bank, int slot, string? bankFile = null)
    {
        var parsed = Parse(bank);
        var items = KeyboardItems(parsed, bankFile);
        items.RemoveAll(item => item.Slot == slot);
        // Surviving records retain their native slot addresses and exact payloads.
        return Rebuild(parsed, items);
    }

    public static IReadOnlyList<KbdSetRecord> ReadRecords(byte[] bank, string bankFile) =>
        KeyboardItems(Parse(bank), bankFile).Select(item => new KbdSetRecord(item.Slot, item.Name, item.Entry, item.Record)).ToArray();

    public static byte[] NormalizeForExport(byte[] bank, string bankFile)
    {
        var parsed = Parse(bank);
        var items = Path.GetExtension(bankFile).Equals(".PRF", StringComparison.OrdinalIgnoreCase)
            ? KeyboardItems(parsed, bankFile) : parsed.Items;
        return Rebuild(parsed, items);
    }

    internal static int? NativeSlot(byte[] entry) => Address(entry)?.Slot + 1;
    internal static byte? NativeType(byte[] entry) => Address(entry)?.Type;
    internal static byte? NativeBank(byte[] entry) => Address(entry)?.Bank;
    internal static bool UsesTlv(byte[] entry) => IsTlv(entry);

    internal static byte[] CopySoundToSlot(byte[] bank, PcgSoundRecord source, int slot, byte? bankNumber)
    {
        if (slot is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(slot));
        if (!source.IsValidated) throw new InvalidDataException("Sunetul sursă nu are date complete.");
        var parsed = Parse(bank);
        if (parsed.Items.Any(item => NativeType(item.Entry) != 4))
            throw new InvalidDataException("Banca PCG conține înregistrări de alt tip.");
        var address = bankNumber ?? parsed.Items.Select(item => NativeBank(item.Entry)).FirstOrDefault()
            ?? NativeBank(source.DirectoryEntry) ?? throw new InvalidDataException("Lipsește adresa băncii SOUND.");
        var items = parsed.Items.Select(item => item with { Slot = NativeSlot(item.Entry)
            ?? throw new InvalidDataException("Lipsește poziția sunetului.") }).ToList();
        if (items.Select(item => item.Slot).Distinct().Count() != items.Count)
            throw new InvalidDataException("Banca SOUND conține adrese duplicate.");
        items.RemoveAll(item => item.Slot == slot);
        items.Add(new BankItem(SetAddress(source.DirectoryEntry, 4, address, slot - 1), source.Name,
            ReadPayload(source.CompressedRecord, source.Name), slot));
        return Rebuild(parsed, items.OrderBy(item => item.Slot).ToArray());
    }

    private static List<BankItem> KeyboardItems(ParsedBank parsed, string? bankFile)
    {
        var targetBank = BankNumber(bankFile);
        var result = new List<BankItem>();
        foreach (var item in parsed.Items)
        {
            var address = Address(item.Entry);
            var slot = parsed.LegacyPlaceholders ? item.Slot : address?.Slot + 1 ?? item.Slot;
            if (slot is < 1 or > 48) throw new InvalidDataException($"Poziție KBD SET invalidă: {slot}.");
            var entry = item.Entry;
            if (targetBank is { } number) entry = SetAddress(entry, 1, number, slot - 1);
            result.Add(item with { Slot = slot, Entry = entry });
        }
        if (result.Select(item => item.Slot).Distinct().Count() != result.Count)
            throw new InvalidDataException("Banca KBD SET conține două tonuri la aceeași poziție.");
        return result.OrderBy(item => item.Slot).ToList();
    }

    private static byte? BankNumber(string? bankFile)
    {
        if (bankFile is null) return null;
        var name = Path.GetFileNameWithoutExtension(bankFile);
        if (name.StartsWith("USER", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(name.AsSpan(4), out var number) && number is >= 1 and <= 128)
            return checked((byte)(number + 10));
        if (name.StartsWith("BANK", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(name.AsSpan(4), out number) && number is >= 1 and <= 128)
            return checked((byte)(number - 1));
        return null;
    }

    private static ParsedBank Parse(byte[] data)
    {
        var korg = data.AsSpan(0, Math.Min(data.Length, 128)).IndexOf("KORF"u8);
        if (korg < 9 || korg + 13 > data.Length) throw new InvalidDataException("Antet KORF invalid.");
        var start = korg + 13;
        var directoryLength = Read32(data, korg + 9);
        if (directoryLength > data.Length - start) throw new InvalidDataException("Index KORF trunchiat.");
        var end = checked(start + (int)directoryLength);
        var kend = data.AsSpan().LastIndexOf("KEND"u8);
        var kbeg = kend < end ? -1 : data.AsSpan(end, kend - end).LastIndexOf("KBEG"u8);
        if (kbeg >= 0) kbeg += end;
        if (kbeg < end || kend < kbeg + 8 || kend + 8 > data.Length || (kend - kbeg - 8) % 4 != 0)
            throw new InvalidDataException("Tabelul offseturilor KORF este invalid.");
        var count = (kend - kbeg - 8) / 4;
        var entries = ReadEntries(data, start, end, count);
        var nativeTrailer = kbeg >= end + 8 && Read32(data, kbeg - 8) == 0xfe000018;
        if (entries.Count != count)
        {
            // Older Setora builds appended a directory entry and its record,
            // but left the original KBEG offsets and KEND count untouched.
            // Recover only when every physical record can be read exactly.
            if (!nativeTrailer || entries.Count < count)
                throw new InvalidDataException("Indexul nu corespunde numărului de înregistrări.");
            var recovered = new List<BankItem>(entries.Count);
            var cursor = end;
            for (var i = 0; i < entries.Count; i++)
            {
                if (cursor + 17 > kbeg - 8 || !data.AsSpan(cursor + 8, 4).SequenceEqual("OC31"u8)
                    && !data.AsSpan(cursor + 8, 4).SequenceEqual("OC32"u8))
                    throw new InvalidDataException("Indexul vechi are o înregistrare incompletă.");
                var size = Read32(data, cursor + 4);
                if (size < 9 || size > kbeg - 8 - cursor - 8)
                    throw new InvalidDataException("Indexul vechi are lungimi de înregistrare invalide.");
                var record = data.AsSpan(cursor, checked((int)size + 8)).ToArray();
                _ = KorgSetReader.ReadRecordParameters(record);
                recovered.Add(new BankItem(entries[i].Raw, entries[i].Name, record, i + 1));
                cursor += record.Length;
            }
            if (cursor != kbeg - 8)
                throw new InvalidDataException("Indexul vechi nu acoperă exact toate înregistrările.");
            return new ParsedBank(data.AsSpan(0, start).ToArray(), korg, recovered, true, data.AsSpan(kend + 8).ToArray());
        }
        // Old Setora files used virtual empty positions and included the FE
        // index header in the last tone. Accept them only for lossless repair.
        var legacy = !nativeTrailer || Read32(data, kend + 4) != count + 1;
        var items = new List<BankItem>();
        for (var i = 0; i < count; i++)
        {
            var position = checked((int)Read32(data, kbeg + 8 + i * 4));
            var limit = i + 1 < count ? checked((int)Read32(data, kbeg + 12 + i * 4)) : (nativeTrailer ? kbeg - 8 : kbeg);
            // Legacy placeholders at EOF may point to KBEG itself.
            if (position == kbeg && string.IsNullOrWhiteSpace(entries[i].Name)) limit = kbeg;
            if (position < end || limit < position || limit > kbeg)
                throw new InvalidDataException($"Offset invalid la înregistrarea {i + 1}.");
            var span = data.AsSpan(position, limit - position);
            var entry = entries[i];
            if (string.IsNullOrWhiteSpace(entry.Name) && (span.Length == 0 || !span.ContainsAnyExcept((byte)0)))
            {
                legacy = true;
                continue;
            }
            items.Add(new BankItem(entry.Raw, entry.Name, ReadPayload(span, entry.Name), i + 1));
        }
        return new ParsedBank(data.AsSpan(0, start).ToArray(), korg, items, legacy, data.AsSpan(kend + 8).ToArray());
    }

    private static byte[] ReadPayload(ReadOnlySpan<byte> span, string name)
    {
        if (span.Length < 17 || span[0] == 0xfe) throw new InvalidDataException($"Înregistrarea «{name}» nu are date complete.");
        var size = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(4, 4));
        if (size > span.Length - 8 || size < 9) throw new InvalidDataException($"Înregistrarea «{name}» are lungime invalidă.");
        var length = checked((int)size + 8);
        var remainder = span[length..];
        if (remainder.Length != 0 && (remainder.Length != 8 || BinaryPrimitives.ReadUInt32BigEndian(remainder) != 0xfe000018))
            throw new InvalidDataException($"Date suplimentare necunoscute după «{name}».");
        return span[..length].ToArray();
    }

    private static List<(byte[] Raw, string Name)> ReadEntries(byte[] data, int start, int end, int count)
    {
        var result = new List<(byte[], string)>();
        var offset = start;
        while (offset + 8 <= end)
        {
            var length = Read16(data, offset) + 2;
            var nameLength = Read16(data, offset + 6);
            if (length < 10 || length > end - offset || nameLength > length - 8) break;
            result.Add((data.AsSpan(offset, length).ToArray(), Names.GetString(data, offset + 8, nameLength).TrimEnd('\0', ' ')));
            offset += length;
        }
        if (offset == end) return result;
        if (end - start != count * 24) throw new InvalidDataException("Indexul nu corespunde numărului de înregistrări.");
        result.Clear();
        for (var i = 0; i < count; i++)
        {
            var raw = data.AsSpan(start + i * 24, 24).ToArray();
            result.Add((raw, Names.GetString(raw, 0, 16).TrimEnd('\0', ' ')));
        }
        return result;
    }

    private static byte[] Rebuild(ParsedBank parsed, IReadOnlyList<BankItem> items)
    {
        var tlv = items.Any(item => IsTlv(item.Entry)) || (items.Count == 0 && parsed.Header[parsed.Korg + 6] != 0);
        if (tlv && items.Any(item => !IsTlv(item.Entry)))
            throw new InvalidDataException("Banca are un format de index diferit de tonul sursă. Folosește o bancă goală pentru acest format.");
        var entries = items.Select(item => item.Entry).ToArray();
        var indexLength = entries.Sum(entry => entry.Length);
        var recordStart = checked(parsed.Header.Length + indexLength);
        var trailerStart = checked(recordStart + items.Sum(item => item.Record.Length));
        var kbeg = trailerStart + 8;
        var kend = checked(kbeg + 8 + items.Count * 4);
        var result = new byte[checked(kend + 8 + parsed.Tail.Length)];
        parsed.Header.CopyTo(result, 0);
        result[parsed.Korg + 6] = (byte)(tlv ? 1 : 0);
        Write32(result, parsed.Korg + 9, indexLength);
        var cursor = parsed.Header.Length;
        foreach (var entry in entries) { entry.CopyTo(result, cursor); cursor += entry.Length; }
        for (var i = 0; i < items.Count; i++)
        {
            Write32(result, kbeg + 8 + i * 4, cursor);
            items[i].Record.CopyTo(result, cursor);
            cursor += items[i].Record.Length;
        }
        result[trailerStart] = 0xfe;
        result[trailerStart + 3] = 0x18;
        Write32(result, trailerStart + 4, 16 + items.Count * 4);
        "KBEG"u8.CopyTo(result.AsSpan(kbeg));
        // This is the native index reference, not its length or bank capacity.
        Write32(result, kbeg + 4, parsed.Korg + 5);
        "KEND"u8.CopyTo(result.AsSpan(kend));
        Write32(result, kend + 4, items.Count + 1);
        parsed.Tail.CopyTo(result, kend + 8);
        Write32(result, 4, result.Length - 8);
        var reread = Parse(result);
        if (reread.Items.Count != items.Count || Enumerable.Range(0, items.Count).Any(i =>
            !reread.Items[i].Record.AsSpan().SequenceEqual(items[i].Record)
            || !reread.Items[i].Entry.AsSpan().SequenceEqual(entries[i])))
            throw new InvalidDataException("Banca scrisă nu păstrează înregistrările originale.");
        return result;
    }

    private static bool IsTlv(byte[] entry) => entry.Length >= 10 && Read16(entry, 0) + 2 == entry.Length && Read16(entry, 4) == 2;

    private static (byte Type, byte Bank, byte Slot)? Address(byte[] entry)
    {
        if (!IsTlv(entry)) return entry.Length == 24 ? (entry[18], entry[19], entry[20]) : null;
        var field = Field(entry, 0);
        return field is { Length: 3 } value ? (entry[value.Offset], entry[value.Offset + 1], entry[value.Offset + 2]) : null;
    }

    private static (int Offset, int Length)? Field(byte[] entry, ushort id)
    {
        var offset = 4;
        for (var i = 0; i < Read16(entry, 2); i++)
        {
            if (offset + 4 > entry.Length) throw new InvalidDataException("Metadate KORF trunchiate.");
            var type = Read16(entry, offset);
            var length = Read16(entry, offset + 2);
            if (length > entry.Length - offset - 4) throw new InvalidDataException("Lungime de metadate KORF invalidă.");
            if (type == id) return (offset + 4, length);
            offset += 4 + length;
        }
        return null;
    }

    private static byte[] SetAddress(byte[] entry, byte type, byte bank, int slot)
    {
        var result = entry.ToArray();
        var offset = IsTlv(result) ? Field(result, 0)?.Offset ?? -1 : result.Length == 24 ? 18 : -1;
        if (offset < 0) throw new InvalidDataException("Lipsește adresa poziției din indexul KORF.");
        result[offset] = type; result[offset + 1] = bank; result[offset + 2] = checked((byte)slot);
        return result;
    }

    private static byte[] SetName(byte[] entry, string name)
    {
        var encoded = Names.GetBytes(name);
        if (!IsTlv(entry))
        {
            if (entry.Length != 24 || encoded.Length > 16) throw new InvalidDataException("Numele acestei bănci poate avea cel mult 16 caractere.");
            var result = entry.ToArray(); result.AsSpan(0, 16).Clear(); encoded.CopyTo(result, 0); return result;
        }
        if (encoded.Length > 28) throw new InvalidDataException("Numele poate avea cel mult 28 de caractere.");
        var field = Field(entry, 2) ?? throw new InvalidDataException("Lipsește numele din indexul KORF.");
        var length = Math.Max(28, field.Length);
        var output = new byte[entry.Length - field.Length + length];
        entry.AsSpan(0, field.Offset).CopyTo(output);
        encoded.CopyTo(output, field.Offset);
        entry.AsSpan(field.Offset + field.Length).CopyTo(output.AsSpan(field.Offset + length));
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(field.Offset - 2, 2), checked((ushort)length));
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(0, 2), checked((ushort)(output.Length - 2)));
        return output;
    }

    private static ushort Read16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, 2));
    private static uint Read32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
    private static void Write32(byte[] data, int offset, int value) => BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offset, 4), checked((uint)value));
    private sealed record BankItem(byte[] Entry, string Name, byte[] Record, int Slot);
    private sealed record ParsedBank(byte[] Header, int Korg, List<BankItem> Items, bool LegacyPlaceholders, byte[] Tail);
}
