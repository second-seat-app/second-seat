using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

static class SeatLink
{
    [DllImport("seatlink", CharSet = CharSet.Unicode)] static extern int LinkOpen(string log, string user, string password, int width, int height, int scale, string sound, string mic, string tune);
    [DllImport("seatlink")] static extern void LinkRun();
    [DllImport("seatlink", CharSet = CharSet.Unicode)] static extern void LinkType(string text);
    [DllImport("seatlink", CharSet = CharSet.Unicode)] static extern int LinkSee(string path);
    public delegate void Lights(int flags);
    [DllImport("seatlink")] public static extern void LinkLights(Lights tell);
    [DllImport("seatlink")] public static extern int LinkLocks(int flags);
    [DllImport("seatlink")] public static extern int LinkMouse(int flags, int x, int y);
    [DllImport("seatlink")] public static extern int LinkWheel(int flags);
    [DllImport("seatlink")] public static extern int LinkKey(int scan, int down, int repeat);

    [DllImport("wtsapi32", SetLastError = true)] static extern bool WTSGetChildSessionId(out uint id);

    static StreamWriter service; public static void Ask(string what) { lock (service) service.WriteLine(what); }

    static uint? Child() { uint id; return WTSGetChildSessionId(out id) && id != uint.MaxValue ? (uint?)id : null; }

    public static void Run(string pipeName, string logs)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous); pipe.Connect(10000); var from = Pipes.Reader(pipe); service = Pipes.Writer(pipe);
        var order = from.ReadLine(); if (order == null) return;

        Presence.Watch(); Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High;
        var seat = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(order); var size = ((string)seat["size"]).Split('x').Select(int.Parse).ToArray();
        const int NobodyListens = 0x2000c; int why; var patience = Stopwatch.StartNew(); // TermService is "running" a few seconds before it starts to listen
        do { why = LinkOpen(Path.Combine(logs, "link.log"), (string)seat["user"], (string)seat["password"], size[0], size[1], Convert.ToInt32(seat["scale"]), (string)seat["sound"], (string)seat["mic"], (string)seat["tune"]); }
        while (why == NobodyListens && patience.Elapsed.TotalSeconds < 20 && Pause(500));
        if (why != 0) { Ask("error Windows did not let " + seat["user"] + " in, code " + why.ToString("x8")); return; }

        new Thread(() => { try { string line; while ((line = from.ReadLine()) != null) if (line == "unlock") Unlock((string)seat["password"]); else Obey(line, logs); } catch (IOException) { } Environment.Exit(0); }) { IsBackground = true }.Start();
        new Thread(() => { uint? id; while ((id = Child()) == null) Thread.Sleep(100); Ask("session " + id); }) { IsBackground = true }.Start();
        LinkRun(); Ask("lost");
    }

    static bool Pause(int ms) { Thread.Sleep(ms); return true; }

    static void Unlock(string password)
    {
        const int Space = 0x39, Control = 0x1d, A = 0x1e, Backspace = 0x0e, Enter = 0x1c;
        Action<int> tap = key => { LinkKey(key, 1, 0); LinkKey(key, 0, 0); };
        tap(Space); Thread.Sleep(1200); LinkKey(Control, 1, 0); tap(A); LinkKey(Control, 0, 0); tap(Backspace); LinkType(password); tap(Enter);
    }

    static void Obey(string line, string logs)
    {
        var word = line.Split(' ');
        if (word[0] == "parts") { Locks.Start(); foreach (var part in word.Skip(1)) new SeatInput(part, Path.Combine(logs, "input-" + Regex.Replace(part, "[^0-9A-Za-z]+", "-") + ".log")); }
        else if (word[0] == "see") LinkSee(Path.Combine(logs, "see.bmp"));
        else if (word[0] == "stir") new Thread(() => Rehearsal.Stir(int.Parse(word[1]))) { Priority = ThreadPriority.Highest }.Start();
        else if (word[0] == "rehearse") new Thread(() => Rehearsal.Play(Path.Combine(logs, "rehearsal.log"))) { Priority = ThreadPriority.Highest }.Start();
    }
}

