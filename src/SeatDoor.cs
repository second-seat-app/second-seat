using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;

enum Phase { Closed, Opening, Open, Closing, Failed }

class Board
{
    string line = Phase.Closed + "|"; long version = 1;

    public void Show(Phase phase, string text) { lock (this) { line = phase + "|" + text.Replace('\r', ' ').Replace('\n', ' '); version++; Monitor.PulseAll(this); } }

    public string Next(ref long seen, int wait)
    {
        lock (this) { if (seen == version) Monitor.Wait(this, wait); if (seen == version) return null; seen = version; return line; }
    }
}

static class Pipes
{
    [DllImport("kernel32", SetLastError = true)] static extern bool GetNamedPipeClientSessionId(IntPtr pipe, out uint session);
    [DllImport("kernel32", SetLastError = true)] static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint process);

    public static NamedPipeServerStream Create(string name, SecurityIdentifier owner)
    {
        var who = new PipeSecurity();
        who.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        who.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        who.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return new NamedPipeServerStream(name, PipeDirection.InOut, 32, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, who);
    }

    public static uint SessionOf(NamedPipeServerStream pipe) { uint id; return GetNamedPipeClientSessionId(pipe.SafePipeHandle.DangerousGetHandle(), out id) ? id : 0; }
    public static uint ProcessOf(NamedPipeServerStream pipe) { uint id; return GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out id) ? id : 0; }
    public static StreamReader Reader(Stream pipe) { return new StreamReader(pipe, new UTF8Encoding(false)); }
    public static StreamWriter Writer(Stream pipe) { return new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true }; }
}

class SeatDoor
{
    public const string Name = "seat";
    readonly SecurityIdentifier owner; readonly Board board; readonly Action<string, uint> command;

    public SeatDoor(SecurityIdentifier owner, Board board, Action<string, uint> command)
    {
        this.owner = owner; this.board = board; this.command = command; new Thread(Listen) { IsBackground = true }.Start();
    }

    void Listen()
    {
        while (true)
        {
            NamedPipeServerStream pipe = null;
            try { pipe = Pipes.Create(Name, owner); pipe.WaitForConnection(); var guest = pipe; new Thread(() => Serve(guest)) { IsBackground = true }.Start(); }
            catch (IOException) { if (pipe != null) pipe.Dispose(); Thread.Sleep(200); }
        }
    }

    void Serve(NamedPipeServerStream pipe)
    {
        var session = Pipes.SessionOf(pipe); var gone = false; long seen = 0;
        new Thread(() =>
        {
            try { string line; var from = Pipes.Reader(pipe); while ((line = from.ReadLine()) != null) command(line, session); }
            catch (IOException) { } catch (ObjectDisposedException) { }
            Volatile.Write(ref gone, true);
        }) { IsBackground = true }.Start();
        try { using (pipe) { var to = Pipes.Writer(pipe); while (!Volatile.Read(ref gone)) { var line = board.Next(ref seen, 1000); if (line != null) to.WriteLine(line); } } }
        catch (IOException) { } catch (ObjectDisposedException) { }
    }
}
