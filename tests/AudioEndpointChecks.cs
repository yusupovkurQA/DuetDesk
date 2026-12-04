using System;

using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;


using System.Threading;

// Independent Windows multimedia client. Sends and records generated tones only on
// a disposable hosted VM. Nothing is written to an audio file.
internal static class AudioEndpointChecks
{
    const int Rate=48000;
    const BindingFlags Methods=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static;
    static void Check(bool yes,string message){if(!yes)throw new IOException(message);}
    internal static byte[] Tone(int frames,int channels,int left,int right)
    {
        var pcm=new byte[frames*channels*2];
        for(int i=0;i<frames;i++)for(int ch=0;ch<channels;ch++){
            int sample=(short)Math.Round(6000*Math.Sin(2*Math.PI*(ch==0?left:right)*i/Rate));
            int pos=(i*channels+ch)*2;pcm[pos]=(byte)sample;pcm[pos+1]=(byte)(sample>>8);
        }
        return pcm;
    }
    internal static bool Matches(byte[] pcm,int channels,int channel,int frequency)
    {
        int n=pcm.Length/(channels*2);
        if(n<240)return false;
        double cos=0,sin=0,energy=0,omega=2*Math.PI*frequency/Rate;
        for(int i=0;i<n;i++){
            int p=(i*channels+channel)*2;double v=(short)(pcm[p]+(pcm[p+1]<<8));
            energy+=v*v;cos+=v*Math.Cos(i*omega);sin+=v*Math.Sin(i*omega);
        }
        return energy>n*50*50 && 2*(cos*cos+sin*sin)>0.70*energy*n;
    }
    static Assembly Reference {get {
        return Assembly.LoadFrom(Path.Combine(Environment.GetEnvironmentVariable("RUNNER_TEMP"),"DuetAudioReference","AudioReference.dll"));
    }}
    internal sealed class Recording : IDisposable
    {
        readonly IDisposable reader=(IDisposable)Activator.CreateInstance(Reference.GetType("AudioReference+Recording",true));
        public bool WaitTone(int left,int right,int timeout){return (bool)Call(reader.GetType(),reader,"WaitTone",left,right,timeout);}
        public void Dispose(){reader.Dispose();}
    }
    internal sealed class Source : IDisposable
    {
        readonly IDisposable source;
        public Source(int left,int right,string prefix=null){source=(IDisposable)Activator.CreateInstance(Reference.GetType("AudioReference+Source",true),new object[]{left,right,prefix});}
        public void Dispose(){source.Dispose();}
    }
    static object Call(Type t,object instance,string op,params object[] args){return t.GetMethod(op,Methods).Invoke(instance,args);}
    internal static void SetRecordingEndpointEnabled(bool enabled){
        Call(Reference.GetType("AudioReference",true),null,"SetRecordingEndpointEnabled",enabled);
    }
    internal static void WaitAvailable(){
        var api=Reference.GetType("AudioReference",true);
        var deadline=Stopwatch.StartNew();
        while(deadline.ElapsedMilliseconds<12000){
            if((bool)Call(api,null,"Available"))return;
            Thread.Sleep(250);
        }
        throw new IOException("Test endpoints not activated");
    }
    static void NativeWrite(Type t,bool mic,int left,int right){
        using(var record=new Recording()){
            Exception failure=null;
            var worker=new Thread(delegate(){
                try{using(var device=(IDisposable)Call(t,null,"Open",false,mic)){
                    var bytes=Tone(480,mic?1:2,left,right);
                    var clock=Stopwatch.StartNew();
                    for(int i=0;i<240;i++){Call(t,device,"Write",bytes);int delay=(i+1)*10-(int)clock.ElapsedMilliseconds;if(delay>0)Thread.Sleep(delay);}
                }}catch(Exception ex){failure=ex;}
            });
            worker.Start();bool matches=record.WaitTone(left,right,5000);worker.Join();
            if(failure!=null)throw failure;
            Check(matches,"Windows recorder did not receive expected tone for "+(mic?"virtual microphone":"headphones"));
        }
    }
    public static int Main(string[] args){
        try {
            Check(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")=="github-hosted" && Environment.GetEnvironmentVariable("RUNNER_OS")=="Windows"
                && Environment.GetEnvironmentVariable("GITHUB_ACTIONS")=="true","Real audio test restricted to disposable VM");
            if(args[0]=="no-cable"){
                var target=Assembly.LoadFrom(Path.GetFullPath(args[1])).GetType("DuetDesk.AudioDevice",true);
                Check(!(bool)target.GetProperty("CableAvailable",Methods).GetValue(null,null),"Fresh VM already has a virtual mic");
                try{using((IDisposable)Call(target,null,"Open",false,true)){}}
                catch(TargetInvocationException ex){if(ex.InnerException is IOException && ex.InnerException.Message.Contains("CABLE")){
                    Console.WriteLine("OS NO-CABLE PASS: missing mic destination reported; no fallback to another render device.");return 0;}throw;}
                throw new IOException("Missing cable silently rerouted mic audio");
            }
            WaitAvailable();
            try{
                using(var record=new Recording())using(var generator=new Source(700,1100))
                    Check(record.WaitTone(700,1100,5000),"Independent reference loop failed");
            }catch{
                // Distinguish permissions on recording from a machine without a working audio engine.
                try{using(new Source(700,1100)){Thread.Sleep(150);}
                    Console.WriteLine("Independent render probe opened a WASAPI stream.");
                }catch(Exception ex){Console.Error.WriteLine("Independent render probe: "+ex.GetBaseException());}
                if(args.Length>1){
                    var device=Assembly.LoadFrom(Path.GetFullPath(args[1])).GetType("DuetDesk.AudioDevice",true);
                    foreach(bool capture in new[]{false,true})foreach(bool mic in new[]{false,true}){
                        try{using((IDisposable)Call(device,null,"Open",capture,mic)){}
                            Console.WriteLine("Native probe capture={0} mic={1} opened.",capture,mic);}
                        catch(Exception ex){Console.Error.WriteLine("Native probe capture={0} mic={1}: {2}",capture,mic,ex.GetBaseException().Message);}
                    }
                }
                throw;
            }
            Console.WriteLine("OS CABLE PASS: independently generated 700/1100 Hz reached Windows recorder on separate L/R channels.");
            if(args.Length<2)return 0;
            var t=Assembly.LoadFrom(Path.GetFullPath(args[1])).GetType("DuetDesk.AudioDevice",true);
            NativeWrite(t,true,900,900);
            Console.WriteLine("OS MICROPHONE INJECTION PASS: DuetDesk mono 900 Hz reached separate Windows recording API.");
            return 0;
        }catch(Exception e){
            for(Exception item=e;item!=null;item=item.InnerException)
                Console.Error.WriteLine("{0} HRESULT=0x{1:X8}",item.GetType().Name,item.HResult);
            Console.Error.WriteLine(e);return 1;
        }
    }
}
