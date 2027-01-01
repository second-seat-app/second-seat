using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.DirectoryServices.AccountManagement;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Second seat setup")]

static class Account
{
    [DllImport("wtsapi32")] static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int what, out IntPtr answer, out int size);
    [DllImport("wtsapi32")] static extern void WTSFreeMemory(IntPtr memory);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool LogonUserW(string user, string domain, string password, int kind, int provider, out IntPtr token);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr handle);

    static string Ask(int what) { IntPtr answer; int size; if (!WTSQuerySessionInformationW(IntPtr.Zero, Process.GetCurrentProcess().SessionId, what, out answer, out size)) return ""; try { return Marshal.PtrToStringUni(answer); } finally { WTSFreeMemory(answer); } }

    // The administrator who answered the UAC prompt can be someone else.
    public static SecurityIdentifier AtTheScreen()
    {
        const int UserName = 5, Domain = 7; var name = Ask(UserName); if (name == "") throw new Exception("Run the setup from the desktop of the person who owns the first seat.");
        return (SecurityIdentifier)new NTAccount(Ask(Domain), name).Translate(typeof(SecurityIdentifier));
    }

    static List<KeyValuePair<string, string>> Local()
    {
        using (var found = new ManagementObjectSearcher("SELECT Name, SID FROM Win32_UserAccount WHERE LocalAccount=True AND Disabled=False").Get()) return found.Cast<ManagementObject>().Select(u => new KeyValuePair<string, string>((string)u["Name"], (string)u["SID"])).ToList();
    }

    public static string[] Others(SecurityIdentifier owner) { return Local().Where(u => u.Value != owner.Value).Select(u => u.Key).ToArray(); }

    public static void Ready(string name, string password, SecurityIdentifier owner)
    {
        var known = Local().FirstOrDefault(u => u.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (known.Value == owner.Value) throw new Exception("The second seat needs an account of its own, not the one you are using now.");
        if (known.Key == null) Create(name, password);
        IntPtr token; if (!LogonUserW(name, ".", password, 2, 0, out token)) throw new Exception("Windows did not accept this account: " + new Win32Exception().Message + "."); CloseHandle(token);
    }

    static void Create(string name, string password)
    {
        using (var here = new PrincipalContext(ContextType.Machine)) using (var who = new UserPrincipal(here) { SamAccountName = name, PasswordNeverExpires = true })
        {
            who.SetPassword(password); who.Save();
            using (var users = GroupPrincipal.FindByIdentity(here, IdentityType.Sid, "S-1-5-32-545")) { users.Members.Add(who); users.Save(); }
        }
    }
}

// Lies in the owner's Start menu only: the service does not listen to the second person.
static class Shortcut
{
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] class ShellLink { }
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellLinkW
    {
        void GetPath(); void GetIDList(); void SetIDList(); void GetDescription(); void SetDescription(); void GetWorkingDirectory(); void SetWorkingDirectory(); void GetArguments();
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(); void SetHotkey(); void GetShowCmd(); void SetShowCmd(); void GetIconLocation(); void SetIconLocation(); void SetRelativePath(); void Resolve();
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }

    static string Place(SecurityIdentifier owner)
    {
        using (var k = Registry.Users.OpenSubKey(owner.Value + @"\Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders")) { var menu = k == null ? null : k.GetValue("Programs") as string; return menu == null ? null : Path.Combine(menu, "Second seat.lnk"); }
    }

    public static void Put(SecurityIdentifier owner, string exe, string arguments)
    {
        var place = Place(owner); if (place == null) return;
        var link = (IShellLinkW)new ShellLink(); link.SetPath(exe); link.SetArguments(arguments); ((IPersistFile)link).Save(place, true);
    }

    public static void Remove(SecurityIdentifier owner) { var place = Place(owner); if (place != null) File.Delete(place); }
}

static class Setup
{
    const string Dumps = @"SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\svchost.exe", Programs = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\SecondSeat", Autostart = @"\Software\Microsoft\Windows\CurrentVersion\Run";
    static readonly string Bin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Seat"), Me = Assembly.GetExecutingAssembly().Location, Kept = Path.Combine(Bin, "Setup.exe");
    static readonly string Crash = Path.Combine(Files.Data, "crash"), Settings = Path.Combine(Files.Data, "seat.json");
    static readonly SecurityIdentifier LocalSystem = Sid("S-1-5-18"), Admins = Sid("S-1-5-32-544"), Users = Sid("S-1-5-32-545"), Network = Sid("S-1-5-20");
    static readonly JavaScriptSerializer json = new JavaScriptSerializer();
    public static readonly string Log = Path.Combine(Path.GetTempPath(), "second-seat-setup.log");

    static SecurityIdentifier Sid(string s) { return new SecurityIdentifier(s); }
    static ServiceController Service() { return ServiceController.GetServices().FirstOrDefault(s => s.ServiceName == "Seat"); }
    public static bool Changing { get { return Me.Equals(Kept, StringComparison.OrdinalIgnoreCase); } }
    public static bool Installed { get { return Service() != null; } }
    public static Dictionary<string, object> Read(string path) { return json.Deserialize<Dictionary<string, object>>(File.ReadAllText(path)); }
    public static Dictionary<string, object> Current { get { return File.Exists(Settings) ? Read(Settings) : new Dictionary<string, object> { { "tune", "gfx=1 ack=1" } }; } }
    public static bool KnowsPassword { get { return File.Exists(Path.Combine(Files.Data, "secret")); } }

