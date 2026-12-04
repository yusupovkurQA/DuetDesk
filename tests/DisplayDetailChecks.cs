using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

// Exercises the encoder, decoder and retained viewer DIB from an extracted release.
// Compares native RGB samples, including one-pixel strokes and ClearType text.
internal static class DisplayDetailChecks
{
    const BindingFlags Members=BindingFlags.Instance|BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic;
    const int Width=1023,Height=637,Stride=(Width*3+3)&~3;
    static readonly Size Size=new Size(Width,Height);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
    static object Make(Type type,params object[] args){return Activator.CreateInstance(type,Members,null,args,null);}
    static object Call(Type type,object instance,string method,params object[] args){
        return type.GetMethod(method,Members).Invoke(instance,args);
    }

    static byte[] CanvasPixels(IntPtr bits) {
        GdiFlush();
        var rgb=new byte[Width*Height*4];Marshal.Copy(bits,rgb,0,rgb.Length);return rgb;
    }

    static void Draw(Bitmap image,bool mixed)
    {
        using(var g=Graphics.FromImage(image))
        using(var font=new Font("Segoe UI",13,FontStyle.Regular,GraphicsUnit.Pixel))
        {
            g.Clear(Color.White);g.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
            for(int y=19;y<Height-20;y+=24) {
                g.DrawString("Текст 0123456789 · Съешь ещё этих мягких французских булок",font,Brushes.Navy,12,y);
                for(int x=461;x<490;x+=3)g.DrawLine(Pens.Red,x,y,x,y+12);
                for(int x=491;x<521;x+=3)g.DrawLine(Pens.Blue,x,y,x,y+12);
            }
        }
        if(mixed) {
            var region=new Rectangle(530,0,Width-530,Height);
            var data=image.LockBits(region,ImageLockMode.WriteOnly,PixelFormat.Format24bppRgb);
            try { var rng=new Random(91);var bytes=new byte[region.Width*3];
                for(int y=0;y<Height;y++){rng.NextBytes(bytes);Marshal.Copy(bytes,0,IntPtr.Add(data.Scan0,y*data.Stride),bytes.Length);}
            } finally {image.UnlockBits(data);}
        }
        GdiFlush();
    }

    static void Run(Assembly app,bool mixed,string snapshots)
    {
        var source=new byte[Height*Stride];var pin=GCHandle.Alloc(source,GCHandleType.Pinned);
        var ft=app.GetType("DuetDesk.VideoFlow",true);var et=app.GetType("DuetDesk.FrameEncoder",true);
        var ct=app.GetType("DuetDesk.ScreenCanvas",true);var vt=app.GetType("DuetDesk.VideoFrame",true);
        try {
            using(var desktop=new Bitmap(Width,Height,Stride,PixelFormat.Format24bppRgb,pin.AddrOfPinnedObject()))
            using(var encoder=(IDisposable)Make(et,desktop,pin.AddrOfPinnedObject(),Stride))
            using(var flow=(IDisposable)Make(ft,1))
            using(var canvas=(IDisposable)Make(ct,Size))
            using(var stream=new MemoryStream())
            using(var writer=new BinaryWriter(stream))
            {
                Draw(desktop,mixed);
                bool modern=ft.GetMethod("EnableExactPixels",Members)!=null;
                if(modern) Call(ft,flow,"EnableExactPixels");
                ft.GetField("ScrollSupported",Members).SetValue(flow,true);
                ft.GetField("PatchListSupported",Members).SetValue(flow,true);
                int packets=0;long wireBytes=0;
                var bits=(IntPtr)ct.GetField("bits",Members).GetValue(canvas);
                for(int i=0;i<65;i++) {
                    if(i==1) Thread.Sleep(520);
                    stream.SetLength(0);stream.Position=0;
                    object[] credit={0,0L,false,1.0};
                    if(!(bool)Call(ft,flow,"CanCapture",credit)) throw new Exception("Lost frame credit");
                    bool sent=(bool)Call(et,encoder,"SendLatest",writer,(byte)0,flow,credit[1],credit[2],credit[3],i==0);
                    if(sent) {
                        packets++;wireBytes+=stream.Length;stream.Position=0;
                        var reader=new BinaryReader(stream);int kind=reader.ReadByte();reader.ReadByte();
                        int seq=reader.ReadInt32();var wireSize=new Size(reader.ReadInt32(),reader.ReadInt32());
                        if(wireSize!=Size)throw new Exception("Stable desktop is downscaled");
                        var before=i!=0 && modern ? CanvasPixels(bits) : null;
                        using(var frame=(IDisposable)Call(vt,null,"Read",reader,kind,wireSize,seq,i==0?Size.Empty:Size))
                            Call(ct,canvas,"Apply",frame);
                        if(before!=null && before.SequenceEqual(CanvasPixels(bits)))
                            throw new Exception("Idle refinement retransmitted identical pixels");
                        Call(ft,flow,"Control",13,0,0,0,seq);
                    }
                    if(i==0 && !sent)throw new Exception("No first frame");
                    if(i==0 || i==64){
                        var rgb=CanvasPixels(bits);
                        if(snapshots!=null && i==0 && !mixed) {
                            Directory.CreateDirectory(snapshots);
                            var area=new Rectangle(8,15,515,48);
                            using(var original=desktop.Clone(area,PixelFormat.Format24bppRgb))
                            using(var view=new Bitmap(Width,Height,Width*4,PixelFormat.Format32bppRgb,bits))
                            using(var received=view.Clone(area,PixelFormat.Format24bppRgb)) {
                                original.Save(Path.Combine(snapshots,"original.png"),ImageFormat.Png);
                                received.Save(Path.Combine(snapshots,app.GetName().Version+".png"),ImageFormat.Png);
                            }
                        }
                        int bad=0,max=0,colored=0;long error=0;int xLimit=mixed?384:Width;
                        for(int y=0;y<Height;y++)for(int x=0;x<xLimit;x++){
                            bool equal=true;int raw=y*Stride+x*3, dst=(y*Width+x)*4;
                            if(source[raw]!=source[raw+2])colored++;
                            for(int c=0;c<3;c++){int d=Math.Abs(source[raw+c]-rgb[dst+c]);error+=d;max=Math.Max(max,d);equal &= d==0;}
                            if(!equal)bad++;
                        }
                        if(colored<1000)throw new Exception("Benchmark has no color detail");
                        Console.WriteLine("RGB version={0} scene={1} phase={2} checked={3} different={4} mean={5:F4} max={6} packets={7} bytes={8}",
                            app.GetName().Version,mixed?"mixed-text-region":"office",i==0?"first":"settled",xLimit*Height,bad,
                            (double)error/(3*xLimit*Height),max,packets,wireBytes);
                        if(modern && bad!=0)throw new Exception("Text did not reconstruct exactly");
                    }
                }
            }
        } finally {pin.Free();}
    }
    static int Main(string[] args){
        try { var assembly=Assembly.LoadFrom(Path.GetFullPath(args[0]));var snapshots=args.Length>1 ? args[1] : null;
            Run(assembly,false,snapshots);Run(assembly,true,snapshots);return 0; }
        catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
}
