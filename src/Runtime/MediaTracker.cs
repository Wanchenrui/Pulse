using System.Runtime.InteropServices;

namespace Pulse;

partial class Sample
{
    internal VisibleSurface[] Surfaces=[];
    internal int[] SoundingPids=[], RenderPids=[];
    internal long GpuProcessStamp;
    internal bool SessionsReady;
    internal nint[] ProtectedMonitors=[];
}

/// <summary>
/// Media ownership is reconstructed on the brain thread from a read-only process snapshot.
/// No window titles, screen pixels or audio are stored. In particular a global decoder
/// percentage is not proof that the foreground program is playing a video.
/// </summary>
internal sealed class MediaTracker
{
    readonly Dictionary<nint,long> hold=new();
    readonly HashSet<int> visible=new(),protectedRoots=new(),decoding=new(),sounding=new(),drawing=new();
    readonly Dictionary<int,int> roots=new(128);
    readonly Dictionary<int,(nint window,nint monitor,bool moreWindows,bool moreMonitors)> screens=new(8);
    bool ambiguous;
    internal bool Unassigned {get;private set;}
    readonly List<int> safe=new(64),foregroundPresenters=new(8),backgroundPresenters=new(4);
    readonly HashSet<int> activeMedia=new();
    readonly List<nint> monitors=new(4),expired=new(4);
    int[] previousVisible=[],previousSafe=[],previousPresenters=[],previousBackground=[];
    nint[] previousMonitors=[];
    internal long[] PresenterBirths {get;private set;}=[];
    internal long[] BackgroundBirths {get;private set;}=[];
    static long[] Births(int[] pids,Dictionary<int,JobRecord> table,long[] prior)
    {
        Span<long> next=stackalloc long[pids.Length];
        for(int i=0;i<pids.Length;i++)next[i]=table.TryGetValue(pids[i],out var row)?row.Birth:0;
        return next.SequenceEqual(prior)?prior:next.ToArray();
    }
    long pass=-1;
    static bool Wallpaper(string name)=>name.StartsWith("wallpaper",StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Lively.",StringComparison.OrdinalIgnoreCase)
        || name.Equals("Lively.exe",StringComparison.OrdinalIgnoreCase);
    static bool Music(string name)=>name.Equals("Spotify.exe",StringComparison.OrdinalIgnoreCase)
        ||name.Equals("CloudMusic.exe",StringComparison.OrdinalIgnoreCase)
        ||name.Equals("QQMusic.exe",StringComparison.OrdinalIgnoreCase)
        ||name.Equals("foobar2000.exe",StringComparison.OrdinalIgnoreCase);
    static bool Renderer(string name)=>name.Equals("msedgewebview2.exe",StringComparison.OrdinalIgnoreCase)
        || name.Equals("QtWebEngineProcess.exe",StringComparison.OrdinalIgnoreCase)
        || name.Contains("BrowserSubprocess",StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("WeChat",StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Weixin",StringComparison.OrdinalIgnoreCase);
    static bool Join(JobRecord child,JobRecord parent)
    {
        if(parent.Id==child.Id||parent.Birth>child.Birth||JobSafety.IsShell(parent.Name)||
           parent.Name.Equals("explorer.exe",StringComparison.OrdinalIgnoreCase)||Wallpaper(child.Name)!=Wallpaper(parent.Name))return false;
        return parent.Name.Equals(child.Name,StringComparison.OrdinalIgnoreCase)||Renderer(child.Name)
            ||SceneClassifier.IsPlayerName(parent.Name)&&!SceneClassifier.IsBrowser(child.Name);
    }
    int Root(int pid,Dictionary<int,JobRecord> all)
    {
        if(roots.TryGetValue(pid,out int root))return root;
        if(!all.TryGetValue(pid,out var row))return pid;
        for(int i=0;i<12&&row.Parent>0&&all.TryGetValue(row.Parent,out var parent)&&Join(row,parent);i++)row=parent;
        return roots[pid]=row.Id;
    }
    static int[] Freeze(List<int> list,int[] prev)=>CollectionsMarshal.AsSpan(list).SequenceEqual(prev)?prev:list.ToArray();
    void AddPresenter(int pid)
    {
        if(pid>0&&foregroundPresenters.Count<7&&!foregroundPresenters.Contains(pid))foregroundPresenters.Add(pid);
    }
    int SingleOwner()
    {
        foreach(int root in activeMedia)return root;
        return 0;
    }
    void AddBackground(int pid)
    {
        if(pid>0&&backgroundPresenters.Count<3&&!backgroundPresenters.Contains(pid))backgroundPresenters.Add(pid);
    }
    internal int[] Presenters=>previousPresenters;
    internal int[] Background=>previousBackground;

    // Call before a policy pass. Use the last stable process graph. All hardware PID
    // evidence and visible windows are also passed directly to the independent safety gate.
    internal void Resolve(Sample s,ProcessBook book,long now)=>Resolve(s,book.All,book.Pass,book.Ready,now);
    internal void Resolve(Sample s,Dictionary<int,JobRecord> all,long version,bool ready,long now)
    {
        if(pass!=version){pass=version;roots.Clear();}
        visible.Clear();safe.Clear();protectedRoots.Clear();decoding.Clear();sounding.Clear();drawing.Clear();
        foregroundPresenters.Clear();backgroundPresenters.Clear();activeMedia.Clear();screens.Clear();ambiguous=Unassigned=false;
        s.SecondaryPresenterVerified=s.VideoActive=s.VideoInFocus=s.MediaPlayback=s.MediaForeground=false;s.VideoEvidence="";
        foreach(var surface in s.Surfaces)
        {
            if(surface.Pid>0 && visible.Add(surface.Pid))safe.Add(surface.Pid);
        }
        s.VisiblePids=previousVisible=Freeze(safe,previousVisible);
        safe.Clear();
        if(s.Locked||!ready){previousPresenters=previousBackground=[];PresenterBirths=BackgroundBirths=[];return;}
        foreach(int id in s.AudioPids)protectedRoots.Add(Root(id,all));
        foreach(int id in s.EncodePids)protectedRoots.Add(Root(id,all));
        foreach(int id in s.ComputePids)protectedRoots.Add(Root(id,all));
        foreach(int id in s.DecodePids)
        {
            int root=Root(id,all);
            protectedRoots.Add(root);
            if(all.TryGetValue(id,out var r)&&!Wallpaper(r.Name))decoding.Add(root);
        }
        foreach(int id in s.SoundingPids)sounding.Add(Root(id,all));
        foreach(int id in s.RenderPids)drawing.Add(Root(id,all));
        int fg=Root(s.ForegroundPid,all);
        if(protectedRoots.Count>0)
            foreach(var row in all.Values)if(protectedRoots.Contains(Root(row.Id,all)))safe.Add(row.Id);
        s.ProtectedPids=previousSafe=Freeze(safe,previousSafe);
        bool decoded=false,audio=false;
        foreach(var w in s.Surfaces)
        {
            int root=Root(w.Pid,all);
            if(!all.TryGetValue(root,out var r)||Wallpaper(r.Name)||JobSafety.IsShell(r.Name))continue;
            var name=r.Name;
            bool hardware=decoding.Contains(root);
            bool nativePlayer=SceneClassifier.IsPlayerName(name)&&!Music(name);
            bool browser=SceneClassifier.IsBrowser(name);
            bool audible=sounding.Contains(root);
            bool rendered=drawing.Contains(root);
            // Quiet hardware video is valid. An audio-only tab or background music is not.
            bool software=!hardware&&audible&&rendered&&(nativePlayer||browser&&w.Fullscreen);
            if(!hardware&&!software)continue;
            // Window enumeration order need not group a browser's windows together.
            // A single spanning HWND is unambiguous. Two windows of the same
            // media family on different displays cannot be attributed by PID alone.
            if(screens.TryGetValue(root,out var prior))
            {
                // A spanning window can be enumerated as A1, A2, B1. Comparing
                // B1 to just A1 loses the second display. Remember both facts.
                prior.moreWindows|=prior.window!=w.Hwnd;
                prior.moreMonitors|=prior.monitor!=w.Monitor;
                screens[root]=prior;
            }
            else screens[root]=(w.Hwnd,w.Monitor,false,false);
            decoded|=hardware;audio|=audible;
            s.VideoActive=true;activeMedia.Add(root);
            if(root==fg)s.VideoInFocus=true;
            if(w.Monitor!=0)hold[w.Monitor]=now+9000;
        }
        // A second browser family with ambiguous windows cannot invalidate a
        // uniquely identified foreground player. With no such foreground player
        // only one family is eligible for the separate playback timeline.
        int selected=s.VideoInFocus?fg:activeMedia.Count==1?SingleOwner():0;
        ambiguous=screens.TryGetValue(selected,out var owners)&&owners.moreWindows&&owners.moreMonitors;
        Unassigned=ambiguous||selected==0&&activeMedia.Count>1;
        if(ambiguous)s.VideoInFocus=false;
        s.MediaPlayback=s.VideoActive;
        s.MediaForeground=s.VideoInFocus;
        s.VideoEvidence=!s.VideoActive?"":ambiguous?"同一播放进程有多屏窗口，仅保护相关屏幕，播放帧归属不明":
            decoded?(audio?"可见窗口与硬件解码、发声进程匹配":"可见窗口与硬件解码进程匹配"):
            "播放器渲染和音频活动同时出现";
        if(s.ForegroundPid>0&&all.TryGetValue(fg,out var front)&&!Wallpaper(front.Name))
        {
            // ETW PID filters are process-scoped, with space for 8 PIDs including
            // the foreground owner. Restrict secondary presenters to this family.
            foreach(int id in s.DecodePids)if(id!=s.ForegroundPid&&Root(id,all)==fg)AddPresenter(id);
            foreach(int id in s.RenderPids)if(id!=s.ForegroundPid&&Root(id,all)==fg)AddPresenter(id);
        }
        // Keep the playback timeline even while in focus. Only independently
        // observed foreground events enter the scheduler's frame blocks.
        if(s.VideoActive&&!ambiguous&&s.ForegroundPid>0)
        {
            if(selected>0)
            {
                foreach(int id in s.DecodePids)if(Root(id,all)==selected)AddBackground(id);
                foreach(int id in s.RenderPids)if(Root(id,all)==selected)AddBackground(id);
                foreach(var w in s.Surfaces)if(Root(w.Pid,all)==selected)AddBackground(w.Pid);
            }
        }
        while(foregroundPresenters.Count+backgroundPresenters.Count>7)foregroundPresenters.RemoveAt(foregroundPresenters.Count-1);
        foregroundPresenters.Sort();backgroundPresenters.Sort();
        // Discard an observation captured before a PID changed identity.
        if(s.PresentPid>0&&s.PresentPid!=s.ForegroundPid)
        {
            int ix=Array.IndexOf(previousPresenters,s.PresentPid);
            if(ix>=0&&(!all.TryGetValue(s.PresentPid,out var frontRow)||frontRow.Birth!=PresenterBirths[ix]))
            {
                s.PresentPid=0;s.ForegroundFrames=false;s.FrameCount=s.Spikes=0;
                s.Fps=s.P50=s.P95=s.P99=s.Low=double.NaN;s.FrameChain=0;s.PhiStutter=0;
                s.FrameSource=double.IsFinite(s.Desktop)?"桌面合成":"等待帧";
            }
        }
        if(s.MediaPresenterPid>0)
        {
            int ix=Array.IndexOf(previousBackground,s.MediaPresenterPid);
            if(ix<0||!all.TryGetValue(s.MediaPresenterPid,out var mediaRow)||mediaRow.Birth!=BackgroundBirths[ix])
            {s.MediaPresenterPid=0;s.MediaFps=s.MediaP99=double.NaN;s.MediaChain=0;}
        }
        previousPresenters=Freeze(foregroundPresenters,previousPresenters);
        previousBackground=Freeze(backgroundPresenters,previousBackground);
        PresenterBirths=Births(previousPresenters,all,PresenterBirths);
        BackgroundBirths=Births(previousBackground,all,BackgroundBirths);
        s.SecondaryPresenterVerified=s.VideoActive&&!s.VideoInFocus&&s.MediaPresenterPid>0&&backgroundPresenters.Contains(s.MediaPresenterPid);
    }

    // Call after the pass as well if a fresh graph has just been published.
    internal void Finish(Sample s,ProcessBook book,Settings config,long now)
    {
        if(book.Ready&&book.Pass!=pass)Resolve(s,book,now);
        FinishScreens(s,book.All,book.Ready,config,now);
    }

    internal void FinishScreens(Sample s,Dictionary<int,JobRecord> all,bool ready,Settings config,long now)
    {
        if(!s.Locked)
        {
            // Compute this once, before marking a fallback. A single software
            // player can intersect several monitors. Protect every intersection.
            bool fallback=!s.VideoActive&&s.Scene=="Media"&&ready&&all.TryGetValue(s.ForegroundPid,out var player)
                &&!Music(player.Name)&&SceneClassifier.IsPlayerName(player.Name);
            bool fullBrowser=!s.VideoActive&&s.Scene=="Media"&&ready&&all.TryGetValue(s.ForegroundPid,out var app)
                &&SceneClassifier.IsBrowser(app.Name);
            foreach(var w in s.Surfaces)
            {
                if(w.Monitor==0)continue;
                bool match=w.Pid==s.ForegroundPid;
                if(config.GamePassThrough && (match&&s.GameForeground||ready&&all.TryGetValue(w.Pid,out var row)&&row.IsGame))
                    hold[w.Monitor]=now+9000;
                // Preserve a fallback for unsupported GPU providers and players that render
                // entirely in software. Never infer a second video from a global counter.
                if(match&&(fallback||fullBrowser&&w.Fullscreen))
                {
                    hold[w.Monitor]=Math.Max(hold.GetValueOrDefault(w.Monitor),now+4000);
                    s.VideoActive=s.VideoInFocus=true;s.VideoEvidence="播放器场景推断，缺少独立解码证据";
                }
            }
        }
        // Re-check the frame presenter against the current graph after every scan.
        // A recently inactive or reused PID cannot leave stale media points behind.
        bool verified=s.VideoActive&&!ambiguous&&s.MediaPresenterPid>0&&backgroundPresenters.Contains(s.MediaPresenterPid);
        if(!verified&&s.VideoInFocus&&s.ForegroundFrames&&s.PresentPid>0&&activeMedia.Contains(Root(s.PresentPid,all)))
        {
            s.MediaPresenterPid=s.PresentPid;s.MediaFps=s.Fps;s.MediaP99=s.P99;s.MediaChain=s.FrameChain;
        }
        else if(!verified)
        {
            s.MediaPresenterPid=0;s.MediaFps=s.MediaP99=double.NaN;s.MediaChain=0;
        }
        monitors.Clear();expired.Clear();
        foreach(var pair in hold)
        {
            if(now>=pair.Value||now+10000<pair.Value)expired.Add(pair.Key);
            else monitors.Add(pair.Key);
        }
        foreach(var key in expired)hold.Remove(key);
        if(!CollectionsMarshal.AsSpan(monitors).SequenceEqual(previousMonitors))previousMonitors=monitors.ToArray();
        s.ProtectedMonitors=previousMonitors;
        s.OverlayProtected=previousMonitors.Length>0;
    }
}
