using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

class SeatScreen
{
    public string monitor, size, at = "0,0"; public int scale = 100;
    static string Spaced(string pair) { return string.Join(" ", pair.Split('x', ',').Select(n => int.Parse(n).ToString())); }
    public string Shape { get { return Spaced(size) + " " + Spaced(at) + " " + scale; } }
}
class SeatConfig : SeatScreen
{
    public string user, mic, hold; public object sound; public SeatScreen[] more = new SeatScreen[0]; public SeatScreen[] Screens { get { return new SeatScreen[] { this }.Concat(more).ToArray(); } }
    public string[] Sounds { get { return sound is System.Collections.IEnumerable && !(sound is string) ? ((System.Collections.IEnumerable)sound).Cast<string>().ToArray() : new[] { (string)sound ?? "" }; } }
    public string tune = ""; public string[] devices, games; public bool OwnSound { get { return !Regex.IsMatch(tune ?? "", @"\bear=0\b"); } }
}
class Setting { public string path, name; public int? value; }
class Changed { public List<string> parts = new List<string>(); public List<Setting> settings = new List<Setting>(); public bool children; public int boot; public uint session, owner; }

static class Files
{
    public static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Seat"), Log = Path.Combine(Data, "log"), Bin = AppDomain.CurrentDomain.BaseDirectory;
    static readonly string changed = Path.Combine(Data, "changed.json");
    static readonly JavaScriptSerializer json = new JavaScriptSerializer();

    public static SeatConfig Config() { return json.Deserialize<SeatConfig>(File.ReadAllText(Path.Combine(Data, "seat.json"))); }
    public static string Password() { return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(Path.Combine(Data, "secret")), null, DataProtectionScope.LocalMachine)); }
    public static Changed Changed() { return File.Exists(changed) ? json.Deserialize<Changed>(File.ReadAllText(changed)) : null; }
    public static void Forget() { File.Delete(changed); }

    public static void Remember(Changed what)
    {
        var bytes = Encoding.UTF8.GetBytes(json.Serialize(what)); var fresh = changed + ".new";
        using (var f = File.Create(fresh)) { f.Write(bytes, 0, bytes.Length); f.Flush(true); }
        if (File.Exists(changed)) File.Replace(fresh, changed, null); else File.Move(fresh, changed);
    }

    public static void Note(string text) { lock (json) File.AppendAllText(Path.Combine(Data, "service.log"), DateTime.Now.ToString("dd.MM HH:mm:ss.fff ") + text + "\r\n"); }
}

class Link
{
    readonly NamedPipeServerStream pipe; readonly Child process; readonly StreamWriter to; readonly StreamReader from;
    volatile string problem; long session = -1; volatile bool lost;

    public Link(uint owner)
    {
        var name = "seat-link-" + Guid.NewGuid().ToString("N"); pipe = Pipes.Create(name, Session.User(owner));
        process = Session.Start(owner, Files.Bin + "Seat.exe", "link " + name + " \"" + Files.Log + "\"");
        var came = pipe.BeginWaitForConnection(null, null); if (!came.AsyncWaitHandle.WaitOne(15000)) { process.Kill(); throw new Exception("The link process did not start"); }
        pipe.EndWaitForConnection(came); if (Pipes.ProcessOf(pipe) != process.Pid) throw new Exception("Another program answered instead of the link process");
        to = Pipes.Writer(pipe); from = Pipes.Reader(pipe);
    }

    public void Connect(SeatConfig seat, string password)
    {
        to.WriteLine(new JavaScriptSerializer().Serialize(new Dictionary<string, object> { { "user", seat.user }, { "password", password }, { "size", seat.size }, { "scale", seat.scale }, { "sound", seat.Sounds.FirstOrDefault() ?? "" }, { "mic", seat.mic ?? "" }, { "tune", seat.tune ?? "" } }));
        new Thread(() =>
        {
            try
            {
                string line; while ((line = from.ReadLine()) != null)
                    if (line.StartsWith("session ")) Interlocked.Exchange(ref session, long.Parse(line.Substring(8)));
                    else if (line.StartsWith("error ")) problem = line.Substring(6);
                    else if (line.StartsWith("restart ")) Restart(line.Substring(8));
                    else if (line.StartsWith("lost")) lost = true;
            }
            catch (IOException) { } catch (ObjectDisposedException) { }
            lost = true;
        }) { IsBackground = true }.Start();
    }

    // The link has no right to do it itself
    static void Restart(string part) { try { if (Files.Changed().parts.Contains(part)) HidDevice.Restart(part); } catch (Exception e) { Files.Note(e.Message); } }

