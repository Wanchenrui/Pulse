using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Pulse;

internal sealed class DeviceLostException : InvalidOperationException
{
    public int HResultCode { get; }
    public DeviceLostException(string call, int hr) : base($"{call} (0x{hr:X8})") { HResultCode = hr; }
}

/// <summary>
/// Shared UI-thread D3D11 / DXGI / D2D1.1 / DWrite / DirectComposition device context.
/// Shared safely across Shell's Bar Renderer and the on-demand HudBlade drawer so
/// switching Shell to LiteRenderer never destroys HudBlade's live device.
/// Zero external references (compatible with standalone GraphicsProbe.csproj).
/// </summary>
internal sealed unsafe class GraphicsDeviceContext : IDisposable
{
    [DllImport("d3d11.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3D11CreateDevice(nint adapter, uint type, nint software, uint flags, int* levels,
        uint count, uint sdk, nint* device, int* level, nint* immediate);
    [DllImport("dcomp.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DCompositionCreateDevice(nint dxgi, Guid* iid, nint* device);
    [DllImport("d2d1.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D2D1CreateDevice(nint dxgi, nint options, nint* device);
    [DllImport("dwrite.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DWriteCreateFactory(int type, Guid* iid, nint* factory);

    internal const int Bgra8 = 87;
    internal const uint DxgiSwapChainFlagWaitableObject = 0x40;
    private const int DxgiErrorDeviceRemoved = unchecked((int)0x887A0005);
    private const int DxgiErrorDeviceHung = unchecked((int)0x887A0006);
    private const int DxgiErrorDeviceReset = unchecked((int)0x887A0007);
    private const int DxgiErrorWasStillDrawing = unchecked((int)0x887A000A);
    private const int D2dErrRecreateTarget = unchecked((int)0x8899000C);

    private static uint nextGeneration;

    internal nint D3d, Immediate, Dxgi, D2d, DWrite, Composition;
    internal uint Generation { get; }
    internal bool IsDeviceLost { get; private set; }
    internal int LastDeviceLostHr { get; private set; }
    internal bool IsDisposed { get; private set; }

    internal static nint V(nint p, int slot) => (*(nint**)p)[slot];

    internal static bool IsDeviceLostHr(int hr) =>
        hr == DxgiErrorDeviceRemoved || hr == DxgiErrorDeviceHung ||
        hr == DxgiErrorDeviceReset || hr == D2dErrRecreateTarget;

    internal static bool IsTransientBusy(int hr) => hr == DxgiErrorWasStillDrawing;

    internal static void Check(int hr, string call)
    {
        if (hr >= 0) return;
        if (IsDeviceLostHr(hr)) throw new DeviceLostException(call, hr);
        throw new InvalidOperationException($"{call} (0x{hr:X8})");
    }

    internal static void Release(ref nint p)
    {
        nint t = p;
        p = 0;
        if (t != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)V(t, 2))(t);
    }

    internal static nint Query(nint obj, Guid iid)
    {
        nint ptr = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)V(obj, 0))(obj, &iid, &ptr), "QueryInterface");
        return ptr;
    }

    internal static nint Create(nint obj, int slot, string api)
    {
        nint ptr = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)V(obj, slot))(obj, &ptr), api);
        return ptr;
    }

