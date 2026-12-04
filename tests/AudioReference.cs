using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

// Independent shared-mode WASAPI implementation, only for the disposable audio VM.
public static class AudioReference
{
    // Same per-endpoint enable/disable state exposed by Windows Sound settings.
    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicy {
        void GetMixFormat(); void GetDeviceFormat(); void ResetDeviceFormat(); void SetDeviceFormat();
        void GetProcessingPeriod(); void SetProcessingPeriod(); void GetShareMode(); void SetShareMode();
        void GetPropertyValue(); void SetPropertyValue(); void SetDefaultEndpoint();
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)]string id,[MarshalAs(UnmanagedType.Bool)]bool visible);
    }
    public static void SetRecordingEndpointEnabled(bool enabled){
        string id=Environment.GetEnvironmentVariable("DUET_TEST_RECORDING_ID");
        if(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted" ||
            String.IsNullOrEmpty(id) || !id.StartsWith("{0.0.1.",StringComparison.Ordinal))throw new IOException("Expected isolated capture endpoint");
        var policy=(IPolicy)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")));
        try {
            int hr=policy.SetEndpointVisibility(id,enabled);
            Console.WriteLine("OS capture endpoint {0} enabled={1}, HRESULT=0x{2:X8}",id,enabled,hr);
            Marshal.ThrowExceptionForHR(hr);
            using(var all=new MMDeviceEnumerator()){
                var elapsed=Stopwatch.StartNew();
                while(elapsed.ElapsedMilliseconds<8000){
                    using(var port=all.GetDevice(id)){
                        if(port.State==(enabled?DeviceState.Active:DeviceState.Disabled)){
                            Console.WriteLine("OS capture endpoint reported state "+port.State);return;
                        }
                    }
                    Thread.Sleep(100);
                }
            }
            throw new IOException("Target recording endpoint did not change state.");
        } finally {Marshal.ReleaseComObject(policy);}
    }
    static MMDevice Find(bool recording,string prefix){
        using(var enumerator=new MMDeviceEnumerator()){
            var endpoints=enumerator.EnumerateAudioEndPoints(recording?DataFlow.Capture:DataFlow.Render,DeviceState.Active);
            foreach(var d in endpoints) {
                string n=d.FriendlyName;
                bool selected=prefix!=null ? n.StartsWith(prefix,StringComparison.OrdinalIgnoreCase) :
                    n.IndexOf("VB-Audio Virtual Cable",StringComparison.OrdinalIgnoreCase)>=0 &&
                    (recording?n.StartsWith("CABLE Output",StringComparison.OrdinalIgnoreCase):
                        n.IndexOf("16 Ch",StringComparison.OrdinalIgnoreCase)<0);
                Console.WriteLine("OS endpoint {0} {1} {2}",recording?"capture":"render",n,d.ID);
                if(selected)return d;d.Dispose();
            }
        }
        throw new IOException("No matching test endpoint: "+prefix);
    }
    public static bool Available(){
        try{using(Find(true,null))using(Find(false,null))return true;}catch(IOException){return false;}
    }
    public sealed class Source : IDisposable
    {
        readonly MMDevice endpoint;readonly WasapiOut player;
        public Source(int left,int right,string prefix){
            endpoint=Find(false,prefix);
            player=new WasapiOut(endpoint,AudioClientShareMode.Shared,false,35);
            var ring=new BufferedWaveProvider(new WaveFormat(48000,16,2)){BufferDuration=TimeSpan.FromSeconds(5)};
            var pcm=new byte[48000*3*4];
            for(int i=0;i<pcm.Length/4;i++)for(int ch=0;ch<2;ch++){
                short s=(short)(7000*Math.Sin(2*Math.PI*(ch==0?left:right)*i/48000.0));
                int p=4*i+2*ch;pcm[p]=(byte)s;pcm[p+1]=(byte)(s>>8);
            }
            ring.AddSamples(pcm,0,pcm.Length);player.Init(ring);player.Play();
        }
        public void Dispose(){player.Dispose();endpoint.Dispose();}
    }
    public sealed class Recording : IDisposable
    {
        readonly MMDevice endpoint;readonly WasapiCapture capture;
        int left,right,matched,packets;
        Exception error;
        public Recording(){
            endpoint=Find(true,null);
            capture=new WasapiCapture(endpoint,false,40);
            capture.DataAvailable+=delegate(object sender,WaveInEventArgs e){
                if(Volatile.Read(ref left)==0)return;
                try{
                    var f=capture.WaveFormat;int n=e.BytesRecorded/f.BlockAlign;
                    if(n<240)return;
                    Interlocked.Increment(ref packets);
                    if(Detect(e.Buffer,n,f,0,left)&&Detect(e.Buffer,n,f,Math.Min(1,f.Channels-1),right))Interlocked.Increment(ref matched);
                }catch(Exception ex){error=ex;}
            };
            capture.RecordingStopped+=delegate(object sender,StoppedEventArgs e){if(e.Exception!=null)error=e.Exception;};
            Console.WriteLine("Independent capture mix format: "+capture.WaveFormat);
            capture.StartRecording();
        }
        static bool Detect(byte[] buf,int n,WaveFormat format,int channel,int hz){
            var ext=format as WaveFormatExtensible;
            bool floating=format.Encoding==WaveFormatEncoding.IeeeFloat || ext!=null&&ext.SubFormat==new Guid("00000003-0000-0010-8000-00aa00389b71");
            double sin=0,cos=0,power=0,w=2*Math.PI*hz/format.SampleRate;
            int width=format.BitsPerSample/8;
            for(int i=0;i<n;i++){
                int j=i*format.BlockAlign+channel*width;
                double v=floating?BitConverter.ToSingle(buf,j):width==2?BitConverter.ToInt16(buf,j)/32768.0:
                    width==3?((buf[j]<<8)|(buf[j+1]<<16)|(buf[j+2]<<24))/2147483648.0:BitConverter.ToInt32(buf,j)/2147483648.0;
                sin+=v*Math.Sin(w*i);cos+=v*Math.Cos(w*i);power+=v*v;
            }
            return power>n*0.000002 && 2*(sin*sin+cos*cos)>power*n*.70;
        }
        public bool WaitTone(int l,int r,int timeout){right=r;Volatile.Write(ref left,l);
            var clock=Stopwatch.StartNew();
            while(clock.ElapsedMilliseconds<timeout){if(error!=null)throw error;if(Volatile.Read(ref matched)>=3)return true;Thread.Sleep(10);}
            Console.WriteLine("OS recording packets "+packets+" matched "+matched);return false;}
        public void Dispose(){capture.StopRecording();capture.Dispose();endpoint.Dispose();}
    }
}
