using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Drawing;
using NAudio.Wave;
using NAudio.CoreAudioApi;

class Sound : IDisposable {
    WasapiCapture device;
    readonly float[] ring = new float[96000];
    readonly Stopwatch clock;
    long end;
    public volatile bool Failed;
    public Sound(bool loop, Stopwatch timer) {
        clock = timer;
        try {
            device = loop ? new WasapiLoopbackCapture() : new WasapiCapture();
            device.DataAvailable += Receive;
            device.RecordingStopped += delegate { Failed = true; };
            device.StartRecording();
        } catch { Failed = true; }
    }
    void Receive(object sender, WaveInEventArgs args) {
        if (!clock.IsRunning) return;
        var format = device.WaveFormat;
        int frames = args.BytesRecorded / format.BlockAlign;
        int count = (int)Math.Round(frames * 48000.0 / format.SampleRate);
        long start = (long)(clock.Elapsed.TotalSeconds * 48000) - count;
        lock (ring) {
            if (Math.Abs(start-end) < 1440) start = end;
            start = Math.Max(0,start);
            for (int i=0;i<count;i++) {
                int offset = (int)((long)i*format.SampleRate/48000)*format.BlockAlign;
                for (int c=0;c<2;c++) {
                    int p = offset + Math.Min(c, format.Channels-1)*format.BitsPerSample/8;
                    ring[((start+i)*2+c)%ring.Length] = format.BitsPerSample==32 ?
                        BitConverter.ToSingle(args.Buffer,p) : BitConverter.ToInt16(args.Buffer,p)/32768f;
                }
            }
            end=start+count;
        }
    }
    public void Mix(float[] data,long index) {
        lock(ring) {
            for(int i=0;i<data.Length;i++) {
                long p=(index+i)%ring.Length;
                data[i]+=ring[p];
                ring[p]=0;
            }
        }
    }
    public void Dispose() { if(device!=null) device.Dispose(); }
}