// To Windows only the owner is at the PC: without this it turns the monitors off in the middle of the neighbour's game.
static class Presence
{
    [StructLayout(LayoutKind.Sequential)] struct Subscriber { public Told tell; public IntPtr context; }
    [StructLayout(LayoutKind.Sequential)] struct Nudge { public int type, pad, x, y, data, flags, time; public IntPtr extra; }
    delegate int Told(IntPtr context, int type, IntPtr setting);
    [DllImport("powrprof")] static extern int PowerSettingRegisterNotification(ref Guid setting, int flags, ref Subscriber who, out IntPtr handle);
    [DllImport("kernel32")] static extern int SetThreadExecutionState(int state);
    [DllImport("user32")] static extern int SendInput(int count, ref Nudge input, int size);

    const int Callback = 2, SystemRequired = 1, DisplayRequired = 2, Moved = 1; static volatile bool dark; static int last; static Subscriber me;

    public static void Watch() { var screens = new Guid("6fe69556-704a-47a0-8f24-c28d936fda47"); IntPtr h; me.tell = (c, t, setting) => { dark = Marshal.ReadInt32(setting, 20) == 0; return 0; }; PowerSettingRegisterNotification(ref screens, Callback, ref me, out h); }

    public static void Seen()
    {
        var now = Environment.TickCount; if (now - last < (dark ? 1000 : 20000) && last != 0) return;
        last = now; SetThreadExecutionState(SystemRequired | DisplayRequired); if (!dark) return;
        var nudge = new Nudge { flags = Moved }; SendInput(1, ref nudge, Marshal.SizeOf(typeof(Nudge)));
    }
}

static class Rehearsal
{
    const string Letters = "\x1e\x30\x2e\x20\x12\x21\x22\x23\x17\x24\x25\x26\x32\x31\x18\x19\x10\x13\x1f\x14\x16\x2f\x11\x2d\x15\x2c";
    const int Shift = 0x2a, Control = 0x1d;

    static void Press(params int[] keys) { foreach (var k in keys) SeatLink.LinkKey(k, 1, 0); foreach (var k in keys.Reverse()) SeatLink.LinkKey(k, 0, 0); Thread.Sleep(15); }
    static void Button(int flag) { SeatLink.LinkMouse(flag | 0x8000, 0, 0); Thread.Sleep(20); SeatLink.LinkMouse(flag, 0, 0); Thread.Sleep(20); }

    public static void Stir(int seconds)
    {
        var step = Stopwatch.Frequency / 500; var next = Stopwatch.GetTimestamp();
        for (int i = 0; i < seconds * 500; i++) { SeatLink.LinkMouse(0x800, i / 50 % 2 == 0 ? 2 : -2, 0); next += step; while (Stopwatch.GetTimestamp() < next) Thread.Sleep(1); }
    }

    public static void Play(string log)
    {
        Button(0x1000); Thread.Sleep(300);
        foreach (var c in Letters) Press(c); foreach (var c in Letters) Press(Shift, c); Press(Control, 0x2d); Press(Control, 0x2e); Press(Control, 0x2f); Press(0x39); Press(0x1c); Press(0x148);
        foreach (var b in new[] { 0x1000, 0x2000, 0x4000, 0x0001, 0x0002 }) Button(b); SeatLink.LinkWheel(0x278); Thread.Sleep(20); SeatLink.LinkWheel(0x388); Thread.Sleep(100);
        var sent = new List<string>();
        foreach (var plan in new[] { new { count = 250, wait = 8 }, new { count = 1000, wait = 1 } })
            for (int i = 0; i < plan.count; i++)
            {
                var next = Stopwatch.GetTimestamp() + Stopwatch.Frequency * plan.wait / 1000; var step = (1 + i % 5) * (i / 5 % 2 == 0 ? 1 : -1); sent.Add("sent " + Stopwatch.GetTimestamp() + " " + step);
                SeatLink.LinkMouse(0x800, step, 0); while (Stopwatch.GetTimestamp() < next) Thread.Yield();
            }
        File.WriteAllLines(log, sent);
    }
}
