using System.Runtime.InteropServices;
namespace Pulse;

// The observer on a second thread is essential. Testing only from the window
// procedure's own thread can falsely report that HTTRANSPARENT passes clicks.
internal static unsafe class HitProbe
{
    [StructLayout(LayoutKind.Sequential)]
    struct Class
    {
        public uint style;
        public nint proc;
        public int extra,more;
        public nint instance,icon,cursor,brush,menu,name;
    }

    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern nint CreateWindowExW(uint ex,string cls,string name,uint style,int x,int y,int w,int h,nint parent,nint menu,nint module,nint p);
    [DllImport("user32.dll")] static extern int DestroyWindow(nint h);
    [DllImport("user32.dll")] static extern int ShowWindow(nint h,int cmd);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(ulong xy);
    [DllImport("user32.dll")] static extern nint MonitorFromPoint(ulong xy,int flags);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern int SetWindowLongW(nint h,int index,uint v);
    [DllImport("user32.dll")] static extern uint GetWindowLongW(nint h,int index);
    [DllImport("user32.dll")] static extern int SetWindowPos(nint h,nint z,int x,int y,int w,int height,int flags);
    [DllImport("user32.dll")] static extern int SetLayeredWindowAttributes(nint h,uint key,byte a,uint flags);
    [DllImport("user32.dll")] static extern int SetWindowDisplayAffinity(nint h,uint a);
    [DllImport("user32.dll")] static extern int GetWindowDisplayAffinity(nint h,out uint a);
    [DllImport("user32.dll")] static extern nint DefWindowProcW(nint h,uint msg,nuint w,nint l);
    [DllImport("user32.dll")] static extern ushort RegisterClassW(ref Class c);
    [DllImport("kernel32.dll")] static extern nint GetModuleHandleW(nint m);
    [DllImport("user32.dll")] static extern int PeekMessageW(byte* msg,nint h,uint min,uint max,int remove);
    [DllImport("user32.dll")] static extern nint DispatchMessageW(byte* msg);
    [DllImport("dwmapi.dll")] static extern int DwmFlush();

    static nint front,back;
    static bool active;
    const int X=-30000,Y=-30000;
    const uint Base=0x08000088u,Style=Base|0x80000u;
    const ulong Point=unchecked((uint)(X+40))|((ulong)unchecked((uint)(Y+28))<<32);

    [UnmanagedCallersOnly]
    static nint Proc(nint h,uint m,nuint w,nint l)
    {
        if(m==0x84) return h==front && !active ? -1 : 1;
        if(m==0x21) return 3;
        return DefWindowProcW(h,m,w,l);
    }

    static string Name(nint h)=>h==back?"back":h==front && front!=0?"front":h==0?"none":"other";
    static bool Read()
    {
        DwmFlush();
        nint own=WindowFromPoint(Point),external=0;
        var thread=new Thread(()=>external=WindowFromPoint(Point)){IsBackground=true};
        thread.Start();
        byte* msg=stackalloc byte[64];
        long limit=Environment.TickCount64+3000;
        while(!thread.Join(1))
        {
            if (Environment.TickCount64>limit) throw new TimeoutException("hit-test observer timeout");
            while(PeekMessageW(msg,0,0,0,1)!=0) DispatchMessageW(msg);
        }
        Console.Write($" {(active?"active":"passive")}={Name(own)}/{Name(external)}");
        nint expected=active?front:back;
        return own==expected && external==expected && GetForegroundWindow()!=front && GetForegroundWindow()!=back;
    }

    internal static void Run()
    {
        if(MonitorFromPoint(Point,0)!=0)throw new InvalidOperationException("off-screen test point unavailable");
        nint instance=GetModuleHandleW(0);
        const string cls="Pulse.Graphics.HitTest";
        fixed(char* name=cls)
        {
            Class c=new(){style=8,proc=(nint)(delegate* unmanaged<nint,uint,nuint,nint,nint>)&Proc,instance=instance,name=(nint)name};
            if(RegisterClassW(ref c)==0)throw new Exception("test registration failed");
        }
        try
        {
            back=CreateWindowExW(Base,cls,"Backing",0x80000000u,X,Y,80,56,0,0,instance,0);
            if(back==0)throw new Exception("create backing window");
            ShowWindow(back,4);
            Console.Write("Control");
            if(!Read())throw new Exception("baseline hit test failed");
            Console.WriteLine();

            // Use a real DComp active window and a distinct layered, transparent
            // Lite window for peek. Never rely on HTTRANSPARENT alone across threads.
            for (int i=0; i<6; i++)
            {
                bool lite = i%3 != 0;
                active = i%3 != 2;
                uint style = lite ? Style | (active ? 0u : 0x20u) : Base | 0x200000u;
                front = CreateWindowExW(style,cls,"Overlay",0x80000000u,X,Y,80,56,0,0,instance,0);
                if(front==0)throw new Exception("create test overlay");
                using (WidgetPainter renderer=lite?new LiteRenderer(front):new Renderer(front))
                {
                    var frame=new BarFrame{Width=80,Height=48,Theme="obsidian-glass",Slots=[new(){Width=80,Label="Test",Value="123"}]};
                    renderer.Draw(frame);
                    ShowWindow(front,4);
                    Console.Write($"switch={i} lite={lite}");
                    bool ok=Read() && (GetWindowLongW(front,-20)&0x280020u)==(style&0x280020u);
                    if(!ok)throw new Exception("off-screen hit test or style mismatch");
                    ShowWindow(front,0);
                    active=false;
                    if(!Read())throw new Exception("hidden overlay still intercepts input");
                    Console.WriteLine();
                }
                DestroyWindow(front);
                front=0;
            }
            Console.WriteLine("PASS interactive capsule, passive peek, and SW_HIDE from both threads");
        }
        finally
        {
            if(front!=0)DestroyWindow(front);
            if(back!=0)DestroyWindow(back);
        }
    }
}