class Capture {
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd,IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc,IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc,int[] info,int mode,out IntPtr ptr,IntPtr file,int offset);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dest,int x,int y,int w,int h,IntPtr src,int left,int top,uint op);
    struct CursorInfo { public int size,flags; public IntPtr icon; public Point pos; }
    struct IconInfo { public int type,x,y; public IntPtr mask,color; }
    [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll")] static extern bool GetIconInfo(IntPtr icon,out IconInfo info);
    [DllImport("user32.dll")] static extern bool DrawIconEx(IntPtr dc,int x,int y,IntPtr icon,int w,int h,int step,IntPtr brush,int flags);
    public readonly Stopwatch Clock=new Stopwatch();
    public volatile bool Stop,Paused;
    public string Warning="";
    public string FileName;
    readonly int fps;
    readonly Rectangle area;
    readonly bool system,mic;
    public Capture(Rectangle region,int rate,bool sound,bool input,string name) {
        area=region; fps=rate; system=sound; mic=input; FileName=name;
    }
    static Process Start(string args) {
        return Process.Start(new ProcessStartInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"ffmpeg.exe"),
            "-hide_banner -loglevel error "+args) {
            CreateNoWindow=true,UseShellExecute=false,RedirectStandardInput=true,RedirectStandardError=true
        });
    }
    string Encoder(string size) {
        foreach(string codec in new[]{"h264_nvenc -preset p4 -cq 19","h264_qsv -global_quality 20","h264_amf -quality speed"}) {
            using(var test=Start("-f lavfi -i color=s="+size+" -frames:v 1 -c:v "+codec+" -bf 0 -pix_fmt yuv420p -f null -")) {
                if(!test.WaitForExit(3500)) test.Kill();
                else if(test.ExitCode==0) return codec;
            }
        }
        return "libx264 -preset ultrafast -crf 18";
    }
    public static void Export(string input,string output) {
        // Keep the crash-recoverable fragments until the indexed MP4 is committed.
        string args="-nostdin -i \""+input+"\" -map 0:v:0 -map 0:a? -c copy -movflags +faststart -f mp4 \""+output+"\"";
        using(var process=Start(args)) {
            string errors=process.StandardError.ReadToEnd();
            process.WaitForExit();
            if(process.ExitCode!=0 || !File.Exists(output) || new FileInfo(output).Length==0)
                throw new IOException("无法生成 MP4 文件。\n"+errors);
        }
    }
    volatile int lastWrite=Environment.TickCount;
    volatile int written;
    volatile bool finished;
    void Audio(NamedPipeServerStream pipe,Sound a,Sound b,Process proc) {
        var pending=pipe.BeginWaitForConnection(null,null);
        while(!pending.AsyncWaitHandle.WaitOne(50)) if(proc.HasExited) return;
        pipe.EndWaitForConnection(pending);
        float[] mix=new float[96000/fps];
        byte[] bytes=new byte[mix.Length*4];
        int frame=0;
        while(true) {
            bool done=finished;
            // FFmpeg needs at least one complete 1024-sample packet before reading more video.
            int ready=done || Stop || Paused ? written : (int)(Clock.Elapsed.TotalSeconds*fps)-fps/5;
            if(frame>=Math.Max(ready,2)) {
                if(done || proc.HasExited) return;
                Thread.Sleep(4);
                continue;
            }
            Array.Clear(mix,0,mix.Length);
            if(a!=null) a.Mix(mix,(long)frame*mix.Length);
            if(b!=null) b.Mix(mix,(long)frame*mix.Length);
            if((a!=null && a.Failed)||(b!=null && b.Failed)) Warning="部分音频设备不可用，缺失的声音已用静音替代。";
            for(int i=0;i<mix.Length;i++) {
                float value=mix[i]*(a!=null && b!=null ? .5f : 1f);
                mix[i]=Math.Abs(value)<.0003f ? 0 : Math.Max(-.98f,Math.Min(.98f,value));
            }
            Buffer.BlockCopy(mix,0,bytes,0,bytes.Length);
            pipe.Write(bytes,0,bytes.Length);
            frame++;
        }
    }
    public void Run() {
        string size=area.Width+"x"+area.Height;
        int right=area.Width%2, bottom=area.Height%2;
        string encodedSize=(area.Width+right)+"x"+(area.Height+bottom);
        string codec=Encoder(encodedSize);
        string filter="";
        if(right+bottom>0) {
            filter="-vf pad="+(area.Width+right)+":"+(area.Height+bottom)+":0:0,fillborders=right="+right+
                ":bottom="+bottom+":mode=smear,format=yuv420p ";
        }
        string id=Guid.NewGuid().ToString("N");
        string audio=system||mic ? @"-thread_queue_size 64 -probesize 32 -analyzeduration 1 -f f32le -ar 48000 -ac 2 -i \\.\pipe\"+id+" " : "";
        string args="-thread_queue_size 4 -f rawvideo -pix_fmt bgra -s "+size+" -r "+fps+" -i pipe:0 "+
            audio+filter+"-c:v "+codec+" -bf 0 -pix_fmt yuv420p -g "+fps+" -c:a aac -b:a 192k -movflags +frag_keyframe+empty_moov+default_base_moof \""+FileName+"\"";
        using(var pipe=new NamedPipeServerStream(id,PipeDirection.Out,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous))
        using(var a=system ? new Sound(true,Clock) : null)
        using(var b=mic ? new Sound(false,Clock) : null)
        using(var proc=Start(args)) {
            var errors=proc.StandardError.ReadToEndAsync();
            Task sound=audio=="" ? Task.FromResult(0) : Task.Run(()=> { using(pipe) Audio(pipe,a,b,proc); });
            try {
                using(var stream=proc.StandardInput.BaseStream) {
                    using(var watchdog=new Timer(delegate {
                        if(Stop && !finished && Environment.TickCount-lastWrite>8000) {
                            try { if(!proc.HasExited) proc.Kill(); } catch(InvalidOperationException) {}
                        }
                    },null,12000,12000))
                    try { Frames(stream,sound); }
                    finally { Clock.Stop(); finished=true; }
                }
                if(!proc.WaitForExit(15000)) throw new IOException("编码器超时");
                if(proc.ExitCode!=0) throw new IOException(errors.Result);
                sound.GetAwaiter().GetResult();
            } finally {
                if(!proc.HasExited && !proc.WaitForExit(3000)) proc.Kill();
            }
        }
    }
    void Frames(Stream output,Task sound) {
        int w=area.Width,h=area.Height;
        byte[] frame=new byte[checked(w*h*4)];
        var screen=GetDC(IntPtr.Zero);
        var dc=CreateCompatibleDC(screen);
        IntPtr pixels;
        var bitmap=CreateDIBSection(screen,new[]{40,w,-h,2097153,0,0,0,0,0,0,0},0,out pixels,IntPtr.Zero,0);
        var previous=SelectObject(dc,bitmap);
        var disk=new DriveInfo(Path.GetPathRoot(FileName));
        try {
            if(pixels==IntPtr.Zero) throw new IOException("无法分配画面缓冲区");
            Clock.Start();
            do {
                if(Paused && written>0) {
                    Clock.Stop();
                    Thread.Sleep(10);
                    continue;
                }
                Clock.Start();
                double delta=Clock.Elapsed.TotalSeconds*fps-written;
                if(delta<0) { Thread.Sleep(1); continue; }
                if(sound.IsFaulted) sound.GetAwaiter().GetResult();
                if(written%fps==0 && disk.AvailableFreeSpace<134217728) {
                    Warning="临时磁盘空间不足，已提前停止。";
                    break;
                }
                if(!BitBlt(dc,0,0,w,h,screen,area.Left,area.Top,0x40CC0020)) throw new IOException("桌面捕获中断");
                var cursor=new CursorInfo{size=Marshal.SizeOf(typeof(CursorInfo))};
                IconInfo icon;
                if(GetCursorInfo(ref cursor) && cursor.flags==1 && GetIconInfo(cursor.icon,out icon)) {
                    DrawIconEx(dc,cursor.pos.X-area.X-icon.x,cursor.pos.Y-area.Y-icon.y,cursor.icon,0,0,0,IntPtr.Zero,3);
                    DeleteObject(icon.mask);
                    if(icon.color!=IntPtr.Zero) DeleteObject(icon.color);
                }
                GdiFlush();
                Marshal.Copy(pixels,frame,0,frame.Length);
                lastWrite=Environment.TickCount;
                output.Write(frame,0,frame.Length);
                written++;
            } while(!Stop);
        } finally {
            SelectObject(dc,previous);
            DeleteObject(bitmap);
            DeleteDC(dc);
            ReleaseDC(IntPtr.Zero,screen);
        }
    }
}
