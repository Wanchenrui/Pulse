using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Pulse;

/// <summary>Updates are explicit. No automatic polling, arbitrary feed URL or browser-
/// supplied path. A second request must confirm the exact version shown to the user.</summary>
internal static class UpdateService
{
    internal static readonly string Current=typeof(App).Assembly.GetName().Version.ToString(3);
    static readonly Version Installed=Version.Parse(Current);
    static readonly object Gate=new();
    static UpdateManifest available;
    static string archiveEndpoint;
    static string state="idle",message="";
    static string LastUpdate()
    {
        try
        {
            string file=Path.Combine(App.Data,"update-result.txt");
            if(App.HudOnly&&new FileInfo(file) is {Exists:true,Length:>0 and <=512})return File.ReadAllText(file);
        }
        catch{}
        return "检查更新时才会连接 GitHub";
    }
    static int progress;
    static CancellationTokenSource downloading;
    static bool CanCheck=>App.HudOnly&&App.Link!=null&&!App.Ending&&
#if PULSE_UPDATE_TEST
        App.Testing&&App.Offscreen&&!App.Soak;
#else
        !App.Testing;
#endif
    static bool CanInstall=>CanCheck&&Volatile.Read(ref App.TickCount)>0;
    static bool Busy=>state is "checking" or "downloading" or "installing";

    public static string Get()
    {
        lock(Gate)
        {
            using var output=new MemoryStream();
            using(var json=new Utf8JsonWriter(output))
            {
                json.WriteStartObject();
                json.WriteString("current",Current);
                json.WriteString("latest",available?.Version.ToString()??"");
                json.WriteString("state",state);
                json.WriteString("message",state=="idle"?LastUpdate():message);
                json.WriteNumber("progress",progress);
                json.WriteString("notes",available?.Notes??"");
                json.WriteString("url",available?.Page??UpdateManifest.Releases);
                json.WriteBoolean("enabled",CanCheck);
                json.WriteBoolean("canInstall",CanInstall);
                json.WriteEndObject();
            }
            return Encoding.UTF8.GetString(output.GetBuffer(),0,(int)output.Length);
        }
    }
    static void Status(string stage,string detail,int pct=0)
    {
        lock(Gate){state=stage;message=detail;progress=pct;}
    }
    public static string Check()
    {
        lock(Gate)
        {
            if(Busy||!CanCheck)return Get();
            available=null;
            archiveEndpoint=null;
            Status("checking","正在检查正式版");
            _=Task.Run(CheckWorker);
            return Get();
        }
    }
    public static string Install(string expectedVersion)
    {
        lock(Gate)
        {
            var item=available;
            if(!CanInstall||state!="available"||item==null||item.Version<=Installed||item.Version.ToString()!=expectedVersion)return Get();
            Status("downloading","正在下载已签名的正式版");
            var operation=downloading=new CancellationTokenSource();
            _=Task.Run(()=>InstallWorker(item,operation));
            return Get();
        }
    }

    public static string Cancel()
    {
        lock(Gate)
        {
            if(state=="downloading"&&downloading!=null)
            {
                message="正在取消下载";
                downloading.Cancel();
            }
            return Get();
        }
    }

#if PULSE_UPDATE_TEST
    // Compiled only into a 3.99.0 disposable client. A single test marker is
    // consumed before checking, so the rollback instance cannot run it twice.
    internal static void StartTest()
    {
        _=Task.Run(()=>
        {
            string run=Path.Combine(App.Data,"run-update");
            if(!File.Exists(run))return;
            File.Delete(run);
            string log=Path.Combine(App.Data,"test-update.json");
            for(int i=0;i<200&&App.TickCount<4;i++)Thread.Sleep(100);
            if(!CanInstall){File.WriteAllText(log,Get());return;}
            Check();
            for(int i=0;i<37500;i++)
            {
                using var result=JsonDocument.Parse(Get());
                string phase=result.RootElement.GetProperty("state").GetString();
                if(phase=="available")
                {
                    Install("999.999.999");
                    if(state!="available")throw new InvalidOperationException("unexpected version accepted");
                    Install(result.RootElement.GetProperty("latest").GetString());
                }
                if(phase is "error" or "current")break;
                Thread.Sleep(100);
            }
            if(!App.Ending)File.WriteAllText(log,Get());
        });
    }
#endif
    static void Failed(Exception ex)
    {
        // Avoid exposing redirected GitHub asset URLs or local paths in the Studio.
        string detail=ex switch{
            OperationCanceledException or TimeoutException=>"连接或准备超时，请稍后重试",
            EndOfStreamException=>"下载多次中断，请检查网络后重试",
            HttpRequestException=>"未能连接 GitHub，请检查网络后重试",
            UnauthorizedAccessException=>"安装目录不可写，请将 Pulse 放到可写的本地文件夹",
            InvalidDataException e when e.Message.Length<120=>e.Message,
            JsonException or FormatException or System.Security.Cryptography.CryptographicException=>"升级清单无效，已取消安装",
            _=>"更新没有完成，原版本仍可使用"
        };
        Status("error",detail);
    }
    static bool NetworkFailure(Exception ex)=>ex is HttpRequestException or OperationCanceledException or IOException;

