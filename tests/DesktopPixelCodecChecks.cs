using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

// Check the packaged binaries with BGR fixtures in memory. All coordinates, payload
// types and expected pixels are calculated without using DesktopPixels.Tile or its decoder.
internal static class DesktopPixelCodecChecks
{
    const BindingFlags All=BindingFlags.Instance|BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public;
    static Type codec,encoderType,flowType,frameType;
    static int edges,exactPixels,jpegPixels,rejected;
    static object Call(Type t,object instance,string method,params object[] args) {
        return t.GetMethod(method,All).Invoke(instance,args);
    }
    static IDisposable Make(Type t,params object[] args) {
        return (IDisposable)Activator.CreateInstance(t,All,null,args,null);
    }
    static void Check(bool test,string message) {if (!test)throw new Exception(message);}
    static void Invalid(Action action,string name) {
        try {action();}
        catch(TargetInvocationException ex) {
            if(ex.GetBaseException() is IOException || ex.GetBaseException() is InvalidDataException) {rejected++;return;}
            throw;
        }
        throw new Exception("Decoder accepted "+name);
    }
    static string Format(byte[] packet) {return packet.Length>=4 && packet[0]==68 ? Encoding.ASCII.GetString(packet,0,4) : "JPEG";}
    static int Pitch(int w) {return (w*3+3)&~3;}

