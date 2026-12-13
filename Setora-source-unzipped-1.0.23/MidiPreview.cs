using System.Runtime.InteropServices;

namespace Setora.Native;

internal sealed class MidiPreview : IDisposable
{
    private IntPtr _handle;
    private int _channel;
    private int _program = -1;

    public static IReadOnlyList<string> GetOutputNames()
    {
        var names = new List<string>();
        var count = WinMm.midiOutGetNumDevs();
        for (uint i = 0; i < count; i++)
        {
            if (WinMm.midiOutGetDevCaps(i, out var caps, (uint)Marshal.SizeOf<WinMm.MidiOutCaps>()) == 0)
                names.Add(caps.ProductName);
            else
                names.Add($"MIDI OUT {i + 1}");
        }
        return names;
    }

    public void Open(uint deviceIndex)
    {
        Close();
        var result = WinMm.midiOutOpen(out _handle, deviceIndex, IntPtr.Zero, IntPtr.Zero, 0);
        if (result != 0)
        {
            _handle = IntPtr.Zero;
            throw new InvalidOperationException($"Windows MIDI nu a putut deschide portul (cod {result}).");
        }
        _program = -1;
    }

    public void SetChannel(int oneBasedChannel)
    {
        _channel = Math.Clamp(oneBasedChannel - 1, 0, 15);
        _program = -1;
    }

    public bool SelectSound(ProgramEntry program)
    {
        if (_handle == IntPtr.Zero) return false;
        if (!TryResolveBank(program.BankFile, out var msb, out var lsb)) return false;

        SendControl(0, msb);
        SendControl(32, lsb);
        Send(0xC0 | _channel, Math.Clamp(program.Slot - 1, 0, 127), 0);
        _program = program.Slot;
        return true;
    }

    public void NoteOn(int note, int velocity = 100)
    {
        if (_handle == IntPtr.Zero || _program < 0) return;
        Send(0x90 | _channel, Math.Clamp(note, 0, 127), Math.Clamp(velocity, 1, 127));
    }

    public void NoteOff(int note)
    {
        if (_handle == IntPtr.Zero) return;
        Send(0x80 | _channel, Math.Clamp(note, 0, 127), 0);
    }

    private void SendControl(int controller, int value) => Send(0xB0 | _channel, controller, value);

    private void Send(int status, int data1, int data2)
    {
        if (_handle == IntPtr.Zero) return;
        var packed = (uint)(status | (data1 << 8) | (data2 << 16));
        var result = WinMm.midiOutShortMsg(_handle, packed);
        if (result != 0) throw new InvalidOperationException($"Trimiterea MIDI a eșuat (cod {result}).");
    }

    private static bool TryResolveBank(string fileName, out int msb, out int lsb)
    {
        var bankName = Path.GetFileNameWithoutExtension(fileName).ToUpperInvariant();
        var drumKit = bankName.StartsWith("USERDK", StringComparison.Ordinal);
        var prefix = drumKit ? "USERDK" : "USER";
        if (!bankName.StartsWith(prefix, StringComparison.Ordinal)) { msb = lsb = 0; return false; }
        var numberText = new string(bankName[prefix.Length..].TakeWhile(char.IsDigit).ToArray());
        var bank = int.TryParse(numberText, out var n) && n > 0 ? n : 1;
        if (bank > 4) { msb = lsb = 0; return false; }
        // Pa4X User Sound banks use CC00=121 and CC32=64..67.
        // User Drum Kit banks use the corresponding drum bank selector.
        msb = drumKit ? 120 : 121;
        lsb = 63 + bank;
        return true;
    }

    public void Dispose() => Close();

    private void Close()
    {
        if (_handle == IntPtr.Zero) return;
        WinMm.midiOutReset(_handle);
        WinMm.midiOutClose(_handle);
        _handle = IntPtr.Zero;
        _program = -1;
    }

    private static class WinMm
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct MidiOutCaps
        {
            public ushort ManufacturerId;
            public ushort ProductId;
            public uint DriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string ProductName;
            public ushort Technology;
            public ushort Voices;
            public ushort Notes;
            public ushort ChannelMask;
            public uint Support;
        }

        [DllImport("winmm.dll", EntryPoint = "midiOutGetNumDevs")]
        internal static extern uint midiOutGetNumDevs();

        [DllImport("winmm.dll", EntryPoint = "midiOutGetDevCapsW", CharSet = CharSet.Unicode)]
        internal static extern uint midiOutGetDevCaps(uint deviceId, out MidiOutCaps caps, uint size);

        [DllImport("winmm.dll", EntryPoint = "midiOutOpen")]
        internal static extern uint midiOutOpen(out IntPtr handle, uint deviceId, IntPtr callback, IntPtr instance, uint flags);

        [DllImport("winmm.dll", EntryPoint = "midiOutShortMsg")]
        internal static extern uint midiOutShortMsg(IntPtr handle, uint message);

        [DllImport("winmm.dll", EntryPoint = "midiOutReset")]
        internal static extern uint midiOutReset(IntPtr handle);

        [DllImport("winmm.dll", EntryPoint = "midiOutClose")]
        internal static extern uint midiOutClose(IntPtr handle);
    }
}
