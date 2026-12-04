using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// Independent Windows multimedia client. Sends and records generated tones only on
// a disposable hosted VM. Nothing is written to an audio file.
internal static class AudioEndpointChecks
{
    const int Rate=48000, Channels=2, Frames=2400;
    const BindingFlags Methods=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static;
    static void Check(bool yes,string message){if(!yes)throw new IOException(message);}
    static void Mm(uint rc,string op){Check(rc==0,op+" failed, MMRESULT="+rc);}
    [StructLayout(LayoutKind.Sequential, Pack=2)] struct Format
    {
        public ushort Tag,Channels;public uint Rate,BytesPerSecond;public ushort Align,Bits,Extra;
    }
    [StructLayout(LayoutKind.Sequential)] struct Header
    {
        public IntPtr Data;public uint Length,Recorded;public UIntPtr User;
        public uint Flags,Loops;public IntPtr Next;public UIntPtr Reserved;
    }
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] struct Caps
    {
        public ushort Manufacturer,Product;public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)] public string Name;
        public uint Formats;public ushort Channels,Reserved;public uint Support;
    }
    static readonly uint HSize=(uint)Marshal.SizeOf(typeof(Header));
    [DllImport("winmm.dll")] static extern uint waveInGetNumDevs();
    [DllImport("winmm.dll")] static extern uint waveOutGetNumDevs();
    [DllImport("winmm.dll")] static extern uint waveInGetDevCapsW(UIntPtr index,out Caps caps,uint size);
    [DllImport("winmm.dll")] static extern uint waveOutGetDevCapsW(UIntPtr index,out Caps caps,uint size);
    [DllImport("winmm.dll")] static extern uint waveInOpen(out IntPtr h,uint id,ref Format format,IntPtr callback,IntPtr instance,uint flags);
    [DllImport("winmm.dll")] static extern uint waveOutOpen(out IntPtr h,uint id,ref Format format,IntPtr callback,IntPtr instance,uint flags);
    [DllImport("winmm.dll")] static extern uint waveInPrepareHeader(IntPtr h,IntPtr header,uint size);
    [DllImport("winmm.dll")] static extern uint waveOutPrepareHeader(IntPtr h,IntPtr header,uint size);
    [DllImport("winmm.dll")] static extern uint waveInUnprepareHeader(IntPtr h,IntPtr header,uint size);
    [DllImport("winmm.dll")] static extern uint waveOutUnprepareHeader(IntPtr h,IntPtr header,uint size);
    [DllImport("winmm.dll")] static extern uint waveInAddBuffer(IntPtr h,IntPtr header,uint size);
    [DllImport("winmm.dll")] static extern uint waveInStart(IntPtr h);
    [DllImport("winmm.dll")] static extern uint waveOutWrite(IntPtr h,IntPtr header,uint size);
    [DllImport("winmm.dll")] static extern uint waveInReset(IntPtr h);
    [DllImport("winmm.dll")] static extern uint waveOutReset(IntPtr h);
    [DllImport("winmm.dll")] static extern uint waveInClose(IntPtr h);
    [DllImport("winmm.dll")] static extern uint waveOutClose(IntPtr h);
    static int Cable(bool record,bool print=false)
    {
        uint count=record?waveInGetNumDevs():waveOutGetNumDevs();
        int found=-1;
        for(uint i=0;i<count;i++){
            Caps c;
            uint size=(uint)Marshal.SizeOf(typeof(Caps));
            uint rc=record?waveInGetDevCapsW((UIntPtr)i,out c,size-4):waveOutGetDevCapsW((UIntPtr)i,out c,size);
            if(rc!=0)continue;
            if(print)Console.WriteLine("OS endpoint {0} {1} {2}",record?"capture":"render",i,c.Name);
            if(c.Name.StartsWith(record?"CABLE Output":"CABLE Input",StringComparison.OrdinalIgnoreCase))found=(int)i;
        }
        return found;
    }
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
    // Keep WAV headers and sample memory stable while the kernel owns each block.
    sealed class Block : IDisposable
    {
        public IntPtr HeaderPtr, Data;
        public Block(byte[] bytes){
            Data=Marshal.AllocHGlobal(bytes.Length);Marshal.Copy(bytes,0,Data,bytes.Length);
            HeaderPtr=Marshal.AllocHGlobal((int)HSize);
            Marshal.StructureToPtr(new Header{Data=Data,Length=(uint)bytes.Length},HeaderPtr,false);
        }
        public Header State{get{return (Header)Marshal.PtrToStructure(HeaderPtr,typeof(Header));}}
        public void Dispose(){Marshal.FreeHGlobal(HeaderPtr);Marshal.FreeHGlobal(Data);}
    }
    sealed class Recording : IDisposable
    {
        IntPtr handle;
        List<Block> blocks=new List<Block>();
        public Recording(){
            var f=WaveFormat();int dev=Cable(true);Check(dev>=0,"Named CABLE Output missing");
            Mm(waveInOpen(out handle,(uint)dev,ref f,IntPtr.Zero,IntPtr.Zero,0),"waveInOpen");
            try{
                for(int i=0;i<12;i++){
                    var b=new Block(new byte[Frames*4]);blocks.Add(b);
                    Mm(waveInPrepareHeader(handle,b.HeaderPtr,HSize),"waveInPrepareHeader");
                    Mm(waveInAddBuffer(handle,b.HeaderPtr,HSize),"waveInAddBuffer");
                }
                Mm(waveInStart(handle),"waveInStart");
            }catch{Dispose();throw;}
        }
        public bool WaitTone(int left,int right,int timeoutMs){
            var clock=Stopwatch.StartNew();
            int matches=0;
            while(clock.ElapsedMilliseconds<timeoutMs){
                foreach(var b in blocks){
                    var hdr=b.State;
                    if((hdr.Flags&1)==0)continue;
                    var pcm=new byte[hdr.Recorded];Marshal.Copy(b.Data,pcm,0,pcm.Length);
                    if(Matches(pcm,2,0,left)&&Matches(pcm,2,1,right)&&++matches>=3)return true;
                    Mm(waveInAddBuffer(handle,b.HeaderPtr,HSize),"waveInAddBuffer");
                }
                Thread.Sleep(8);
            }
            return false;
        }
        public void Dispose(){
            if(handle==IntPtr.Zero)return;waveInReset(handle);
            foreach(var b in blocks){waveInUnprepareHeader(handle,b.HeaderPtr,HSize);b.Dispose();}
            waveInClose(handle);handle=IntPtr.Zero;
        }
    }
    static Format WaveFormat(){return new Format{Tag=1,Channels=Channels,Rate=Rate,BytesPerSecond=Rate*4,Align=4,Bits=16};}
    sealed class Source : IDisposable
    {
        IntPtr handle;Block b;
        public Source(int left,int right){
            var f=WaveFormat();int dev=Cable(false);Check(dev>=0,"Named CABLE Input missing");
            Mm(waveOutOpen(out handle,(uint)dev,ref f,IntPtr.Zero,IntPtr.Zero,0),"waveOutOpen");
            try{
                b=new Block(Tone(Rate*3,2,left,right));
                Mm(waveOutPrepareHeader(handle,b.HeaderPtr,HSize),"waveOutPrepareHeader");
                Mm(waveOutWrite(handle,b.HeaderPtr,HSize),"waveOutWrite");
            }catch{Dispose();throw;}
        }
        public void Dispose(){if(handle==IntPtr.Zero)return;waveOutReset(handle);if(b!=null){waveOutUnprepareHeader(handle,b.HeaderPtr,HSize);b.Dispose();}waveOutClose(handle);handle=IntPtr.Zero;}
    }

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc callback,IntPtr arg);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr root,EnumWindowsProc callback,IntPtr arg);
    delegate bool EnumWindowsProc(IntPtr w,IntPtr arg);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr w,out uint id);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr w,StringBuilder text,int n);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr w,StringBuilder text,int n);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern bool PostMessage(IntPtr w,int msg,IntPtr wp,IntPtr lp);
    static void Install(string setup){
        if(Cable(true)>=0 && Cable(false)>=0)return;
        var opts=new ProcessStartInfo(setup){UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(setup)};
        using(var p=Process.Start(opts)){
            bool clicked=false;var clock=Stopwatch.StartNew();var titles=new HashSet<string>();
            while(clock.ElapsedMilliseconds<75000){
                EnumWindows(delegate(IntPtr w,IntPtr arg){
                    uint pid;GetWindowThreadProcessId(w,out pid);if(pid!=p.Id)return true;
                    var title=new StringBuilder(160);GetWindowText(w,title,title.Capacity);
                    if(title.Length>0)titles.Add(title.ToString());
                    EnumChildWindows(w,delegate(IntPtr child,IntPtr a){
                        var name=new StringBuilder(160);var cls=new StringBuilder(64);
                        GetWindowText(child,name,name.Capacity);GetClassName(child,cls,cls.Capacity);
                        string label=name.ToString().Replace("&","");
                        if(label.Length>0)titles.Add(label);
                        if(String.Equals(cls.ToString(),"Button",StringComparison.OrdinalIgnoreCase)){
                            if(!clicked && label.Equals("Install Driver",StringComparison.OrdinalIgnoreCase)){
                                clicked=true;PostMessage(child,0xF5,IntPtr.Zero,IntPtr.Zero);
                            }else if(clicked && label.Equals("OK",StringComparison.OrdinalIgnoreCase)){
                                PostMessage(child,0xF5,IntPtr.Zero,IntPtr.Zero);
                            }
                        }
                        return true;
                    },IntPtr.Zero);
                    return true;
                },IntPtr.Zero);
                if(Cable(true)>=0 && Cable(false)>=0){Console.WriteLine("SIGNED VENDOR DEVICE READY");return;}
                Thread.Sleep(200);
            }
            Console.WriteLine("Vendor window: "+String.Join(" | ",titles));Cable(true,true);Cable(false,true);
            throw new Exception("Manufacturer setup did not expose both cable endpoints; clicked="+clicked);
        }
    }
    static object Call(Type t,object instance,string op,params object[] args){return t.GetMethod(op,Methods).Invoke(instance,args);}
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
            if(args[0]=="setup"){Install(Path.GetFullPath(args[1]));return 0;}
            Cable(true,true);Cable(false,true);
            using(var record=new Recording())using(var generator=new Source(700,1100))
                Check(record.WaitTone(700,1100,5000),"Independent reference loop failed");
            Console.WriteLine("OS CABLE PASS: independently generated 700/1100 Hz reached Windows recorder on separate L/R channels.");
            if(args.Length<2)return 0;
            var t=Assembly.LoadFrom(Path.GetFullPath(args[1])).GetType("DuetDesk.AudioDevice",true);
            NativeWrite(t,true,900,900);
            Console.WriteLine("OS MICROPHONE INJECTION PASS: DuetDesk mono 900 Hz reached separate Windows recording API.");
            return 0;
        }catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
}
