using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Forms;
using Microsoft.Win32;

enum Kind { Monitor, Mouse, Keyboard, Sound, Microphone }

// One card of the window. Id tells it from the others while the window is open, Value goes to the settings.
class Thing
{
    public Kind Kind; public string Id, Value, Title, Note = ""; public bool Seat, Main, Fixed, Late, Off; public Int32Rect At; public int Scale = 100; public Screen Screen; public SoundDevice Sound; public IntPtr Device;
}

static class Hardware
{
    public static IEnumerable<string> Listed() { return Monitors().Concat(Inputs(new Dictionary<IntPtr, string>())).Concat(Sounds(false)).Concat(Sounds(true)).Select(t => t.Kind + "\t" + t.Value + "\t" + t.Title + (t.Kind == Kind.Monitor ? "\t" + t.At.Width + "x" + t.At.Height + " at " + t.At.X + "," + t.At.Y + " scale " + t.Scale : "")); }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct Display { public int Size; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Text; public int Flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key; }
    [StructLayout(LayoutKind.Sequential)] struct Input { public IntPtr Device; public int Type; }

    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool EnumDisplayDevicesW(string screen, int index, ref Display display, int flags);
    [DllImport("user32")] static extern IntPtr MonitorFromPoint(System.Drawing.Point at, int otherwise);
    [DllImport("shcore")] static extern int GetDpiForMonitor(IntPtr monitor, int kind, out int x, out int y);
    [DllImport("user32")] static extern int GetRawInputDeviceList([Out] Input[] list, ref int count, int size);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetRawInputDeviceInfoW(IntPtr device, uint what, StringBuilder text, ref int size);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string path, uint access, int share, IntPtr security, int how, uint flags, IntPtr template);
    [DllImport("hid", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetProductString(Microsoft.Win32.SafeHandles.SafeFileHandle device, StringBuilder text, int bytes);

    static bool Has(string text, string part) { return text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0; }

    // Switched off monitors and duplicates too: the seat can take them.
    public static List<Thing> Monitors()
    {
        List<string[]> all; using (var found = new ManagementObjectSearcher("SELECT DeviceID FROM Win32_PnPEntity WHERE Status='OK' AND PNPClass='Monitor'").Get()) all = found.Cast<ManagementObject>().Select(d => ((string)d["DeviceID"]).Split('\\')).Where(id => id.Length == 3).ToList();
        var screens = Screen.AllScreens.Select(s => { var d = new Display { Size = Marshal.SizeOf(typeof(Display)) }; return new { s, path = EnumDisplayDevicesW(s.DeviceName, 0, ref d, 1) ? d.Id : "" }; }).ToList();
        return all.Select(id =>
        {
            var t = new Thing { Kind = Kind.Monitor, Id = id[1] + "#" + id[2] + "#", Title = id[1], At = new Int32Rect(0, 0, 1920, 1080) }; t.Value = all.Count(other => other[1] == id[1]) > 1 ? t.Id : id[1]; ReadEdid(string.Join("\\", id), t); if (t.At.Height >= 2160) t.Scale = 150;
            t.Screen = screens.Where(s => Has(s.path, t.Id)).Select(s => s.s).FirstOrDefault(); if (t.Screen == null) { t.At.X = SystemInformation.VirtualScreen.Right; return t; }
            int x, y; var b = t.Screen.Bounds; t.At = new Int32Rect(b.X, b.Y, b.Width, b.Height); if (GetDpiForMonitor(MonitorFromPoint(b.Location, 2), 0, out x, out y) == 0) t.Scale = x * 100 / 96; return t;
        }).OrderBy(t => t.At.X).ThenBy(t => t.At.Y).ToList();
    }

    static void ReadEdid(string id, Thing monitor)
    {
        using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + id + @"\Device Parameters"))
        {
            var e = k == null ? null : k.GetValue("EDID") as byte[]; if (e == null || e.Length < 128) return;
            for (int at = 54; at < 126; at += 18)
                if (e[at] != 0 || e[at + 1] != 0) { if (at == 54) { monitor.At.Width = e[at + 2] | e[at + 4] >> 4 << 8; monitor.At.Height = e[at + 5] | e[at + 7] >> 4 << 8; } }
                else if (e[at + 3] == 0xfc) monitor.Title = Encoding.ASCII.GetString(e, at + 5, 13).Split('\n')[0].Trim();
        }
    }

    static string DoorOf(IntPtr device) { var size = 512; var name = new StringBuilder(size); GetRawInputDeviceInfoW(device, 0x20000007, name, ref size); return name.ToString(); }

    static string ProductName(string door)
    {
        using (var device = CreateFileW(door, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) { var name = new StringBuilder(128); return !device.IsInvalid && HidD_GetProductString(device, name, 254) ? name.ToString().Trim() : ""; }
    }

    // A gaming mouse looks the same as a receiver with a mouse and a keyboard. It is shown as a mouse, and the keyboard gets its card when a key is pressed, see Touched.
    public static List<Thing> Inputs(Dictionary<IntPtr, string> owners)
    {
        var count = 0; var one = Marshal.SizeOf(typeof(Input)); GetRawInputDeviceList(null, ref count, one); var all = new Input[count + 8]; count = all.Length; count = Math.Max(0, GetRawInputDeviceList(all, ref count, one)); const int Mouse = 0, Keyboard = 1; owners.Clear();
        var parts = all.Take(count).Where(d => d.Type == Mouse || d.Type == Keyboard).Select(d => new { d.Device, IsMouse = d.Type == Mouse, Door = DoorOf(d.Device) }).Select(d => new { d.Device, d.IsMouse, d.Door, Id = HidDevice.NameOf(d.Door), Sold = HidDevice.IsMouse(d.Door) }).Where(d => d.Id != null).ToList();
        foreach (var d in parts) owners[d.Device] = d.Id;
        return parts.GroupBy(d => d.Id).Select(g =>
        {
            var air = g.Key.StartsWith("bluetooth:"); var title = g.Select(d => ProductName(d.Door)).FirstOrDefault(t => t != "") ?? (air ? HidDevice.Title(g.Key) : null) ?? "USB"; var mouse = g.Any(d => d.Sold == true) || g.All(d => d.IsMouse);
            return new Thing { Kind = mouse ? Kind.Mouse : Kind.Keyboard, Id = g.Key, Value = g.Key, Title = title, Note = air ? "Bluetooth" : g.Key.Split('@')[0] };
        }).OrderBy(t => t.Title).ToList();
    }

    public static Thing Other(Thing t, Kind kind) { return new Thing { Kind = kind, Id = t.Id, Value = t.Value, Title = t.Title, Note = t.Note, Seat = t.Seat, Off = t.Off, Late = true }; }

    // A touchpad or a keyboard of a laptop stays with the owner. Windows also lists such devices that are not there, so it gets a card only when it is touched.
    public static Thing Touched(List<Thing> known, string id, IntPtr device, Kind kind)
    {
        if (id != null) { var other = known.FirstOrDefault(t => t.Id == id && (t.Kind == Kind.Mouse || t.Kind == Kind.Keyboard)); return other == null ? null : Other(other, kind); }
        var part = HidDevice.PartOf(DoorOf(device)); var name = part == null ? "" : HidDevice.Described(part); return name == "" ? null : new Thing { Kind = kind, Id = part, Title = name, Fixed = true, Late = true };
    }

    public static List<Thing> Sounds(bool record)
    {
        var all = SoundDevice.All(record); var kind = record ? Kind.Microphone : Kind.Sound;
        return all.Select(d => new Thing { Kind = kind, Id = d.Id, Value = all.Count(o => Has(o.Name, d.Name)) > 1 ? d.Id : d.Name, Title = d.Title, Note = all.Any(o => o.Title == d.Title && o.Kind != d.Kind) ? d.Kind : "", Sound = d }).OrderBy(t => t.Title).ToList();
    }

    public static bool Is(this Thing t, string saved) { return t.Kind == Kind.Monitor ? Has("#" + t.Id, saved) : t.Sound != null ? Has(t.Sound.Name, saved) || t.Sound.Id == saved : HidDevice.Is(saved, t.Id) || HidDevice.Is(t.Id, saved); }
}

