using System.Buffers.Binary;

namespace Setora.Native;

internal static class KorfContainer
{
    // Repair only the native container index; every directory and payload byte stays intact.
    public static byte[] NormalizeIndex(byte[] original)
    {
        var korg = original.AsSpan(0, Math.Min(128, original.Length)).IndexOf("KORF"u8);
        if (korg < 9 || korg + 13 > original.Length) throw new InvalidDataException("Antet KORF invalid la export.");
        var position = checked(korg + 13 + (int)Read(original, korg + 9));
        var offsets = new List<int>();
        while (position + 8 <= original.Length && Read(original, position) != 0xfe000018)
        {
            var size = Read(original, position + 4);
            if (size > original.Length - position - 8) throw new InvalidDataException("Înregistrare KORF trunchiată la export.");
            offsets.Add(position);
            position = checked(position + 8 + (int)size);
        }
        var kbeg = position + 8;
        var kend = checked(kbeg + 8 + offsets.Count * 4);
        if (kend + 8 != original.Length || !original.AsSpan(kbeg, 4).SequenceEqual("KBEG"u8)
            || !original.AsSpan(kend, 4).SequenceEqual("KEND"u8))
            throw new InvalidDataException("Tabelul KORF nu corespunde datelor la export.");
        for (var i = 0; i < offsets.Count; i++)
            if (Read(original, kbeg + 8 + i * 4) != offsets[i])
                throw new InvalidDataException("Un offset KORF nu indică începutul înregistrării.");
        var result = original.ToArray();
        Write(result, 4, result.Length - 8);
        Write(result, position + 4, 16 + offsets.Count * 4);
        Write(result, kbeg + 4, korg + 5);
        Write(result, kend + 4, offsets.Count + 1);
        return result;
    }

    private static uint Read(byte[] data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
    private static void Write(byte[] data, int offset, int value) => BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offset, 4), checked((uint)value));
}
