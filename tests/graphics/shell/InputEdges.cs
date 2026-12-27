using static Pulse.Native;
namespace Pulse;

static unsafe partial class Shell
{
    // Shadow the imported key-state function only in this standalone probe.
    // No raw input is registered or read, and all messages target the fixture.
    static bool ctrl;
    static short GetAsyncKeyState(int key) => ctrl && key==0x11 ? short.MinValue : (short)0;

    static void VerifyInputEdges()
    {
        if(!App.Testing || !App.Offscreen) throw new InvalidOperationException();
        void Alt(bool down) => HandlePeekKey(0x12,down?(ushort)2:(ushort)3);
        void Wheel(nint h, int delta) => SendMessageW(h,0x20A,unchecked((uint)delta<<16),0);
        void Page0()
        {
            App.Edit(c=>{c.Auto=false;c.Page=0;});
            Flush(); overBar=true;overAt=lastExpansion=0;wheel=0;
        }

        App.Edit(c=>
        {
            c.Auto=false;c.Page=0;c.Monitor=0;c.Lite=false;c.Horizon.Pinned=false;
            c.Horizon.PeekKey="RAlt";c.Horizon.CeilingKiss=true;c.Horizon.TopEdgeWheel=true;
        });
        Flush();peekKey=App.Config.Horizon.PeekKey;
        int revision=App.Config.Revision;
        ctrl=true;Alt(true);Flush();
        Check(!peekActive && shown,"Ctrl followed by right Alt never opens a peek");
        Alt(false);ctrl=false;
        Alt(true);Flush();
        Check(peekShown && !shown,"standalone right Alt opens the passive peek");
        // WM_HOTKEY can be pulled before the next queued raw key events.
        SendMessageW(Handle,0x312,2,0x780003);
        Alt(true);Alt(false);Flush();
        Check(!peekActive && state==HorizonState.Clarity && App.Config.Revision==revision,
            "F9 wins over a pending right Alt peek without editing the pin");
        App.Suppressed=true;Notify();Flush();
        Alt(true);Flush();
        int before=App.Feedback;
        SendMessageW(Handle,0x312,3,0x420003);Flush();
        Check(!peekActive && !shown && App.Feedback==before+1,"feedback dismisses the peek and preserves protection");
        Alt(false);peekKey="None";App.Suppressed=false;Notify();Flush();

        Expand();Page0();
        Wheel(BarWindow,-240);Flush();
        Check(App.Config.Page==2,"one two-detent wheel message advances two profiles");
        Page0();
        App.Batch(()=>{Wheel(BarWindow,-120);Wheel(BarWindow,-120);});Flush();
        Check(App.Config.Page==2,"two queued turns compose in a single settings batch");
        Page0();
        Wheel(BarWindow,60);bool partial=App.Config.Page==0;
        Wheel(BarWindow,60);Flush();
        Check(partial && App.Config.Page==2,"fractional turns accumulate and wrap backwards");
        Page0();
        Click(BarWindow,frame.Slots[2].X+10,15);Flush();
        overPanel=true;Wheel(panel,-240);
        Check(panelOpen && drawer.Tab==HudBlade.Brain,"drawer honors all detents in one message");
        Wheel(panel,-60);SendMessageW(panel,0x2A3,0,0);overPanel=true;Wheel(panel,-60);
        Check(drawer.Tab==HudBlade.Brain,"drawer discards partial turns on leave");
        SendMessageW(Handle,FgMsg,1,0);Flush();
        Check(!panelOpen && InputReady(),"foreground change dismisses the drawer but keeps the bar responsive");

        expanded=overBar=false;dirty=true;Flush();
        scales[0]=1.25f; dirty=true;Flush();
        int index=screens.Count;
        var area=new Rect(-1440,-800,1440,2560);
        screens.Add(new Screen{Work=area,Bounds=area});scales.Add(1.75f);monitorHandles.Add(-42);
        // Only the final drag rectangle is synthesized. The actual window
        // remains at the offscreen test coordinates throughout the test.
        overBar=true;SendMessageW(BarWindow,0x201,1,Pos(15,12));
        SendMessageW(BarWindow,0x200,1,Pos(55,12));
        int previous=dragRect.W,grip=dragPoint.X-dragRect.L;
        dragMonitor=index;rect=new Rect(area.L+995,area.T,rect.W,rect.H);
        EndDrag(true);Step(null);
        int anchor=HudGeometry.Anchor(area.W,rect.W,App.Config.DockOffset,scales[index]);
        int nextGrip=(int)Math.Round(grip*rect.W/(double)previous);
        Check(previous==245 && rect.W==343 && App.Config.Dock=="top" && App.Config.Monitor==index &&
            Math.Abs(anchor+nextGrip-995-grip)<=1 && rect.L==-30000,
            "125 to 175 percent top docking on a negative-origin portrait monitor preserves the grip");
        overBar=true;SendMessageW(BarWindow,0x2A1,0,Pos(15,12));Step(null);
        Check(state==HorizonState.Capsule,"a hover queued before the drop cannot trigger an accidental expansion");
        hoverAfterDrop=0;overBar=true;SendMessageW(BarWindow,0x2A1,0,Pos(15,12));Step(null);
        Check(state==HorizonState.Clarity,"a fresh dwell after the drop still expands");
        Check(HudGeometry.DropPosition(-245,-1440,0,245,343,12)==-343 &&
            HudGeometry.DropPosition(-1440,-1440,0,245,343,120)==-1440 &&
            HudGeometry.DropPosition(500,0,1440,343,245,154)==544,
            "edge snapping and reverse DPI changes preserve the intended drop");
        Monitors();App.Edit(c=>c.Monitor=0);Retreat();dirty=true;Flush();
    }
}
