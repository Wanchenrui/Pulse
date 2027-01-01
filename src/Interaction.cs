using System.Diagnostics;
using System.Runtime.InteropServices;
using static Pulse.Native;

namespace Pulse;

static unsafe partial class Shell
{
    [DllImport("user32.dll")] static extern nint GetCapture();
    [DllImport("user32.dll")] static extern uint GetMessagePos();
    [DllImport("user32.dll")] static extern bool TrackMouseEvent(ref TrackInfo track);
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterRawInputDevices(RawInputDevice* devices, uint count, uint size);
    [DllImport("user32.dll")] static extern uint GetRawInputData(nint input, uint command, void* data, ref uint bytes, uint headerSize);

    [StructLayout(LayoutKind.Sequential)]
    struct TrackInfo { public uint Size, Flags; public nint Window; public uint Hover; }

    [StructLayout(LayoutKind.Sequential)]
    struct RawInputDevice { public ushort Page, Usage; public uint Flags; public nint Target; }

    static bool overBar, trackingBar, pressPending, dragging, pressedPill, foldedPin;
    static bool peekRegistered, peekActive, peekLatched, peekShown, dragSink;
    static string peekKey = "None";
    static nint peekWindow;
    static LiteRenderer peekRenderer;
    static readonly BarFrame peekFrame = new();
    static Point dragPoint;
    static Rect dragRect;
    static int hover = -1, pressedSlot = -1, dragMonitor, dragOrigin, snapX, snapY, wheel;
    static int middleSlot = -1, middleX, middleY;
    static long middleAt;
    static Profile middlePage;
    static long hideAt = Never, overAt, peekUntil = Never;
    static long lastExpansion, captureUntil = Never;
    static Point revealPoint;
    static long revealUntil, hoverAfterDrop;
    static int dockMonitor, dockOffset, dockX, dockY, dockRevision;
    static bool awaitingDock;
    static long dockUntil = Never;
    static string pendingDock;
    static string CurrentDock(Settings settings) => awaitingDock ? pendingDock : settings.Dock;

    static bool Track(nint h, bool hoverRequested)
    {
        var tracking = new TrackInfo
        {
            Size = (uint)sizeof(TrackInfo), Flags = hoverRequested ? 3u : 2u, Window = h, Hover = HudGeometry.DwellMs
        };
        return TrackMouseEvent(ref tracking);
    }

    static void ConfigurePeek()
    {
        if (App.Offscreen) return;
        var h = App.Config.Horizon;
        string next = h.SingleKeyPeek ? h.PeekKey : "None";
        if (next == peekKey && (next == "None" || peekRegistered)) return;
        UnregisterPeek();
        peekKey = next;
        if (peekKey == "None") return;
        // The idle subscription is keyboard-only. Never poll the cursor.
        RawInputDevice dev = new() { Page = 1, Usage = 6, Flags = 0x100u, Target = Handle };
        peekRegistered = RegisterRawInputDevices(&dev, 1, (uint)sizeof(RawInputDevice));
    }

    static void UnregisterPeek()
    {
        FinishPeek();
        peekKey = "None"; peekLatched = false;
        if (!peekRegistered) return;
        RawInputDevice dev = new() { Page = 1, Usage = 6, Flags = 1u, Target = 0 };
        RegisterRawInputDevices(&dev, 1, (uint)sizeof(RawInputDevice));
        peekRegistered = false;
    }

    // A non-activating background window can lose WM_LBUTTONUP when a fast
    // drag leaves its bounds. Keep a passive mouse sink only for that gesture.
    // Never suppress the foreground app's input or move the system pointer.
    static void DragSink(bool enabled)
    {
        if (App.Offscreen || App.Testing || enabled == dragSink) return;
        RawInputDevice dev = new() { Page = 1, Usage = 2, Flags = enabled ? 0x100u : 1u, Target = enabled ? Handle : 0 };
        if (RegisterRawInputDevices(&dev, 1, (uint)sizeof(RawInputDevice))) dragSink = enabled;
    }

    static void DragOutside(bool release, Point point)
    {
        if (!pressPending && !dragging) { DragSink(false); return; }
        if (rect.Has(point)) return; // Normal movement and releases inside use the window messages.
        int x = point.X - rect.L, y = point.Y - rect.T;
        if (release) Release(x, y);
        else Move(x, y);
    }