    public void Tell(string what) { try { to.WriteLine(what); } catch (IOException) { } }
    public bool Lost { get { return lost || !process.Alive; } }
    public string Problem { get { return problem; } }
    public uint? Inside { get { var id = Interlocked.Read(ref session); return id < 0 ? (uint?)null : (uint)id; } }
    public void Close() { process.Kill(); pipe.Dispose(); }
}

class Kept
{
    readonly uint session; readonly string exe, arguments; Child process; DateTime next;
    public Kept(uint session, string exe, string arguments) { this.session = session; this.exe = exe; this.arguments = arguments; Start(); }

    void Start() { process = Session.Start(session, Files.Bin + exe, arguments); Files.Note(exe + " pid " + process.Pid + " in session " + session); next = DateTime.MinValue; }

    public void Check()
    {
        if (process.Alive) return;
        if (next == DateTime.MinValue) { Files.Note(exe + " pid " + process.Pid + " ended"); next = DateTime.UtcNow.AddSeconds(1); }
        else if (DateTime.UtcNow >= next) Start();
    }

    public void Kill() { process.Kill(); }
}

class Seat
{
    const string Frames = @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations", Prompts = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", Forever = "2592000";
    static readonly Setting[] Wanted = { new Setting { path = Frames, name = "DWMFRAMEINTERVAL", value = 15 }, new Setting { path = Prompts, name = "PromptOnSecureDesktop", value = 0 } };

    readonly Board board; readonly AutoResetEvent wake = new AutoResetEvent(false); readonly List<Kept> kept = new List<Kept>();
    volatile string asked; volatile bool stopping; uint owner, inside; Link link; bool open; DateTime returned, knocked; int knocks;

    public Seat(Board board) { this.board = board; }

    public void Command(string what, uint session)
    {
        if (what == "restart") { Files.Note("restart asked from session " + session); Process.Start(Files.Bin + "Seat.exe", "restart"); return; }
        if (what != "open" && what != "close" && !Regex.IsMatch(what, @"^(test( load \d{1,4})?|see)$")) return;
        Files.Note(what + " asked from session " + session); if (what == "open") owner = session; asked = what; wake.Set();
    }

    public void Stop() { stopping = true; wake.Set(); }

    public void Run()
    {
        Guard(() => { foreach (var name in new[] { "SeatInput", "seatview" }) foreach (var p in Process.GetProcessesByName(name)) p.Kill(); Restore(); });
        while (!stopping)
        {
            wake.WaitOne(500); var now = asked; asked = null;
            if (now == "see" && open) { link.Tell("see"); now = null; }
            if (now == "open" && !open) Guard(Open);
            else if (now == "close") Guard(() => Close(""));
            else if (now != null && now.StartsWith("test") && open) Guard(() => Test(now));
            else if (open) Guard(Check);
        }
        if (open) Guard(() => Close(""));
    }

    void Guard(Action work)
    {
        try { work(); }
        catch (Exception e)
        {
            var cancelled = e is OperationCanceledException; Files.Note(cancelled ? "cancelled" : "FAILED " + e); var text = cancelled ? "" : e.Message;
            try { Close(text); } catch (Exception worse) { Files.Note("FAILED to close: " + worse); text = worse.Message; }
            board.Show(text == "" ? Phase.Closed : Phase.Failed, text);
        }
    }

