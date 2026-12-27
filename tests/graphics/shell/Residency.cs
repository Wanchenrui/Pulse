using System.Diagnostics;

namespace Pulse;

static unsafe partial class Shell
{
    // Probe only. No production polling of the graphics driver. Keep only a
    // display adapter reference so the query survives release of the device.
    // Windows SDK dxgi1_4.h, IDXGIAdapter3::QueryVideoMemoryInfo, x64.
    static nint QueryAdapter()
    {
        nint adapter=0;
        try
        {
            adapter=GraphicsDeviceContext.Create(gpuDevice.Dxgi,7,"GetAdapter");
            return GraphicsDeviceContext.Query(adapter,new Guid("645967a4-1392-4310-a798-8053ce3e93fd"));
        }
        catch (InvalidOperationException) { return 0; }
        finally {GraphicsDeviceContext.Release(ref adapter);}
    }

    static double VideoUsage(nint adapter, int group)
    {
        if (adapter==0) return double.NaN;
        ulong* info=stackalloc ulong[4];
        int hr=((delegate* unmanaged[Stdcall]<nint,uint,int,ulong*,int>)GraphicsDeviceContext.V(adapter,14))
            (adapter,0,group,info);
        return hr<0 ? double.NaN : info[1]/1048576d;
    }

    static void RepeatRecovery()
    {
        using var self=Process.GetCurrentProcess();
        nint proc=self.Handle;
        int startGdi=GetGuiResources(proc,0),startUser=GetGuiResources(proc,1);
        long prior=handoffDraws, expected=5;
        bool confirmedBridge=false;
        for(int i=0;i<5;i++)
        {
            App.Suppressed=true;Notify();Flush();
            releaseAt=Environment.TickCount64;Flush();
            if(gpuDevice!=null||shown||panel!=0)throw new Exception("Released state");
            App.Latest.Time+=1000;
            App.Suppressed=false;Notify();Flush();
            if(!shown||!lite||!InputReady())throw new Exception("Non-interactive temporary frame");
            if(i==0)
            {
                Click(Handle,frame.Slots[2].X+10,20);Flush();
                restoreAt=Environment.TickCount64;Flush();
                Check(panelShown && panelPainter is LiteRenderer && pendingDevice==null && gpuDevice==null,
                    "drawer is fully interactive during recovery and defers the switch");
                HidePop();
            }
            restoreAt=Environment.TickCount64;Flush();
            if(i==1 && pendingDevice!=null)
            {
                App.Suppressed=true;Notify();Flush();
                Check(!shown&&pendingDevice==null&&handoff==0&&gpuDevice==null,"new protection abandons a pending device");
                App.Suppressed=false;Notify();Flush();
            }
            if(i==2 && pendingDevice!=null)
            {
                App.Edit(c=>c.Lite=true);Flush();
                Check(lite && shown && pendingDevice==null && handoff==0 && !coldResume,"explicit Lite selection cancels promotion");
                App.Edit(c=>c.Lite=false);Flush();
                expected--;
            }
            long until=Environment.TickCount64+6000;
            while(Environment.TickCount64<until&&(coldResume||handoff!=0))
            {
                if(handoff!=0) confirmedBridge|=IsWindowVisible(handoff) && (Native.GetWindowLongPtrW(handoff,-20)&0x280020)==0x80020;
                Thread.Sleep(5);
                Flush();
                if(!shown&&handoff==0)throw new Exception("Both windows blank during handoff");
            }
            if(lite || gpuDevice==null || !shown || panel!=0 || handoff!=0 || pendingDevice!=null || !InputReady())
                throw new Exception("Invalid final state after cold recovery");
        }
        int deltaGdi=GetGuiResources(proc,0)-startGdi,deltaUser=GetGuiResources(proc,1)-startUser;
        Console.WriteLine($"Recovery transitions=5 GDI-delta={deltaGdi} USER-delta={deltaUser} handoffs={handoffDraws-prior}");
        Check(confirmedBridge&&deltaGdi<=2&&deltaUser<=2&&handoffDraws-prior==expected,
              "five recovery cycles preserve input and release temporary windows");
    }