    static void HandleRawInput(nint input)
    {
        if (!peekRegistered && !dragSink) return;
        const uint header = 24; // Win64 RAWINPUTHEADER
        byte* buffer = stackalloc byte[64];
        uint size = 64;
        uint got = GetRawInputData(input, 0x10000003u, buffer, ref size, header);
        if (got == uint.MaxValue || got < header + 16) return;
        if (*(uint*)buffer == 0 && dragSink)
        {
            ushort buttons = *(ushort*)(buffer + header + 4);
            uint pos = GetMessagePos();
            DragOutside((buttons & 2) != 0, new Point { X = (short)pos, Y = (short)(pos >> 16) });
            return;
        }
        if (!peekRegistered || *(uint*)buffer != 1) return;
        HandlePeekKey(*(ushort*)(buffer + header + 6), *(ushort*)(buffer + header + 2));
    }

    static void HandlePeekKey(ushort key, ushort flags)
    {
        bool up = (flags & 1) != 0;
        bool alt = key == 0xA5 || key == 0x12 && (flags & 2) != 0;
        bool target = peekKey == "RAlt" ? alt : key == 0x91;
        if (!target)
        {
            if (!up && peekActive) FinishPeek();
            if (!up && key == 0x1B && (panelOpen || expanded))
            {
                HidePop(); expanded = false; hover = -1; dirty = true;
            }
            return;
        }
        if (up) { peekLatched = false; FinishPeek(); return; }
        if (peekLatched) return;
        peekLatched = true;
        if (hidden || App.Locked || App.Off || activeMenu || dragging || pressPending || panelOpen ||
            (shown && state == HorizonState.Clarity) ||
            GetAsyncKeyState(0x11) < 0 || GetAsyncKeyState(0x10) < 0 ||
            GetAsyncKeyState(0x5B) < 0 || GetAsyncKeyState(0x5C) < 0 ||
            (!alt && GetAsyncKeyState(0x12) < 0)) return;
        // Deliberate hold-to-peek only. No tap sequence ever edits user settings.
        Retreat();
        peekActive = true;
        peekUntil = Environment.TickCount64 + 3000;
        dirty = true;
    }

    static void DrawPeek(Settings c, Sample s)
    {
        int mi = ScreenId;
        var p = c.Profiles[c.Choose(s)];
        if (!FillLayout(peekFrame, p, s, DesktopWidth(mi), -1))
        {
            retryAt = Environment.TickCount64 + 16;
            return;
        }
        peekFrame.BottomAnchored = CurrentDock(c) is "bottom" or "taskbar";
        SizeFrame(peekFrame, scales[mi]);
        var next = Placement(c, screens[mi], peekFrame.Width, peekFrame.Height, scales[mi]);
        if (peekWindow == 0)
        {
            // A tiny temporary layered window is the only transparent input
            // surface. The normal DComp HWND never toggles WS_EX_TRANSPARENT.
            peekWindow = CreateWindowExW(LiteStyle | Passive, Class, "Pulse.Peek", WsPopup,
                next.L, next.T, next.W, next.H, 0, 0, GetModuleHandleW(0), 0);
            if (peekWindow == 0) throw new System.ComponentModel.Win32Exception();
            peekRenderer = new LiteRenderer(peekWindow);
        }
        SetWindowPos(peekWindow, -1, next.L, next.T, next.W, next.H, 0x10);
        Paint(peekRenderer, peekFrame, false);
        if (!peekShown) { ShowWindow(peekWindow, 4); peekShown = true; }
    }

    static void EndPeek()
    {
        if (peekWindow != 0) ShowWindow(peekWindow, 0);
        peekShown = false;
        peekRenderer?.Dispose(); peekRenderer = null;
        if (peekWindow != 0) { nint h = peekWindow; peekWindow = 0; DestroyWindow(h); }
    }

    static void FinishPeek()
    {
        if (!peekActive && peekWindow == 0) return;
        peekActive = false; peekUntil = Never;
        EndPeek();
        dirty = true;
    }

    static bool InputReady() => shown && !hidden && !App.Locked && !App.Off && !peekActive && !activeMenu && !Suppress();

    static void ScheduleHide()
    {
        if (!overBar && !overPanel && !dragging && !pressPending && drawer.Pressed < 0 && !activeMenu)
            hideAt = Math.Min(hideAt, Environment.TickCount64 + HudGeometry.LeaveMs);
    }

