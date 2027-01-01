using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class SoundDevices { }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceEnumerator { void EnumAudioEndpoints(int flow, int state, out IMMDeviceCollection all); void GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device); void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device); }

[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceCollection { void GetCount(out int count); void Item(int i, out IMMDevice device); }

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDevice { void Activate(ref Guid what, int context, IntPtr with, [MarshalAs(UnmanagedType.IUnknown)] out object made); void OpenPropertyStore(int mode, out IPropertyStore store); void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id); }

[ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPropertyStore { void GetCount(out int count); void GetAt(int i, out PropertyKey key); void GetValue(ref PropertyKey key, out Variant value); }

[ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioMeterInformation { void GetPeakValue(out float peak); }

[ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioClient
{
    void Initialize(int mode, uint flags, long length, long period, IntPtr format, IntPtr session); void GetBufferSize(out int frames); void GetStreamLatency(out long time); void GetCurrentPadding(out int frames); void IsFormatSupported(); void GetMixFormat(out IntPtr format);
    void GetDevicePeriod(); void Start(); void Stop(); void Reset(); void SetEventHandle(IntPtr beat); void GetService(ref Guid what, [MarshalAs(UnmanagedType.IUnknown)] out object made);
}

[ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioRenderClient { void GetBuffer(int frames, out IntPtr data); void ReleaseBuffer(int frames, int flags); }

[StructLayout(LayoutKind.Sequential)] struct PropertyKey { public Guid Set; public int Id; }
[StructLayout(LayoutKind.Sequential)] struct Variant { public ushort Kind, a, b, c; public IntPtr Value, More; }

class SoundDevice
{
    const int Out = 0, In = 1, Active = 1; public readonly string Name, Title, Kind, Id; readonly IAudioMeterInformation meter; readonly object door = new object(); IAudioClient listening; volatile bool wanted;

    static T Made<T>(IMMDevice d) { var id = typeof(T).GUID; const int Anywhere = 23; object o; d.Activate(ref id, Anywhere, IntPtr.Zero, out o); return (T)o; }

    SoundDevice(IMMDevice d)
    {
        IPropertyStore about; Variant name; var friendly = new PropertyKey { Set = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 14 };
        // Windows writes "Headphones (2- HP Dock)"
        d.GetId(out Id); d.OpenPropertyStore(0, out about); about.GetValue(ref friendly, out name); Name = Marshal.PtrToStringUni(name.Value) ?? Id; meter = Made<IAudioMeterInformation>(d);
        var m = Regex.Match(Name, @"^(.+?) \((?:\d+- ?)?(.+)\)$"); if (!m.Success) { Title = Name; Kind = ""; return; }
        // A monitor is called by the word before the brackets, in them is the video card
        const int ThroughMonitor = 9; var form = new PropertyKey { Set = new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), Id = 0 }; about.GetValue(ref form, out name); var monitor = (int)name.Value == ThroughMonitor; Title = m.Groups[monitor ? 1 : 2].Value; Kind = m.Groups[monitor ? 2 : 1].Value;
    }

    public static List<SoundDevice> All(bool record)
    {
        IMMDeviceCollection all; int n; ((IMMDeviceEnumerator)new SoundDevices()).EnumAudioEndpoints(record ? In : Out, Active, out all); all.GetCount(out n); var found = new List<SoundDevice>();
        for (int i = 0; i < n; i++) try { IMMDevice d; all.Item(i, out d); found.Add(new SoundDevice(d)); } catch (COMException) { }
        return found;
    }

    public static string Usual() { try { IMMDevice d; string id; ((IMMDeviceEnumerator)new SoundDevices()).GetDefaultAudioEndpoint(Out, 0, out d); d.GetId(out id); return id; } catch (COMException) { return null; } }

    public float Peak() { try { float peak; meter.GetPeakValue(out peak); return peak; } catch (COMException) { return 0; } }

    // These objects do not cross threads, each takes its own.
    IAudioClient Client() { IMMDevice d; ((IMMDeviceEnumerator)new SoundDevices()).GetDevice(Id, out d); return Made<IAudioClient>(d); }

    // The level of a microphone stays zero until somebody records from it.
    public void Listen(bool on)
    {
        wanted = on; const int Shared = 0, Fifth = 2000000;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (door) try
                {
                    if (wanted && listening == null) { IntPtr shape; var c = Client(); c.GetMixFormat(out shape); c.Initialize(Shared, 0, Fifth, 0, shape, IntPtr.Zero); c.Start(); listening = c; }
                    else if (!wanted && listening != null) { var c = listening; listening = null; c.Stop(); Marshal.ReleaseComObject(c); }
                }
                catch (Exception e) { if (!Sound(e)) throw; }
        });
    }

    // Windows refuses the microphone when its privacy settings say so.
    static bool Sound(Exception e) { return e is COMException || e is UnauthorizedAccessException; }

    static float[] Bells(int frames, int ways, int rate)
    {
        var tone = new float[frames * ways]; var notes = new[] { 1319.0, 1568.0, 2093.0 };
        for (int i = 0; i < frames; i++)
        {
            double sum = 0;
            for (int k = 0; k < notes.Length; k++) { var x = (double)i / rate - k * 0.11; if (x > 0) sum += Math.Min(1, x / 0.003) * (Math.Exp(-x * 6) * Math.Sin(2 * Math.PI * notes[k] * x) + 0.35 * Math.Exp(-x * 14) * Math.Sin(2 * Math.PI * notes[k] * 2.76 * x)); }
            for (int w = 0; w < ways; w++) tone[i * ways + w] = (float)(0.16 * sum * Math.Min(1, (frames - i) / (rate * 0.05)));
        }
        return tone;
    }

    public void Chime()
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                const int Shared = 0, Long = 14000000; IntPtr shape, data; int size; object made; var c = Client(); c.GetMixFormat(out shape); c.Initialize(Shared, 0, Long, 0, shape, IntPtr.Zero); c.GetBufferSize(out size);
                var id = typeof(IAudioRenderClient).GUID; c.GetService(ref id, out made); var voice = (IAudioRenderClient)made; int ways = Marshal.ReadInt16(shape, 2), rate = Marshal.ReadInt32(shape, 4), n = Math.Min(size, rate * 12 / 10);
                var tone = Bells(n, ways, rate); voice.GetBuffer(n, out data); Marshal.Copy(tone, 0, data, tone.Length); voice.ReleaseBuffer(n, 0); c.Start(); Thread.Sleep(1250); c.Stop();
            }
            catch (Exception e) { if (!Sound(e)) throw; }
        });
    }
}