    static int Residency()
    {
        using var self=Process.GetCurrentProcess();
        var wall=Stopwatch.StartNew();
        nint adapter=0;
        void Snapshot(string label)
        {
            double local=VideoUsage(adapter,0),shared=VideoUsage(adapter,1);
            self.Refresh();
            Console.WriteLine($"{wall.Elapsed.TotalSeconds:F3}s {label} WS={self.WorkingSet64/1048576d:F2}MiB private={self.PrivateMemorySize64/1048576d:F2}MiB "+
                $"local={local:F2}MiB nonlocal={shared:F2}MiB handles={self.HandleCount} GDI={GetGuiResources(self.Handle,0)} USER={GetGuiResources(self.Handle,1)} "+
                $"draws={Draws} peek={peekDraws} device={gpuDevice?.Generation??0} panel={panel!=0} visible={shown}");
        }
        void Advance(long goalMs)
        {
            long next=wall.ElapsedMilliseconds+1000;
            while(wall.ElapsedMilliseconds<goalMs)
            {
                long remaining=goalMs-wall.ElapsedMilliseconds;
                if(remaining<=0)break;
                long deadline=NextDeadline();
                if(deadline!=Never) remaining=Math.Min(remaining,Math.Max(0,deadline-Environment.TickCount64));
                Thread.Sleep((int)Math.Min(250,remaining));
                if(wall.ElapsedMilliseconds>=next)
                {
                    next+=1000;
                    App.Latest.Time+=1000;
                    Notify();
                }
                Flush();
            }
        }
        void Reveal()
        {
            peekActive=true;peekUntil=Environment.TickCount64+3000;dirty=true;Flush();
        }
        void Restore(string label)
        {
            var start=Stopwatch.GetTimestamp();
            App.Suppressed=false;Notify();Flush();
            Console.WriteLine($"{label} visible-to-submit-ms={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2}");
        }
        try
        {
            App.Edit(c=>{c.Lite=false;c.Horizon.Pinned=true;c.Auto=false;c.Page=0;});
            App.Latest.Time+=1000;
            Flush();
            Check(shown&&gpuDevice!=null&&!lite,"full renderer ready");
            adapter=QueryAdapter();
            uint startingDevice=deviceGen;
            Click(Handle,frame.Slots[2].X+10,20);Flush();
            Check(panelShown,"drawer resources present before suppression");
            Advance(wall.ElapsedMilliseconds+350);
            Snapshot("warm");

            App.Suppressed=true;Notify();Flush();
            Advance(wall.ElapsedMilliseconds+800);
            Restore("short");
            Check(shown&&gpuDevice!=null&&deviceGen==startingDevice&&!panelShown,"brief hide reuses device, leaves drawer closed");
            Click(Handle,frame.Slots[2].X+10,20);Flush();
            Advance(wall.ElapsedMilliseconds+350);
            Snapshot("reopened");

            App.Suppressed=true;Notify();Flush();
            var startHidden=wall.ElapsedMilliseconds;
            long normalDraws=Draws-peekDraws;
            Advance(startHidden+2200); Snapshot("hidden-2s");
            Advance(startHidden+14250);Snapshot("hidden-14s");
            Check(!shown&&!panelShown&&deviceGen==startingDevice&&gpuDevice!=null,"delayed release avoids short hide/reopen thrash");
            Reveal();
            var peek=peekRenderer;
            Advance(startHidden+15700); Snapshot("peek-across-release");
            Check(ReferenceEquals(peek,peekRenderer),"retained peek across device release");
            Check(peekShown&&gpuDevice==null&&panel==0&&renderer==null,"deadline releases DComp under temporary peek");
            FinishPeek();Flush();
            Advance(startHidden+19000); Snapshot("hidden-19s");
            Advance(startHidden+28800);
            long beginPeek=Stopwatch.GetTimestamp();
            Reveal();
            Console.WriteLine($"cold-peek-to-submit-ms={Stopwatch.GetElapsedTime(beginPeek).TotalMilliseconds:F2}");
            Check(peekShown&&gpuDevice==null&&deviceGen==startingDevice&&panel==0,"post-release peek uses Lite alone");
            Advance(startHidden+29300); Snapshot("peek-29s");
            FinishPeek();Flush();
            Advance(startHidden+32200); Snapshot("hidden-32s");
            Check(!shown&&gpuDevice==null&&peekWindow==0&&Draws-peekDraws==normalDraws,"zero ordinary presentations for 32 seconds");
            Restore("long");
            Check(shown&&InputReady()&&gpuDevice==null&&lite&&coldResume&&panel==0&&Draws-peekDraws>normalDraws,
                "interactive fallback before cold allocation");
            Snapshot("first-restored");
            Advance(wall.ElapsedMilliseconds+70);
            App.Suppressed=true;Notify();Flush();
            Advance(wall.ElapsedMilliseconds+650);
            Check(!shown && gpuDevice==null && pendingDevice==null && handoff==0,"flapping protection cancels device request");
            Restore("repeat");
            long started=wall.ElapsedMilliseconds;double slowest=0;
            while(wall.ElapsedMilliseconds<started+5000 && (coldResume||handoff!=0))
            {
                Thread.Sleep(5);
                long tick=Stopwatch.GetTimestamp();
                Flush();
                slowest=Math.Max(slowest,Stopwatch.GetElapsedTime(tick).TotalMilliseconds);
                if(!shown&&handoff==0)throw new Exception("Restored window has no visual");
            }
            Console.WriteLine($"full-restore-ms={wall.ElapsedMilliseconds-started} max-pump-ms={slowest:F2} handoff-presentations={handoffDraws}");
            Check(shown&&gpuDevice!=null&&deviceGen!=startingDevice&&panel==0&&handoff==0&&!lite&&handoffDraws==1,
                "first fresh submission precedes restored visible state, drawer still lazy");
            Advance(wall.ElapsedMilliseconds+400); Snapshot("restored");
            RepeatRecovery();
            Snapshot("after-repeats");
            return 0;
        }
        finally {GraphicsDeviceContext.Release(ref adapter);}
    }
}