    static void Expand()
    {
        if (hidden || App.Locked || App.Off || peekActive || Suppress()) return;
        foldedPin = false;
        expanded = true; dirty = true; hover = -1;
        lastExpansion = Environment.TickCount64;
        hideAt = Never;
    }

    static void ExpandUnderPointer(Point origin)
    {
        // A hover or a double click can move an unrelated metric beneath the
        // pointer. Keep that gesture from opening an unintended drawer.
        revealPoint = origin;
        revealUntil = Environment.TickCount64 + 185;
        Expand();
    }

    static void Swap()
    {
        hidden = !hidden;
        if (hidden) { FinishPeek(); Retreat(); }
        dirty = true;
    }

    static bool FullBar(Settings c) => expanded || panelOpen || (c.Horizon.Pinned && !foldedPin);

    static void ToggleExpanded()
    {
        if (hidden)
        {
            hidden = false;
            foldedPin = false;
            if (!App.Config.Horizon.Pinned) Expand();
            dirty = true;
            return;
        }
        if (Suppress() || App.Locked || App.Off || peekActive) return;
        // The shortcut controls visibility. Only the explicit pin command
        // edits the user's preference, even with an open drawer.
        var c = App.Config;
        if (FullBar(c))
        {
            HidePop(); expanded = false; foldedPin = c.Horizon.Pinned;
            hover = -1; dirty = true;
        }
        else Expand();
    }

    static void TogglePin() => App.Edit(c => c.Horizon.Pinned = !c.Horizon.Pinned);

    static void Choose(int index) => App.Edit(c => { c.Page = index; c.Auto = false; });

    // Wheel messages can contain several detents, or a fraction of one.
    static int WheelSteps(ref int residual, nuint w)
    {
        residual += (short)(w >> 16);
        int steps = residual / 120;
        residual %= 120;
        return steps;
    }

    static int Turn(int current, int steps, int count) => (current - steps % count + count) % count;

    static void TurnPage(int steps)
    {
        int selected = App.Config.Choose(App.Latest);
        // The writer may drain several gestures into the same settings copy.
        // Resolve relative turns against that copy in their original order.
        App.Edit(c =>
        {
            c.Page = Turn(c.Auto ? selected : c.Page, steps, c.Profiles.Length);
            c.Auto = false;
        });
    }

    static int HitSlot(int x, int y)
    {
        if (x < 0 || y < 0 || x >= rect.W || y >= rect.H || frame.HorizonMode != 2) return -1;
        for (int i = 0; i < frame.Count; i++)
            if (x < frame.Slots[i].X + frame.Slots[i].Width) return i;
        return -1;
    }

    internal static bool DragThreshold(int dx, int dy, int width, int height) =>
        Math.Abs((long)dx) >= Math.Max(1, width) || Math.Abs((long)dy) >= Math.Max(1, height);

    // Middle click bypasses the automatic CPU/frame/decision tab choice.
    // Only a complete gesture on the same displayed slot is accepted. No
    // new capture, key registration or persistent configuration is needed.
    static void ReadMetric(int x, int y, bool down)
    {
        int pressed = middleSlot;
        middleSlot = -1;
        if (!InputReady() || pressPending || dragging) return;
        int slot = HitSlot(x, y);
        if (slot < 0) return;
        if (down)
        {
            middleSlot = slot; middleX = x; middleY = y;
            middlePage = page; middleAt = Environment.TickCount64;
            return;
        }
        int slop = HudGeometry.Px(6, dpiScale);
        if (slot == pressed && ReferenceEquals(page, middlePage) && Environment.TickCount64 - middleAt <= 2000 &&
            !DragThreshold(x - middleX, y - middleY, slop, slop))
            OpenBladeForSlot(slot, readout: true);
    }

