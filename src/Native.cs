using System.Runtime.InteropServices;
namespace Pulse;
[StructLayout(LayoutKind.Sequential)]
struct Rect{
    public int L,T,R,B;
    public int W=>R-L; public int H=>B-T;
    public bool Has(Point p)=>p.X>=L&&p.X<R&&p.Y>=T&&p.Y<B;
    public Rect(int x,int y,int w,int h){L=x;T=y;R=x+w;B=y+h;}
}
struct Point{public int X,Y;}
unsafe static class Native
{
    const string U="user32.dll",K="kernel32.dll",G="gdi32.dll";
    public const uint Passive=0x20,WindowStyle=0x00200000|0x08000000|0x80|8;
    [StructLayout(LayoutKind.Sequential)]
    public struct WndClass{public uint style; public nint proc;public int clExtra,wnExtra;public nint instance,icon,cursor,brush,menu,name;}
    [StructLayout(LayoutKind.Sequential)]
    public struct Message{public nint hwnd;public uint msg;public nuint w;public nint l; public uint time; public Point point;public uint extra;}
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    public struct Tray{
        public uint size;public nint hwnd;public uint id,flags,msg;public nint icon;
        public fixed char tip[128];public uint state,mask;public fixed char info[256];
        public uint timeout;public fixed char title[64];public uint infoFlags;public Guid guid;public nint balloon;
    }
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    public struct Screen{public uint cb;public Rect Bounds,Work;public uint flags;public fixed ushort device[32];}
    [StructLayout(LayoutKind.Explicit,Size=220)]public struct Mode{[FieldOffset(68)]public ushort size;[FieldOffset(184)]public uint hz;}
    [DllImport(U)] public static extern nint GetForegroundWindow();
    [DllImport(U)] public static extern uint GetWindowThreadProcessId(nint h,out int id);
    [DllImport(U)] public static extern bool GetWindowRect(nint h,out Rect r);
    [DllImport(U)] public static extern bool GetCursorPos(out Point point); // one shot for tray menu positioning only
    [DllImport(U)] public static extern bool ClientToScreen(nint h,ref Point point);
    [DllImport(U)] public static extern nint WindowFromPoint(Point p);
    [DllImport(U)] public static extern nint MonitorFromWindow(nint h,int flags);
    [DllImport(U)] public static extern bool GetMonitorInfoW(nint mon,ref Screen info);
    [DllImport(U)] public static extern bool EnumDisplayMonitors(nint dc,nint clip,nint cb,nint param);
    [DllImport(U)] public static extern bool EnumDisplaySettingsW(char* display,int mode,ref Mode info);
    [DllImport(U)] public static extern short GetAsyncKeyState(int key);
    [DllImport(U)] public static extern bool RegisterHotKey(nint h,int id,uint mods,uint key);
    [DllImport(U)] public static extern bool UnregisterHotKey(nint h,int id);
    [DllImport(U)] public static extern nint DefWindowProcW(nint hwnd,uint msg,nuint w,nint l);
    [DllImport(U)] public static extern int GetMessageW(out Message msg,nint hwnd,uint lo,uint hi);
    [DllImport(U)] public static extern bool TranslateMessage(ref Message msg);
    [DllImport(U)] public static extern nint DispatchMessageW(ref Message msg);
    [DllImport(U)] public static extern bool PostMessageW(nint hwnd,uint msg,nuint w,nint l);
    [DllImport(U)] public static extern void PostQuitMessage(int code);
    [DllImport(U)] public static extern nint LoadCursorW(nint h,nint id);
    [DllImport(U)] public static extern nint LoadIconW(nint h,nint id);
    [DllImport(U,SetLastError=true)] public static extern ushort RegisterClassW(ref WndClass c);
    [DllImport(U,CharSet=CharSet.Unicode,SetLastError=true)] public static extern nint CreateWindowExW(uint ex,string cls,string name,uint style,int x,int y,int width,int height,nint owner,nint menu,nint instance,nint param);
    [DllImport(U,CharSet=CharSet.Unicode)] public static extern nint FindWindowW(string cls,string title);
    [DllImport(U,CharSet=CharSet.Unicode)] public static extern uint RegisterWindowMessageW(string msg);
    [DllImport(U)] public static extern nint GetShellWindow();
    [DllImport(U)] public static extern nint GetDesktopWindow();
    [DllImport(U)] public static extern bool SetWindowPos(nint h,nint after,int x,int y,int width,int height,uint flags);
    [DllImport(U)] public static extern bool ShowWindow(nint hwnd,int cmd);
    [DllImport(U)] public static extern bool DestroyWindow(nint hwnd);
    [DllImport(U)] public static extern bool SetForegroundWindow(nint h);
    [DllImport(U)] public static extern int SetWindowLongW(nint h,int i,uint value);
    [DllImport(U)] public static extern bool SetWindowDisplayAffinity(nint h,uint affinity);
    [DllImport(U)] public static extern bool GetWindowDisplayAffinity(nint h,out uint affinity);
    [DllImport(U)] public static extern nint SetTimer(nint h,nuint id,uint ms,nint proc);
    [DllImport(U)] public static extern bool KillTimer(nint h,nuint id);
    [DllImport(U)] public static extern nint CreatePopupMenu();
    [DllImport(U,CharSet=CharSet.Unicode)] public static extern bool AppendMenuW(nint menu,uint flags,nuint id,string title);
    [DllImport(U)] public static extern uint TrackPopupMenu(nint menu,uint flags,int x,int y,int reserved,nint h,nint r);
    [DllImport(U)] public static extern bool DestroyMenu(nint h);
    [DllImport(U)] public static extern nint SetCapture(nint h);
    [DllImport(U)] public static extern bool ReleaseCapture();
    [DllImport(U)] public static extern bool ValidateRect(nint h,nint rect);
    [DllImport(U)] public static extern nint GetDC(nint h);
    [DllImport(U)] public static extern int ReleaseDC(nint h,nint dc);
    [DllImport(U)] public static extern bool InvalidateRect(nint h,nint r,bool erase);
    [DllImport(U)] public static extern int FillRect(nint dc,ref Rect rect,nint brush);
    [DllImport(U,CharSet=CharSet.Unicode)] public static extern int DrawTextW(nint dc,string text,int n,ref Rect rect,uint format);
    [DllImport(G)] public static extern nint CreateSolidBrush(uint color);
    [DllImport(G)] public static extern uint SetTextColor(nint dc,uint color);
    [DllImport(G)] public static extern int SetBkMode(nint dc,int mode);
    [DllImport(G,CharSet=CharSet.Unicode)] public static extern nint CreateFontW(int height,int width,int esc,int ori,int weight,uint italic,uint underline,uint strike,uint charset,uint op,uint clip,uint quality,uint pitch,string name);
    [DllImport(G)] public static extern nint SelectObject(nint dc,nint obj);
    [DllImport(G)] public static extern bool DeleteObject(nint obj);
    [DllImport(G)] public static extern nint CreateCompatibleDC(nint dc);
    [DllImport(G)] public static extern bool DeleteDC(nint dc);
    [DllImport(G)] public static extern nint CreateDIBSection(nint dc,int* bmi,uint usage,out nint bits,nint section,uint offset);
    [DllImport("shell32.dll")] public static extern bool Shell_NotifyIconW(uint code,ref Tray icon);
    [DllImport("wtsapi32.dll")] public static extern bool WTSRegisterSessionNotification(nint h,uint flags);
    [DllImport("wtsapi32.dll")] public static extern bool WTSUnRegisterSessionNotification(nint h);
    [DllImport(U)] public static extern nint RegisterPowerSettingNotification(nint h,ref Guid guid,uint flags);
    [DllImport(U)] public static extern bool UnregisterPowerSettingNotification(nint reg);
    [DllImport(U)] public static extern bool IsZoomed(nint h);
    [DllImport(U)] public static extern uint GetDpiForWindow(nint h);
    [DllImport(U)] public static extern nint GetWindowLongPtrW(nint h,int index);
    [DllImport(U)] public static extern nint SetWindowLongPtrW(nint h,int index,nint value);
    [DllImport(U)] public static extern uint MsgWaitForMultipleObjectsEx(uint count,nint* handles,uint timeoutMs,uint wakeMask,uint flags);
    [DllImport(K)] public static extern nint OpenProcess(uint access,bool inherit,int pid);
    [DllImport(K)] public static extern bool GetExitCodeProcess(nint h,out uint code);
    [DllImport(K)] public static extern bool GetProcessTimes(nint h,out long creation,out long exit,out long kernel,out long user);
    [DllImport(K)] public static extern bool CloseHandle(nint h);
    [DllImport(K,CharSet=CharSet.Unicode)] public static extern bool QueryFullProcessImageNameW(nint h,uint flags,char* buf,ref uint size);
    [DllImport(K,CharSet=CharSet.Unicode)] public static extern nint CreateWaitableTimerExW(nint security,string name,uint flags,uint access);
    [DllImport(K)] public static extern bool SetWaitableTimer(nint timer,long* dueTime,int period,nint cb,nint arg,bool resume);
    public static bool QueryProcessIdentity(int pid,out long birth,out string exeName){
        birth=0;exeName="";
        if(pid<=0)return false;
        nint h=OpenProcess(0x1000,false,pid);
        if(h==0)return false;
        try{
            if(!GetExitCodeProcess(h,out uint code)||code!=259)return false;
            if(!GetProcessTimes(h,out birth,out _,out _,out _))return false;
            char* buf=stackalloc char[512];uint len=512;
            if(QueryFullProcessImageNameW(h,0,buf,ref len)&&len>0){
                var span=new ReadOnlySpan<char>(buf,(int)len);
                int slash=span.LastIndexOf('\\');
                exeName=slash>=0?span[(slash+1)..].ToString():span.ToString();
            }
            return true;
        }finally{CloseHandle(h);}
    }
    [DllImport(K)] public static extern nint GetModuleHandleW(nint name);
    public static Screen Monitor(nint h){
        Screen info=new(){cb=(uint)sizeof(Screen)};
        GetMonitorInfoW(MonitorFromWindow(h,1),ref info);
        return info;
    }
    public static int Current(out bool full){
        full=false;var w=GetForegroundWindow();GetWindowThreadProcessId(w,out int id);
        if(w!=0&&w!=GetShellWindow()&&w!=GetDesktopWindow()&&GetWindowRect(w,out var r)){
            var b=Monitor(w).Bounds;
            full=b.W>0&&r.L<=b.L&&r.R>=b.R&&r.T<=b.T&&r.B>=b.B;
        }
        return id;
    }
    public static void Foreground(Sample s)=>s.ForegroundPid=Current(out s.Fullscreen);
    static long refreshAt;static nint refreshMon;static double frequency;
    public static double Refresh(bool active){
        nint w=active?GetForegroundWindow():0;
        var mon=MonitorFromWindow(w,1);
        if(mon!=refreshMon||Environment.TickCount64>=refreshAt){
            var info=Monitor(w);Mode mode=new(){size=220};
            frequency=EnumDisplaySettingsW((char*)info.device,-1,ref mode)&&mode.hz>=10?mode.hz:double.NaN;
            refreshAt=Environment.TickCount64+5000;refreshMon=mon;
        }
        return frequency;
    }
}