    void Until(Func<bool> ready, int seconds, string otherwise)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (!ready())
        {
            if (stopping || asked == "close") { asked = null; throw new OperationCanceledException(); }
            if (link.Problem != null) throw new Exception(link.Problem);
            if (link.Lost) throw new Exception(otherwise + ": the connection to the seat was lost");
            if (DateTime.UtcNow > end) throw new Exception(otherwise + " within " + seconds + " s");
            Thread.Sleep(100);
        }
    }

    void Step(string text) { Files.Note(text); board.Show(Phase.Opening, text); }

    void Open()
    {
        Step("Looking for the monitor"); if (Files.Changed() != null) Restore();
        var seat = Files.Config(); var who = (SecurityIdentifier)new NTAccount(Environment.MachineName, seat.user).Translate(typeof(SecurityIdentifier));
        foreach (var old in Directory.GetFiles(Files.Log, "*.log")) File.Delete(old);
        link = new Link(owner);

        var changed = new Changed { owner = owner, children = Session.ChildrenAllowed, boot = Boot(), settings = Wanted.Select(s => new Setting { path = s.path, name = s.name, value = Current(s) }).ToList() };
        Files.Remember(changed); foreach (var s in Wanted) Apply(s);
        Session.ChildrenAllowed = true;
        var screens = seat.Screens; var names = string.Join(" ", screens.Select(s => "\"" + s.monitor + "\"")); var shapes = string.Join(" ", screens.Select(s => s.Shape));
        const int NoneLeft = 5, NotFound = 10; var answer = Arrange("apart", owner, names);
        if (answer != 0) throw new Exception(answer == NoneLeft ? "That would leave you without a monitor" : answer >= NotFound ? "Monitor " + screens[answer - NotFound].monitor + " not found. Is it on?" : "Windows did not give up monitor " + string.Join(", ", screens.Select(s => s.monitor)));

        Step("Signing in as " + seat.user); Session.AllowUnlock(who); WakeRemoteDesktop(); link.Connect(seat, Files.Password());
        Until(() => link.Inside != null, 60, "Windows did not let " + seat.user + " in");
        inside = link.Inside.Value; Until(() => Session.User(inside) != null, 20, seat.user + " did not finish signing in");
        if (Session.User(inside) != who) throw new Exception("The wrong user is in the second seat");
        changed.session = inside; Files.Remember(changed);

        Step("Waiting for the desktop"); Until(() => Process.GetProcessesByName("explorer").Any(p => p.SessionId == inside), 120, "The desktop did not appear. If " + seat.user + " has never signed in on this PC, do it once the normal way and sign out");
        if (seat.devices.Any(HidDevice.Asleep))
        {
            Step("Wake up the second person's Bluetooth mouse and keyboard: move the mouse, press a key"); Until(() => !seat.devices.Any(HidDevice.Asleep), 60, "The Bluetooth mouse or keyboard did not wake up");
            Thread.Sleep(1000); // its parts appear one by one
        }
        Step("Taking the mouse and keyboard"); changed.parts = seat.devices.SelectMany(HidDevice.Parts).Distinct().ToList(); Files.Remember(changed); foreach (var p in changed.parts) HidDevice.Take(p);
        Step("Starting input and picture");
        link.Tell("parts " + string.Join(" ", changed.parts));
        for (int i = 0; i < screens.Length; i++)
        {
            var log = (i == 0 ? "" : "-" + (i + 1)) + ".log\" " + Forever + " " + i + " ";
            kept.Add(new Kept(inside, "seatview.exe", "send \"" + Path.Combine(Files.Log, "send") + log + shapes)); kept.Add(new Kept(owner, "seatview.exe", "show \"" + Path.Combine(Files.Log, "show") + log + names));
        }
        if (seat.OwnSound && seat.Sounds.Length > 0)
        {
            kept.Add(new Kept(owner, "seatview.exe", "speak \"" + Path.Combine(Files.Log, "speak.log") + "\" " + Forever + string.Concat(seat.Sounds.Select(s => " \"" + s + "\""))));
            kept.Add(new Kept(inside, "seatview.exe", "hear \"" + Path.Combine(Files.Log, "hear.log") + "\" " + Forever));
        }
        open = true; Files.Note("open in session " + inside + " on " + string.Join(", ", screens.Select(s => s.monitor))); board.Show(Phase.Open, "since " + DateTime.Now.ToString("HH:mm"));
    }

    void Test(string what)
    {
        var seen = Path.Combine(Files.Log, "eye.log"); File.Delete(seen); var load = what.Split(' ').Skip(2).FirstOrDefault(); Session.Start(inside, Files.Bin + "seateye.exe", "\"" + seen + "\"" + (load == null ? "" : " " + load + " load"));
        for (int i = 0; i < 100 && !File.Exists(seen); i++) Thread.Sleep(100); Thread.Sleep(1500); link.Tell(load == null ? "rehearse" : "stir " + load);
    }

    void Check()
    {
        if (!link.Lost) { foreach (var k in kept) k.Check(); Unlock(); return; }
        Files.Note("link lost"); var end = DateTime.UtcNow.AddSeconds(5); while (!Session.Disconnected(inside) && Session.User(inside) != null && DateTime.UtcNow < end) Thread.Sleep(100);
        if (!Session.Disconnected(inside)) Close("the session ended by itself"); else if (DateTime.UtcNow - returned < TimeSpan.FromMinutes(1)) Close("the connection keeps dropping"); else Return();
    }

    void Unlock()
    {
        const int Tries = 3; if (!Session.Locked(inside)) { if (knocks > 0) Files.Note("unlocked"); knocks = 0; return; }
        if (knocks == Tries || DateTime.UtcNow - knocked < TimeSpan.FromSeconds(6)) return;
        knocks++; knocked = DateTime.UtcNow; Files.Note("locked, try " + knocks); link.Tell("unlock");
    }

    void Return()
    {
        Step("Connection lost, going back"); var seat = Files.Config(); var end = DateTime.UtcNow.AddSeconds(60);
        foreach (var log in new[] { "link", "freerdp" }) File.Copy(Path.Combine(Files.Log, log + ".log"), Path.Combine(Files.Log, log + ".lost.log"), true);
        while (true)
        {
            link.Close();
            try
            {
                WakeRemoteDesktop();
                link = new Link(owner); link.Connect(seat, Files.Password()); Until(() => link.Inside != null, 20, "Windows did not let " + seat.user + " in"); break;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Files.Note("no way back yet: " + e.Message); if (DateTime.UtcNow > end) throw; Thread.Sleep(1000); }
        }
        if (link.Inside != inside) throw new Exception("The old session did not come back");
        link.Tell("parts " + string.Join(" ", Files.Changed().parts)); returned = DateTime.UtcNow; knocks = 0; Files.Note("back in session " + inside); board.Show(Phase.Open, "again since " + DateTime.Now.ToString("HH:mm"));
    }

    void Close(string why)
    {
        board.Show(Phase.Closing, ""); open = false;
        foreach (var k in kept) k.Kill(); kept.Clear();
        if (link != null) { link.Close(); link = null; }
        Restore(); Files.Note("closed" + (why == "" ? "" : ": " + why)); board.Show(Phase.Closed, why);
    }

    static int Arrange(string what, uint owner, string monitors)
    {
        var work = Session.Start(owner, Files.Bin + "seatview.exe", what + " \"" + Path.Combine(Files.Log, what + ".log") + "\" 0 " + monitors); for (int i = 0; i < 100 && work.Alive; i++) Thread.Sleep(100);
        return work.Code;
    }

    static void WakeRemoteDesktop()
    {
        var end = DateTime.UtcNow.AddSeconds(20);
        using (var rdp = new ServiceController("TermService"))
            while (rdp.Status != ServiceControllerStatus.Running)
            {
                if (DateTime.UtcNow > end) throw new Exception("Windows Remote Desktop Services do not start: " + rdp.Status);
                if (rdp.Status == ServiceControllerStatus.Stopped) rdp.Start();
                Thread.Sleep(50); rdp.Refresh();
            }
    }

    static void Restore()
    {
        var was = Files.Changed(); if (was == null) return;
        if (was.session != 0 && was.boot == Boot() && Session.User(was.session) != null)
        {
            Session.LogOff(was.session); for (int i = 0; i < 200 && Session.User(was.session) != null; i++) Thread.Sleep(100);
        }
        if (was.owner != 0 && was.boot == Boot() && Session.User(was.owner) != null) Arrange("back", was.owner, "");
        was.session = was.owner = 0; Exception stuck = null;
        try { foreach (var p in HidDevice.Give(was.parts)) Files.Note(p + " is unplugged, Windows forgot that it was taken"); } catch (Exception e) { Files.Note("did not return: " + e.Message); stuck = e; }
        foreach (var s in was.settings) Apply(s);
        if (!was.children) Session.ChildrenAllowed = false;
        if (stuck != null) { Files.Remember(was); throw new Exception("Windows did not take back: " + stuck.Message + ". Check the cable, quit the program and start Second seat again"); }
        Files.Forget(); Files.Note("restored: " + string.Join(", ", was.settings.Select(s => s.name + "=" + Current(s))));
    }

    static int? Current(Setting s) { using (var k = Registry.LocalMachine.OpenSubKey(s.path)) return (int?)k.GetValue(s.name); }
    static void Apply(Setting s) { using (var k = Registry.LocalMachine.OpenSubKey(s.path, true)) if (s.value == null) k.DeleteValue(s.name, false); else k.SetValue(s.name, s.value.Value, RegistryValueKind.DWord); }
    static int Boot() { using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters")) return (int)k.GetValue("BootId", 0); }
}

class SeatService : ServiceBase
{
    readonly SecurityIdentifier owner; Seat seat; Thread work;
    public SeatService(string owner) { this.owner = new SecurityIdentifier(owner); ServiceName = "Seat"; }

    protected override void OnStart(string[] a)
    {
        var board = new Board(); seat = new Seat(board); work = new Thread(seat.Run) { IsBackground = true }; work.Start(); new SeatDoor(owner, board, seat.Command);
    }

    protected override void OnStop() { seat.Stop(); for (int i = 0; i < 12 && !work.Join(5000); i++) RequestAdditionalTime(10000); }

    public static void Restart()
    {
        using (var s = new ServiceController("Seat")) { if (s.Status == ServiceControllerStatus.Running) s.Stop(); s.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(90)); s.Start(); }
    }
}