    static void Press(int x, int y)
    {
        middleSlot = -1;
        if (!InputReady() || pressPending || dragging) return;
        hoverAfterDrop = 0;
        EndCover();
        dragPoint = new() { X = x, Y = y };
        if (!ClientToScreen(BarWindow, ref dragPoint)) return;
        pressedPill = frame.HorizonMode == 1;
        pressedSlot = HitSlot(x, y);
        int slop = HudGeometry.Px(5, dpiScale);
        if (!pressedPill && Environment.TickCount64 < revealUntil &&
            !DragThreshold(dragPoint.X - revealPoint.X, dragPoint.Y - revealPoint.Y, slop, slop))
            pressedSlot = -1;
        revealUntil = 0;
        dragRect = rect; dragOrigin = dragMonitor = ScreenId; snapX = snapY = 0;
        pressPending = true; hideAt = Never;
        captureUntil = Environment.TickCount64 + 12000;
        SetCapture(BarWindow);
        if (GetCapture() != BarWindow) EndDrag(false);
        else DragSink(true);
    }

    static void Move(int x, int y)
    {
        if (!pressPending && !dragging) return;
        var pos = new Point { X = x, Y = y };
        if (!InputReady() || !ClientToScreen(BarWindow, ref pos)) { EndDrag(false); return; }
        captureUntil = Environment.TickCount64 + 12000;
        int dx = pos.X - dragPoint.X, dy = pos.Y - dragPoint.Y;
        int threshold = HudGeometry.Px(6, dpiScale);
        if (pressPending)
        {
            if (!DragThreshold(dx, dy, threshold, threshold)) return;
            HidePop();
            pressPending = false; dragging = true;
        }
        for (int i = 0; i < screens.Count; i++)
        {
            if (!screens[i].Bounds.Has(pos)) continue;
            if (ProtectMonitor(monitorHandles[i])) { EndDrag(false); return; }
            if (dragMonitor != i) { dragMonitor = i; snapX = snapY = 0; }
            break;
        }
        if (dragMonitor >= screens.Count) { EndDrag(false); return; }
        var area = screens[dragMonitor].Work;
        int left = HudGeometry.Snap(dragRect.L + dx, area.L, area.R - rect.W, scales[dragMonitor], ref snapX);
        int top = HudGeometry.Snap(dragRect.T + dy, area.T, area.B - rect.H, scales[dragMonitor], ref snapY);
        if (left == rect.L && top == rect.T) return;
        rect = new(left, top, rect.W, rect.H);
        if (!App.Offscreen) SetWindowPos(BarWindow, -1, left, top, 0, 0, 0x11);
    }

    static void EndDrag(bool commit)
    {
        if (!pressPending && !dragging) return;
        bool moved = dragging && (rect.L != dragRect.L || rect.T != dragRect.T);
        pressPending = dragging = false; captureUntil = Never;
        DragSink(false);
        if (GetCapture() == BarWindow) ReleaseCapture();
        if (!moved) return;
        if (!commit || dragMonitor >= screens.Count)
        {
            rect = dragRect;
            if (!App.Offscreen) SetWindowPos(BarWindow, -1, rect.L, rect.T, 0, 0, 0x11);
            dirty = true;
            return;
        }
        int index = dragMonitor, left = rect.L, top = rect.T;
        var area = screens[index].Work;
        string dock = top == area.T ? "top" : rect.B == area.B ? "bottom" : "float";
        int targetWidth = rect.W;
        if (index != dragOrigin && page != null)
        {
            int available = DesktopWidth(index);
            int dip = pressedPill ? Math.Min(HudGeometry.PillWidth, available) :
                HudGeometry.Width(page.Slots.Sum(slot => slot.Width), page.Slots.Length, available);
            targetWidth = HudGeometry.Px(dip, scales[index]);
            int targetHeight = HudGeometry.Px(pressedPill ? HudGeometry.PillHeight : HudGeometry.BarHeight, scales[index]);
            left = HudGeometry.DropPosition(left, area.L, area.R, dragRect.W, targetWidth, dragPoint.X - dragRect.L);
            top = HudGeometry.DropPosition(top, area.T, area.B, dragRect.H, targetHeight, dragPoint.Y - dragRect.T);
        }
        int offset = HudGeometry.DockOffset(area.W, targetWidth, left - area.L);
        hoverAfterDrop = Environment.TickCount64 + HudGeometry.DwellMs;
        // Save asynchronously. A sample arriving during the write should not
        // snap the window back to the previous location for a single frame.
        awaitingDock = true; dockMonitor = index; pendingDock = dock;
        dockX = left; dockY = top; dockOffset = offset;
        dockRevision = App.Config.Revision;
        dockUntil = Environment.TickCount64 + 1500;
        dirty = true;
        App.Edit(c =>
        {
            c.Monitor = index; c.Dock = dock; c.X = left; c.Y = top; c.DockOffset = offset;
        });
    }

