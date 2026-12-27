using System.Diagnostics;
using System.Security.Cryptography;
using System.Xml.Linq;

namespace Pulse;

/// <summary>The helper is a byte-for-byte copy of the already running program, outside
/// the set of files it replaces. All work is performed as the interactive user. The
/// data directory is never in the set. A new executable is the last file committed.</summary>
internal static class UpdateInstaller
{
    const string Work=".pulse-update",Helper="Pulse.Apply.exe",TaskName="PersonalRealtimePerformanceMonitor";
#if PULSE_UPDATE_TEST
    const bool Testing=true;
#else
    const bool Testing=false;
#endif
    static string DaemonArgs=>Testing?"--test --offscreen":"";
    static string DataFolder=>Testing?"test-data":"data";
    internal static void Folder(string path)
    {
        Directory.CreateDirectory(path);
        Regular(path);
    }
    static void Regular(string path)
    {
        if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
            throw new InvalidDataException("升级路径包含重定向，请使用独立的本地目录");
    }
    internal static byte[] Read(string file,int limit)
    {
        Regular(file);
        using var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(input.Length<=0||input.Length>limit)throw new InvalidDataException("更新文件大小异常");
        var bytes=new byte[input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }
    static void Create(string file,byte[] content)
    {
        using var output=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        output.Write(content);
        output.Flush(true);
    }
    static Process Launch(string exe,string args)
    {
        var start=new ProcessStartInfo(exe,args){UseShellExecute=false,CreateNoWindow=true,
            WorkingDirectory=Path.GetDirectoryName(exe),WindowStyle=ProcessWindowStyle.Hidden};
        return Process.Start(start)??throw new IOException("无法启动升级助手");
    }
    static bool Is(string a,string b)=>string.Equals(a,b,StringComparison.OrdinalIgnoreCase);
    static bool Same(int pid,string exe,long birth)=>DesktopLaunch.FromPath(pid,exe,out var b)&&b==birth;
    internal static void Start(UpdateManifest item,byte[] archive)
    {
        if(DesktopLaunch.Elevated||!App.HudOnly||App.Testing!=Testing||App.Link==null||
            !Is(Path.Combine(App.Root,"Pulse.exe"),Environment.ProcessPath))
            throw new InvalidDataException("请使用标准用户版 Pulse.exe 更新");
        int daemon=App.Link.DaemonPid,hud=Environment.ProcessId;
        if(!DesktopLaunch.SameInstall(daemon,out var dtime)||!DesktopLaunch.SameInstall(hud,out var htime))
            throw new InvalidDataException("无法确认当前实例，已保留原版本");
        // Keep room for the helper, archive, extracted files, old files and
        // a rollback. Leave the current daemon in place on admission failure.
        if(RecordingSpace.Available(App.Root) is >=0 and <512*RecordingSpace.MiB)
            throw new InvalidDataException("安装目录可用空间不足 512 MiB，已保留当前版本");
        string nonce=Guid.NewGuid().ToString("N");
        string work=Path.Combine(App.Root,Work),stage=Path.Combine(work,nonce);
        Regular(App.Root);
        Folder(work);
        Folder(stage);
        string helper=Path.Combine(stage,Helper);
        Create(Path.Combine(stage,UpdateManifest.FeedName),item.Signed);
        Create(Path.Combine(stage,item.Name),archive);
        File.Copy(Environment.ProcessPath,helper);
        string role=App.Link.Elevated?"scheduled":"desktop";
        using var child=Launch(helper,$"--apply-update {nonce} {hud} {htime} {daemon} {dtime} {role}");
        var watch=Stopwatch.StartNew();
        while(!File.Exists(Path.Combine(stage,"ready")))
        {
            if(child.HasExited)throw new InvalidDataException("升级准备失败，原版仍在运行。请查看 .pulse-update 内的记录");
            if(watch.Elapsed.TotalSeconds>=20||App.Ending)throw new TimeoutException();
            Thread.Sleep(80);
        }
        // Only after the independent signature, backup and disk checks may the HUD exit.
        Create(Path.Combine(stage,"proceed"),[1]);
        Shell.Close();
    }

    static bool TaskAction(bool run,string executable)
    {
        // Only resume an existing, single-action Pulse task pointing at this installation.
        // The updater never registers, edits or elevates a task. Most installs stay standard.
        try
        {
            var psi=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"schtasks.exe"),
                run?"/Run /TN "+TaskName:"/Query /TN "+TaskName+" /XML")
                {UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,RedirectStandardOutput=true};
            using var task=Process.Start(psi);
            if(task==null)return false;
            var output=task.StandardOutput.ReadToEndAsync();
            if(!task.WaitForExit(5000)||task.ExitCode!=0||!output.Wait(1500))return false;
            if(run)return true;
            var nodes=XDocument.Parse(output.Result.TrimStart('\uFEFF')).Root.Elements().Single(x=>x.Name.LocalName=="Actions");
            var action=nodes.Elements().Single();
            if(action.Name.LocalName!="Exec")return false;
            string Prop(string name)=>action.Elements().FirstOrDefault(x=>x.Name.LocalName==name)?.Value?.Trim()??"";
            return Is(Prop("Command").Trim('"'),executable)&&string.IsNullOrWhiteSpace(Prop("Arguments"));
        }
        catch{return false;}
    }
    static void Restart(string exe,bool scheduled)
    {
        if(scheduled&&TaskAction(false,exe)&&TaskAction(true,exe))return;
        Launch(exe,DaemonArgs).Dispose();
    }
    static bool Healthy(string data,string exe,long since,string expected,out int daemon,out int hud)
    {
        daemon=hud=0;
        try
        {
            var file=Path.Combine(data,"runtime.txt");
            if(!File.Exists(file)||File.GetLastWriteTimeUtc(file).ToFileTimeUtc()<since)return false;
            var values=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(string line in File.ReadLines(file))
            {
                int eq=line.IndexOf('=');
                if(eq>0)values.TryAdd(line[..eq],line[(eq+1)..]);
            }
            if(!int.TryParse(values.GetValueOrDefault("PID"),out int d)||!int.TryParse(values.GetValueOrDefault("HudPID"),out int h)||
                !DesktopLaunch.FromPath(d,exe,out var dt)||!DesktopLaunch.FromPath(h,exe,out var ht)||dt<since||ht<since)return false;
            daemon=d;hud=h;
            return values.GetValueOrDefault("Version")==expected&&int.TryParse(values.GetValueOrDefault("Samples"),out int samples)&&samples>=4&&
                values.GetValueOrDefault("LastError")=="";
        }
        catch{return false;}
    }
    static bool WaitHealthy(string data,string exe,long since,string version)
    {
        var watch=Stopwatch.StartNew();
        while(watch.ElapsedMilliseconds<32000)
        {
            Thread.Sleep(250);
            if(Healthy(data,exe,since,version,out var d,out var h))
            {
                Thread.Sleep(850);
                if(Healthy(data,exe,since,version,out var d2,out var h2)&&d==d2&&h==h2)return true;
            }
        }
        return false;
    }
    static bool WaitExit(string exe,long since,int milliseconds)
    {
        var watch=Stopwatch.StartNew();
        do
        {
            bool active=false;
            foreach(var p in Process.GetProcessesByName("Pulse"))
            {
                using(p)if(DesktopLaunch.FromPath(p.Id,exe,out var birth)&&birth>=since)active=true;
            }
            if(!active)return true;
            Thread.Sleep(150);
        }while(watch.ElapsedMilliseconds<milliseconds);
        return false;
    }
    static bool StopFailedStart(string exe,string data,long since)
    {
        if(!WaitExit(exe,since,400))
        {
            // Do not signal a window from another copy of Pulse.
            var window=Native.FindWindowW("Pulse.Monitor.4"+App.Channel,"Pulse");
            if(window==0||Native.GetWindowThreadProcessId(window,out var pid)==0||
                !DesktopLaunch.FromPath((int)pid,exe,out var birth)||birth<since)return false;
            if(!Shell.Request(true,false)||!WaitExit(exe,since,20000))return false;
        }
        return BrainEngine.VerifyReleased(data)==0;
    }

    static void Paths(string root)
    {
        Regular(root);
        Folder(Path.Combine(root,"themes"));
        Regular(Path.Combine(root,DataFolder));
        foreach(string name in UpdateManifest.Files)
        {
            string path=Path.Combine(root,name);
            if(Directory.Exists(path))throw new InvalidDataException("安装目录存在同名文件夹");
            if(File.Exists(path))Regular(path);
        }
    }
    static void Move(string incoming,string target)
    {
        for(int retry=0;;retry++)
        {
            try
            {
                if(File.Exists(target))File.Replace(incoming,target,null,true);
                else File.Move(incoming,target);
                return;
            }
            catch(Exception e)when(retry<12&&e is IOException or UnauthorizedAccessException){Thread.Sleep(200);}
        }
    }
    static void Restore(string root,string backup,string stage,List<string> changed)
    {
        Paths(root);
        for(int i=changed.Count-1;i>=0;--i)
        {
            string name=changed[i];
            string prior=Path.Combine(backup,name),target=Path.Combine(root,name);
            if(File.Exists(prior))
            {
                Regular(prior);
                var tmp=Path.Combine(stage,"restore-"+i);
                File.Copy(prior,tmp);
                Move(tmp,target);
            }
            else File.Delete(target);
        }
    }

    internal static int Apply(string[] args)
    {
        string stage=Path.TrimEndingDirectorySeparator(App.Root);
        string record=null;
        void Note(string detail)
        {
            try{if(record!=null)File.AppendAllText(record,DateTimeOffset.Now.ToString("O")+" "+detail+Environment.NewLine);}
            catch{}
        }
        try
        {
            if(DesktopLaunch.Elevated||args.Length!=7||!Guid.TryParseExact(args[1],"N",out var nonce)||
                !int.TryParse(args[2],out int hud)||!long.TryParse(args[3],out long ht)||
                !int.TryParse(args[4],out int daemon)||!long.TryParse(args[5],out long dt)||hud==daemon||
                args[6] is not ("scheduled" or "desktop")||!Is(Path.GetFileName(Environment.ProcessPath),Helper)||
                !Is(Path.GetFileName(stage),nonce.ToString("N")))return 51;
            string work=Path.GetDirectoryName(stage);
            if(!Is(Path.GetFileName(work),Work))return 51;
            string root=Path.GetDirectoryName(work);
            string exe=Path.Combine(root,"Pulse.exe"),data=Path.Combine(root,DataFolder);
            if(!Same(hud,exe,ht)||!Same(daemon,exe,dt))return 52;
            App.Testing=Testing;
            App.Data=data;
            Paths(root);Regular(work);Regular(stage);
            using var mutex=new FileStream(Path.Combine(work,"updating.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            record=Path.Combine(stage,"update.log");
            Create(record,[]);
            if(!SHA256.HashData(Read(exe,128*1024*1024)).AsSpan().SequenceEqual(SHA256.HashData(Read(Environment.ProcessPath,128*1024*1024))))return 52;
            var item=UpdateManifest.Parse(Read(Path.Combine(stage,UpdateManifest.FeedName),UpdateManifest.MaxManifest));
            if(item.Version<=Version.Parse(UpdateService.Current))return 53;
            Note($"检查 {UpdateService.Current} → {item.Version}");
            string incoming=Path.Combine(stage,"new");
            string archive=Path.Combine(stage,item.Name);
            item.Extract(Read(archive,item.Size),incoming);
            bool scheduled=!Testing&&args[6]=="scheduled"&&TaskAction(false,exe);
            if(args[6]=="scheduled"&&!scheduled)Note("无匹配的登录任务，重新启动时使用当前用户权限");
            string backup=Path.Combine(stage,"previous");
            Folder(backup);Folder(Path.Combine(backup,"themes"));
            foreach(string name in UpdateManifest.Files)
            {
                string file=Path.Combine(root,name);
                if(File.Exists(file))File.Copy(file,Path.Combine(backup,name));
            }
            Note("签名和内容已复核，原版备份位于 previous");
            Create(Path.Combine(stage,"ready"),[1]);
            var start=Stopwatch.StartNew();
            while(!File.Exists(Path.Combine(stage,"proceed")))
            {
                if(start.Elapsed.TotalSeconds>25||!Same(hud,exe,ht))return 54;
                Thread.Sleep(60);
            }
            if(!WaitExit(exe,0,25000))
            {
                Note("旧进程仍在运行，未替换任何文件");
                return 55;
            }
            string summary=Path.Combine(data,"update-result.txt");
            void Result(string text)
            {
                Note(text);
                try
                {
                    var name=Path.Combine(stage,"result");
                    Create(name,System.Text.Encoding.UTF8.GetBytes(DateTime.Now.ToString("yyyy-MM-dd HH:mm")+" · "+text));
                    File.Move(name,summary,true);
                }
                catch{}
            }
            var changed=new List<string>();
            long launched=0;
            try
            {
                if(BrainEngine.VerifyReleased(data)!=0)throw new InvalidDataException("旧版本尚未解除调度");
                Paths(root);
                foreach(string name in UpdateManifest.Files)
                {
                    string dest=Path.Combine(root,name);
                    Move(Path.Combine(incoming,name),dest);
                    changed.Add(name);
                }
                Note("已替换应用，开始启动检查");
                launched=DateTime.UtcNow.ToFileTimeUtc();
                Restart(exe,scheduled);
                if(!WaitHealthy(data,exe,launched,item.Version.ToString()))throw new TimeoutException("新版启动检查不通过");
#if PULSE_UPDATE_TEST
                if(File.Exists(Path.Combine(data,"fixture","fail-after-launch")))throw new InvalidDataException("仅测试版模拟回退");
#endif
                Result($"已从 {UpdateService.Current} 更新至 {item.Version}，启动检查通过");
                return 0;
            }
            catch(Exception failure)
            {
                Note("启动或替换未完成 "+failure.GetType().Name+" "+failure.Message);
                if(launched!=0&&!StopFailedStart(exe,data,launched))
                {
                    Result("更新中断。无法确认进程已安全退出，请退出 Pulse 后检查 previous 备份");
                    return 56;
                }
                Restore(root,backup,stage,changed);
                long restarted=DateTime.UtcNow.ToFileTimeUtc();
                Restart(exe,scheduled);
                bool ok=WaitHealthy(data,exe,restarted,UpdateService.Current);
                Result(ok?$"升级未完成，已恢复至 {UpdateService.Current} 并通过启动检查":"原版文件已恢复，请检查启动状态");
                return ok?57:58;
            }
            finally
            {
                try{File.Delete(archive);}catch{}
            }
        }
        catch(Exception failure)
        {
            Note(failure.GetType().Name+" "+failure.Message);
            return 59;
        }
    }
}
