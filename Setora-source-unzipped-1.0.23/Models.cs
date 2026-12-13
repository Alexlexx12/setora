namespace Setora.Native;

public sealed record ProgramEntry(int Slot, string Name, string BankFile, string SetPath)
{
    public PcgSoundRecord? SoundRecord { get; init; }
    public KbdSetRecord? KbdSetRecord { get; init; }
}

public sealed record KbdSetRecord(int Slot, string Name, byte[] DirectoryEntry, byte[] CompressedRecord);

public sealed record PcgSoundRecord(
    int Slot,
    string Name,
    ushort DirectoryType,
    ushort DirectorySubtype,
    byte[] DirectoryEntry,
    byte[] CompressedRecord,
    byte[] DecompressedParameters,
    byte Checksum)
{
    public bool IsValidated { get; init; } = true;
}

public sealed record SoundBank(string FileName, bool IsDrumKit, IReadOnlyList<ProgramEntry> Programs);

public sealed record KorgSet(
    string Path,
    string DisplayName,
    IReadOnlyList<SoundBank> SoundBanks,
    string RootPrefix = "",
    IReadOnlyList<string>? LoadWarnings = null,
    IReadOnlyList<string>? FavoriteBanks = null,
    IReadOnlyList<SoundBank>? StyleBanks = null,
    IReadOnlyList<SoundBank>? KeyboardSetBanks = null,
    IReadOnlyList<SoundBank>? PadBanks = null,
    IReadOnlyList<string>? StyleUserBankNames = null,
    IReadOnlyList<string>? KeyboardSetBankNames = null,
    IReadOnlyList<string>? PadUserBankNames = null);

public sealed record MergeToneRequest(ProgramEntry SourceProgram, KorgSet SourceSet, KorgSet DestinationSet, string DestinationBankFile, int DestinationSlot);
public sealed record MergeKbdSetRequest(ProgramEntry SourceProgram, KorgSet SourceSet, KorgSet DestinationSet, string DestinationBankFile, int DestinationSlot);
