using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Windows.Forms;

// Loads the shipped EXE and replaces only its local audio hardware. The handshake,
// approval, two TLS sockets, packet queues, UI, pause, failure recovery are production.
internal static class AudioSessionChecks
{
    const BindingFlags Methods=BindingFlags.Instance|BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic;
    static object Call(Type t,object instance,string op,params object[] args)
    {return t.GetMethods(Methods).Single(m=>m.Name==op && m.GetParameters().Length==args.Length).Invoke(instance,args);}
    static void Check(bool yes,string message){if(!yes)throw new IOException(message);}
    static void Pump(int msec){var clock=Stopwatch.StartNew();while(clock.ElapsedMilliseconds<msec){Application.DoEvents();Thread.Sleep(6);}}
    static void Wait(Func<bool> ready,string message){var clock=Stopwatch.StartNew();while(clock.ElapsedMilliseconds<9000){Pump(10);if(ready())return;}throw new IOException(message);}

    sealed class Counter
    {
        internal int Active, Opens, Blocks, Mismatch, DetectedTone, ListenHz, RightHz, LastSequence;
        internal volatile bool Fail, Removed;
        internal byte[] Samples;
    }
    sealed class Probe : RealProxy
    {
        readonly Counter state;readonly bool capture;
        internal Probe(Type contract,Counter s,bool record):base(contract){state=s;capture=record;}
        public override IMessage Invoke(IMessage message){
            var m=(IMethodCallMessage)message;
            object result=null;
            if(m.MethodName=="Dispose")Interlocked.Decrement(ref state.Active);
            else if(state.Removed)throw new IOException("QA audio device disconnected in use");
            else if(m.MethodName=="Read" && capture){
                Thread.Sleep(10);
                var bytes=(byte[])state.Samples.Clone();
                int sequence=Interlocked.Increment(ref state.Blocks);
                bytes[0]=(byte)sequence;bytes[1]=(byte)(sequence>>8);result=bytes;
            }
            else if(m.MethodName=="Write" && !capture){
                var bytes=(byte[])m.GetArg(0);
                int channels=state.RightHz==0?1:2;
                if(state.ListenHz!=0 && AudioEndpointChecks.Matches(bytes,channels,0,state.ListenHz) &&
                    (channels==1 || AudioEndpointChecks.Matches(bytes,2,1,state.RightHz)))Interlocked.Increment(ref state.DetectedTone);
                if(state.ListenHz==0){
                    int sequence=bytes[0]|(bytes[1]<<8);
                    if(bytes.Length!=state.Samples.Length || sequence<=state.LastSequence ||
                        !state.Samples.Skip(2).SequenceEqual(bytes.Skip(2)))Interlocked.Increment(ref state.Mismatch);
                    state.LastSequence=sequence;
                }
                Interlocked.Increment(ref state.Blocks);
            }else throw new Exception("Unexpected QA device method "+m.MethodName);
            return new ReturnMessage(result,null,0,m.LogicalCallContext,m);
        }
    }
    sealed class Hardware
    {
        internal readonly Counter Source,Sink;
        readonly Type contract;readonly bool viewer;
        internal bool RealSource,RealSink;
        public Hardware(Type endpoint,bool isViewer){
            contract=endpoint;viewer=isViewer;
            var desktop=AudioEndpointChecks.Tone(480,2,700,1100);var mic=AudioEndpointChecks.Tone(480,1,900,900);
            Source=new Counter{Samples=isViewer?mic:desktop};Sink=new Counter{Samples=isViewer?desktop:mic};
        }
        public object Open(bool capture,bool microphone){
            if(microphone!=(viewer==capture))throw new Exception("Audio opened on wrong side/direction");
            if(capture?RealSource:RealSink){
                var device=contract.Assembly.GetType("DuetDesk.AudioDevice",true);
                return Call(device,null,"Open",capture,microphone);
            }
            var state=capture?Source:Sink;Interlocked.Increment(ref state.Opens);
            if(state.Fail)throw new IOException("QA unavailable audio endpoint");
            Interlocked.Increment(ref state.Active);
            return new Probe(contract,state,capture).GetTransparentProxy();
        }
        internal void Attach(object node){
            var prop=node.GetType().GetProperty("AudioFactory",Methods);
            var c=Expression.Parameter(typeof(bool),"capture");var m=Expression.Parameter(typeof(bool),"microphone");
            var invoke=Expression.Call(Expression.Constant(this),GetType().GetMethod("Open"),c,m);
            prop.SetValue(node,Expression.Lambda(prop.PropertyType,Expression.Convert(invoke,contract),c,m).Compile(),null);
        }
    }
    static int AvailablePort(){var p=new TcpListener(IPAddress.Loopback,0);p.Start();int port=((IPEndPoint)p.LocalEndpoint).Port;p.Stop();return port;}
    static bool WindowVisible(){return Application.OpenForms.Cast<Form>().Any(f=>f.GetType().Name=="MonitorWindow" && f.Visible);}
    static void SetCableState(bool enabled){
        string id=Environment.GetEnvironmentVariable("DUET_TEST_CABLE_INSTANCE");
        Check(!String.IsNullOrEmpty(id) && id.StartsWith(@"ROOT\MEDIA\",StringComparison.OrdinalIgnoreCase),
            "An isolated PnP cable instance is required");
        string command=(enabled?"/enable-device ":"/disable-device ")+"\""+id+"\""+(enabled?"":" /force");
        var start=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"pnputil.exe"),command){
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true
        };
        using(var p=Process.Start(start)){
            p.OutputDataReceived+=delegate(object sender,DataReceivedEventArgs line){if(line.Data!=null)Console.WriteLine("PnP: "+line.Data);};
            p.ErrorDataReceived+=delegate(object sender,DataReceivedEventArgs line){if(line.Data!=null)Console.Error.WriteLine("PnP: "+line.Data);};
            p.BeginOutputReadLine();p.BeginErrorReadLine();
            if(!p.WaitForExit(30000)){p.Kill();throw new TimeoutException("Cable state did not change");}
            p.WaitForExit();
            Console.WriteLine("PnP {0} returned 0x{1:X8}",command,p.ExitCode);
            Check(p.ExitCode==0 || p.ExitCode==3010,"Windows did not change cable PnP state");
        }
    }
    static void CableRoute(Assembly app,int route,string speakerPrefix=null){
        var wire=app.GetType("DuetDesk.Wire",true);var viewer=app.GetType("DuetDesk.ViewerSession",true);var host=app.GetType("DuetDesk.HostEngine",true);
        var endpoint=app.GetType("DuetDesk.IAudioEndpoint",true);
        var pc=new Hardware(endpoint,true);var laptop=new Hardware(endpoint,false);
        pc.RealSink=route==0;laptop.RealSink=route==1;pc.RealSource=route==2 || route==4;
        laptop.RealSource=route==3;
        if(route==3){pc.Sink.ListenHz=900;pc.Sink.RightHz=1700;}
        laptop.Sink.ListenHz=pc.RealSource?900:0;
        int port=AvailablePort();
        using(var crt=(X509Certificate2)Call(wire,null,"NewAudioHostCertificate"))
        using(var h=(IDisposable)Activator.CreateInstance(host,Methods,null,new object[]{new Action<string>(Console.WriteLine)},null))
        using(var v=(IDisposable)Activator.CreateInstance(viewer,Methods,null,new object[]{new Action<string>(Console.WriteLine),
                new Func<Rectangle[]>(()=>new[]{new Rectangle(0,0,320,180)})},null)){
            laptop.Attach(h);pc.Attach(v);
            Call(host,h,"Start",IPAddress.Loopback,port,crt,"845731",new Func<string,bool>(ip=>ip=="127.0.0.1"));
            bool desktop=route==0||route==3||route==4;
            Call(viewer,v,"SetAudioOptions",desktop,!desktop||route==4);
            Call(viewer,v,"Start","127.0.0.1",port,"845731",Call(wire,null,"Fingerprint",crt),1);
            Wait(WindowVisible,"No remote monitor on hosted cable route");
            if(route==4){
                using(var source=new AudioEndpointChecks.Source(900,900))
                    Wait(()=>laptop.Sink.DetectedTone>=12 && pc.Sink.Blocks>=12,"No duplex baseline before cable removal");
                try {
                    SetCableState(false);
                    int stereo=pc.Sink.Blocks;
                    Wait(()=>laptop.Sink.Active==0 && pc.Sink.Blocks>=stereo+12 && WindowVisible(),
                        "A removed Windows microphone affected the other stream or was not released");
                } finally {SetCableState(true);}
                AudioEndpointChecks.WaitAvailable();
                int previous=laptop.Sink.DetectedTone;
                Call(viewer,v,"SetAudioOptions",true,false);Call(viewer,v,"SetAudioOptions",true,true);
                using(var source=new AudioEndpointChecks.Source(900,900))
                    Wait(()=>laptop.Sink.DetectedTone>=previous+12,"Restored Windows microphone failed in the same session");
            }else if(route==3){
                try{Wait(()=>pc.Sink.DetectedTone>=12,"Laptop desktop loopback did not reach PC via TLS with expected L/R spectra");}
                finally{Console.WriteLine("External source {0}, received blocks {1}, verified stereo blocks {2}",
                    speakerPrefix,pc.Sink.Blocks,pc.Sink.DetectedTone);}
            }else if(route==2){
                using(var source=new AudioEndpointChecks.Source(900,900))
                    Wait(()=>laptop.Sink.DetectedTone>=12,"PC WASAPI mic could not deliver known tone over TLS to host");
            }else{
                Wait(()=> (route==0?laptop.Source:pc.Source).Blocks>=10,"Source was not started for real receiver");
                using(var record=new AudioEndpointChecks.Recording())
                    Check(record.WaitTone(route==0?700:900,route==0?1100:900,5000),"Windows recording endpoint did not detect expected network tone, route "+route);
            }
            Call(viewer,v,"Stop");
            Console.WriteLine("OS TLS AUDIO PASS: "+new[]{"stereo 700/1100 Hz reached PC default playback and independent L/R recorder","PC mono 900 Hz reached separate Windows recording API on laptop CABLE Output","generated Windows mic signal reached remote host via actual PC WASAPI capture","independent speaker 900/1700 Hz captured by laptop WASAPI loopback and detected on peer via TLS","Windows PnP removal closed microphone while stereo continued; microphone recovered at 900 Hz after re-enumeration"}[route]);
        }
    }
    static void Run(Assembly app,bool legacy){
        var wire=app.GetType("DuetDesk.Wire",true);var viewer=app.GetType("DuetDesk.ViewerSession",true);var host=app.GetType("DuetDesk.HostEngine",true);
        var endpoint=app.GetType("DuetDesk.IAudioEndpoint",true);
        var pc=new Hardware(endpoint,true);var laptop=new Hardware(endpoint,false);
        var messages=new List<string>();
        Action<string> log=s=>{ lock(messages)messages.Add(s);Console.WriteLine("SESSION "+s); };
        int port=AvailablePort(),approvals=0;
        using(var crt=(X509Certificate2)Call(wire,null,legacy?"NewHostCertificate":"NewAudioHostCertificate"))
        using(var h=(IDisposable)Activator.CreateInstance(host,Methods,null,new object[]{log},null))
        using(var v=(IDisposable)Activator.CreateInstance(viewer,Methods,null,new object[]{log,
                new Func<Rectangle[]>(()=>new[]{new Rectangle(0,0,320,180)})},null)){
            laptop.Attach(h);pc.Attach(v);
            string pin=(string)Call(wire,null,"Fingerprint",crt);
            Func<string,bool> allow=ip=>{Interlocked.Increment(ref approvals);return ip=="127.0.0.1";};
            Call(host,h,"Start",IPAddress.Loopback,port,crt,"845731",allow);
            Call(viewer,v,"SetAudioOptions",false,false);
            Call(viewer,v,"Start","127.0.0.1",port,"845731",pin,1);
            Wait(WindowVisible,"No remote monitor after pairing");
            Check(approvals==1,"Unexpected approval count");
            if(!legacy){
                // A second socket by itself cannot start any recording.
                using(var wrong=new TcpClient("127.0.0.1",port)){
                    wrong.ReceiveTimeout=4500;
                    using(var tls=(SslStream)Call(wire,null,"ClientAuthenticate",wrong,"127.0.0.1",pin)){
                        Call(wire,null,"WriteText",tls,"DUETA1");Call(wire,null,"WriteText",tls,new string('X',44));
                        Check((string)Call(wire,null,"ReadText",tls,64)=="ACCESS_DENIED","Wrong audio token accepted");
                    }
                }
                Check(pc.Source.Opens+laptop.Source.Opens==0,"Capture opened without requested direction");
            }
            Call(viewer,v,"SetAudioOptions",true,true);
            if(legacy){Pump(400);Check(pc.Source.Opens+pc.Sink.Opens+laptop.Source.Opens+laptop.Sink.Opens==0 && WindowVisible(),"Legacy audio advertised unexpectedly");}
            else{
                Wait(()=>pc.Sink.Blocks>=8 && laptop.Sink.Blocks>=8,"Duplex samples did not arrive");
                Call(viewer,v,"SetAudioOptions",true,false);
                Wait(()=>pc.Source.Active==0 && laptop.Sink.Active==0,"Microphone not closed after mute");
                int voice=laptop.Sink.Blocks, sound=pc.Sink.Blocks;
                Wait(()=>pc.Sink.Blocks>=sound+8,"Desktop audio stopped with microphone mute");
                Check(laptop.Sink.Blocks==voice,"Muted voice kept reaching receiver");
                Call(viewer,v,"Toggle");
                Wait(()=>pc.Sink.Active+laptop.Source.Active==0 && !WindowVisible(),"Local mode leaked active media endpoint");
                int afterPause=pc.Sink.Blocks;Pump(160);Check(afterPause==pc.Sink.Blocks,"Desktop audio continued while paused");
                Call(viewer,v,"SetAudioOptions",true,true);Pump(100);
                Check(pc.Source.Active==0,"Enabling microphone while local started capture");
                Call(viewer,v,"Toggle");
                Wait(()=>WindowVisible() && laptop.Sink.Blocks>voice+5 && pc.Sink.Blocks>afterPause+5,"Resume did not deliver both new signals");
                Call(viewer,v,"Toggle");
                Wait(()=>pc.Sink.Active+pc.Source.Active+laptop.Source.Active+laptop.Sink.Active==0 && !WindowVisible(),"Both directions were not released on local switch");
                voice=laptop.Sink.Blocks;sound=pc.Sink.Blocks;Pump(160);
                Check(voice==laptop.Sink.Blocks && sound==pc.Sink.Blocks,"Audio continued after switching to PC");
                Call(viewer,v,"Toggle");
                Wait(()=>laptop.Sink.Blocks>voice+5 && pc.Sink.Blocks>sound+5,"Both streams did not restart");
                Call(viewer,v,"SetAudioOptions",true,false);
                Wait(()=>pc.Source.Active==0 && laptop.Sink.Active==0,"Microphone mute failed");
                laptop.Sink.Fail=true;int opened=laptop.Sink.Opens;int micOpens=pc.Source.Opens;sound=pc.Sink.Blocks;
                Call(viewer,v,"SetAudioOptions",true,true);
                Wait(()=>laptop.Sink.Opens>opened && pc.Sink.Blocks>sound+8,"Headphones blocked when microphone endpoint missing");
                Check(pc.Source.Opens==micOpens && WindowVisible(),"PC recorded with no destination or lost desktop");
                lock(messages)Check(messages.Any(s=>s.Contains("QA unavailable")),"No usable device error");
                Check(pc.Sink.Mismatch+laptop.Sink.Mismatch==0,"PCM changed channels, order, or contents in transport");
                laptop.Sink.Fail=false;
                Call(viewer,v,"SetAudioOptions",false,false);
                Wait(()=>pc.Sink.Active+laptop.Source.Active==0,"Audio did not close before retry");
                voice=laptop.Sink.Blocks;
                Call(viewer,v,"SetAudioOptions",true,true);
                Wait(()=>laptop.Sink.Blocks>voice+6 && pc.Sink.Active>0,"Microphone did not recover after device became available");
                Call(viewer,v,"SetAudioOptions",false,true);
                Wait(()=>pc.Sink.Active+laptop.Source.Active==0,"Desktop sound did not switch off independently");
                pc.Sink.Fail=true;int receiverOpens=pc.Sink.Opens, desktopOpens=laptop.Source.Opens;
                voice=laptop.Sink.Blocks;
                Call(viewer,v,"SetAudioOptions",true,true);
                Wait(()=>pc.Sink.Opens>receiverOpens && laptop.Sink.Blocks>voice+6,"Headphone failure blocked the microphone");
                Check(laptop.Source.Opens==desktopOpens && WindowVisible(),"Laptop captured without a working PC output");
                Call(viewer,v,"SetAudioOptions",false,false);
                Wait(()=>pc.Source.Active+laptop.Sink.Active==0,"Microphone remained open");
                pc.Source.Fail=true;micOpens=pc.Source.Opens;
                Call(viewer,v,"SetAudioOptions",true,true);
                Wait(()=>pc.Source.Opens>micOpens && laptop.Sink.Active==0,"Missing PC microphone did not release its remote sink");
                Check(WindowVisible() && pc.Source.Active+pc.Sink.Active+laptop.Source.Active+laptop.Sink.Active==0,
                    "Desktop unavailable after both PC audio devices failed");
                pc.Sink.Fail=false;pc.Source.Fail=false;
                Call(viewer,v,"SetAudioOptions",false,false);
                Call(viewer,v,"SetAudioOptions",true,true);
                voice=laptop.Sink.Blocks;sound=pc.Sink.Blocks;
                Wait(()=>laptop.Sink.Blocks>voice+5 && pc.Sink.Blocks>sound+5,"Restoring PC audio devices failed");
                pc.Source.Removed=true;sound=pc.Sink.Blocks;
                Wait(()=>pc.Source.Active+laptop.Sink.Active==0 && pc.Sink.Blocks>sound+6,
                    "Unplugging the active PC microphone did not release its route independently");
                pc.Source.Removed=false;Call(viewer,v,"SetAudioOptions",true,false);Call(viewer,v,"SetAudioOptions",true,true);
                voice=laptop.Sink.Blocks;
                Wait(()=>laptop.Sink.Blocks>voice+6,"Reconnected PC microphone did not resume");
                pc.Sink.Removed=true;voice=laptop.Sink.Blocks;
                Wait(()=>pc.Sink.Active+laptop.Source.Active==0 && laptop.Sink.Blocks>voice+6,
                    "Unplugging the active headset did not release its route independently");
                pc.Sink.Removed=false;Call(viewer,v,"SetAudioOptions",false,true);Call(viewer,v,"SetAudioOptions",true,true);
                sound=pc.Sink.Blocks;
                Wait(()=>pc.Sink.Blocks>sound+6 && WindowVisible(),"Reconnected headset did not resume");
                // Simulate network loss on the main control socket only. Deliberately
                // keep the companion socket intact to check session-bound teardown.
                object primary=viewer.GetField("current",Methods).GetValue(v);
                ((TcpClient)primary.GetType().GetField("Client",Methods).GetValue(primary)).Close();
                Wait(()=>!WindowVisible() && pc.Source.Active+pc.Sink.Active+laptop.Source.Active+laptop.Sink.Active==0,
                    "Audio companion outlived its approved control connection");
            }
            Call(viewer,v,"Stop");
            Wait(()=>!WindowVisible() && pc.Source.Active+pc.Sink.Active+laptop.Source.Active+laptop.Sink.Active==0,"Stopping did not release all audio devices");
            Console.WriteLine(legacy?"AUDIO LEGACY PASS: DUET4 video paired without opening audio.":"AUDIO SESSION PASS: stereo and mono PCM over approved TLS; mute, hide, resume, missing cable, invalid attachment and disconnect.");
        }
    }
    public static int Main(string[] args){
        try{var app=Assembly.LoadFrom(Path.GetFullPath(args[0]));
            if(args.Length>1 && (args[1]=="cable" || args[1]=="loopback" || args[1]=="hot-unplug")){
                Check(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")=="github-hosted" && Environment.GetEnvironmentVariable("RUNNER_OS")=="Windows"
                    && Environment.GetEnvironmentVariable("GITHUB_ACTIONS")=="true","Real audio test restricted to disposable VM");
                if(args[1]=="loopback"){InstalledViewerChecks.PrivateDesktop(()=>CableRoute(app,3,args[2]));}
                else if(args[1]=="hot-unplug"){InstalledViewerChecks.PrivateDesktop(()=>CableRoute(app,4));}
                else for(int i=0;i<3;i++){int route=i;InstalledViewerChecks.PrivateDesktop(()=>CableRoute(app,route));}
                return 0;
            }
            InstalledViewerChecks.PrivateDesktop(()=>Run(app,false));
            InstalledViewerChecks.PrivateDesktop(()=>Run(app,true));return 0;}
        catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
}