    internal static void Put(nint obj, int slot, nint value, string api) =>
        Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)V(obj, slot))(obj, value), api);

    internal void MarkDeviceLost(int hr)
    {
        if (!IsDeviceLost)
        {
            IsDeviceLost = true;
            LastDeviceLostHr = hr;
        }
    }

    internal bool CheckDeviceState()
    {
        if (IsDisposed || D3d == 0) return false;
        if (IsDeviceLost) return false;
        int reason = ((delegate* unmanaged[Stdcall]<nint, int>)V(D3d, 39))(D3d); // GetDeviceRemovedReason
        if (reason < 0)
        {
            MarkDeviceLost(reason);
            return false;
        }
        if (Composition != 0)
        {
            int valid = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint, int*, int>)V(Composition, 26))(Composition, &valid); // CheckDeviceState
            if (hr < 0 || valid == 0)
            {
                MarkDeviceLost(hr < 0 ? hr : DxgiErrorDeviceRemoved);
                return false;
            }
        }
        return true;
    }

    internal GraphicsDeviceContext(bool createComposition = true) : this(createComposition, false) { }

    // D3D11CreateDevice can take hundreds of milliseconds after a long idle.
    // The worker creates only the thread-safe D3D device. Its immediate context
    // is never used there. Publish the pair once, then the UI owns both.
    internal static GraphicsDeviceContext PrepareDevice() => new(false, true);
    private GraphicsDeviceContext(bool createComposition, bool defer)
    {
        Generation = Interlocked.Increment(ref nextGeneration);
        try
        {
            // BGRA support is mandatory for shared DXGI/D2D/DComp surfaces.
            nint device = 0, dc = 0;
            int level = 0;
            int hr = D3D11CreateDevice(0, 1, 0, 0x20, null, 0, 7, &device, &level, &dc);
            if (hr < 0)
                Check(D3D11CreateDevice(0, 5, 0, 0x20, null, 0, 7, &device, &level, &dc), "D3D11CreateDevice");
            D3d = device;
            Immediate = dc;
            if (level < 0xa000) throw new NotSupportedException("需要 Direct3D 功能级别 10.0");
            if (!defer) Attach(createComposition);
        }
        catch { Dispose(); throw; }
    }

    internal void Attach(bool createComposition = true)
    {
        if (IsDisposed || D3d == 0 || Dxgi != 0) throw new InvalidOperationException("图形设备状态无效");
        try
        {
            nint p = 0;
            Dxgi = Query(D3d, new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c"));
            Check(D2D1CreateDevice(Dxgi, 0, &p), "D2D1CreateDevice");
            D2d = p;
            // Keep the glyph atlas bounded. No intermediate bitmap per widget or per tick.
            ((delegate* unmanaged[Stdcall]<nint, ulong, void>)V(D2d, 6))(D2d, 2 * 1024 * 1024);
            Guid writeId = new("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");
            Check(DWriteCreateFactory(0, &writeId, &p), "DWriteCreateFactory");
            DWrite = p;
            if (createComposition)
            {
                Guid compId = new("c37ea93a-e7aa-450d-b16f-9746cb0407f3");
                Check(DCompositionCreateDevice(Dxgi, &compId, &p), "DCompositionCreateDevice");
                Composition = p;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal nint Texture(int w, int h, int format, int bind, bool staging = false)
    {
        int* desc = stackalloc int[11] { w, h, 1, 1, format, 1, 0, staging ? 3 : 0, bind, staging ? 0x20000 : 0, 0 };
        nint t = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, int*, nint, nint*, int>)V(D3d, 5))(D3d, desc, 0, &t), "CreateTexture2D");
        return t;
    }

    internal void Upload(nint resource, void* data, int pitch) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, int, nint, void*, int, int, void>)V(Immediate, 48))
            (Immediate, resource, 0, 0, data, pitch, 0);

    internal void Copy(nint to, nint from) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)V(Immediate, 47))(Immediate, to, from);

    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        Release(ref Composition);
        Release(ref D2d);
        Release(ref DWrite);
        Release(ref Dxgi);
        Release(ref Immediate);
        Release(ref D3d);
    }
}