    static void Release(int x, int y)
    {
        if (!pressPending && !dragging) return;
        Move(x, y);
        if (!pressPending && !dragging) return;
        bool allowed = InputReady();
        bool click = !dragging && allowed && x >= 0 && x < rect.W && y >= 0 && y < rect.H;
        int up = HitSlot(x, y);
        bool open = click && HudGeometry.ReportableClick(pressedSlot, up, dragging, !allowed);
        bool reveal = click && pressedPill;
        EndDrag(allowed);
        if (reveal) ExpandUnderPointer(dragPoint);
        else if (open) OpenBladeForSlot(up);
        if (!overBar && !overPanel) ScheduleHide();
    }

    static void PointerMove(int x, int y)
    {
        if (pressPending || dragging) { Move(x, y); return; }
        if (!InputReady()) return;
        if (!trackingBar) trackingBar = Track(BarWindow, App.Config.Horizon.CeilingKiss && frame.HorizonMode == 1);
        hideAt = Never;
        if (!overBar)
        {
            overAt = Environment.TickCount64; overBar = true;
            wheel = 0; dirty = true;
        }
        int next = HitSlot(x, y);
        if (middleSlot >= 0)
        {
            int slop = HudGeometry.Px(6, dpiScale);
            if (next != middleSlot || DragThreshold(x - middleX, y - middleY, slop, slop)) middleSlot = -1;
        }
        if (next != hover) { hover = next; dirty = true; }
    }

    static bool sleeping;
    static Sample wakeSample;
    static long wakeUntil = Never;
    static int activeSamples;

    // The daemon publishes a locked heartbeat without GPU or window data.
    // On resume, the first active sample can still precede the sensor worker.
    // Wait for fresh evidence, with a bounded fallback for unsupported GPUs.
    static bool WaitingForActivity(Sample s, long now)
    {
        if (wakeUntil == Never) return s.Locked;
        if (now < wakeUntil)
        {
            if (s.Locked || ReferenceEquals(s, wakeSample)) return true;
            wakeSample = s;
            if (!s.ActivityReady && ++activeSamples < 3) return true;
        }
        wakeUntil = Never;
        wakeSample = null;
        return s.Locked;
    }

    static void SleepState()
    {
        if (App.Locked || App.Off)
        {
            sleeping = true;
            wakeUntil = Never;
            wakeSample = null;
            peekLatched = false;
            FinishPeek(); Retreat();
        }
        else if (sleeping)
        {
            sleeping = false;
            wakeSample = App.Latest;
            activeSamples = 0;
            wakeUntil = Environment.TickCount64 + 4500;
        }
        dirty = true; App.Wake();
    }

