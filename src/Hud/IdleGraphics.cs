using static Pulse.Native;
namespace Pulse;

static unsafe partial class Shell
{
    // The original HWND stays registered for IPC, raw input and tray callbacks.
    // The CPU client and the DComp client have different immutable window styles.
    // The old one remains visible until its replacement has submitted a frame.
    const uint BitmapStyle = WindowStyle & ~0x00200000u;
    const int CacheDuration = 15000, PromoteDelay = 550;
    static nint bitmapWindow, visibleWindow;
    static BitmapPainter bitmapBar;
    static Renderer cachedGpu;
    static long discardAt = Never, promoteAt = Never, coverUntil = Never, gpuRetryAfter;
    static bool bitmapUnavailable;
    static bool CpuBar => renderer is BitmapPainter;
    static nint Destination => CpuBar ? bitmapWindow : Handle;
    static nint BarWindow => shown && visibleWindow != 0 ? visibleWindow : Destination;

    static bool CanUseBitmap(Settings c, Profile p)
    {
        if (bitmapUnavailable || c.Horizon.Pinned || c.Lite || TemporaryLite) return false;
        // A redirected GDI client is opaque. Explicit translucent settings and
        // custom low-opacity themes keep the original alpha-composited path.
        return p.Opacity < 0 ? themes.Get(p.Theme).Opacity >= .95f : p.Opacity >= 1;
    }

    static void DestroyBitmap()
    {
        coverUntil = promoteAt = Never;
        if (bitmapWindow != 0)
        {
            var h = bitmapWindow;
            bitmapWindow = 0;
            DestroyWindow(h);
        }
        bitmapBar?.Dispose();
        bitmapBar = null;
    }

    static bool PrepareBitmap()
    {
        if (bitmapBar != null) return true;
        try
        {
            bitmapWindow = CreateWindowExW(BitmapStyle, Class, "Pulse.Surface", WsPopup, -30000, -30000,
                HudGeometry.PillWidth, HudGeometry.PillHeight, 0, 0, GetModuleHandleW(0), 0);
            if (bitmapWindow == 0) throw new System.ComponentModel.Win32Exception();
            bitmapBar = new BitmapPainter(bitmapWindow);
            return true;
        }
        catch (Exception ex)
        {
            bitmapUnavailable = true;
            DestroyBitmap();
            App.Error("静态界面", ex);
            return false;
        }
    }

    static void EvictGpu()
    {
        discardAt = Never;
        pendingDevice?.Cancel(); pendingDevice = null;
        if (!panelOpen) DestroyPanel();
        cachedGpu?.Dispose(); cachedGpu = null;
        ReleaseDevice();
    }

    static void EndCover()
    {
        if (coverUntil != Never && bitmapWindow != 0 && visibleWindow != bitmapWindow)
            ShowWindow(bitmapWindow, 0);
        coverUntil = Never;
    }

    static void SelectRenderer(bool compact, bool allowBitmap, long now)
    {
        if (compact)
        {
            promoteAt = Never;
            // A short glance ending before the worker finishes must not
            // leave an unclaimed device waiting behind a software pill.
            if (CpuBar && pendingDevice != null)
            {
                pendingDevice.Cancel();
                pendingDevice = null;
            }
            // One graphics backend for a burst of actions. Repeated capsule,
            // expanded bar and drawer clicks should not alternate HWNDs.
            if (gpuDevice != null)
            {
                if (discardAt == Never) discardAt = now + CacheDuration;
                if (now < discardAt || overBar) return;
            }
            if (!CpuBar)
            {
                if (!PrepareBitmap()) { discardAt = Never; return; }
                cachedGpu = renderer as Renderer;
                cachedGpu?.CancelDeferred();
                renderer = bitmapBar;
                activeRegion = -1; dirty = true;
            }
            return;
        }
        discardAt = Never;
        if (!CpuBar) return;
        // The software bar is fully interactive while the worker builds a device.
        // Never replace a pressed surface or an open drawer under the pointer.
        if (gpuDevice == null)
        {
            if (panelOpen)
            {
                pendingDevice?.Cancel(); pendingDevice = null;
                promoteAt = Never;
                return;
            }
            if (pendingDevice == null)
            {
                if (promoteAt == Never) promoteAt = Math.Max(now + PromoteDelay, allowBitmap ? gpuRetryAfter : 0);
                if (now < promoteAt) return;
            }
            promoteAt = Never;
            pendingDevice ??= new DeviceRequest();
            if (!pendingDevice.TryTake(out var device, out var error)) return;
            pendingDevice = null;
            try
            {
                if (error != null) throw error;
                device.Attach();
            }
            catch (Exception ex)
            {
                device?.Dispose();
                // A failed optional upgrade must not tear down a working
                // software surface or lead to a tight device creation loop.
                if (!allowBitmap) { renderer = null; throw; }
                promoteAt = gpuRetryAfter = now + 60000;
                App.Error("图形加速", ex);
                return;
            }
            gpuRetryAfter = 0;
            gpuDevice = device;
            deviceGen = device.Generation;
        }
        if (panelOpen && panelShown) return;
        if (!panelOpen && panelPainter is BitmapPainter) DestroyPanel();
        renderer = null;
        activeRegion = -1; dirty = true;
    }

    static void RevealBar()
    {
        var next = Destination;
        if (shown && visibleWindow == next)
        {
            if (CpuBar) bitmapBar.RefreshClient();
            if (CpuBar && gpuDevice != null) EvictGpu();
            return;
        }
        nint prior = shown ? visibleWindow : 0;
        visibleWindow = next;
        ShowWindow(next, 4);
        if (CpuBar) bitmapBar.RefreshClient(true);
        shown = true;
        if (prior != 0 && prior != next)
        {
            // Keep the last complete frame under the committed GPU image for
            // the compositor hand-off. Never leave an old hit area exposed.
            if (prior == bitmapWindow && GetWindowRect(prior, out var old) &&
                old.L == rect.L && old.T == rect.T && old.W == rect.W && old.H == rect.H)
                coverUntil = Environment.TickCount64 + 36;
            else ShowWindow(prior, 0);
            trackingBar = overBar && Track(next, frame.HorizonMode == 1 && App.Config.Horizon.CeilingKiss);
        }
        if (CpuBar && gpuDevice != null) EvictGpu();
        if (handoff != 0) handoffUntil = Environment.TickCount64 + 36;
    }
}