    static void Fill(byte[] raw,int offset,int pitch,int w,int h,bool mixed) {
        var rng=new Random(w*17+h);
        for(int y=0;y<h;y++)for(int x=0;x<w;x++){
            int p=offset+y*pitch+3*x;
            if(mixed && x>=256 && x<512) {
                byte gray=(byte)rng.Next(256);raw[p]=raw[p+1]=raw[p+2]=gray;continue;
            }
            if(y>0 && y%9!=0 && (y%4==1 || y%4==2)) {
                int old=p-pitch-(y%4==2 && x>0?3:0);
                for(int c=0;c<3;c++)raw[p+c]=raw[old+c];
            } else {
                int v=(x/9+13*(y/4))%7;
                raw[p]=(byte)(v*37);raw[p+1]=(byte)(241-v*31);raw[p+2]=(byte)(19+v*13);
            }
        }
    }
    static byte[] Encode(IntPtr ptr,int stride,int w,int h) {
        using(var dst=new MemoryStream()) {
            return (bool)Call(codec,null,"TryWrite",ptr,stride,w,h,dst) ? dst.ToArray() : null;
        }
    }
    static void DecodeExact(byte[] bytes,int w,int h,Action<BitmapData> verify) {
        object[] args={bytes,w,h,null};
        using(var buffer=(IDisposable)Call(codec,null,"Decode",args)) verify((BitmapData)args[3]);
    }
    static void RawRoundTrip(int w,int h) {
        int stride=Pitch(w)+12,offset=17;
        var raw=new byte[offset+h*stride+32];new Random(h).NextBytes(raw);Fill(raw,offset,stride,w,h,false);
        var pinned=GCHandle.Alloc(raw,GCHandleType.Pinned);
        try {
            var start=IntPtr.Add(pinned.AddrOfPinnedObject(),offset);
            byte[] wire=Encode(start,stride,w,h);
            Check(wire!=null,"Unexpected refusal for flat image "+w+"x"+h);
            string expected=w*h>=8192?"DDP2":"DDP1";
            Check(Format(wire)==expected,"Wrong format at "+w+"x"+h);
            DecodeExact(wire,w,h,delegate(BitmapData data) {
                var row=new byte[w*3];
                for(int y=0;y<h;y++) {
                    Marshal.Copy(IntPtr.Add(data.Scan0,y*data.Stride),row,0,row.Length);
                    for(int i=0;i<row.Length;i++) Check(raw[offset+y*stride+i]==row[i],"BGR channel mismatch");
                }
            });
            exactPixels+=w*h;
            for(int y=0;y<h;y++) for(int i=w*3;i<stride;i++) raw[offset+y*stride+i]^=255;
            Check(wire.SequenceEqual(Encode(start,stride,w,h)),"Source padding leaked into exact payload");
            if(w==257 && h==35) {
                Invalid(()=>DecodeExact(wire.Take(7).ToArray(),w,h,data=>{}),"short DDP2 header");
                Invalid(()=>DecodeExact(wire.Take(wire.Length/2).ToArray(),w,h,data=>{}),"incomplete DDP2 archive");
                var wrong=(byte[])wire.Clone();Array.Clear(wrong,4,4);
                Invalid(()=>DecodeExact(wrong,w,h,data=>{}),"impossible filtered length");
                wrong=(byte[])wire.Clone();wrong[3]=(byte)'9';
                Invalid(()=>DecodeExact(wrong,w,h,data=>{}),"unrecognized signature");
            }
            if(w==97 && h==63)
                Invalid(()=>DecodeExact(wire.Take(wire.Length/2).ToArray(),w,h,data=>{}),"incomplete DDP1 archive");
        } finally {pinned.Free();}
    }
    static byte[] Packet(byte[] raw,int stride,Size size,bool negotiated) {
        var pinned=GCHandle.Alloc(raw,GCHandleType.Pinned);
        try {
            using(var bitmap=new Bitmap(size.Width,size.Height,stride,PixelFormat.Format24bppRgb,pinned.AddrOfPinnedObject()))
            using(var encoder=Make(encoderType,bitmap,pinned.AddrOfPinnedObject(),stride))
            using(var flow=Make(flowType,1))
            using(var wire=new MemoryStream())
            using(var writer=new BinaryWriter(wire)) {
                if(negotiated)Call(flowType,flow,"EnableExactPixels");
                object[] credit={0,0L,false,1.0};
                Check((bool)Call(flowType,flow,"CanCapture",credit),"Missing credit");
                Check((bool)Call(encoderType,encoder,"SendLatest",writer,(byte)0,flow,credit[1],credit[2],credit[3],true),"Missing seed");
                return wire.ToArray();
            }
        } finally {pinned.Free();}
    }
    static IDisposable DecodePacket(byte[] packet,Size size) {
        using(var stream=new MemoryStream(packet,false))
        using(var reader=new BinaryReader(stream)) {
            int kind=reader.ReadByte();Check(reader.ReadByte()==0,"Wrong display");int sequence=reader.ReadInt32();
            Check(reader.ReadInt32()==size.Width && reader.ReadInt32()==size.Height,"Unexpected canvas");
            var frame=(IDisposable)Call(frameType,null,"Read",reader,kind,size,sequence,Size.Empty);
            try {Check(stream.Position==stream.Length,"Unexpected unconsumed test bytes");return frame;}
            catch {frame.Dispose();throw;}
        }
    }
    static void Mixed(Size size,bool expectMixed) {
        int stride=Pitch(size.Width);var raw=new byte[stride*size.Height];Fill(raw,0,stride,size.Width,size.Height,true);
        byte[] wire=Packet(raw,stride,size,true);
        Check(wire[0]==(expectMixed?5:2),"Wrong negotiated full-frame format "+wire[0]);
        using(var frame=DecodePacket(wire,size)){
            var patches=(Array)frameType.GetField("Patches",All).GetValue(frame);
            if(!expectMixed) {
                Check(patches.Length==1 && wire[34]==0xff && wire[35]==0xd8,"JPEG-only fallback required");
                return;
            }
            int n=0,lastLengthAt=0,exact=0,photo=0;
            using(var input=new BinaryReader(new MemoryStream(wire))) {
                input.BaseStream.Position=14;
                for(int y=0;y<size.Height;y+=96)for(int x=0;x<size.Width;x+=256) {
                    var rect=new Rectangle(x,y,Math.Min(256,size.Width-x),Math.Min(96,size.Height-y));
                    var patch=patches.GetValue(n++);var actual=(Rectangle)patch.GetType().GetField("Area",All).GetValue(patch);
                    Check(actual==rect,"Incorrect tile position");
                    lastLengthAt=(int)input.BaseStream.Position;
                    byte[] content=input.ReadBytes(input.ReadInt32());
                    var data=(BitmapData)patch.GetType().GetProperty("Pixels",All).GetValue(patch,null);
                    Check(data.Width==rect.Width && data.Height==rect.Height,"Bad decoded tile geometry");
                    bool lossless=Format(content)!="JPEG";
                    Check(lossless || content[0]==255 && content[1]==216,"Expected JPEG marker");
                    // Tiny noisy edges may fit losslessly too. Interior text must be exact.
                    if(x!=256)Check(lossless,"Text tile turned into JPEG");
                    if(lossless)exact++;else photo++;
                    if(rect.Width!=256||rect.Height!=96)edges++;
                    long error=0;var row=new byte[rect.Width*3];
                    for(int j=0;j<rect.Height;j++) {
                        Marshal.Copy(IntPtr.Add(data.Scan0,data.Stride*j),row,0,row.Length);
                        int pos=(y+j)*stride+3*x;
                        for(int i=0;i<row.Length;i++)error+=Math.Abs((int)row[i]-raw[pos+i]);
                    }
                    if(lossless){Check(error==0,"Exact tile changed a channel");exactPixels+=rect.Width*rect.Height;}
                    else {Check(error<18L*3*rect.Width*rect.Height,"JPEG tile quality/orientation mismatch");jpegPixels+=rect.Width*rect.Height;}
                }
            }
            Check(n==patches.Length && exact>0 && photo>0,"Incomplete mixed canvas");
            Invalid(()=>{using(DecodePacket(wire.Take(wire.Length-1).ToArray(),size)){};},"truncated final tile");
            var broken=(byte[])wire.Clone();Array.Clear(broken,lastLengthAt,4);
            Invalid(()=>{using(DecodePacket(broken,size)){};},"zero-length final tile");
            using(DecodePacket(wire,size)){} // a failed candidate never poisons the next complete frame
        }
    }
    static int Main(string[] args) {
        var app=Assembly.LoadFrom(args[0]);codec=app.GetType("DuetDesk.DesktopPixels",true);
        encoderType=app.GetType("DuetDesk.FrameEncoder",true);flowType=app.GetType("DuetDesk.VideoFlow",true);
        frameType=app.GetType("DuetDesk.VideoFrame",true);
        bool available=(bool)codec.GetField("Available",All).GetValue(null);
        if(args.Length>1) {
            Check(available==(args[1]=="no-jpeg-dll"),"Incorrect fallback capability");
            Mixed(new Size(769,293),false);
            Console.WriteLine("PASS  complete JPEG fallback encodes and decodes for "+args[1]);return 0;
        }
        Check(available,"Installed v2 codec unavailable.");
        var dims=new List<Size>{new Size(1,1),new Size(1,8193),new Size(8193,1),new Size(17,47),new Size(97,63),
            new Size(127,64),new Size(128,64),new Size(129,64),new Size(257,35),new Size(3,2791)};
        var rng=new Random(47);
        for(int i=0;i<48;i++) dims.Add(new Size(rng.Next(1,303),rng.Next(1,212)));
        foreach(var size in dims)RawRoundTrip(size.Width,size.Height);
        foreach(var size in new[]{new Size(769,293),new Size(1031,433),new Size(513,389),new Size(1024,192)})Mixed(size,true);
        var notNegotiated=Packet(new byte[Pitch(779)*271],Pitch(779),new Size(779,271),false);
        Check(notNegotiated[0]==2 && notNegotiated[34]==255 && notNegotiated[35]==216,"Exact payload sent without capability");
        Console.WriteLine("PASS  {0} strided, offset DDP1/DDP2 shapes, {1} RGB pixels exact, {2} JPEG pixels, {3} partial tiles, {4} rejected malformed packets",
            dims.Count,exactPixels,jpegPixels,edges,rejected);
        return 0;
    }
}