    [UnmanagedCallersOnly]
    static nint Proc(nint h, uint msg, nuint w, nint l)
    {
        try
        {
            if (msg == 0x21) return 3; // MA_NOACTIVATE
            if (msg == 0x14) return 1; // transparent background
            if (h == panel && panel != 0) return PanelProc(h, msg, w, l);
            if ((h == peekWindow || h == handoff) && h != 0 && msg == 0x84) return -1;
            if (h == bitmapWindow && h != 0 && msg == 15 && bitmapBar != null)
            {
                bitmapBar.PaintClient(); return 0;
            }
            if ((h == Handle || h == bitmapWindow) && h != 0)
            {
                // Ignore delayed leave/click messages from the other surface.
                if (h != BarWindow && msg is >= 0x200 and <= 0x215 or 0x2A1 or 0x2A3) return 0;
                if (msg == taskbar && taskbar != 0) { if (h == Handle && !App.Offscreen) Shell_NotifyIconW(0, ref tray); return 0; }
                int x = (short)(l & 0xFFFF), y = (short)((l >> 16) & 0xFFFF);
                switch (msg)
                {
                    case Update:
                        Volatile.Write(ref posted, 0);
                        if (activeMenu) ObserveSample(App.Latest, Environment.TickCount64);
                        sampleReady = true;
                        return 0;
                    case ThemesMsg: dirty = panelDirty = true; activeRegion = -1; return 0;
                    case FgMsg:
                        if (!activeMenu && w != 0) focusChanged = true;
                        return 0;
                    case StudioMsg: OpenStudio(); return 0;
                    case StudioNoticeMsg: Balloon("Pulse", "控制台已经打开，请切换到现有窗口。", 1); return 0;
                    case PreviewMsg: QueuePreview(); return 0;
                    case Alert:
                        if (l == 0x205) Popup();
                        else if (l == 0x203 || l == 0x405) OpenStudio();
                        return 0;
                    case 0xFF: HandleRawInput(l); break;
                    case 0x2E0:
                        if (!dragging && !pressPending)
                        {
                            Monitors(); activeRegion = -1; panelDirty = dirty = true;
                        }
                        return 0;
                    case 0x312:
                        // WM_HOTKEY can precede queued raw input for the
                        // modifier chord. The explicit shortcut takes priority.
                        if (w is 1 or 2 or 3) FinishPeek();
                        if (w == 1) Swap();
                        else if (w == 2) ToggleExpanded();
                        else if (w == 3 && !App.Locked && !App.Off) Stutter();
                        return 0;
                    case 0x84: return h == BarWindow && InputReady() ? 1 : -1;
                    case 0x205: if (InputReady()) Popup(); return 0;
                    case 0x201: Press(x, y); return 0;
                    case 0x207: ReadMetric(x, y, true); return 0;
                    case 0x208: ReadMetric(x, y, false); return 0;
                    case 0x200: PointerMove(x, y); return 0;
                    case 0x202: Release(x, y); return 0;
                    case 0x215: case 0x1F: middleSlot = -1; EndDrag(false); break;
                    case 0x2A1:
                        if (frame.HorizonMode == 1 && HudGeometry.HoverToExpand(App.Config.Horizon.Pinned && !foldedPin,
                            App.Config.Horizon.CeilingKiss, dragging || pressPending, overBar, !InputReady()))
                        {
                            if (Environment.TickCount64 < hoverAfterDrop)
                            {
                                // A hover started before the drop no longer
                                // describes a deliberate pause at this point.
                                trackingBar = Track(BarWindow, true);
                                return 0;
                            }
                            var pt = new Point { X = x, Y = y };
                            if (ClientToScreen(BarWindow, ref pt)) ExpandUnderPointer(pt);
                        }
                        return 0;
                    case 0x2A3:
                        overBar = trackingBar = false;
                        hover = middleSlot = -1; wheel = 0; dirty = true;
                        ScheduleHide();
                        return 0;
                    case 0x20A:
                        if (InputReady() && overBar && !pressPending && !dragging && frame.HorizonMode == 2 &&
                            App.Config.Horizon.TopEdgeWheel && Environment.TickCount64 - Math.Max(overAt, lastExpansion) >= 140)
                        {
                            int steps = WheelSteps(ref wheel, w);
                            if (steps != 0) TurnPage(steps);
                        }
                        return 0;
                    case 0x7E: case 0x1A:
                        if (h != Handle) return 0;
                        EndDrag(false); HidePop(); Monitors(); activeRegion = -1; dirty = true;
                        return 0;
                    case 0x2B1:
                        if (w == 7 || w == 8) { App.Locked = w == 7; SleepState(); }
                        return 0;
                    case 0x218:
                        if (h != Handle) return 1;
                        if (w == 0x8013 && l != 0 && *(uint*)(l + 16) >= 4) { App.Off = *(int*)(l + 20) == 0; SleepState(); }
                        else if (w == 4 || w == 18) { App.Off = w == 4; SleepState(); }
                        return 1;
                    case 15:
                        // Always validate WM_PAINT, including hidden windows. DComp
                        // surfaces are retained and need no presentation on exposure.
                        if (shown && !protectedScreen && !lite && gpuDevice != null && !gpuDevice.CheckDeviceState())
                            deviceLoss ??= new DeviceLostException("CheckDeviceState", gpuDevice.LastDeviceLostHr);
                        break;
                    case 0x11: return 1;
                    case 0x16: if (w == 0) return 0; goto case 16;
                    case ExitMsg: case 16: App.Ending = true; App.Wake(); PostQuitMessage(0); return 0;
                }
            }
        }
        catch (Exception e) { App.Error("窗口消息 " + msg, e); }
        return DefWindowProcW(h, msg, w, l);
    }
}