    static void Run(string exe, string arguments)
    {
        using (var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, exe), arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }))
        { var said = p.StandardOutput.ReadToEnd(); p.WaitForExit(); if (p.ExitCode != 0) throw new Exception(exe + " " + arguments.Split(' ')[0] + ": " + said.Trim()); }
    }

    static void Allow(string folder, bool alone, params object[] who)
    {
        var rights = alone ? new DirectorySecurity() : Directory.GetAccessControl(folder); if (alone) rights.SetAccessRuleProtection(true, false);
        for (int i = 0; i < who.Length; i += 2) rights.AddAccessRule(new FileSystemAccessRule((SecurityIdentifier)who[i], (FileSystemRights)who[i + 1], InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        Directory.SetAccessControl(folder, rights);
    }

    static void Patiently(Action work) { for (int i = 0; ; i++) try { work(); return; } catch (Exception e) { if (i == 20 || !(e is IOException || e is UnauthorizedAccessException)) throw; Thread.Sleep(250); } }

    // The service has just stopped and its process may be exiting right now. Unpack waits until its files are free.
    static void End(Process p)
    {
        try { if (p.MainModule.FileName.StartsWith(Bin, StringComparison.OrdinalIgnoreCase)) { p.Kill(); p.WaitForExit(10000); } }
        catch (Exception e) { if (!(e is InvalidOperationException || e is Win32Exception)) throw; }
    }

    static void NotOpen() { if (Files.Changed() != null) throw new Exception("The second seat is open. Close it from the tray icon and try again."); }

    static void Quiet()
    {
        NotOpen();
        var service = Service(); if (service != null && service.Status != ServiceControllerStatus.Stopped) { service.Stop(); service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30)); }
        foreach (var p in Process.GetProcessesByName("Seat").Concat(Process.GetProcessesByName("seatview"))) End(p);
    }

    // The installed Setup.exe carries nothing inside and only changes the settings or removes the program.
    static void Unpack()
    {
        var inside = Assembly.GetExecutingAssembly().GetManifestResourceStream("dist"); if (inside == null) return;
        Directory.CreateDirectory(Bin); foreach (var old in Directory.GetFiles(Bin)) Patiently(() => File.Delete(old));
        using (var zip = new ZipArchive(inside)) foreach (var f in zip.Entries.Where(f => f.Name != "")) using (var from = f.Open()) using (var to = File.Create(Path.Combine(Bin, f.Name))) from.CopyTo(to);
    }

    static void Save(Dictionary<string, object> settings, string password, SecurityIdentifier owner)
    {
        if (password != "")
        {
            var secret = Path.Combine(Files.Data, "secret"); var only = new FileSecurity(); only.SetAccessRuleProtection(true, false);
            foreach (var who in new[] { LocalSystem, Admins }) only.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl, AccessControlType.Allow));
            File.Delete(secret); var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.LocalMachine);
            using (var f = new FileStream(secret, FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, only)) f.Write(bytes, 0, bytes.Length);
        }
        Write(settings);
        var rights = File.GetAccessControl(Settings); rights.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.Modify, AccessControlType.Allow)); File.SetAccessControl(Settings, rights);
    }

    static void Write(Dictionary<string, object> settings)
    {
        File.WriteAllText(Settings, "{\r\n" + string.Join(",\r\n", settings.Where(s => s.Key != "password").Select(s => "  " + json.Serialize(s.Key) + ": " + json.Serialize(s.Value))) + "\r\n}\r\n");
    }

    static readonly bool Admin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    static int AsAdmin(string arguments) { using (var p = Process.Start(new ProcessStartInfo(Me, arguments) { Verb = "runas" })) { p.WaitForExit(); return p.ExitCode; } }

    // The owner may write seat.json, so only another account or password takes an administrator.
    public static void Change(Dictionary<string, object> settings, string password)
    {
        if (Admin) { Install(settings, password); return; }
        NotOpen(); if (password == "") { Write(settings); return; }
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, json.Serialize(new Dictionary<string, object>(settings) { { "password", password } })); var code = AsAdmin("/quiet \"" + file + "\""); if (code == 0) return;
            var why = Regex.Match(File.ReadAllText(Log), @"^FAILED \S+: (.+?)\r?$", RegexOptions.Multiline); throw new Exception(why.Success ? why.Groups[1].Value : "Setup.exe: " + code);
        }
        finally { File.Delete(file); }
    }

    // settings == null: only the program is replaced
    public static void Install(Dictionary<string, object> settings, string password)
    {
        var owner = Account.AtTheScreen(); if (settings == null && !File.Exists(Settings)) throw new Exception("Nothing is installed yet, settings are needed.");
        if (settings != null && password != "") Account.Ready((string)settings["user"], password, owner);
        Quiet(); Unpack();
        Directory.CreateDirectory(Files.Log); Allow(Files.Data, true, LocalSystem, FileSystemRights.FullControl, Admins, FileSystemRights.FullControl, Users, FileSystemRights.ReadAndExecute); Allow(Files.Log, false, Users, FileSystemRights.Modify);
        Directory.CreateDirectory(Crash); Allow(Crash, false, Network, FileSystemRights.Modify); if (settings != null) Save(settings, password, owner);
        using (var k = Registry.LocalMachine.OpenSubKey(Dumps)) if (k == null) using (var fresh = Registry.LocalMachine.CreateSubKey(Dumps)) { fresh.SetValue("DumpFolder", Crash); fresh.SetValue("DumpType", 2); fresh.SetValue("DumpCount", 2); }

        var exe = Path.Combine(Bin, "Seat.exe");
        Run("sc.exe", (Installed ? "config" : "create") + " Seat binPath= \"\\\"" + exe + "\\\" service " + owner.Value + "\" start= auto DisplayName= \"Second seat\"");
        Run("sc.exe", "failure Seat reset= 86400 actions= restart/2000/restart/5000/restart/30000");
        using (var k = Registry.Users.CreateSubKey(owner.Value + Autostart)) k.SetValue("Seat", "\"" + exe + "\""); Shortcut.Put(owner, exe, "greet");
        using (var k = Registry.LocalMachine.CreateSubKey(Programs))
        {
            foreach (var v in new Dictionary<string, string> { { "DisplayName", "Second seat" }, { "DisplayVersion", Assembly.GetExecutingAssembly().GetName().Version.ToString(3) }, { "DisplayIcon", exe }, { "Publisher", "second-seat contributors" },
                { "URLInfoAbout", "https://github.com/cziberpv/second-seat" }, { "ModifyPath", "\"" + Kept + "\"" }, { "UninstallString", "\"" + Kept + "\" /remove" }, { "QuietUninstallString", "\"" + Kept + "\" /remove /quiet" } }) k.SetValue(v.Key, v.Value);
            k.SetValue("NoRepair", 1); k.SetValue("EstimatedSize", (int)(Directory.GetFiles(Bin).Sum(f => new FileInfo(f).Length) / 1024));
        }
        Service().Start(); Process.Start("explorer.exe", "\"" + exe + "\"");
    }

    public static void Remove()
    {
        var owner = Account.AtTheScreen(); Quiet(); if (Installed) Run("sc.exe", "delete Seat");
        bool ours; using (var k = Registry.LocalMachine.OpenSubKey(Dumps)) ours = k != null && (string)k.GetValue("DumpFolder") == Crash; if (ours) Registry.LocalMachine.DeleteSubKey(Dumps);
        using (var k = Registry.Users.OpenSubKey(owner.Value + Autostart, true)) if (k != null) k.DeleteValue("Seat", false); Shortcut.Remove(owner); Registry.LocalMachine.DeleteSubKey(Programs, false); StepOut();
        foreach (var folder in new[] { Bin, Files.Data }) if (Directory.Exists(folder)) Patiently(() => Directory.Delete(folder, true));
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool MoveFileExW(string from, string to, int how);

    // A running exe cannot be deleted, but it can be moved out of the folder being deleted.
    static void StepOut()
    {
        if (!Changing) return; const int AfterReboot = 4;
        var aside = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp", Path.GetRandomFileName()); File.Move(Me, aside); MoveFileExW(aside, null, AfterReboot);
    }

    [STAThread] static int Main(string[] args)
    {
        var quiet = args.Contains("/quiet"); var remove = args.Contains("/remove");
        if ((quiet || remove) && !Admin) try { return AsAdmin(string.Join(" ", args.Select(a => "\"" + a + "\""))); } catch (Win32Exception) { return 1; }
        File.WriteAllText(Log, "");
        try
        {
            Application.EnableVisualStyles();
            if (args.Contains("/list")) { File.WriteAllLines(Log, Hardware.Listed()); return 0; }
            if (!quiet && !remove) { new System.Windows.Application().Run(new SeatWindow()); return 0; }
            if (remove)
            {
                if (!quiet && MessageBox.Show(Lang.Of("Remove Second seat? The Windows account of the second person and their files stay."), "Second seat", MessageBoxButtons.OKCancel) != DialogResult.OK) return 0;
                Remove(); if (!quiet) MessageBox.Show(Lang.Of("Second seat is removed."), "Second seat");
            }
            else
            {
                var file = args.FirstOrDefault(a => !a.StartsWith("/")); var settings = file == null ? null : Read(file);
                Install(settings, settings == null ? "" : (string)settings["password"]); if (file != null) File.Delete(file);
            }
            File.AppendAllText(Log, remove ? "removed" : "installed"); return 0;
        }
        catch (Exception e) { File.AppendAllText(Log, "FAILED " + e); if (!quiet) MessageBox.Show(Lang.Of(e.Message), "Second seat", MessageBoxButtons.OK, MessageBoxIcon.Warning); return 1; }
    }
}
