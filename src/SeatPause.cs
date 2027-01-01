using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

// While a game runs in the seat the file `hold` exists, so that background GPU jobs know the card is taken.
class SeatPause
{
    const string Why = "Seat: a game is running in the second seat"; static readonly TimeSpan Patience = TimeSpan.FromMinutes(3);
    readonly Func<Phase?> phase; readonly Timer timer; DateTime played;

    public SeatPause(Func<Phase?> phase) { this.phase = phase; timer = new Timer(_ => { try { Look(); } catch (IOException) { } catch (UnauthorizedAccessException) { } finally { try { timer.Change(5000, Timeout.Infinite); } catch (ObjectDisposedException) { } } }); timer.Change(1000, Timeout.Infinite); }

    void Look()
    {
        var now = phase(); if (now == null || now == Phase.Opening) return;
        var seat = Files.Config(); if (string.IsNullOrEmpty(seat.hold) || seat.games == null || !Directory.Exists(Path.GetDirectoryName(seat.hold))) return;
        if (now == Phase.Open && Playing(seat.games)) { played = DateTime.UtcNow; if (!File.Exists(seat.hold)) using (var f = new StreamWriter(File.Open(seat.hold, FileMode.CreateNew))) f.Write(Why); }
        else if ((now != Phase.Open || DateTime.UtcNow - played > Patience) && File.Exists(seat.hold) && File.ReadAllText(seat.hold) == Why) File.Delete(seat.hold);
    }

    public void Stop()
    {
        timer.Dispose(); var hold = Files.Config().hold;
        try { if (!string.IsNullOrEmpty(hold) && File.Exists(hold) && File.ReadAllText(hold) == Why) File.Delete(hold); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    static bool Playing(string[] games)
    {
        int mine; using (var me = Process.GetCurrentProcess()) mine = me.SessionId; const int Services = 0;
        return games.SelectMany(g => Process.GetProcessesByName(Path.GetFileNameWithoutExtension(g))).Aggregate(false, (found, p) => { using (p) return found | (p.SessionId != mine && p.SessionId != Services); });
    }
}