    static UpdateManifest CheckFeed(out string endpoint)
    {
        const string direct=UpdateManifest.Releases+"/latest/download/"+UpdateManifest.FeedName;
#if PULSE_UPDATE_TEST
        if(!(App.Testing&&App.Offscreen&&File.Exists(Path.Combine(App.Data,"fixture",UpdateManifest.FeedName))))
#endif
        {
            try
            {
                var catalog=ReleaseCatalog.Parse(Fetch(ReleaseCatalog.Latest,ReleaseCatalog.Limit,false));
                var item=UpdateManifest.Parse(Fetch(catalog.FeedEndpoint,UpdateManifest.MaxManifest,false));
                catalog.Match(item);
                endpoint=catalog.ArchiveEndpoint;
                return item;
            }
            catch(Exception ex) when(NetworkFailure(ex))
            {
                // The unauthenticated catalog can be unavailable or rate-limited.
                // Keep the same repository and signature checks on the direct path.
            }
        }
        var result=UpdateManifest.Parse(Fetch(direct,UpdateManifest.MaxManifest,false));
        endpoint=result.Download;
        return result;
    }

    static byte[] Download(UpdateManifest item,CancellationToken token)
    {
        string endpoint=archiveEndpoint??item.Download;
        try{return Fetch(endpoint,item.Size,true,token);}
        catch(HttpRequestException ex) when(!token.IsCancellationRequested&&endpoint!=item.Download&&
            ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests)
        {
            return Fetch(item.Download,item.Size,true,token);
        }
    }

    static void CheckWorker()
    {
        try
        {
            var item=CheckFeed(out string endpoint);
            lock(Gate)
            {
                available=item;
                archiveEndpoint=endpoint;
                if(item.Version>Installed)Status("available","发现正式版 "+item.Version+"，清单签名已验证");
                else if(item.Version==Installed)Status("current","已是最新正式版，清单签名已验证");
                else Status("current","本机版本较新，已保留当前版本");
            }
        }
        catch(Exception ex){Failed(ex);}
    }
    static void InstallWorker(UpdateManifest item,CancellationTokenSource operation)
    {
        try
        {
            var bytes=Download(item,operation.Token);
            item.CheckArchive(bytes);
            lock(Gate)
            {
                // A cancellation acknowledged while downloading always wins,
                // even between the final byte and the start of the transaction.
                operation.Token.ThrowIfCancellationRequested();
                if(!CanInstall){Status("error","监控状态已变化，已停止升级");return;}
                Status("installing","签名和文件校验通过，正在准备回退副本",100);
            }
            UpdateInstaller.Start(item,bytes);
        }
        catch(Exception ex)
        {
            lock(Gate)
            {
                if(operation.IsCancellationRequested)Status("available","已取消下载，当前版本未更改");
                else Failed(ex);
            }
        }
        finally
        {
            lock(Gate)
            {
                if(ReferenceEquals(downloading,operation))downloading=null;
                operation.Dispose();
            }
        }
    }

    static byte[] Fetch(string url,int limit,bool archive,CancellationToken token=default)
    {
#if PULSE_UPDATE_TEST
        if(App.Testing&&App.Offscreen&&File.Exists(Path.Combine(App.Data,"fixture",UpdateManifest.FeedName)))
            return UpdateInstaller.Read(Path.Combine(App.Data,"fixture",Path.GetFileName(url)),limit);
#endif
        return ReleaseTransfer.Get(url,limit,archive,token,received=>
        {
            int pct=(int)((long)received*99/limit);
            lock(Gate)
            {
                if(state!="downloading"||token.IsCancellationRequested||pct<progress)return;
                progress=pct;
                message=$"正在下载正式版 · {received/1024} / {(limit+1023)/1024} KiB";
            }
        });
    }

    // A release operator can recheck the public feed without opening another HUD.
    // --verify-download unpacks into a new isolated directory and never activates it.
    internal static int CheckConsole(string[] args)
    {
        try
        {
            if(DesktopLaunch.Elevated||args.Length>2||args.Length==2&&args[1]!="--verify-download")return 40;
            var root=Path.Combine(App.Root,"test-data");
            UpdateInstaller.Folder(root);
            CheckWorker();
            if(args.Length==2&&available!=null)
            {
                var archive=Download(available,CancellationToken.None);
                available.Extract(archive,Path.Combine(root,"verified-"+Guid.NewGuid().ToString("N")));
            }
            File.WriteAllText(Path.Combine(root,"update-check.json"),Get());
            return state=="error"?41:0;
        }
        catch{return 42;}
    }
}
