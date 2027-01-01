using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.Win32;
using Forms=System.Windows.Forms;
using P=System.Drawing.Point;
using R=System.Drawing.Rectangle;

class App : Window {
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr hwnd,uint value);
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hwnd,int id,int mod,int key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd,int id);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd,IntPtr after,int x,int y,int w,int h,int flags);
    [DllImport("user32.dll")] static extern int GetDoubleClickTime();
    [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(P point,int flags);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor,int type,out uint x,out uint y);
    static double Scale(P p) {
        uint x,y;
        GetDpiForMonitor(MonitorFromPoint(p,2),0,out x,out y);
        return x==0 ? 1 : x/96.0;
    }
    static P MousePos { get { return Forms.Cursor.Position; } }
    static P Offset(P p,int x,int y) { return new P(p.X+x,p.Y+y); }
    static int Round(double n) { return (int)Math.Round(n); }
    static P Fit(P p,int w,int h) {
        var r=Forms.Screen.FromPoint(p).WorkingArea;
        double s=Scale(p);
        return new P(Math.Max(r.Left+Round(w*s),Math.Min(r.Right-Round(w*s),p.X)),
            Math.Max(r.Top+Round(h*s),Math.Min(r.Bottom-Round(h*s),p.Y)));
    }
    enum Mode { Idle,Selecting,Recording,Paused,Stopping,Saving }
    Mode mode;
    Capture capture;
    bool system=true,mic,ball,bar,left,drag,wasBall,exitAfter;
    int fps=30,pressed,hover;
    P mainPos,ballPos,down,origin,anchor;
    IntPtr handle;
    string folder=Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
    static readonly string root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"LightRec");
    static readonly string config=Path.Combine(root,"settings");
    readonly DispatcherTimer click=new DispatcherTimer();
    readonly Stopwatch time=Stopwatch.StartNew();
    bool transitioning;
    R surface;
    double lastDraw;
    double compact,extension,zoom=1,fromCompact,fromBar,fromZoom=1,start,zoomStart,duration,zoomDuration=1;
    bool ticking;
    bool Active { get { return mode==Mode.Recording || mode==Mode.Paused; } }
    static readonly Brush ink=ColorBrush(37,37,37),gray=ColorBrush(146,146,146),red=ColorBrush(255,59,48);
    static Brush ColorBrush(byte r,byte g,byte b) {
        var brush=new SolidColorBrush(Color.FromRgb(r,g,b)); brush.Freeze(); return brush;
    }
    const int RevealMessage=0x8000+431;
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int processId);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd,int message,IntPtr w,IntPtr l);
    delegate bool VisitWindow(IntPtr hwnd,IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(VisitWindow callback,IntPtr data);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd,out int pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    static void FindRunningWindow() {
        using(var current=Process.GetCurrentProcess()) {
            foreach(var other in Process.GetProcessesByName(current.ProcessName)) {
                using(other) {
                    try {
                        if(other.Id==current.Id || other.SessionId!=current.SessionId) continue;
                        AllowSetForegroundWindow(other.Id);
                        other.WaitForInputIdle(1200);
                        other.Refresh();
                        var hwnd=other.MainWindowHandle;
                        if(hwnd==IntPtr.Zero) {
                            EnumWindows(delegate(IntPtr window,IntPtr data) {
                                int pid;
                                GetWindowThreadProcessId(window,out pid);
                                if(pid!=other.Id || !IsWindowVisible(window)) return true;
                                hwnd=window;
                                return false;
                            },IntPtr.Zero);
                        }
                        if(hwnd==IntPtr.Zero) continue;
                        SetForegroundWindow(hwnd);
                        PostMessage(hwnd,RevealMessage,IntPtr.Zero,IntPtr.Zero);
                    } catch(InvalidOperationException) {}
                    catch(System.ComponentModel.Win32Exception) {}
                }
            }
        }
    }
    void BringForward() {
        if(WindowState==WindowState.Minimized) WindowState=WindowState.Normal;
        if(!IsVisible) Show();
        mainPos=Fit(mainPos,160,120);
        if(ball) Morph(false);
        else if(!transitioning) {
            Place();
            Topmost=true;
        }
        Activate();
        SetForegroundWindow(handle);
    }
    [STAThread] static void Main() {
        using(var mutex=new System.Threading.Mutex(false,"Local\\LightRecDesktop")) {
            try { if(!mutex.WaitOne(0)) { FindRunningWindow(); return; } } catch(System.Threading.AbandonedMutexException) {}
            Directory.CreateDirectory(root);
            var app=new Application();
            app.Run(new App());
        }
    }
    void Remember() {
        try { File.WriteAllLines(config,new[]{system.ToString(),mic.ToString(),fps.ToString(),ballPos.X.ToString(),ballPos.Y.ToString(),folder,motion.ToString()}); }
        catch(IOException) {}
    }
    public App() {
        Title="轻录";
        Topmost=true;

        WindowStyle=WindowStyle.None; ResizeMode=ResizeMode.NoResize;
        AllowsTransparency=true; Background=null;
        Width=360; Height=280;
        var screen=Forms.Screen.FromPoint(MousePos).WorkingArea;
        mainPos=Fit(new P(screen.Left+screen.Width/2,screen.Top+screen.Height/2),160,120);
        ballPos=new P(screen.Right-60,screen.Top+screen.Height/3);
        try {
            var lines=File.ReadAllLines(config);
            system=bool.Parse(lines[0]); mic=bool.Parse(lines[1]); fps=lines[2]=="60"?60:30;
            ballPos=new P(int.Parse(lines[3]),int.Parse(lines[4]));
            if(Directory.Exists(lines[5])) folder=lines[5];
            if(lines.Length>6) motion=lines[6]!="False";
        } catch {}
        ballPos=Fit(ballPos,28,28);
        hint.PlacementTarget=this;
        hint.Opened+=delegate {
            var source=PresentationSource.FromVisual(hint) as HwndSource;
            if(source!=null) {
                var p=hint.PointToScreen(new Point(0,0));
                double scale=VisualTreeHelper.GetDpi(hint).DpiScaleX;
                var box=new R((int)p.X,(int)p.Y,Round(hint.ActualWidth*scale)+4,Round(hint.ActualHeight*scale)+4);
                SetWindowDisplayAffinity(source.Handle,Active && recordingArea.IntersectsWith(box)?17u:0u);
            }
        };
        hintDelay.Tick+=delegate {
            hintDelay.Stop();
            if(!IsVisible || !IsMouseOver || IsMouseCaptured || transitioning) return;
            hint.Content=HintText(hover);
            hint.IsOpen=hint.Content!=null;
        };
        click.Interval=TimeSpan.FromMilliseconds(Math.Min(90,GetDoubleClickTime()));
        click.Tick+=delegate { click.Stop(); if(ball) ToggleBar(); };
        SourceInitialized+=delegate {
            var source=(HwndSource)PresentationSource.FromVisual(this);
            handle=source.Handle;
            source.AddHook(Hook);
            Place();

            foreach(int n in new[]{9,10}) if(!RegisterHotKey(handle,n,16384,111+n))
                MessageBox.Show("F"+n+" 已被占用，请使用窗口按钮。");
        };
        Loaded+=async delegate {
            Place();
            foreach(string file in Directory.GetFiles(root,"*.mp4")) {
                if(new FileInfo(file).Length>0) await Save(file);
                else File.Delete(file);
            }
        };
        Closing+=(o,e)=>{
            if(mode!=Mode.Idle) {
                e.Cancel=true;
                if(Active) { exitAfter=true; Dispatcher.BeginInvoke(new Action(Stop)); }
                else if(mode==Mode.Selecting) Cancel();
            }
        };
        Closed+=delegate {
            Remember();
            SystemEvents.DisplaySettingsChanged-=Changed;
            CompositionTarget.Rendering-=Tick;
        };
        SystemEvents.DisplaySettingsChanged+=Changed;
        PreviewKeyDown+=(o,e)=>{ if(e.Key==Key.Escape && mode==Mode.Selecting) Cancel(); };
    }
    void Changed(object sender,EventArgs e) {
        Dispatcher.BeginInvoke(new Action(delegate {
            if(Active) Stop();
            if(mode==Mode.Selecting) Cancel();
            mainPos=Fit(mainPos,160,120); ballPos=Fit(ballPos,28,28); Place();
        }));
    }
    IntPtr Hook(IntPtr hwnd,int msg,IntPtr id,IntPtr param,ref bool handled) {
        if(msg==RevealMessage && (mode==Mode.Idle || Active)) {
            handled=true;
            BringForward();
        }
        if(msg==786) {
            handled=true;
            if(id.ToInt32()==9) ActionRecord();
            if(id.ToInt32()==10) Pause();
            if(id.ToInt32()==27 && mode==Mode.Selecting) Cancel();
        }
        return IntPtr.Zero;
    }
    double pauseMix,pauseFrom,pauseStart;
    bool motion=true,finishing;

    bool RecordingControls { get { return Active || finishing; } }
    void Fade(Window win,double target,int ms) {
        var fade=new System.Windows.Media.Animation.DoubleAnimation(win.Opacity,target,
            TimeSpan.FromMilliseconds(motion?ms:0));
        fade.EasingFunction=new System.Windows.Media.Animation.CubicEase { EasingMode=System.Windows.Media.Animation.EasingMode.EaseOut };
        win.BeginAnimation(OpacityProperty,fade);
    }
    void Animate(double ms,double delay=0) {
        ClearHint();
        fromCompact=compact; fromBar=extension;
        start=-1; startDelay=motion?delay:0;
        duration=motion?ms:0;
        transitioning=true;
        Wake();
    }
    void Wake() {
        if(!ticking) { ticking=true; CompositionTarget.Rendering+=Tick; }
        InvalidateVisual();
    }
    double startDelay;
    void Morph(bool small,double delay=0) {
        click.Stop(); ball=small; bar=false;
        Topmost=true;
        Animate(small?395:425,delay);
    }
    void ToggleBar() {
        if(!bar && !Active) left=Forms.Screen.FromPoint(ballPos).WorkingArea.Right-ballPos.X<100*Scale(ballPos);
        bar=!bar;
        Animate(bar?340:265);
    }
    void Feedback() {
        fromZoom=zoom; zoomStart=time.Elapsed.TotalMilliseconds;
        zoomDuration=pressed==7?72:pressed==1?85:hover==1?135:180;
        Wake();
    }
    // Normalized critical damping gives a quick launch and a soft, exact stop.
    static double Spring(double progress,double response) {
        if(progress<=0) return 0;
        if(progress>=1) return 1;
        double x=response*progress;
        return (1-(1+x)*Math.Exp(-x))/(1-(1+response)*Math.Exp(-response));
    }
    // A small lead keeps the panel compact while it travels across the screen.
    static double PanelScale(double travel) {
        return travel+.32*travel*(1-travel);
    }
    static double Reveal(double fraction,double threshold) {
        double u=Math.Max(0,Math.Min(1,(fraction-threshold)/(1-threshold)));
        return u*u*(3-2*u);
    }
    void Tick(object sender,EventArgs args) {
        double now=time.Elapsed.TotalMilliseconds;
        double blend=motion?Spring((now-pauseStart)/180,6.4):1;
        pauseMix=pauseFrom+((mode==Mode.Paused?1:0)-pauseFrom)*blend;
        if(!transitioning && now-zoomStart>zoomDuration && mode==Mode.Recording && ball && now-lastDraw<16) return;
        lastDraw=now;
        if(start<0) start=now+startDelay;
        double progress=duration==0?1:Math.Max(0,Math.Min(1,(now-start)/duration));
        bool stripOnly=ball && fromCompact==1;
        double response=stripOnly?7.4:ball?7.1:6.6;
        double t=Spring(progress,response);
        double z=motion?Spring((now-zoomStart)/zoomDuration,6.2):1;
        double targetZoom=1;
        if(pressed==7 && !drag) targetZoom=.91;
        else if(pressed==1) targetZoom=.94;
        else if(hover==1 && !ball) targetZoom=1.025;
        zoom=fromZoom+(targetZoom-fromZoom)*z;
        double c=t==1?(ball?1:0):fromCompact+((ball?1:0)-fromCompact)*t;
        double b=t==1?(bar?1:0):fromBar+((bar?1:0)-fromBar)*t;
        if(transitioning && (c!=compact || b!=extension)) {
            compact=c; extension=b;
        }
        if(transitioning && RecordingControls) {
            var frame=Bounds(compact,extension);
            Exclude(recordingArea.IntersectsWith(frame) || recordingArea.IntersectsWith(previousFrame));
            previousFrame=frame;
        }
        if(t==1 && transitioning) {
            // Commit native geometry outside the rendering callback to avoid a clipped frame.
            if(!settling) {
                settling=true;
                Dispatcher.BeginInvoke(DispatcherPriority.Normal,new Action(Settle));
            }
        }
        InvalidateVisual();
        if(t==1 && z==1 && blend==1 && !(mode==Mode.Recording && (bar || (ball && motion)))) {
            CompositionTarget.Rendering-=Tick; ticking=false;
        }
    }

    bool settling;
    void Settle() {
        settling=false;
        if(!transitioning || compact!=(ball?1:0) || extension!=(bar?1:0)) return;
        transitioning=false;
        Exclude(RecordingControls && recordingArea.IntersectsWith(Bounds(compact,extension)));
        if(IsMouseOver) { hover=Hit(Mouse.GetPosition(this)); UpdateHint(); }
        else hover=0;
        if(!ball && IsVisible && IsActive) SetForegroundWindow(handle);
    }
    double Extra { get { return extension*(RecordingControls?180:56); } }
    R Bounds(double k,double expand) {
        double extra=expand*(RecordingControls?180:56);
        var center=new P(Round(mainPos.X*(1-k)+ballPos.X*k),Round(mainPos.Y*(1-k)+ballPos.Y*k));
        double s=Scale(center);
        k=PanelScale(k);
        int w=Round((360-268*k+extra)*s),h=Round((280-188*k)*s);
        return new R(center.X-w/2+Round((left?-1:1)*extra*s/2),center.Y-h/2,w,h);
    }
    void Place() {
        // WPF may hide a layered HWND when its taskbar style changes. Keep its
        // style and bounds stable throughout both morphs, even at the endpoints.
        var dock=Bounds(1,0);
        dock.Inflate(Round(181*Scale(ballPos)),0);
        var next=R.Union(Bounds(0,0),dock);
        var visible=Bounds(compact,extension);
        bool overlap=RecordingControls && recordingArea.IntersectsWith(visible);
        if(overlap) Exclude(true);
        if(next!=surface) {
            surface=next;
            InvalidateVisual();
            SetWindowPos(handle,IntPtr.Zero,next.X,next.Y,next.Width,next.Height,20);
        }
        if(!overlap) Exclude(false);
        previousFrame=visible;
        InvalidateVisual();
    }
    static readonly System.Collections.Generic.Dictionary<string,Geometry> shapes=new System.Collections.Generic.Dictionary<string,Geometry>();
    static Geometry Shape(string path) {
        Geometry shape;
        if(!shapes.TryGetValue(path,out shape)) {
            shape=Geometry.Parse(path);
            shape.Freeze();
            shapes.Add(path,shape);
        }
        return shape;
    }
    static void Glyph(DrawingContext d,double x,double y,string path,Brush brush) {
        d.PushTransform(new TranslateTransform(x-12,y-12));
        var pen=new Pen(brush,1.75){StartLineCap=PenLineCap.Round,EndLineCap=PenLineCap.Round,LineJoin=PenLineJoin.Round};
        d.DrawGeometry(null,pen,Shape(path)); d.Pop();
    }
    protected override void OnRender(DrawingContext d) {
        base.OnRender(d);
        double k=PanelScale(compact),r=18+8*Reveal(k,0);
        var current=Bounds(compact,extension);
        double scale=VisualTreeHelper.GetDpi(this).DpiScaleX;
        double w=current.Width/scale,h=current.Height/scale;
        d.PushTransform(new TranslateTransform((current.Left-surface.Left)/scale,(current.Top-surface.Top)/scale));
        double x=w/2+(left?1:-1)*Extra/2,y=h/2;
        double cy=y-13*(1-k);
        double pressScale=ball && k==1?1+(zoom-1)*.6*(1-extension):1;
        d.PushTransform(new ScaleTransform(pressScale,pressScale,x,y));
        Rect box=new Rect(20,20,Math.Max(1,w-40),Math.Max(1,h-40));
        for(int i=14;i>0;i--) {
            Rect shadow=box; shadow.Inflate(i*.85,i*.85); shadow.Offset(0,3);
            d.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb((byte)(i<5?4:1),0,0,0)),null,shadow,r+i*.85,r+i*.85);
        }
        d.DrawRoundedRectangle(Brushes.White,new Pen(new SolidColorBrush(Color.FromArgb(20,0,0,0)),1),box,r,r);
        if(k<.5) {
            d.PushOpacity(1-Reveal(2*k,0));
            if(hover>=2 && hover<=5) {
                double hx=hover==2?92:hover==3?132:hover==4?-28:28;
                d.DrawRoundedRectangle(Brushes.WhiteSmoke,null,new Rect(x+hx-17,y+(hover<4?-113:47),34,34),8,8);
            }
            Glyph(d,x+92,y-96,"M6,12 H18",ink);
            Glyph(d,x+132,y-96,"M7,7 L17,17 M17,7 L7,17",ink);
            Glyph(d,x-28,y+64,"M3,9 H7 L12,5 V19 L7,15 H3 Z M16,9 Q19,12 16,15 M19,6 Q25,12 19,18",system?ink:gray);
            Glyph(d,x+28,y+64,"M9,6 A3,3 0 0 1 15,6 V12 A3,3 0 0 1 9,12 Z M5,11 A7,7 0 0 0 19,11 M12,18 V21 M9,21 H15",mic?ink:gray);
            if(!system) Slash(d,x-28,y+64);
            if(!mic) Slash(d,x+28,y+64);
            d.Pop();
        }
        double radius=(41-33*PanelScale(k))*zoom;
        if(mode==Mode.Recording && motion)
            radius*=1+k*.03*(1-Math.Cos(time.Elapsed.TotalSeconds*Math.PI/1.2));
        d.DrawEllipse(red,null,new Point(x,cy),radius,radius);
        if(k<.5) {
            d.PushOpacity(1-Reveal(2*k,0));
            d.PushTransform(new TranslateTransform(x,cy));
            d.PushTransform(new ScaleTransform(zoom,zoom));
            double showPause=RecordingControls?1-pauseMix:0;
            d.PushOpacity(showPause);
            foreach(int dx in new[]{-10,4}) d.DrawRoundedRectangle(Brushes.White,null,new Rect(dx,-13,6,26),2,2);
            d.Pop();
            d.PushOpacity(1-showPause);
            d.DrawGeometry(Brushes.White,null,Shape("M -8,-13 Q -8,-16 -5,-14 L 15,-2 Q 18,0 15,2 L -5,14 Q -8,16 -8,13 Z"));
            d.Pop();
            d.Pop(); d.Pop();
            if(RecordingControls) {
                d.DrawRoundedRectangle(hover==8?Brushes.Gainsboro:Brushes.WhiteSmoke,null,new Rect(x+62,cy-18,36,36),18,18);
                d.DrawRoundedRectangle(ink,null,new Rect(x+73,cy-7,14,14),3,3);
            }
            d.Pop();
        }
        if(pauseMix>0 && k>.85) {
            d.PushOpacity(pauseMix);
            foreach(int dx in new[]{-3,1}) d.DrawRectangle(Brushes.White,null,new Rect(x+dx,cy-4,2,8));
            d.Pop();
        }
        if(extension>0) {
            double direction=left?-1:1;
            double slide=1-Reveal(extension,0);
            if(RecordingControls) {
                double showTime=Reveal(extension,.42);
                d.PushOpacity(showTime);
                var label=new FormattedText(capture.Clock.Elapsed.ToString(@"hh\:mm\:ss"),System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,new Typeface("Segoe UI"),15,ink,scale);
                d.DrawText(label,new Point(x+direction*(70-28*slide)-label.Width/2,y-label.Height/2));
                d.Pop();
                double pauseX=x+direction*(125-42*slide);
                d.PushOpacity(Reveal(extension,.64));
                d.PushOpacity(pauseMix);
                Glyph(d,pauseX,y,"M7,5 L18,12 L7,19 Z",ink);
                d.Pop(); d.PushOpacity(1-pauseMix);
                Glyph(d,pauseX,y,"M9,6 V18 M15,6 V18",ink);
                d.Pop(); d.Pop();
                d.PushOpacity(Reveal(extension,.81));
                d.DrawRoundedRectangle(red,null,new Rect(x+direction*(161-48*slide)-7,y-7,14,14),3,3);
                d.Pop();
            } else {
                d.PushOpacity(Reveal(extension,.43));
                Glyph(d,x+direction*(51-18*slide),y,"M7,5 L18,12 L7,19 Z",ink);
                d.Pop();
            }
        }
        d.Pop(); d.Pop();
    }
    static void Slash(DrawingContext d,double x,double y) {
        d.DrawLine(new Pen(Brushes.White,4),new Point(x-9,y-9),new Point(x+9,y+9));
        Glyph(d,x,y,"M3,3 L21,21",gray);
    }
    int Hit(Point p) {
        double scale=VisualTreeHelper.GetDpi(this).DpiScaleX;
        double dx=p.X-(mainPos.X-surface.Left)/scale,dy=p.Y-(mainPos.Y-surface.Top)/scale;
        if(ball) {
            double u=(p.X-(ballPos.X-surface.Left)/scale)*(left?-1:1);
            if(u>28 && extension>0) {
                if(!bar || extension<.78) return 0;
                if(!Active) return 1;
                if(u>143) return extension>.90?1:0;
                return u>105?6:9;
            }
            return 7;
        }
        if(Active && Math.Abs(dx-80)<20 && Math.Abs(dy+13)<20) return 8;
        if(dy< -76 && dx>72) return dx>112?3:2;
        if(Math.Abs(dy-64)<21 && Math.Abs(dx)<50) return dx<0?4:5;
        return dx*dx+(dy+13)*(dy+13)<1764?1:0;
    }
    readonly DispatcherTimer hintDelay=new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(380) };
    readonly ToolTip hint=new ToolTip { Placement=System.Windows.Controls.Primitives.PlacementMode.Mouse, FontFamily=new FontFamily("Microsoft YaHei UI"), FontSize=12, Padding=new Thickness(9,5,9,5) };
    string HintText(int n) {
        string pause=mode==Mode.Paused?"继续录制 (F10)":"暂停录制 (F10)";
        switch(n) {
            case 1: return !Active?"选择录制区域 (F9)":ball?"停止并保存 (F9)":pause;
            case 2: return "缩成悬浮球";
            case 3: return Active?"停止、保存并退出":"关闭";
            case 4: return Active?(system?"系统声音已开启":"系统声音已关闭"):(system?"关闭系统声音":"开启系统声音");
            case 5: return Active?(mic?"麦克风已开启":"麦克风已关闭"):(mic?"关闭麦克风":"开启麦克风");
            case 6: return pause;
            case 7: return (bar?"单击收起":"单击展开")+"控制条 · 双击恢复主窗口\n拖动移动 · 右键打开菜单";
            case 9: return mode==Mode.Paused?"已暂停 · 计时已停止":"录制时长 · 不含暂停时间";
            case 8: return "停止并保存 (F9)";
            default: return null;
        }
    }
    void ClearHint() {
        hintDelay.Stop();
        hint.IsOpen=false;
    }
    void UpdateHint() {
        ClearHint();
        if(hover!=0 && !IsMouseCaptured && !transitioning && IsVisible) hintDelay.Start();
    }
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) {
        if(finishing) return;
        ClearHint();
        pressed=Hit(e.GetPosition(this)); drag=false; down=MousePos; origin=ball?ballPos:mainPos;
        if(transitioning && fromCompact!=(ball?1:0)) {
            pressed=0;
            Morph(!ball);
            return;
        }
        if(pressed==7) {
            click.Stop();
            if(e.ClickCount%2==0) { pressed=0; Feedback(); BringForward(); return; }
        }
        CaptureMouse(); Feedback();
    }
    protected override void OnMouseMove(MouseEventArgs e) {
        if(IsMouseCaptured && (pressed==7 || pressed==0)) {
            int dx=MousePos.X-down.X,dy=MousePos.Y-down.Y;
            if(!drag && Math.Abs(dx)+Math.Abs(dy)<5) return;
            if(transitioning && compact<1) return;
            if(transitioning) extension=fromBar=bar?1:0;
            transitioning=false;
            if(!drag) { drag=true; Feedback(); }
            if(ball) {
                ballPos=Fit(Offset(origin,dx,dy),34,34);
                if(bar) {
                    var work=Forms.Screen.FromPoint(ballPos).WorkingArea;
                    int span=Round((26+Extra)*Scale(ballPos));
                    if((left && ballPos.X-span<work.Left) || (!left && ballPos.X+span>work.Right)) {
                        left=!left;
                    }
                }
            }
            else mainPos=Fit(Offset(origin,dx,dy),160,120);
            Place(); InvalidateVisual(); return;
        }
        int n=Hit(e.GetPosition(this));
        if(n==hover) {
            if(!hint.IsOpen && !hintDelay.IsEnabled && !click.IsEnabled) UpdateHint();
            return;
        }
        hover=n; Cursor=n==0?Cursors.Arrow:Cursors.Hand;
        UpdateHint();
        Feedback();
    }
    protected override void OnMouseLeave(MouseEventArgs e) { hover=0; ClearHint(); Feedback(); }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) {
        if(!IsMouseCaptured) return;
        ReleaseMouseCapture();
        int n=pressed; pressed=0; Feedback();
        if(drag) {
            if(ball && Active) {
                PositionBall(recordingArea);
                transitioning=false;
                extension=fromBar=bar?1:0;
                Place();
            }
            Remember();
            return;
        }
        if(n!=Hit(e.GetPosition(this))) return;
        if(n==1 && Active && !ball) Pause();
        else if(n==1 || n==8) ActionRecord();
        if(n==2) Morph(true);
        if(n==3) Close();
        if((n==4 || n==5) && mode==Mode.Idle) {
            if(n==4) system=!system; else mic=!mic;
            UpdateHint(); Remember(); InvalidateVisual();
        }
        if(n==6) Pause();
        if(n==7) click.Start();
        if(n==9 || (Active && (n==4 || n==5))) UpdateHint();
    }
    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e) {
        ClearHint();
        if(!ball || transitioning || finishing) return;
        click.Stop();
        var menu=new ContextMenu{FontFamily=new FontFamily("Microsoft YaHei UI"),FontSize=13};
        foreach(int rate in new[]{30,60}) {
            int value=rate;
            var item=new MenuItem{Header=rate+" FPS",IsChecked=fps==rate,IsEnabled=!Active};
            item.Click+=delegate { fps=value; Remember(); };
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var animations=new MenuItem{Header="界面动画",IsCheckable=true,IsChecked=motion};
        animations.Click+=delegate { motion=animations.IsChecked; Remember(); Wake(); };
        menu.Items.Add(animations);
        var restore=new MenuItem{Header="恢复主窗口"};
        restore.Click+=delegate { BringForward(); };
        menu.Items.Add(restore);
        var quit=new MenuItem{Header="退出"};
        quit.Click+=delegate { Close(); };
        menu.Items.Add(quit);
        menu.Opened+=delegate { if(Active) SetWindowDisplayAffinity(((HwndSource)PresentationSource.FromVisual(menu)).Handle,17); };
        menu.IsOpen=true;
    }
    R recordingArea,previousFrame;
    bool excluded;
    void Exclude(bool value) {
        if(value!=excluded && SetWindowDisplayAffinity(handle,value?17u:0u)) excluded=value;
    }
    static int Clamp(int value,int min,int max) {
        return Math.Max(min,Math.Min(max,value));
    }
    // Reserve room for the expanded strip as well as the circle. A single
    // layered HWND is excluded as a whole when any of it enters the capture.
    void PositionBall(R region) {
        P preferred=ballPos;
        var screen=Forms.Screen.FromPoint(preferred);
        R work=screen.WorkingArea;
        double scale=Scale(preferred);
        int radius=Round(47*scale), strip=Round(180*scale);
        int inset=Round(34*scale);
        double best=double.MaxValue;
        foreach(int extra in new[]{strip,0}) {
            foreach(bool towardLeft in new[]{false,true}) {
                int l=radius+(towardLeft?extra:0), r=radius+(towardLeft?0:extra);
                int minX=work.Left+inset+(towardLeft?extra:0);
                int maxX=work.Right-inset-(towardLeft?0:extra);
                int minY=work.Top+inset, maxY=work.Bottom-inset;
                if(minX>maxX || minY>maxY) continue;
                foreach(int x in new[]{preferred.X,region.Left-r,region.Right+l})
                foreach(int y in new[]{preferred.Y,region.Top-radius,region.Bottom+radius}) {
                    var candidate=new P(Clamp(x,minX,maxX),Clamp(y,minY,maxY));
                    var area=new R(candidate.X-l,candidate.Y-radius,l+r,2*radius);
                    if(area.IntersectsWith(region)) continue;
                    double dx=candidate.X-preferred.X,dy=candidate.Y-preferred.Y;
                    double score=dx*dx+dy*dy;
                    if(score>=best) continue;
                    best=score;
                    ballPos=candidate;
                    left=towardLeft;
                }
            }
            if(best<double.MaxValue) return;
        }
        ballPos=Fit(preferred,34,34);
        left=work.Right-ballPos.X<Round(220*scale);
    }
    Window overlay;
    void ActionRecord() {
        if(Active) { Stop(); return; }
        if(mode!=Mode.Idle) return;
        transitioning=false;
        compact=fromCompact=ball?1:0;
        extension=fromBar=0; bar=false;
        IsHitTestVisible=false; ClearHint(); mode=Mode.Selecting; wasBall=ball; click.Stop(); Fade(this,0,140);
        var bounds=Forms.SystemInformation.VirtualScreen;
        var canvas=new Canvas{Background=Brushes.Transparent};
        var mask=new System.Windows.Shapes.Path{Fill=new SolidColorBrush(Color.FromArgb(75,0,0,0)),Stroke=Brushes.White,StrokeThickness=1};
        var label=new TextBlock{Background=ink,Foreground=Brushes.White,FontSize=14,Padding=new Thickness(8,3,8,3)};
        canvas.Children.Add(mask); canvas.Children.Add(label);
        overlay=new Window{WindowStyle=WindowStyle.None,AllowsTransparency=true,ShowInTaskbar=false,Topmost=true,
            ResizeMode=ResizeMode.NoResize,Background=Brushes.Transparent,Content=canvas,Cursor=Cursors.Cross,Width=100,Height=100};
        overlay.SourceInitialized+=delegate {
            var hwnd=new WindowInteropHelper(overlay).Handle;
            SetWindowPos(hwnd,IntPtr.Zero,bounds.X,bounds.Y,bounds.Width,bounds.Height,20);

        };
        overlay.KeyDown+=(o,e)=>{ if(e.Key==Key.Escape) Cancel(); };
        RegisterHotKey(handle,27,16384,27);
        canvas.SizeChanged+=delegate { mask.Data=new RectangleGeometry(new Rect(canvas.RenderSize)); };
        canvas.MouseLeftButtonDown+=delegate { anchor=MousePos; canvas.CaptureMouse(); };
        canvas.MouseMove+=delegate {
            if(!canvas.IsMouseCaptured) return;
            R rect=Selection();
            var p=canvas.PointFromScreen(new Point(rect.X,rect.Y));
            var q=canvas.PointFromScreen(new Point(rect.Right,rect.Bottom));
            mask.Data=new CombinedGeometry(GeometryCombineMode.Exclude,new RectangleGeometry(new Rect(canvas.RenderSize)),new RectangleGeometry(new Rect(p,q)));
            label.Text=rect.Width+" × "+rect.Height;
            Canvas.SetLeft(label,Math.Max(0,Math.Min(canvas.ActualWidth-124,q.X-108)));
            Canvas.SetTop(label,q.Y+38<canvas.ActualHeight?q.Y+6:q.Y-34);
        };
        canvas.MouseLeftButtonUp+=delegate {
            if(!canvas.IsMouseCaptured) return;
            R rect=Selection();
            if(rect.Width<2 || rect.Height<2) { Cancel(); return; }
            EndSelection(); Record(rect);
        };
        overlay.Closing+=(o,e)=>{ if(mode==Mode.Selecting) { e.Cancel=true; Dispatcher.BeginInvoke(new Action(Cancel)); } };
        overlay.Opacity=0; overlay.Show(); overlay.Activate(); Fade(overlay,1,150);
    }
    R Selection() {
        var p=MousePos;
        return R.FromLTRB(Math.Min(p.X,anchor.X),Math.Min(p.Y,anchor.Y),Math.Max(p.X,anchor.X),Math.Max(p.Y,anchor.Y));
    }
    void EndSelection() {
        mode=Mode.Idle;
        IsHitTestVisible=true; UnregisterHotKey(handle,27);
        overlay.Close(); overlay=null;
    }
    void Cancel() {
        if(mode!=Mode.Selecting) return;
        EndSelection(); Restore(wasBall); Fade(this,1,170); Activate();
    }
    void Pause() {
        if(!Active) return;
        pauseFrom=pauseMix; pauseStart=time.Elapsed.TotalMilliseconds;
        capture.Paused=!capture.Paused;
        mode=capture.Paused?Mode.Paused:Mode.Recording; UpdateHint(); Wake();
    }
    void Stop() {
        ClearHint(); click.Stop(); finishing=true;
        mode=Mode.Stopping; capture.Stop=true;
        Fade(this,0,150);
    }
    void Restore(bool small) {
         transitioning=false; bar=false; extension=fromBar=0; ball=small; compact=fromCompact=small?1:0;
        Topmost=true; Place(); Show();
        if(Active && recordingArea.IntersectsWith(Bounds(compact,extension)) && !excluded) MessageBox.Show("当前系统无法排除录屏窗口，请将控件移出选区。");
        Wake();
    }
    async void Record(R rect) {
        string file=Path.Combine(root,Guid.NewGuid()+".mp4");
        capture=new Capture(rect,fps,system,mic,file);
        mode=Mode.Recording;
        recordingArea=rect;
        PositionBall(rect);
        pauseMix=pauseFrom=0;
        hover=pressed=0; zoom=fromZoom=1;
        Restore(false);
        Morph(true,150);
        UpdateLayout();
        Fade(this,1,105);
        try { await Task.Run(()=>capture.Run()); }
        catch(Exception ex) { capture.Warning="录制中断。"+ex.Message; }
        ClearHint();
        if(!finishing) { finishing=true; mode=Mode.Stopping; Fade(this,0,140); }
        if(motion && Opacity>0) await Task.Delay(155);
        mode=Mode.Saving;
        Hide(); finishing=false; 
        if(capture.Warning!="") MessageBox.Show(capture.Warning,"轻录");
        if(File.Exists(file) && new FileInfo(file).Length>0) await Save(file);
        else { File.Delete(file); MessageBox.Show("未生成影片，请检查编码器及磁盘空间。"); }
        mode=Mode.Idle;
        if(exitAfter) Close();
        else {
            pauseMix=pauseFrom=0;
            Restore(ball); Fade(this,1,180);
            if(ball!=wasBall) Morph(wasBall);
        }
    }
    async Task Save(string file) {
        mode=Mode.Saving;
        while(true) {
            var dialog=new SaveFileDialog{Filter="MP4 视频|*.mp4",InitialDirectory=folder,DefaultExt=".mp4",
                FileName="录屏_"+File.GetCreationTime(file).ToString("yyyy-MM-dd_HHmmss")+".mp4"};
            try {
                if(dialog.ShowDialog()==true) {
                    string target=dialog.FileName;
                    if(string.Equals(target,file,StringComparison.OrdinalIgnoreCase)) continue;
                    string stage=target+"."+Guid.NewGuid()+".tmp";
                    try {
                        await Task.Run(()=>Capture.Export(file,stage));
                        if(File.Exists(target)) File.Replace(stage,target,null);
                        else File.Move(stage,target);
                    } finally { File.Delete(stage); }
                    folder=Path.GetDirectoryName(target); Remember(); File.Delete(file); break;
                }
                var choice=MessageBox.Show("是否重新保存？\n\n是　重新选择位置\n否　放弃并删除录像\n取消　保留至下次启动","轻录",MessageBoxButton.YesNoCancel,MessageBoxImage.Question,MessageBoxResult.Cancel);
                if(choice==MessageBoxResult.Yes) continue;
                if(choice==MessageBoxResult.No) File.Delete(file);
                break;
            } catch(Exception ex) { MessageBox.Show(ex.Message,"保存失败"); }
        }
        mode=Mode.Idle;
    }
}








