using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Pulse;

/// <summary>
/// The sole elevated GUI hand-off is "launch our own HUD". No elevated URL handling,
/// no elevation requests, no user-supplied path or command text. Windows Explorer
/// chooses the interactive user's normal integrity level. See Microsoft's ExecInExplorer.
/// </summary>
internal static unsafe class DesktopLaunch
{
    [DllImport("ole32.dll")] static extern int CoInitializeEx(nint reserved,uint flags);
    [DllImport("ole32.dll")] static extern void CoUninitialize();
    [DllImport("ole32.dll")] static extern int CoCreateInstance(Guid* cls,nint outer,uint flags,Guid* iid,nint* value);
    [DllImport("shlwapi.dll",ExactSpelling=true)] static extern int IUnknown_QueryService(nint obj,Guid* service,Guid* iid,nint* result);
    [DllImport("oleaut32.dll")] static extern int VariantClear(Variant* v);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool GetTokenInformation(nint token,int infoClass,void* data,int bytes,out int needed);
    [DllImport("kernel32.dll",SetLastError=true)] static extern nint OpenProcess(uint access,bool inherit,int pid);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool QueryFullProcessImageNameW(nint process,uint flags,char* path,ref uint n);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(nint process,out long creation,out long exit,out long kernel,out long user);
    [DllImport("kernel32.dll")] static extern bool ProcessIdToSessionId(int pid,out uint session);
    [StructLayout(LayoutKind.Explicit, Size=24)]
    struct Variant { [FieldOffset(0)]public ushort Kind; [FieldOffset(8)]public nint Value; }
    [StructLayout(LayoutKind.Sequential)] struct Args {public Variant* Values;public nint Named;public uint Count,Names;}
    static nint Slot(nint obj,int index)=>(*(nint**)obj)[index];
    static void Drop(nint obj){if(obj!=0)((delegate* unmanaged<nint,uint>)Slot(obj,2))(obj);}
    static void Check(int hr,nint obj=1)
    {
        if(hr!=0||obj==0)throw new InvalidOperationException($"无法通过桌面启动标准权限界面 (0x{hr:X8})");
    }
    internal static bool Elevated
    {
        get
        {
            using var current=WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            int flag=0;
            if(!GetTokenInformation(current.Token,20,&flag,4,out _))throw new InvalidOperationException("未知运行权限");
            return flag!=0;
        }
    }
    internal static bool SameInstall(int pid,out long birth)=>FromPath(pid,Environment.ProcessPath,out birth);
    internal static bool FromPath(int pid,string executable,out long birth)
    {
        birth=0;
        if(pid<=0||!ProcessIdToSessionId(pid,out uint theirs)||!ProcessIdToSessionId(Environment.ProcessId,out uint ours)||theirs!=ours)return false;
        nint process=OpenProcess(0x1000,false,pid);
        if(process==0)return false;
        try
        {
            char* buf=stackalloc char[2048];uint n=2048;
            return QueryFullProcessImageNameW(process,0,buf,ref n)&&n>0&&n<=2048&&
                new ReadOnlySpan<char>(buf,(int)n).Equals(executable,StringComparison.OrdinalIgnoreCase)&&
                GetProcessTimes(process,out birth,out _,out _,out _)&&birth>0;
        }
        finally {CloseHandle(process);}
    }

    static void Dispatch(nint disp,string name,ushort flags,Variant* args,int n,Variant* result)
    {
        Guid empty=Guid.Empty;
        int id=0;
        fixed(char* chars=name)
        {
            char* text=chars;
            Check(((delegate* unmanaged<nint,Guid*,char**,int,int,int*,int>)Slot(disp,5))(disp,&empty,&text,1,0x400,&id));
        }
        Args input=new(){Values=args,Count=(uint)n};
        Check(((delegate* unmanaged<nint,int,Guid*,int,ushort,Args*,Variant*,nint,nint,int>)Slot(disp,6))
            (disp,id,&empty,0x400,flags,&input,result,0,0));
    }
    static void Explorer(string arguments)
    {
        int status=CoInitializeEx(0,6); // apartment-threaded + disable OLE1 DDE
        if(status<0)Check(status);
        nint windows=0,desktop=0,browser=0,view=0,background=0;
        Variant app=default;
        try
        {
            Guid shellWindows=new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
            Guid iid=new("85CB6900-4D95-11CF-960C-0080C7F4EE85");
            int hr=CoCreateInstance(&shellWindows,0,4,&iid,&windows);Check(hr,windows);
            Variant empty=default;int hwnd=0;
            hr=((delegate* unmanaged<nint,Variant*,Variant*,int,int*,int,nint*,int>)Slot(windows,15))
                (windows,&empty,&empty,8,&hwnd,1,&desktop);
            Check(hr,desktop);
            Guid top=new("4C96BE40-915C-11CF-99D3-00AA004AE837");
            Guid isb=new("000214E2-0000-0000-C000-000000000046");
            hr=IUnknown_QueryService(desktop,&top,&isb,&browser);Check(hr,browser);
            hr=((delegate* unmanaged<nint,nint*,int>)Slot(browser,15))(browser,&view);Check(hr,view);
            Guid dispatch=new("00020400-0000-0000-C000-000000000046");
            hr=((delegate* unmanaged<nint,uint,Guid*,nint*,int>)Slot(view,15))(view,0,&dispatch,&background);Check(hr,background);
            Dispatch(background,"Application",2,null,0,&app);
            if(app.Kind!=9||app.Value==0)Check(-1);
            Variant* args=stackalloc Variant[5];
            new Span<Variant>(args,5).Clear();
            try
            {
                args[0]=new(){Kind=3,Value=0}; // SW_HIDE, the native shell explicitly shows its HUD
                args[1]=new(){Kind=8,Value=Marshal.StringToBSTR("open")};
                args[2]=new(){Kind=8,Value=Marshal.StringToBSTR(App.Root)};
                args[3]=new(){Kind=8,Value=Marshal.StringToBSTR(arguments)};
                args[4]=new(){Kind=8,Value=Marshal.StringToBSTR(Environment.ProcessPath)};
                Dispatch(app.Value,"ShellExecute",1,args,5,null);
            }
            finally {for(int i=0;i<5;i++)VariantClear(args+i);}
        }
        finally
        {
            VariantClear(&app);Drop(background);Drop(view);Drop(browser);Drop(desktop);Drop(windows);CoUninitialize();
        }
    }
    internal static void Hud(Guid nonce,bool open,bool viaExplorer=false)
    {
        string args=$"--hud {nonce:N} {Environment.ProcessId}"+(App.Testing?" --test":"")+(App.Soak?" --soak":"")+
            (App.Offscreen?" --offscreen":"")+(open?" --open":"");
        if(!Elevated&&!viaExplorer)
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath,args){UseShellExecute=false,CreateNoWindow=true,
                WindowStyle=ProcessWindowStyle.Hidden,WorkingDirectory=App.Root})?.Dispose();
            return;
        }
        Exception failure=null;
        var launch=new Thread(()=>
        {
            for(int i=0;i<4;i++)
            {
                try {Explorer(args);failure=null;return;}
                catch(Exception ex){failure=ex;Thread.Sleep(400+i*350);}
            }
        }){IsBackground=true,Name="Pulse · desktop hand-off"};
        launch.SetApartmentState(ApartmentState.STA);
        launch.Start();
        if(!launch.Join(12000))throw new TimeoutException("桌面启动超时");
        if(failure!=null)throw failure;
    }
}
