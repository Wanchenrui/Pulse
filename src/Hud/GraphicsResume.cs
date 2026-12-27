using System.Diagnostics;
using static Pulse.Native;
namespace Pulse;

static unsafe partial class Shell
{
    // A long hide releases all D3D resources. On return, paint a fully
    // interactive Lite frame immediately. Wait for a quiet interval before
    // creating a fresh device so protection flapping does not thrash D3D.
    static bool coldResume;
    static long restoreAt = Never, handoffUntil = Never, handoffDraws;
    static nint handoff;
    static DeviceRequest pendingDevice;

    sealed class DeviceRequest
    {
        readonly object gate = new();
        GraphicsDeviceContext result;
        Exception failure;
        bool cancelled, complete;

        internal DeviceRequest() => ThreadPool.QueueUserWorkItem(static item => item.Build(), this, false);

        void Build()
        {
            GraphicsDeviceContext owned = null;
            Exception error = null;
            lock (gate) if (cancelled) return;
            try { owned = GraphicsDeviceContext.PrepareDevice(); }
            catch (Exception ex) { error = ex; }
            lock (gate)
            {
                if (!cancelled)
                {
                    result = owned; failure = error; complete = true;
                    Notify();
                    return;
                }
            }
            owned?.Dispose();
        }

        internal bool TryTake(out GraphicsDeviceContext device, out Exception error)
        {
            lock (gate)
            {
                device = result; error = failure;
                result = null;
                return complete;
            }
        }

        internal void Cancel()
        {
            GraphicsDeviceContext owned;
            lock (gate) { cancelled = true; owned = result; result = null; }
            owned?.Dispose();
        }
    }

    static void EndHandoff()
    {
        handoffUntil = Never;
        if (handoff == 0) return;
        var h = handoff;
        handoff = 0;
        DestroyWindow(h);
    }

    static void PauseRestore()
    {
        EndHandoff();
        pendingDevice?.Cancel(); pendingDevice = null;
        restoreAt = Never;
    }

    static void CancelRestore()
    {
        PauseRestore();
        coldResume = false;
    }

    static void ResumeGraphics(long now)
    {
        if (!lite) SwitchRenderer(true);
        if (pendingDevice == null && restoreAt == Never) restoreAt = now + 550;
        if (!shown || overBar || panelOpen) return;
        if (pendingDevice == null)
        {
            if (now < restoreAt) return;
            restoreAt = Never;
            pendingDevice = new DeviceRequest();
        }
        if (!pendingDevice.TryTake(out var next, out var failure)) return;
        pendingDevice = null;
        try
        {
            if (failure != null) throw failure;
            next.Attach();
            // Preserve the previous good frame across the style change. This
            // window is passive and disappears after the first DComp commit.
            handoff = CreateWindowExW(LiteStyle | Passive, Class, "Pulse.Transfer", WsPopup,
                rect.L, rect.T, rect.W, rect.H, 0, 0, GetModuleHandleW(0), 0);
            if (handoff == 0) throw new System.ComponentModel.Win32Exception();
            long start = Stopwatch.GetTimestamp();
            ((LiteRenderer)renderer).CopyCurrentFrame(handoff);
            LastDraw = Stopwatch.GetTimestamp() - start; DrawTicks += LastDraw;
            ShowWindow(handoff, 4);
            handoffUntil = Environment.TickCount64 + 300;
            Draws++; handoffDraws++;
        }
        catch (Exception ex)
        {
            EndHandoff();
            next?.Dispose();
            App.Error("恢复完整绘制", ex);
            UpdateMaterialState(true);
            if (TemporaryLite) coldResume = false;
            else restoreAt = now + 1500;
            return;
        }
        ShowWindow(Handle, 0); shown = false;
        DestroyPanel();
        renderer.Dispose(); renderer = null;
        gpuDevice = next;
        deviceGen = next.Generation;
        lite = coldResume = false;
        SetWindowLongPtrW(Handle, -20, (nint)Style(false));
        SetWindowPos(Handle, -1, 0, 0, 0, 0, 0x37);
        activeRegion = -1; dirty = true;
    }
}
