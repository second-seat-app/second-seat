using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

// What a report means, asked from Windows.
class Meaning
{
    [StructLayout(LayoutKind.Explicit, Size = 64)] struct Sizes { [FieldOffset(0)] public ushort Usage; [FieldOffset(2)] public ushort Page; [FieldOffset(4)] public ushort Input; [FieldOffset(6)] public ushort Output; [FieldOffset(8)] public ushort Feature; }
    [StructLayout(LayoutKind.Explicit, Size = 72)] struct Value { [FieldOffset(2)] public byte Report; [FieldOffset(6)] public ushort Link; [FieldOffset(15)] public byte Absolute; [FieldOffset(18)] public ushort Bits; [FieldOffset(40)] public int Min; }

    [DllImport("hid", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetPreparsedData(SafeFileHandle file, out IntPtr about);
    [DllImport("hid", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_FreePreparsedData(IntPtr about);
    [DllImport("hid", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_SetNumInputBuffers(SafeFileHandle file, int count);
    [DllImport("hid", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetFeature(SafeFileHandle file, byte[] report, int size);
    [DllImport("hid", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_SetOutputReport(SafeFileHandle file, byte[] report, int size);
    [DllImport("hid")] static extern int HidP_GetCaps(IntPtr about, out Sizes sizes);
    [DllImport("hid")] static extern int HidP_GetSpecificValueCaps(int type, ushort page, ushort link, ushort usage, [Out] Value[] values, ref ushort count, IntPtr about);
    [DllImport("hid")] static extern int HidP_GetUsagesEx(int type, ushort link, [Out] uint[] usages, ref int count, IntPtr about, byte[] report, int size);
    [DllImport("hid")] static extern int HidP_GetUsageValue(int type, ushort page, ushort link, ushort usage, out uint value, IntPtr about, byte[] report, int size);
    [DllImport("hid")] static extern int HidP_GetScaledUsageValue(int type, ushort page, ushort link, ushort usage, out int value, IntPtr about, byte[] report, int size);
    [DllImport("hid")] static extern int HidP_SetUsages(int type, ushort page, ushort link, ushort[] usages, ref int count, IntPtr about, byte[] report, int size);
    [DllImport("hid")] static extern int HidP_UnsetUsages(int type, ushort page, ushort link, ushort[] usages, ref int count, IntPtr about, byte[] report, int size);

    const int Input = 0, Output = 1, Feature = 2, Ok = 0x110000; const ushort Lamps = 8;
    readonly SafeFileHandle file; readonly IntPtr about; readonly Sizes sizes;
    public int Size { get { return sizes.Input; } }
    public string Kind { get { return sizes.Page.ToString("x") + ":" + sizes.Usage.ToString("x"); } }

    public Meaning(SafeFileHandle file) { this.file = file; HidDevice.Check(HidD_GetPreparsedData(file, out about), "HidD_GetPreparsedData"); HidP_GetCaps(about, out sizes); HidD_SetNumInputBuffers(file, 512); }
    public void Forget() { HidD_FreePreparsedData(about); }

    // null: this kind of report has no buttons, whatever is pressed stays pressed
    public HashSet<uint> Pressed(byte[] report)
    {
        var usages = new uint[256]; var count = usages.Length; return HidP_GetUsagesEx(Input, 0, usages, ref count, about, report, report.Length) == Ok ? new HashSet<uint>(usages.Take(count)) : null;
    }

    Value? Find(int type, uint usage) { var one = new Value[1]; ushort count = 1; HidP_GetSpecificValueCaps(type, (ushort)(usage >> 16), 0, (ushort)usage, one, ref count, about); return count == 0 || one[0].Bits == 0 ? null : (Value?)one[0]; }

    // A touchpad tells where the finger is, not how far it moved: that is not a mouse
    public Func<byte[], int> Axis(uint usage)
    {
        var axis = Find(Input, usage); if (axis == null || axis.Value.Absolute != 0) return report => 0; var empty = axis.Value.Min < 0 ? 32 - axis.Value.Bits : 0;
        return report => { uint v; return HidP_GetUsageValue(Input, (ushort)(usage >> 16), 0, (ushort)usage, out v, about, report, report.Length) == Ok ? (int)v << empty >> empty : 0; };
    }

    // Windows switches a wheel to fine steps when it finds the mouse, and the mouse stays so. In how many steps is one notch now? 0: the mouse did not answer
    public int StepsInNotch(uint wheel)
    {
        const uint Multiplier = 0x10048; int steps; var axis = Find(Input, wheel); var way = Find(Feature, Multiplier); if (way == null) return 1;
        var report = new byte[sizes.Feature]; report[0] = way.Value.Report;
        return HidD_GetFeature(file, report, report.Length) && HidP_GetScaledUsageValue(Feature, 1, axis.Value.Link, 0x48, out steps, about, report, report.Length) == Ok ? Math.Max(1, steps) : 0;
    }

    public bool HasLamps { get { return sizes.Output > 0 && Lamp(new byte[sizes.Output], 1, true); } }
    bool Lamp(byte[] report, ushort lamp, bool on) { var one = new[] { lamp }; int count = 1; return HidP_SetUsages(Output, Lamps, 0, one, ref count, about, report, report.Length) == Ok && (on || HidP_UnsetUsages(Output, Lamps, 0, one, ref count, about, report, report.Length) == Ok); }

    public bool Light(int flags)
    {
        const ushort Num = 1, Caps = 2, Scroll = 3; var report = new byte[sizes.Output];
        Lamp(report, Num, (flags & 2) != 0); Lamp(report, Caps, (flags & 4) != 0); Lamp(report, Scroll, (flags & 1) != 0); return HidD_SetOutputReport(file, report, report.Length);
    }
}

class Wheel
{
    const int Notch = 120; readonly Meaning meaning; readonly uint usage; readonly Func<byte[], int> axis; int steps, asked, rest;
    public Wheel(Meaning meaning, uint usage) { this.meaning = meaning; this.usage = usage; axis = meaning.Axis(usage); }

    // Asked when the wheel turns for the first time: a Bluetooth mouse can take seconds to answer
    public int Turned(byte[] report)
    {
        var way = axis(report); if (way == 0) return 0; if (steps == 0 && asked++ < 3) steps = meaning.StepsInNotch(usage);
        var inNotch = Math.Max(1, steps); rest += way * Notch; var turn = rest / inNotch; rest -= turn * inNotch; return turn;
    }
}

// Windows does not tell an RDP client what its own press of Num Lock has switched, so the count is kept here.
static class Locks
{
    const int Scroll = 1, Num = 2, Caps = 4; static readonly List<Action<int>> boards = new List<Action<int>>(); static readonly object count = new object(); static volatile int on; static SeatLink.Lights told;

    public static void Start() { on = Console.NumberLock ? Num : 0; SeatLink.LinkLocks(on); SeatLink.LinkLights(told = flags => { lock (count) on = flags; Show(); }); }
    public static void Join(Action<int> board) { lock (boards) boards.Add(board); Show(); }
    public static void Leave(Action<int> board) { lock (boards) boards.Remove(board); }

    public static void Press(uint usage)
    {
        var key = usage == 0x70053 ? Num : usage == 0x70039 ? Caps : usage == 0x70047 ? Scroll : 0; if (key == 0) return;
        lock (count) on ^= key; Show();
    }

    static void Show() { ThreadPool.QueueUserWorkItem(_ => { lock (boards) foreach (var b in boards) b(on); }); }
}

class SeatInput
{
    const string Letters = "\x1e\x30\x2e\x20\x12\x21\x22\x23\x17\x24\x25\x26\x32\x31\x18\x19\x10\x13\x1f\x14\x16\x2f\x11\x2d\x15\x2c";
    const string Rest = "\x02\x03\x04\x05\x06\x07\x08\x09\x0a\x0b\x1c\x01\x0e\x0f\x39\x0c\x0d\x1a\x1b\x2b\x2b\x27\x28\x29\x33\x34\x35\x3a";
    static readonly int[] Upper = { 0x3b, 0x3c, 0x3d, 0x3e, 0x3f, 0x40, 0x41, 0x42, 0x43, 0x44, 0x57, 0x58, 0xe037, 0x46, 0, 0xe052, 0xe047, 0xe049, 0xe053, 0xe04f, 0xe051, 0xe04d, 0xe04b, 0xe050, 0xe048,
        0x45, 0xe035, 0x37, 0x4a, 0x4e, 0xe01c, 0x4f, 0x50, 0x51, 0x4b, 0x4c, 0x4d, 0x47, 0x48, 0x49, 0x52, 0x53, 0x56, 0xe05d };
    static readonly int[] Modifiers = { 0x1d, 0x2a, 0x38, 0xe05b, 0xe01d, 0x36, 0xe038, 0xe05c };
    const int Down = 0x8000, Move = 0x0800, Vertical = 0x0200, Horizontal = 0x0400, Extended = 0x100, RepeatAfter = 500, RepeatEvery = 33;
    static readonly int[] Buttons = { 0x1000, 0x2000, 0x4000, 0x0001, 0x0002 };
    const uint X = 0x10030, Y = 0x10031, Up = 0x10038, Side = 0xc0238;

    // Volume, mute, tracks: the page of a remote control to the codes of a keyboard
    static readonly Dictionary<uint, int> Media = new Dictionary<uint, int> { { 0xc00e9, 0xe030 }, { 0xc00ea, 0xe02e }, { 0xc00e2, 0xe020 }, { 0xc00cd, 0xe022 }, { 0xc00b5, 0xe019 }, { 0xc00b6, 0xe010 }, { 0xc00b7, 0xe024 } };

    [DllImport("kernel32", SetLastError = true)] static extern bool ReadFile(SafeFileHandle file, IntPtr buffer, int size, IntPtr read, IntPtr overlapped);
    [DllImport("kernel32", SetLastError = true)] static extern bool GetOverlappedResult(SafeFileHandle file, IntPtr overlapped, out int read, bool wait);

    readonly string part, log; long sent, refused, seen; readonly object sending = new object(); readonly Timer repeat; int held;

    public SeatInput(string part, string log)
    {
        this.part = part; this.log = log; repeat = new Timer(_ => { lock (sending) if (held != 0) Count(SeatLink.LinkKey(held, 1, 1)); }); new Thread(Run) { IsBackground = true, Priority = ThreadPriority.Highest }.Start();
    }

    void Note(string s) { File.AppendAllText(log, DateTime.Now.ToString("HH:mm:ss.fff ") + s + "\r\n"); }
    void Count(int ok) { if (ok != 0) sent++; else refused++; }

    static int Scan(uint usage)
    {
        int media; if (Media.TryGetValue(usage, out media)) return media; int u = (int)(usage & 0xffff); if (usage >> 16 != 7) return 0;
        return u >= 4 && u < 30 ? Letters[u - 4] : u >= 30 && u < 0x3a ? Rest[u - 30] : u >= 0x3a && u < 0x3a + Upper.Length ? Upper[u - 0x3a] : u >= 0xe0 && u <= 0xe7 ? Modifiers[u - 0xe0] : 0;
    }

    static bool Repeats(uint usage) { const uint VolumeUp = 0xc00e9, VolumeDown = 0xc00ea, Modifiers = 0x700e0; return usage == VolumeUp || usage == VolumeDown || usage >> 16 == 7 && usage < Modifiers; }

    void Change(uint usage, bool down)
    {
        if (usage >> 16 == 9)
        {
            int b = (int)(usage & 0xffff) - 1; if (b >= 0 && b < Buttons.Length) Count(SeatLink.LinkMouse(Buttons[b] | (down ? Down : 0), 0, 0));
            return;
        }
        int scan = Scan(usage); if (scan == 0) return; if (down) Locks.Press(usage);
        var key = scan & 0xff | (scan > 0xff ? Extended : 0); Count(SeatLink.LinkKey(key, down ? 1 : 0, 0)); if (!Repeats(usage)) return;
        if (down) { held = key; repeat.Change(RepeatAfter, RepeatEvery); } else if (held == key) { held = 0; repeat.Change(-1, -1); }
    }

    static int Turn(int way) { var v = Math.Max(-255, Math.Min(255, way)); return v >= 0 ? v : Extended | v & 0xff; }

    // Reads do not block other calls on the door, so lights work while we wait for a key
    static byte[] Read(SafeFileHandle file, int size, IntPtr room, EventWaitHandle done)
    {
        const int Pending = 997, Header = 32; for (int i = 0; i < Header + size; i++) Marshal.WriteByte(room, i, 0); Marshal.WriteIntPtr(room, 24, done.SafeWaitHandle.DangerousGetHandle());
        int n; if (!ReadFile(file, room + Header, size, IntPtr.Zero, room) && Marshal.GetLastWin32Error() != Pending || !GetOverlappedResult(file, room, out n, true)) return null;
        var report = new byte[size]; Marshal.Copy(room + Header, report, 0, size); return report;
    }

    void Hold()
    {
        using (var file = HidDevice.Open(part, p => SeatLink.Ask("restart " + p), Note)) using (var done = new ManualResetEvent(false))
        {
            var meaning = new Meaning(file); var room = Marshal.AllocHGlobal(32 + meaning.Size); Action<int> shine = flags => Note("lights " + flags + (meaning.Light(flags) ? "" : " refused " + Marshal.GetLastWin32Error()));
            Func<byte[], int> x = meaning.Axis(X), y = meaning.Axis(Y); Wheel wheel = new Wheel(meaning, Up), pan = new Wheel(meaning, Side); var lamps = meaning.HasLamps;
            const uint TooManyKeys = 0x70001; var pressed = new Dictionary<byte, HashSet<uint>>(); Note("holding " + part + ", " + meaning.Kind + ", report " + meaning.Size + " bytes" + (lamps ? ", lights" : "")); if (lamps) Locks.Join(shine);
            try
            {
                byte[] report;
                while ((report = Read(file, meaning.Size, room, done)) != null)
                    lock (sending)
                    {
                        int dx = x(report), dy = y(report); if (dx != 0 || dy != 0) Count(SeatLink.LinkMouse(Move, dx, dy));
                        var now = meaning.Pressed(report); if (now != null && !now.Contains(TooManyKeys)) { HashSet<uint> was; Press(pressed.TryGetValue(report[0], out was) ? was : new HashSet<uint>(), now); pressed[report[0]] = now; }
                        int turned = wheel.Turned(report), aside = pan.Turned(report); if (turned != 0) Count(SeatLink.LinkWheel(Vertical | Turn(turned))); if (aside != 0) Count(SeatLink.LinkWheel(Horizontal | Turn(aside))); Presence.Seen(); if (++seen % 500 == 1) Note("reports " + seen + " sent " + sent + " refused " + refused);
                    }
                throw new IOException("error " + Marshal.GetLastWin32Error());
            }
            finally { Locks.Leave(shine); lock (sending) foreach (var p in pressed.Values) Press(p, new HashSet<uint>()); meaning.Forget(); Marshal.FreeHGlobal(room); }
        }
    }

    void Press(HashSet<uint> was, HashSet<uint> now)
    {
        foreach (var u in was.Except(now)) Change(u, false);
        foreach (var u in now.Except(was).OrderByDescending(u => (u & 0xffff) >= 0xe0)) Change(u, true);
    }

    void Run()
    {
        while (true)
        {
            try { Hold(); }
            catch (Exception e) { Note(e.Message + "; sent " + sent + " refused " + refused); }
            Thread.Sleep(1000);
        }
    }
}