// What seat.json says about each thing, both ways.
static class Chosen
{
    static string Text(IDictionary<string, object> from, string key) { object v; return from.TryGetValue(key, out v) ? v as string : null; }
    static string[] Texts(IDictionary<string, object> from, string key) { object v; from.TryGetValue(key, out v); return v is string ? new[] { (string)v } : v is IEnumerable ? ((IEnumerable)v).Cast<string>().ToArray() : new string[0]; }
    static List<IDictionary<string, object>> Screens(IDictionary<string, object> settings) { object more; settings.TryGetValue("more", out more); return new[] { settings }.Concat(more is IEnumerable ? ((IEnumerable)more).Cast<IDictionary<string, object>>() : new IDictionary<string, object>[0]).ToList(); }

    // What is chosen and not plugged in keeps its card, or saving would lose it.
    static IEnumerable<KeyValuePair<Kind, string>> Saved(IDictionary<string, object> settings)
    {
        foreach (var m in Screens(settings)) yield return new KeyValuePair<Kind, string>(Kind.Monitor, Text(m, "monitor"));
        var devices = Texts(settings, "devices"); for (int i = 0; i < devices.Length; i++) yield return new KeyValuePair<Kind, string>(i == 0 ? Kind.Mouse : Kind.Keyboard, devices[i]);
        foreach (var s in Texts(settings, "sound")) yield return new KeyValuePair<Kind, string>(Kind.Sound, s == "" ? SoundDevice.Usual() : s);
        yield return new KeyValuePair<Kind, string>(Kind.Microphone, Text(settings, "mic"));
    }

