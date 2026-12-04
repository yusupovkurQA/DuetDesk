using System;
using System.Diagnostics;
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
        using(var window=(Form)Activator.CreateInstance(type,true)) {
            try {
                window.Show(); Application.DoEvents();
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
            } finally {window.Close();}
        }
    }

    static byte[] Frame(Color color)
    {
        using(var image=new Bitmap(320,180)) using(var g=Graphics.FromImage(image)) using(var data=new MemoryStream()) {
            g.Clear(color); image.Save(data,ImageFormat.Jpeg); return data.ToArray();
        }
    }
    static Form[] Windows() {return Application.OpenForms.Cast<Form>().Where(f=>f.GetType().Name=="MonitorWindow").ToArray();}
    static bool Shows(Form window,Color expected)
    {
        using(var bitmap=new Bitmap(window.ClientSize.Width,window.ClientSize.Height)) {
            window.DrawToBitmap(bitmap,new Rectangle(Point.Empty,window.ClientSize));
            Color p=bitmap.GetPixel(bitmap.Width/2,bitmap.Height/2);
            return Math.Abs(p.R-expected.R)<18 && Math.Abs(p.G-expected.G)<18 && Math.Abs(p.B-expected.B)<18;
        }
    }

    // Exercise Start/Toggle/Stop of the installed viewer on the real local monitor configuration.
    // A TLS peer provides synthetic remote screens; the host and SendInput checks run separately.
    internal static void CheckSessions(string path,Screen[] screens)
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
                string last="";
                Exception peerError=null;
                using(var done=new ManualResetEvent(false))
                using(var viewer=(IDisposable)Activator.CreateInstance(viewerType,Instance,null,new object[]{new Action<string>(s=>last=s)},null)){
                    var worker=new Thread(delegate() {
                        try {
                            using(var client=listener.AcceptTcpClient())
                            using(var stream=(SslStream)wire.GetMethod("ServerAuthenticate",Static).Invoke(null,new object[]{client,cert})){
                                client.ReceiveTimeout=4000;
                                Func<string> read=()=> (string)wire.GetMethod("ReadText",Static).Invoke(null,new object[]{stream,32});
                                Check(read()=="DUET2" && read()=="173921" && read()==wireRequested.ToString(),"Viewer sent incorrect monitor negotiation");
                                wire.GetMethod("WriteText",Static).Invoke(null,new object[]{stream,"OK"});
                                var writer=new BinaryWriter(stream);
                                writer.Write(negotiated);
                                for(int i=0;i<negotiated;i++){writer.Write(320);writer.Write(180);}
                                for(int i=0;i<negotiated;i++){byte[] data=Frame(Colors[i]);writer.Write((byte)1);writer.Write((byte)i);writer.Write(data.Length);writer.Write(data);}
                                writer.Flush(); done.WaitOne(12000);
                            }
                        }catch(Exception e){peerError=e;}
                    }){IsBackground=true};
                    worker.Start();
                    try{
                        start.Invoke(viewer,new object[]{"127.0.0.1",port,"173921",pin,requested});
                        Wait(delegate {
                            if(peerError!=null)throw new IOException("TLS fixture failed",peerError);
                            var views=Windows();
                            if(views.Length!=negotiated) return false;
                            for(int i=0;i<negotiated;i++){
                                var form=views.SingleOrDefault(f=>f.Bounds==screens[i].Bounds);
                                if(form==null || !form.Visible || !Shows(form,Colors[i]))return false;
                            }
                            return true;
                        },"Installed viewer did not draw each negotiated screen. "+last);
                        var peerWindows=Windows();
                        viewerType.GetMethod("Toggle",Instance).Invoke(viewer,null);
                        Wait(()=>peerWindows.All(f=>!f.Visible),"Switch back to local desktop");
                        viewerType.GetMethod("Toggle",Instance).Invoke(viewer,null);
                        Wait(()=>peerWindows.All(f=>f.Visible),"Restore the same viewer windows");
                        viewerType.GetMethod("Stop",Instance).Invoke(viewer,null);
                        Wait(()=>peerWindows.All(f=>f.IsDisposed),"Close viewer windows after Stop");
                        Console.WriteLine("VIEWER MODE PASS: local="+screens.Length+" remote="+remote+" requested="+requested+" windows="+negotiated+" pixels, switch, restore and stop");
                    }finally {
                        done.Set(); listener.Stop(); worker.Join(3000);
                    }
                    if(peerError!=null)throw new IOException("TLS fixture failed",peerError);
                }
            }
        }
    }
}
