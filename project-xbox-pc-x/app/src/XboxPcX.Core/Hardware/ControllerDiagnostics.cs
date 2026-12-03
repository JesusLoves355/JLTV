using System.Runtime.InteropServices;

namespace XboxPcX.Core.Hardware;

public sealed record PadSnapshot(
    int Slot, bool Connected, uint Packet, ushort Buttons, byte LeftTrigger, byte RightTrigger,
    short LeftX, short LeftY, short RightX, short RightY, string? Battery)
{
    public static readonly (ushort Mask, string Name)[] ButtonNames =
    {
        (0x0001, "D-pad up"), (0x0002, "D-pad down"), (0x0004, "D-pad left"), (0x0008, "D-pad right"),
        (0x0010, "Menu"), (0x0020, "View"), (0x0040, "Left stick"), (0x0080, "Right stick"),
        (0x0100, "LB"), (0x0200, "RB"), (0x1000, "A"), (0x2000, "B"), (0x4000, "X"), (0x8000, "Y"),
    };

    public IEnumerable<string> Pressed => ButtonNames.Where(b => (Buttons & b.Mask) != 0).Select(b => b.Name);
}

/// <summary>Controller mapping the app applies to its own navigation (the Core reads controllers itself through GameInput).</summary>
public sealed class ControllerMapping
{
    /// <summary>XInput's recommended dead zones (XINPUT_GAMEPAD_*_THUMB_DEADZONE, TRIGGER_THRESHOLD).</summary>
    public const int DefaultLeftDeadZone = 7849, DefaultRightDeadZone = 8689, DefaultTriggerThreshold = 30;
    public int LeftDeadZone { get; set; } = DefaultLeftDeadZone;
    public int RightDeadZone { get; set; } = DefaultRightDeadZone;
    public int TriggerThreshold { get; set; } = DefaultTriggerThreshold;
    public bool SwapAB { get; set; }
    public bool InvertY { get; set; }

    /// <summary>Applies a radial dead zone and rescales to -1..1, so small drift reads as zero.</summary>
    public static (double X, double Y) ApplyDeadZone(short x, short y, int deadZone)
    {
        var mag = Math.Sqrt((double)x * x + (double)y * y);
        if (mag <= deadZone) return (0, 0);
        var clipped = Math.Min(mag, 32767);
        var scaled = (clipped - deadZone) / (32767 - deadZone);
        return (x / mag * scaled, y / mag * scaled);
    }

    public double Trigger(byte v) => v <= TriggerThreshold ? 0 : (v - TriggerThreshold) / (255.0 - TriggerThreshold);
}

/// <summary>Reads all four XInput slots, battery levels, and drives vibration. Windows only; elsewhere reports nothing connected.</summary>
public static class ControllerDiagnostics
{
    [StructLayout(LayoutKind.Sequential)] private struct Gamepad { public ushort Buttons; public byte LT, RT; public short LX, LY, RX, RY; }
    [StructLayout(LayoutKind.Sequential)] private struct State { public uint Packet; public Gamepad Pad; }
    [StructLayout(LayoutKind.Sequential)] private struct Vibration { public ushort Left, Right; }
    [StructLayout(LayoutKind.Sequential)] private struct Battery { public byte Type, Level; }

    [DllImport("xinput1_4.dll")] private static extern uint XInputGetState(uint i, out State s);
    [DllImport("xinput1_4.dll")] private static extern uint XInputSetState(uint i, ref Vibration v);
    [DllImport("xinput1_4.dll")] private static extern uint XInputGetBatteryInformation(uint i, byte devType, out Battery b);

    public static string? LastError { get; private set; }

    public static IReadOnlyList<PadSnapshot> ReadAll()
    {
        var list = new List<PadSnapshot>();
        for (var i = 0; i < 4; i++) list.Add(Read(i));
        return list;
    }

    public static PadSnapshot Read(int slot)
    {
        var none = new PadSnapshot(slot, false, 0, 0, 0, 0, 0, 0, 0, 0, null);
        if (!OperatingSystem.IsWindows()) { LastError = "XInput needs Windows."; return none; }
        try
        {
            if (XInputGetState((uint)slot, out var s) != 0) return none;
            string? battery = null;
            if (XInputGetBatteryInformation((uint)slot, 0, out var b) == 0)
                battery = b.Type switch { 1 => "Wired", 0 => "Disconnected", _ => b.Level switch { 0 => "Empty", 1 => "Low", 2 => "Medium", _ => "Full" } };
            return new(slot, true, s.Packet, s.Pad.Buttons, s.Pad.LT, s.Pad.RT, s.Pad.LX, s.Pad.LY, s.Pad.RX, s.Pad.RY, battery);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { LastError = "XInput 1.4 isn't available: " + ex.Message; return none; }
    }

    /// <summary>Sets motor speeds (0..1). Returns false when the controller isn't connected.</summary>
    public static bool Vibrate(int slot, double left, double right)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var v = new Vibration { Left = (ushort)(Math.Clamp(left, 0, 1) * 65535), Right = (ushort)(Math.Clamp(right, 0, 1) * 65535) };
            return XInputSetState((uint)slot, ref v) == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { LastError = ex.Message; return false; }
    }
}

/// <summary>Keeps a timestamped log of controllers connecting and disconnecting.</summary>
public sealed class ConnectionLog
{
    private readonly bool[] _state = new bool[4];
    public List<string> Entries { get; } = new();

    public IReadOnlyList<string> Update(IReadOnlyList<PadSnapshot> pads, DateTimeOffset now)
    {
        var changes = new List<string>();
        foreach (var p in pads)
        {
            if (p.Slot is < 0 or > 3 || _state[p.Slot] == p.Connected) continue;
            _state[p.Slot] = p.Connected;
            var line = $"{now:HH:mm:ss} controller {p.Slot + 1} {(p.Connected ? "connected" : "disconnected")}";
            changes.Add(line);
            Entries.Insert(0, line);
        }
        if (Entries.Count > 100) Entries.RemoveRange(100, Entries.Count - 100);
        return changes;
    }
}
