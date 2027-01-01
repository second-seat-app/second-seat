using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

class SeatTray : ApplicationContext
{
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);

    readonly NotifyIcon icon = new NotifyIcon { Visible = true }; readonly Control ui = new Control();
    readonly ToolStripMenuItem state = new ToolStripMenuItem { Enabled = false }, act = new ToolStripMenuItem(), setup = new ToolStripMenuItem(Lang.Of("Settings"));
    readonly System.Windows.Forms.Timer blink = new System.Windows.Forms.Timer { Interval = 450 };
    Phase phase = Phase.Closed; bool lit = true, known; volatile StreamWriter service; readonly SeatPause pause;

    SeatTray(WaitHandle greet)
    {
        ui.CreateControl(); var handle = ui.Handle;
        icon.ContextMenuStrip = new ContextMenuStrip(); icon.ContextMenuStrip.Items.AddRange(new ToolStripItem[] { state, new ToolStripSeparator(), act, setup, new ToolStripSeparator(), new ToolStripMenuItem(Lang.Of("Quit the program"), null, (s, e) => Exit()) });
        icon.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(icon, null); };
        act.Click += (s, e) => Ask(phase == Phase.Closed || phase == Phase.Failed ? "open" : "close");
        setup.Click += (s, e) => { try { Process.Start(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Setup.exe")); } catch (Win32Exception) { } };
        blink.Tick += (s, e) => { lit = !lit; Draw(); };
        Show(Phase.Failed, "The service is not responding"); new Thread(Listen) { IsBackground = true }.Start(); pause = new SeatPause(() => known ? phase : (Phase?)null);
        ThreadPool.RegisterWaitForSingleObject(greet, (s, late) => ui.BeginInvoke((Action)(() => icon.ShowBalloonTip(10000, "Second seat", Lang.Of("The icon is next to the clock, look under ^ too."), ToolTipIcon.Info))), null, Timeout.Infinite, false);
    }

    // The service starts afresh and gives back whatever it still holds, so quitting and a new start also cure a stuck seat.
    void Exit()
    {
        if (known && phase != Phase.Closed && phase != Phase.Failed && MessageBox.Show(Lang.Of("The second seat is open. Quitting the program closes it and signs the second person out."), "Second seat", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        Ask("restart"); try { var to = service; if (to != null) ((PipeStream)to.BaseStream).WaitForPipeDrain(); } catch (IOException) { } catch (ObjectDisposedException) { }
        pause.Stop(); icon.Visible = false; ExitThread();
    }

    void Ask(string what) { try { var to = service; if (to != null) to.WriteLine(what); } catch (IOException) { } }

    void Listen()
    {
        while (true)
        {
            try
            {
                using (var pipe = new NamedPipeClientStream(".", SeatDoor.Name, PipeDirection.InOut, PipeOptions.Asynchronous))
                {
                    pipe.Connect(3000); service = Pipes.Writer(pipe); var from = Pipes.Reader(pipe); string line;
                    while ((line = from.ReadLine()) != null) { var at = line.IndexOf('|'); var now = (Phase)Enum.Parse(typeof(Phase), line.Substring(0, at)); var text = line.Substring(at + 1); ui.BeginInvoke((Action)(() => { Show(now, text); known = true; })); }
                }
            }
            catch (IOException) { } catch (TimeoutException) { } catch (UnauthorizedAccessException) { }
            service = null; ui.BeginInvoke((Action)(() => { known = false; Show(Phase.Failed, "The service is not responding"); })); Thread.Sleep(2000);
        }
    }

    void Show(Phase now, string text)
    {
        var fell = now == Phase.Failed && phase != Phase.Failed && known; phase = now; text = Lang.Of(text);
        var name = now == Phase.Open ? "Second seat open" : now == Phase.Opening ? "Second seat opening" : now == Phase.Closing ? "Second seat closing" : now == Phase.Failed ? "Second seat failed" : "Second seat closed";
        state.Text = Lang.Of(name) + (text == "" ? "" : now == Phase.Open ? " " + text : ": " + text); icon.Text = state.Text.Length < 64 ? state.Text : state.Text.Substring(0, 62) + "…";
        act.Text = Lang.Of(now == Phase.Open ? "Close the second seat" : now == Phase.Opening ? "Cancel" : now == Phase.Failed ? "Try again" : "Open the second seat"); act.Enabled = now != Phase.Closing; setup.Enabled = now == Phase.Closed || now == Phase.Failed;
        blink.Enabled = now == Phase.Opening || now == Phase.Closing; lit = true; Draw();
        if (fell) icon.ShowBalloonTip(15000, "Second seat", text, ToolTipIcon.Warning);
    }

    void Draw()
    {
        var quiet = Color.FromArgb(140, 140, 140); var busy = phase == Phase.Opening || phase == Phase.Closing;
        var own = phase == Phase.Open ? Color.FromArgb(46, 190, 90) : phase == Phase.Failed ? Color.FromArgb(225, 70, 60) : busy && lit ? Color.FromArgb(240, 170, 30) : quiet;
        using (var picture = new Bitmap(32, 32)) using (var g = Graphics.FromImage(picture))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias; Monitor(g, quiet, 1, false); Monitor(g, own, 17, phase != Phase.Closed);
            var fresh = picture.GetHicon(); var old = icon.Icon; icon.Icon = (Icon)Icon.FromHandle(fresh).Clone(); DestroyIcon(fresh); if (old != null) old.Dispose();
        }
    }

    static void Monitor(Graphics g, Color color, int x, bool filled)
    {
        using (var pen = new Pen(color, 3)) using (var brush = new SolidBrush(color))
        {
            if (filled) g.FillRectangle(brush, x, 6, 14, 14); else g.DrawRectangle(pen, x + 1.5f, 7.5f, 11, 11);
            g.FillRectangle(brush, x + 5, 20, 4, 4); g.FillRectangle(brush, x + 2, 24, 10, 3);
        }
    }

    public static void Run(bool asked)
    {
        bool first;
        using (var greet = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\SeatTrayGreet")) using (new Mutex(true, @"Local\SeatTray", out first))
        {
            if (asked) greet.Set(); if (!first) return;
            SetProcessDpiAwarenessContext((IntPtr)(-4)); Application.EnableVisualStyles(); Application.Run(new SeatTray(greet));
        }
    }
}

static class Program
{
    [STAThread]
    static void Main(string[] a)
    {
        if (a.Length > 0 && a[0] == "service") System.ServiceProcess.ServiceBase.Run(new SeatService(a[1]));
        else if (a.Length > 0 && a[0] == "link") SeatLink.Run(a[1], a[2]);
        else if (a.Length > 0 && a[0] == "restart") SeatService.Restart();
        else SeatTray.Run(a.Length > 0 && a[0] == "greet");
    }
}