    public static void Mark(List<Thing> all, IDictionary<string, object> settings)
    {
        foreach (var s in Saved(settings).Where(s => !string.IsNullOrEmpty(s.Value)))
        {
            var input = s.Key == Kind.Mouse || s.Key == Kind.Keyboard; var mine = all.Where(t => (input ? t.Kind == Kind.Mouse || t.Kind == Kind.Keyboard : t.Kind == s.Key) && !t.Fixed && t.Is(s.Value)).ToList();
            if (mine.Count == 0) { mine.Add(new Thing { Kind = s.Key, Id = s.Value, Value = s.Value, Title = s.Value, Off = true, At = new Int32Rect(SystemInformation.VirtualScreen.Right, 0, 1920, 1080) }); all.AddRange(mine); }
            if (s.Key == Kind.Mouse && Texts(settings, "devices").Length == 1 && mine.Count == 1) { mine.Add(Hardware.Other(mine[0], mine[0].Kind == Kind.Mouse ? Kind.Keyboard : Kind.Mouse)); all.Add(mine[1]); }
            foreach (var t in mine) { t.Seat = true; t.Value = input || s.Key == Kind.Monitor ? s.Value : t.Value; }
        }
        var main = Text(settings, "monitor"); foreach (var t in all.Where(t => t.Kind == Kind.Monitor && t.Seat)) t.Main = t.Value == main;
    }

    public static void Write(List<Thing> all, IDictionary<string, object> settings)
    {
        var seat = all.Where(t => t.Seat).ToList(); var was = Screens(settings); var screens = seat.Where(t => t.Kind == Kind.Monitor).OrderBy(t => t.Main ? 0 : 1).ToList(); var main = screens[0];
        // The size, the scale and the place could have been changed by hand.
        var now = screens.Select(t =>
        {
            var old = was.FirstOrDefault(m => Text(m, "monitor") == t.Value); var place = t.At.X - main.At.X + "," + (t.At.Y - main.At.Y); var s = old == null ? new Dictionary<string, object> { { "monitor", t.Value }, { "size", t.At.Width + "x" + t.At.Height }, { "scale", t.Scale } } : new Dictionary<string, object> { { "monitor", t.Value }, { "size", old["size"] }, { "scale", old["scale"] } };
            if (t != main) s["at"] = old != null && was[0] != old && Text(was[0], "monitor") == main.Value ? Text(old, "at") ?? place : place; return s;
        }).ToList();
        foreach (var v in now[0]) settings[v.Key] = v.Value; if (now.Count > 1) settings["more"] = now.Skip(1).ToArray(); else settings.Remove("more");
        var sounds = seat.Where(t => t.Kind == Kind.Sound).Select(t => t.Value).ToArray(); settings["sound"] = sounds.Length == 1 ? (object)sounds[0] : sounds; settings["mic"] = seat.Where(t => t.Kind == Kind.Microphone).Select(t => t.Value).FirstOrDefault() ?? "";
        settings["devices"] = seat.Where(t => t.Kind == Kind.Mouse || t.Kind == Kind.Keyboard).OrderBy(t => t.Kind).Select(t => t.Value).Distinct().ToArray();
    }
}