// Narrow Win64 COM surface, matched against d3d11.h, d2d1_1.h, dxgi1_2.h and dcomp.h.
// All interfaces are owned by the UI thread. No RCWs, type libraries, WPF or GDI+.
internal sealed unsafe partial class Renderer : WidgetPainter
{
    [DllImport("kernel32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CloseHandle(nint handle);

    private readonly GraphicsDeviceContext device;
    private readonly bool ownsContext;

    // Thin aliases preserve RenderPreview.cs and Probe.cs untouched.
    private nint d3d => device.D3d;
    private nint immediate => device.Immediate;
    private nint dwrite => device.DWrite;
    private nint composition => device.Composition;
    private const int Bgra8 = GraphicsDeviceContext.Bgra8;

    private nint context, brush;
    private nint target, visual, fade, waitable;
    internal nint chain, backBuffer, canvas;
    private nint bitmap, material;

    private bool visualDirty;
    private bool pendingPresent;
    [DllImport("kernel32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WaitForSingleObject(nint handle, uint timeout);

    private bool granted, backingOff, animateOnCommit, fromBottom;
    private float requestedVisibility = 1f;
    private long due;
    internal long RetryDue => LastPresentBusy ? due : long.MaxValue;
    internal nint PendingWaitable => LastPresentBusy && !granted && !backingOff ? waitable : 0;
    internal void Grant() => granted = true;
    internal void Enter(bool bottom) { animateOnCommit = true; fromBottom = bottom; }

    internal GraphicsDeviceContext Device => device;
    internal bool LastPresentBusy { get; private set; }
    internal nint FrameLatencyWaitable => waitable;

    private static nint V(nint p, int slot) => GraphicsDeviceContext.V(p, slot);
    private static void Check(int hr, string call) => GraphicsDeviceContext.Check(hr, call);
    private static void Release(ref nint p) => GraphicsDeviceContext.Release(ref p);
    private static nint Query(nint obj, Guid iid) => GraphicsDeviceContext.Query(obj, iid);
    private static nint Create(nint obj, int slot, string api) => GraphicsDeviceContext.Create(obj, slot, api);
    private static void Put(nint obj, int slot, nint value, string api) => GraphicsDeviceContext.Put(obj, slot, value, api);
    private nint Texture(int w, int h, int format, int bind, bool staging = false) => device.Texture(w, h, format, bind, staging);
    private void Upload(nint resource, void* data, int pitch) => device.Upload(resource, data, pitch);
    private void Copy(nint to, nint from) => device.Copy(to, from);

    public Renderer(nint hwnd) : this(hwnd, new GraphicsDeviceContext(createComposition: hwnd != 0), ownsContext: true)
    {
    }

    internal Renderer(nint hwnd, GraphicsDeviceContext shared, bool ownsContext = false) : base(hwnd)
    {
        device = shared ?? throw new ArgumentNullException(nameof(shared));
        this.ownsContext = ownsContext;
        try
        {
            nint p = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)V(device.D2d, 4))(device.D2d, 0, &p), "CreateDeviceContext");
            context = p;
            ((delegate* unmanaged[Stdcall]<nint, int, void>)V(context, 34))(context, 2); // grayscale alpha text
            Vector4 white = Vector4.One;
            Check(((delegate* unmanaged[Stdcall]<nint, Vector4*, nint, nint*, int>)V(context, 8))(context, &white, 0, &p), "CreateSolidColorBrush");
            brush = p;
            if (hwnd != 0)
            {
                if (composition == 0)
                    throw new InvalidOperationException("共享图形设备未启用 DirectComposition");
                Check(((delegate* unmanaged[Stdcall]<nint, nint, int, nint*, int>)V(composition, 6))(composition, hwnd, 1, &p), "CreateTargetForHwnd");
                target = p;
                visual = Create(composition, 7, "CreateVisual");
                fade = Create(composition, 23, "CreateEffectGroup");
                Put(visual, 10, fade, "SetEffect");
                Put(target, 3, visual, "SetRoot");
                visualDirty = true;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void CreateChain(int w, int h)
    {
        nint adapter = Create(device.Dxgi, 7, "GetAdapter"), factory = 0;
        try
        {
            Guid id = new("50c83a1c-e072-4c48-87b0-3630fa36a6d0");
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)V(adapter, 6))(adapter, &id, &factory), "GetParent");
            // Stretch, flip-sequential, premultiplied alpha. Use waitable object on live HWNDs when supported.
            uint flags = hwnd != 0 ? GraphicsDeviceContext.DxgiSwapChainFlagWaitableObject : 0u;
            int* desc = stackalloc int[12] { w, h, Bgra8, 0, 1, 0, 32, 2, 0, 3, 1, (int)flags };
            nint p = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint, nint, int*, nint, nint*, int>)V(factory, 24))
                (factory, d3d, desc, 0, &p);
            if (hr < 0 && flags != 0)
            {
                desc[11] = 0;
                flags = 0;
                hr = ((delegate* unmanaged[Stdcall]<nint, nint, int*, nint, nint*, int>)V(factory, 24))
                    (factory, d3d, desc, 0, &p);
            }
            Check(hr, "CreateSwapChainForComposition");
            chain = p;

            if (flags != 0)
            {
                Guid chain2Id = new("a8be2ac4-199f-4946-b331-79599fb98de7");
                nint chain2 = 0;
                if (((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)V(chain, 0))(chain, &chain2Id, &chain2) >= 0 && chain2 != 0)
                {
                    try
                    {
                        ((delegate* unmanaged[Stdcall]<nint, uint, int>)V(chain2, 31))(chain2, 1); // SetMaximumFrameLatency(1)
                        waitable = ((delegate* unmanaged[Stdcall]<nint, nint>)V(chain2, 33))(chain2); // GetFrameLatencyWaitableObject
                    }
                    finally { Release(ref chain2); }
                }
            }
        }
        finally { Release(ref factory); Release(ref adapter); }
    }

    protected override void Resize(int w, int h)
    {
        if (w < 1 || h < 1 || w > 16384 || h > 2048) throw new ArgumentOutOfRangeException(nameof(w));
        FreeSurfaces();
        width = w;
        height = h;
        if (hwnd != 0)
        {
            CreateChain(w, h);
            Guid iid = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
            nint p = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, int, Guid*, nint*, int>)V(chain, 9))(chain, 0, &iid, &p), "GetBuffer");
            backBuffer = p;
        }
        // Retain the material and final composite separately. Restoring one dirty slot is a GPU copy.
        material = Texture(w, h, Bgra8, 0);
        canvas = Texture(w, h, Bgra8, 32 | 8);
        nint surface = Query(canvas, new Guid("cafcb56c-6ac3-4889-bf47-9e23bbd260ec"));
        try
        {
            nint p = 0;
            int* props = stackalloc int[8] { Bgra8, 1, 0, 0, 3, 0, 0, 0 };
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int*, nint*, int>)V(context, 62))
                (context, surface, props, &p), "CreateBitmapFromDxgiSurface");
            bitmap = p;
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(context, 74))(context, bitmap);
        }
        finally { Release(ref surface); }
        if (hwnd != 0)
        {
            // Previous visual stays on-screen until a fully painted replacement commits.
            Put(visual, 15, chain, "SetContent");
            visibility = -1;
            granted = backingOff = LastPresentBusy = false;
            visualDirty = true;
            pendingPresent = false;
        }
    }

    private void FreeSurfaces()
    {
        if (context != 0) ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(context, 74))(context, 0);
        Release(ref bitmap);
        Release(ref canvas);
        Release(ref material);
        Release(ref backBuffer);
        if (waitable != 0) { CloseHandle(waitable); waitable = 0; }
        Release(ref chain);
    }

    protected override void RenderMaterial(float cut, float highlight)
    {
        uint* pixels = (uint*)NativeMemory.Alloc((nuint)(width * height), sizeof(uint));
        try
        {
            SurfaceMaterial.Bake(pixels, width, height, scale, theme, opacity, cut, highlight);
            Upload(material, pixels, width * 4);
        }
        finally { NativeMemory.Free(pixels); }
    }

    protected override void RestoreAll() => Copy(canvas, material);

    protected override void Restore(int x, int end)
    {
        if (end <= x) return;
        int* box = stackalloc int[6] { x, 0, 0, end, height, 1 };
        ((delegate* unmanaged[Stdcall]<nint, nint, int, int, int, int, nint, int, int*, void>)V(immediate, 46))
            (immediate, canvas, 0, x, 0, 0, material, 0, box);
    }

    // The compositor owns both easing curves. No timer, CPU-side animation loop
    // or per-frame Present is necessary during an entrance.
    private void Ease(nint obj, int method, float start, float end)
    {
        nint animation = Create(composition, 25, "CreateAnimation");
        try
        {
            const float duration = .12f;
            float d = end - start;
            Check(((delegate* unmanaged[Stdcall]<nint, double, float, float, float, float, int>)V(animation, 5))
                (animation, 0, start, 3 * d / duration, -3 * d / (duration * duration),
                d / (duration * duration * duration)), "AddCubic");
            Check(((delegate* unmanaged[Stdcall]<nint, double, float, int>)V(animation, 8))
                (animation, duration, end), "End");
            Put(obj, method, animation, "SetAnimation");
        }
        finally { Release(ref animation); }
    }

    private void Commit(float next)
    {
        if (animateOnCommit)
        {
            Ease(fade, 3, next * .76f, next);
            Ease(visual, 5, (fromBottom ? 1 : -1) * 3 * scale, 0);
            animateOnCommit = false;
            visibility = next;
            visualDirty = true;
        }
        else if (visibility != next)
        {
            Check(((delegate* unmanaged[Stdcall]<nint, float, int>)V(fade, 4))(fade, next), "SetOpacity");
            visibility = next;
            visualDirty = true;
        }
        if (visualDirty)
        {
            Check(((delegate* unmanaged[Stdcall]<nint, int>)V(composition, 3))(composition), "Commit");
            visualDirty = false;
            Commits++;
        }
    }

    // Called only by the UI loop after a frame-latency signal, or on the
    // bounded fallback timeout for drivers that do not implement one.
    internal void RetryPresent()
    {
        if (!LastPresentBusy || disposed || hwnd == 0) return;
        granted = true;
        Present(false, requestedVisibility);
    }
    internal void CancelDeferred()
    {
        if (LastPresentBusy) validAfterCancel = false;
        pendingPresent = LastPresentBusy = granted = backingOff = animateOnCommit = false;
    }
    private bool validAfterCancel = true;
    protected override void Present(bool painted, float newVisibility)
    {
        if (hwnd == 0) return;
        requestedVisibility = newVisibility;
        if (painted || pendingPresent || !validAfterCancel)
        {
            if (backingOff && Environment.TickCount64 < due) return;
            backingOff = false;
            bool wait = !granted && waitable != 0 && WaitForSingleObject(waitable, 0) == 258; // WAIT_TIMEOUT
            if (wait || !granted && LastPresentBusy && waitable == 0 && Environment.TickCount64 < due)
            {
                pendingPresent = true;
                if (!LastPresentBusy)
                {
                    Backpressure++;
                    due = Environment.TickCount64 + 90;
                }
                LastPresentBusy = true;
                return;
            }
            granted = false;
            Copy(backBuffer, canvas);
            const int DxgiPresentDoNotWait = 8;
            int hr = ((delegate* unmanaged[Stdcall]<nint, int, int, int>)V(chain, 8))
                (chain, 0, DxgiPresentDoNotWait);
            if (GraphicsDeviceContext.IsTransientBusy(hr))
            {
                pendingPresent = LastPresentBusy = true;
                // A signaled latency handle does not guarantee that Present
                // itself won't be busy. Delay retries in this exceptional path.
                backingOff = true;
                due = Environment.TickCount64 + 20;
                Backpressure++;
                return;
            }
            if (hr < 0)
            {
                if (GraphicsDeviceContext.IsDeviceLostHr(hr)) device.MarkDeviceLost(hr);
                Check(hr, "Present");
            }
            Presents++;
            validAfterCancel = true;
            pendingPresent = LastPresentBusy = false;
        }
        Commit(newVisibility);
    }

    public override void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            if (target != 0 && composition != 0 && !device.IsDeviceLost)
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, int>)V(target, 3))(target, 0); // SetRoot(0)
                ((delegate* unmanaged[Stdcall]<nint, int>)V(composition, 3))(composition); // Commit()
            }
        }
        catch { }
        FreeText();
        FreeSurfaces();
        Release(ref fade);
        Release(ref visual);
        Release(ref target);
        Release(ref brush);
        Release(ref context);
        if (ownsContext) device.Dispose();
    }
}
