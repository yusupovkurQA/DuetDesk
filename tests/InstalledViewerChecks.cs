using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Windows.Forms;

// Invoked by InstalledInputChecks only on a disposable interactive CI VM.
internal static class InstalledViewerChecks
{
    const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    static readonly Color[] Colors = { Color.DarkGreen, Color.DarkMagenta };

    static T Field<T>(object source, string name)
    { return (T)source.GetType().GetField(name, Instance).GetValue(source); }
    static void Check(bool ok,string detail) { if (!ok) throw new Exception(detail); }
    static void Wait(Func<bool> predicate,string detail)
    {
        var clock=Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 7000) {
            Application.DoEvents();
            if (predicate()) return;
            Thread.Sleep(15);
        }
        throw new TimeoutException(detail);
    }

    internal static void CheckSingleHostButton(string path)
    {
        var type=Assembly.LoadFrom(path).GetType("DuetDesk.ControlWindow",true);
        var startup=type.GetConstructor(Instance,null,new[]{typeof(bool)},null);
        using(var window=(Form)(startup==null ? Activator.CreateInstance(type,true) : startup.Invoke(new object[]{false}))) {
            Exception failure=null;
            window.Shown += delegate {window.BeginInvoke(new MethodInvoker(delegate {
              try {
                Check(SynchronizationContext.Current is WindowsFormsSynchronizationContext,
                    "Host controls must run on the Windows Forms dispatcher.");
                var expand=Field<CheckBox>(window,"useSecondMonitor");
                Check(!expand.Checked && !expand.Enabled,"A single-monitor PC should start with the second monitor option off and disabled.");
                var tabs=Field<TabControl>(window,"tabs");
                tabs.SelectedIndex=1; Application.DoEvents();
                var networks=Field<ComboBox>(window,"networks");
                var address=Activator.CreateInstance(type.GetNestedType("AddressItem",BindingFlags.NonPublic),true);
                address.GetType().GetField("Name",Instance).SetValue(address,"QA loopback");
                address.GetType().GetField("Address",Instance).SetValue(address,IPAddress.Loopback);
                networks.Items.Clear(); networks.Items.Add(address); networks.SelectedIndex=0;
                var start=Field<Button>(window,"serve");
                Check(start.Enabled && Field<Button>(window,"addDisplay").Visible,"Expected separate controls for hosting and optional display setup.");
                start.PerformClick();
                Wait(delegate {return Field<bool>(window,"serving") && !Field<bool>(window,"preparing");},
                    "Start hosting on a fresh one-screen system without a driver setup dialog.");
                Check(Field<TextBox>(window,"invitation").Text.Contains("127.0.0.1"),"The host UI must issue an invitation.");
                start.PerformClick();
                Wait(delegate {return !Field<bool>(window,"serving");},"Stop single-screen hosting in the UI.");
                Console.WriteLine("SINGLE UI PASS: normal host button issued invitation on the sole OS display; optional setup was not selected");
              } catch(Exception error) {failure=error;}
              finally {window.Close();}
            }));};
            Application.Run(window);
            if(failure!=null) throw new Exception("Single-screen host UI check failed.",failure);
        }
    }

    static byte[] Frame(Color color, Size size)
    {
        using(var image=new Bitmap(size.Width,size.Height)) using(var g=Graphics.FromImage(image)) using(var data=new MemoryStream()) {
            g.Clear(color); image.Save(data,ImageFormat.Jpeg); return data.ToArray();
        }
    }

    static readonly Rectangle Canvas = new Rectangle(0,0,320,180), Patch = new Rectangle(144,72,48,40);
    static readonly Color[] Changes = {Color.Turquoise, Color.Gold};
    static readonly Color[] Restored = {Color.Salmon, Color.SteelBlue};
    static void SendFrame(BinaryWriter writer, bool fast, int i, int sequence, Rectangle rect, Color color)
    {
        byte[] data = Frame(color,rect.Size);
        writer.Write(fast ? (byte)2 : (byte)1); writer.Write((byte)i);
        if (fast) {
            writer.Write(sequence); writer.Write(Canvas.Width); writer.Write(Canvas.Height);
            writer.Write(rect.X); writer.Write(rect.Y); writer.Write(rect.Width); writer.Write(rect.Height);
        }
        writer.Write(data.Length); writer.Write(data); writer.Flush();
    }
    static Form[] Windows() {return Application.OpenForms.Cast<Form>().Where(f=>f.GetType().Name=="MonitorWindow").ToArray();}
    static bool Near(Color p,Color expected)
    {return Math.Abs(p.R-expected.R)<18 && Math.Abs(p.G-expected.G)<18 && Math.Abs(p.B-expected.B)<18;}
    static bool Shows(Form window,Color center,Color surrounding)
    {
        using(var bitmap=new Bitmap(window.ClientSize.Width,window.ClientSize.Height)) {
            window.DrawToBitmap(bitmap,new Rectangle(Point.Empty,window.ClientSize));
            int x=bitmap.Width/2, y=bitmap.Height/2;
            int width=(int)Math.Min(bitmap.Width,bitmap.Height*320.0/180.0);
            return Near(bitmap.GetPixel(x,y),center) && Near(bitmap.GetPixel(x-width/4,y),surrounding);
        }
    }
    static void Key(Form window, bool down, Keys key)
    {
        var message=Message.Create(window.Handle,down ? 0x100 : 0x101,(IntPtr)(int)key,(IntPtr)1);
        window.PreProcessMessage(ref message);
    }
    sealed class Received
    {
        readonly List<int[]> events = new List<int[]>();
        internal int Add(BinaryReader reader)
        {
            var packet = new[]{(int)reader.ReadByte(),reader.ReadInt32(),reader.ReadInt32(),reader.ReadInt32(),reader.ReadInt32()};
            lock(events) events.Add(packet);
            return packet[0];
        }
        internal bool Has(int kind,int index=0,int detail=0)
        {lock(events) return events.Any(p=>p[0]==kind && p[1]==index && p[2]==0 && p[3]==0 && p[4]==detail);}
        internal bool HasWheel(int x,int y)
        {lock(events) return events.Any(p=>p[0]==8 && p[1]==0 && Math.Abs(p[2]-x)<=2 && Math.Abs(p[3]-y)<=2 && p[4]==120);}
        internal int Count(int kind)
        {lock(events) return events.Count(p=>p[0]==kind);}
    }

    // Exercise the viewer from the supplied production binary; all outbound input terminates at the fixture.
    internal static void CheckSessions(string path,Screen[] screens,bool fast,bool simulatedLocal=false)
    {
        var assembly=Assembly.LoadFrom(path);
        var wire=assembly.GetType("DuetDesk.Wire",true);
        var viewerType=assembly.GetType("DuetDesk.ViewerSession",true);
        var start=viewerType.GetMethod("Start",Instance,null,new[]{typeof(string),typeof(int),typeof(string),typeof(string),typeof(int)},null);
        Check(start!=null,"Missing installed viewer entrypoint supporting display count");
        using(var cert=(X509Certificate2)wire.GetMethod("NewCertificate",Static).Invoke(null,null)) {
            string pin=(string)wire.GetMethod("Fingerprint",Static).Invoke(null,new object[]{cert});
            foreach(int remote in new[]{1,2}) foreach(int requested in new[]{1,2}) {
                var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
                int port=((IPEndPoint)listener.LocalEndpoint).Port;
                int wireRequested=Math.Min(requested,screens.Length);
                int negotiated=Math.Min(remote,wireRequested);
                var captured=new Received();
                string last="";
                Exception peerError=null;
                var log=new Action<string>(s=>last=s);
                var arguments=simulatedLocal
                    ? new object[]{log,new Func<Rectangle[]>(()=>screens.Select(screen=>screen.Bounds).ToArray())}
                    : new object[]{log};
                using(var sendPatch=new ManualResetEvent(false))
                using(var patchWritten=new ManualResetEvent(false))
                using(var viewer=(IDisposable)Activator.CreateInstance(viewerType,Instance,null,arguments,null)){
                    var worker=new Thread(delegate() {
                        try {
                            using(var client=listener.AcceptTcpClient())
                            using(var stream=(SslStream)wire.GetMethod("ServerAuthenticate",Static).Invoke(null,new object[]{client,cert})){
                                client.NoDelay=true;
                                Func<string> read=()=> (string)wire.GetMethod("ReadText",Static).Invoke(null,new object[]{stream,32});
                                Check(read()==(fast ? "DUET3" : "DUET2") && read()=="173921" && read()==wireRequested.ToString(),"Viewer sent incorrect monitor negotiation");
                                wire.GetMethod("WriteText",Static).Invoke(null,new object[]{stream,"OK"});
                                var writer=new BinaryWriter(stream);
                                writer.Write(negotiated);
                                for(int i=0;i<negotiated;i++){writer.Write(fast ? 640 : Canvas.Width);writer.Write(fast ? 360 : Canvas.Height);}
                                for(int i=0;i<negotiated;i++)SendFrame(writer,fast,i,1,Canvas,Colors[i]);
                                if(fast){
                                    var incoming=new BinaryReader(stream);
                                    while(!Enumerable.Range(0,negotiated).All(i=>captured.Has(13,i,1)))captured.Add(incoming);
                                    if(!sendPatch.WaitOne(9000))throw new TimeoutException("Timed out waiting to send patches.");
                                    for(int i=0;i<negotiated;i++)SendFrame(writer,true,i,2,Patch,Changes[i]);
                                    patchWritten.Set();
                                }
                                var reader=new BinaryReader(stream);
                                while(true) {
                                    int kind=captured.Add(reader);
                                    if(fast && kind==15)
                                        for(int i=0;i<negotiated;i++)SendFrame(writer,true,i,3,Canvas,Restored[i]);
                                }
                            }
                        }catch(EndOfStreamException){}
                         catch(IOException e){if(!(e.InnerException is SocketException))peerError=e;}
                         catch(Exception e){peerError=e;}
                    }){IsBackground=true};
                    worker.Start();
                    try{
                        start.Invoke(viewer,new object[]{"127.0.0.1",port,"173921",pin,requested});
                        Func<int,bool> viewsMatch=stage=>{
                            if(peerError!=null)throw new IOException("TLS fixture failed",peerError);
                            var views=Windows();
                            if(views.Length!=negotiated) return false;
                            for(int i=0;i<negotiated;i++){
                                var form=views.SingleOrDefault(f=>f.Bounds==screens[i].Bounds);
                                Color centerPixel=stage==2 ? Restored[i] : stage==1 ? Changes[i] : Colors[i];
                                Color surrounding=stage==2 ? Restored[i] : Colors[i];
                                if(form==null || !form.Visible || !Shows(form,centerPixel,surrounding))return false;
                            }
                            return true;
                        };
                        Wait(()=>viewsMatch(0),"Installed viewer did not draw each negotiated screen. "+last);
                        var peerWindows=Windows();
                        if(fast) {
                            Wait(()=>Enumerable.Range(0,negotiated).All(i=>captured.Has(13,i,1)),"Missing initial frame ACK");
                            sendPatch.Set();
                            Check(patchWritten.WaitOne(2000),"TLS fixture did not send patches");
                            // Deliberately do not dispatch a window message while the patches arrive.
                            Thread.Sleep(180);
                            Check(captured.Count(13)==negotiated,"Viewer returned credit before its UI consumed the patch");
                            Wait(()=>viewsMatch(1) && Enumerable.Range(0,negotiated).All(i=>captured.Has(13,i,2)),
                                "Installed viewer did not compose and acknowledge the patch on its matching base");
                        }
                        var primary=peerWindows.Single(f=>f.Bounds==screens[0].Bounds);
                        var center=new MouseEventArgs(MouseButtons.None,0,primary.ClientSize.Width/2,primary.ClientSize.Height/2,120);
                        primary.GetType().GetMethod("OnMouseWheel",Instance).Invoke(primary,new object[]{center});
                        Wait(()=>captured.HasWheel(fast ? 320 : 160,fast ? 180 : 90),
                            "A pointer on the scaled image must still target the original host desktop coordinates");
                        Key(primary,true,Keys.X);
                        Wait(()=>captured.Has(9,0,(int)Keys.X),"Viewer did not route a held key");
                        int releases=captured.Count(11);
                        viewerType.GetMethod("Toggle",Instance).Invoke(viewer,null);
                        Wait(()=>peerWindows.All(f=>!f.Visible) && captured.Count(11)>releases && (!fast || captured.Has(14)),
                            "Switch must release held input, hide windows and pause the sender");
                        Key(primary,true,Keys.Y); Key(primary,false,Keys.Y);
                        viewerType.GetMethod("Toggle",Instance).Invoke(viewer,null);
                        Wait(()=>peerWindows.All(f=>f.Visible) && (!fast || captured.Has(15)),"Restore same viewer windows and resume sender");
                        if(fast) Wait(()=>viewsMatch(2) && Enumerable.Range(0,negotiated).All(i=>captured.Has(13,i,3)),
                            "Viewer did not replace the old canvas with the current image after resume");
                        Key(primary,true,Keys.Z); Key(primary,false,Keys.Z);
                        Wait(()=>captured.Has(9,0,(int)Keys.Z) && captured.Has(10,0,(int)Keys.Z),"Viewer did not route keys after return");
                        Check(!captured.Has(9,0,(int)Keys.Y),"Hidden viewer forwarded a key");
                        viewerType.GetMethod("Stop",Instance).Invoke(viewer,null);
                        Wait(()=>peerWindows.All(f=>f.IsDisposed),"Close viewer windows after Stop");
                        Console.WriteLine("VIEWER MODE PASS: local="+screens.Length+" remote="+remote+" requested="+requested+" windows="+negotiated+" pixels, switch, key routing and restore, protocol="+(fast?"DUET3":"DUET2"));
                    }finally {
                        viewerType.GetMethod("Stop",Instance).Invoke(viewer,null);
                        sendPatch.Set(); listener.Stop(); worker.Join(3500);
                    }
                    if(peerError!=null)throw new IOException("TLS fixture failed",peerError);
                }
            }
        }
    }

    [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern IntPtr CreateDesktop(string name,IntPtr device,IntPtr mode,int flags,int access,IntPtr security);
    [DllImport("user32.dll",SetLastError=true)] static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
    internal static void PrivateDesktop(Action check)
    {
        var desktop=CreateDesktop("DuetDesk-ViewerQA-"+Guid.NewGuid().ToString("N"),IntPtr.Zero,IntPtr.Zero,0,0x01ff,IntPtr.Zero);
        if(desktop==IntPtr.Zero)throw new System.ComponentModel.Win32Exception();
        Exception error=null;
        try {
            var thread=new Thread(delegate(){
                try {
                    if(!SetThreadDesktop(desktop))throw new System.ComponentModel.Win32Exception();
                    check();
                }catch(Exception e){error=e;}
            });
            thread.Start();thread.Join();
            if(error!=null)throw new Exception("Private desktop test failed",error);
        }finally{ CloseDesktop(desktop); }
    }
}
