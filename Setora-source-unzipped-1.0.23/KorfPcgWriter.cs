namespace Setora.Native;

/// <summary>Writes occupied SOUND positions without filling native gaps with cloned sounds.</summary>
public static class KorfPcgWriter
{
    public static byte[] ClearSoundBank(byte[] sourcePcg) => KorfKeyboardSetWriter.ClearAllSlots(sourcePcg);

    public static byte[] AppendTone(byte[] destinationPcg, PcgSoundRecord sourceTone)
    {
        var used = KorgSetReader.ReadPcgSoundRecords(destinationPcg).Select(record => record.Slot).ToHashSet();
        var slot = Enumerable.Range(1, 128).FirstOrDefault(slot => !used.Contains(slot));
        if (slot == 0) throw new InvalidOperationException("Banca SOUND este plină.");
        return CopyToneToSlot(destinationPcg, sourceTone, slot);
    }

    public static byte[] CopyToneToSlot(byte[] destinationPcg, PcgSoundRecord sourceTone, int targetSlot,
        string? destinationBankFile = null) => KorfKeyboardSetWriter.CopySoundToSlot(destinationPcg, sourceTone,
            targetSlot, destinationBankFile is null ? null : Pa4KeyboardSet.SoundBankAddress(destinationBankFile));
}
