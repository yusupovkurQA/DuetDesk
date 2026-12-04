using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

// Only run on a disposable Actions Windows VM. NAudio uses the ordinary OS
// playback path; the host capture comes from the unmodified installed release.
internal static class LoopbackEndpointChecks
{
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevices
    {
        void EnumAudioEndpoints(int flow, uint mask, out IntPtr list);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IDevice endpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevice
    {
        void Activate(ref Guid iid, uint context, IntPtr param, out IntPtr result);
        void OpenPropertyStore(uint flags, out IntPtr store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)]out string id);
    }

    // Test harness only. Save and restore Windows' default render endpoints.
    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicy
    {
        void GetMixFormat(); void GetDeviceFormat(); void ResetDeviceFormat(); void SetDeviceFormat();
        void GetProcessingPeriod(); void SetProcessingPeriod(); void GetShareMode(); void SetShareMode();
        void GetPropertyValue(); void SetPropertyValue();
        void SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)]string id, int role);
    }

    static string Default(IDevices all, int role)
    {
        IDevice device;
        if(all.GetDefaultAudioEndpoint(0,role,out device)<0 || device==null) return null;
        try { string id; device.GetId(out id); return id; }
        finally {Marshal.ReleaseComObject(device);}
    }

    static MemoryStream MakeStereoWave()
    {
        const int rate=44100, frames=rate*9;
        var stream=new MemoryStream();
        var w=new BinaryWriter(stream);
        w.Write(0x46464952); w.Write(36+frames*4); w.Write(0x45564157);
        w.Write(0x20746D66); w.Write(16); w.Write((short)1); w.Write((short)2);
        w.Write(rate); w.Write(rate*4); w.Write((short)4); w.Write((short)16);
        w.Write(0x61746164); w.Write(frames*4);
        for(int i=0;i<frames;i++) {
            double t=2*Math.PI*i/rate;
            w.Write((short)(1400*Math.Sin(t*900))); w.Write((short)(1400*Math.Sin(t*1700)));
        }
        w.Flush(); stream.Position=0; return stream;
    }

    static double ToneFraction(byte[] pcm,int channel,int hz)
    {
        int frames=pcm.Length/4;
        double energy=0, cosine=0, sine=0;
        for(int i=0;i<frames;i++) {
            double sample=BitConverter.ToInt16(pcm,i*4+channel*2);
            energy+=sample*sample;
            double phase=2*Math.PI*hz*i/48000;
            cosine+=Math.Cos(phase)*sample; sine+=Math.Sin(phase)*sample;
        }
        return energy<frames*9 ? 0 : 2*(cosine*cosine+sine*sine)/(energy*frames);
    }

    static void CheckCaptured(Assembly release)
    {
        var type=release.GetType("DuetDesk.AudioDevice",true);
        var open=type.GetMethod("Open",BindingFlags.Static|BindingFlags.NonPublic);
        var read=type.GetMethod("Read");
        using(var tone=MakeStereoWave())
        using(var wave=new WaveFileReader(tone))
        using(var endpoints=new MMDeviceEnumerator())
        using(var output=endpoints.GetDefaultAudioEndpoint(DataFlow.Render,NAudio.CoreAudioApi.Role.Multimedia))
        using(var player=new WasapiOut(output,AudioClientShareMode.Shared,false,40))
        using(var host=(IDisposable)open.Invoke(null,new object[]{true,false})) {
            player.Init(wave); player.Play();
            try {
                var elapsed=Stopwatch.StartNew();
                int streak=0,observed=0,maxStreak=0;
                while(elapsed.ElapsedMilliseconds<8000) {
                    var pcm=(byte[])read.Invoke(host,null);
                    if(pcm.Length==0)continue;
                    if(pcm.Length!=480*4)throw new IOException("Wrong output geometry "+pcm.Length);
                    observed++;
                    if(ToneFraction(pcm,0,900)>.75 && ToneFraction(pcm,1,1700)>.75 &&
                       ToneFraction(pcm,0,1700)<.1 && ToneFraction(pcm,1,900)<.1) streak++;
                    else streak=0;
                    maxStreak=Math.Max(streak,maxStreak);
                    if(streak>=10) {
                        Console.WriteLine("OS DESKTOP LOOPBACK PASS source=44100Hz stereo independent=NAudio capture=48000Hz signed16 stereo L=900Hz R=1700Hz consecutive_blocks={0} samples_per_channel={1}",streak,streak*480);
                        return;
                    }
                }
                throw new IOException("Captured "+observed+" blocks, longest correct stereo sequence was "+maxStreak);
            } finally {player.Stop();}
        }
    }

    [MTAThread] static int Main(string[] args)
    {
        if(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted" ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS")!="true" ||
            Environment.GetEnvironmentVariable("RUNNER_OS")!="Windows" || args.Length!=4) return 2;
        try {
            Assembly release=Assembly.LoadFrom(Path.GetFullPath(args[0]));
            string renderId=args[1];
            var all=(IDevices)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")));
            var policy=(IPolicy)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")));
            string[] old={Default(all,0),Default(all,1),Default(all,2)};
            try {
                // Both the reference player and DuetDesk use the default multimedia endpoint.
                for(int role=0;role<2;role++)policy.SetDefaultEndpoint(renderId,role);
                var ids=StringComparer.OrdinalIgnoreCase;
                for(int i=0;i<60 && (!ids.Equals(Default(all,0),renderId) || !ids.Equals(Default(all,1),renderId));i++)Thread.Sleep(100);
                if(!ids.Equals(Default(all,0),renderId) || !ids.Equals(Default(all,1),renderId))
                    throw new IOException("Windows did not select test output "+renderId+"; console="+Default(all,0)+" multimedia="+Default(all,1));
                CheckCaptured(release);
                var test=new ProcessStartInfo {
                    FileName="pwsh.exe", UseShellExecute=false, CreateNoWindow=true,
                    Arguments="-NoLogo -NoProfile -File \""+Path.GetFullPath(args[2])+"\" -CurrentExe \""+
                        Path.GetFullPath(args[0])+"\" -Loopback \""+args[3]+"\""
                };
                using(var session=Process.Start(test)) {
                    if(!session.WaitForExit(150000)) { session.Kill(); throw new TimeoutException("Loopback TLS fixture timeout."); }
                    if(session.ExitCode!=0) throw new IOException("Loopback TLS fixture failed.");
                }
            } finally {
                for(int role=0;role<3;role++)if(old[role]!=null)policy.SetDefaultEndpoint(old[role],role);
                Marshal.ReleaseComObject(policy); Marshal.ReleaseComObject(all);
            }
            return 0;
        } catch(Exception e) {Console.Error.WriteLine(e);return 1;}
    }
}
