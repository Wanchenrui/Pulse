using System.Diagnostics;
using System.Net;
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
            _=Task.Run(()=>InstallWorker(item));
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
            for(int i=0;i<800;i++)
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
            HttpRequestException=>"未能连接 GitHub，请检查网络后重试",
            UnauthorizedAccessException=>"安装目录不可写，请将 Pulse 放到可写的本地文件夹",
            InvalidDataException e when e.Message.Length<120=>e.Message,
            JsonException or FormatException or System.Security.Cryptography.CryptographicException=>"升级清单无效，已取消安装",
            _=>"更新没有完成，原版本仍可使用"
        };
        Status("error",detail);
    }
    static void CheckWorker()
    {
        try
        {
            var data=Fetch(UpdateManifest.Releases+"/latest/download/"+UpdateManifest.FeedName,UpdateManifest.MaxManifest,false);
            var item=UpdateManifest.Parse(data);
            lock(Gate)
            {
                available=item;
                if(item.Version>Installed)Status("available","发现正式版 "+item.Version+"，清单签名已验证");
                else if(item.Version==Installed)Status("current","已是最新正式版，清单签名已验证");
                else Status("current","本机版本较新，已保留当前版本");
            }
        }
        catch(Exception ex){Failed(ex);}
    }
    static void InstallWorker(UpdateManifest item)
    {
        try
        {
            var bytes=Fetch(item.Download,item.Size,true);
            item.CheckArchive(bytes);
            if(!CanInstall)return;
            Status("installing","签名和文件校验通过，正在准备回退副本",100);
            UpdateInstaller.Start(item,bytes);
        }
        catch(Exception ex){Failed(ex);}
    }

    static byte[] Fetch(string url,int limit,bool archive)
    {
#if PULSE_UPDATE_TEST
        if(App.Testing&&App.Offscreen&&File.Exists(Path.Combine(App.Data,"fixture",UpdateManifest.FeedName)))
            return UpdateInstaller.Read(Path.Combine(App.Data,"fixture",Path.GetFileName(url)),limit);
#endif
        using var handler=new SocketsHttpHandler{AllowAutoRedirect=false,UseCookies=false,ConnectTimeout=TimeSpan.FromSeconds(12)};
        using var client=new HttpClient(handler);
        using var cutoff=new CancellationTokenSource(TimeSpan.FromSeconds(archive?150:35));
        var address=new Uri(url);
        for(int i=0;i<6;i++)
        {
            if(!UpdateManifest.Allowed(address))throw new InvalidDataException("更新地址不在 GitHub 发布域名内");
            using var request=new HttpRequestMessage(HttpMethod.Get,address);
            request.Headers.UserAgent.ParseAdd("Pulse/"+Current);
            using var res=client.Send(request,HttpCompletionOption.ResponseHeadersRead,cutoff.Token);
            if(res.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Found or HttpStatusCode.SeeOther or
                HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                var next=res.Headers.Location??throw new InvalidDataException("GitHub 没有返回下载地址");
                address=next.IsAbsoluteUri?next:new Uri(address,next);
                continue;
            }
            if(res.StatusCode!=HttpStatusCode.OK)throw new HttpRequestException("GitHub release unavailable");
            if(res.Content.Headers.ContentLength is long n&&(n<1||n>limit||archive&&n!=limit))
                throw new InvalidDataException("升级文件长度异常");
            using var stream=res.Content.ReadAsStream(cutoff.Token);
            using var output=new MemoryStream(archive?limit:2048);
            var buf=new byte[65536];
            while(true)
            {
                int got=stream.ReadAsync(buf.AsMemory(),cutoff.Token).AsTask().GetAwaiter().GetResult();
                if(got<=0)break;
                if(output.Length+got>limit)throw new InvalidDataException("升级文件超过大小限制");
                output.Write(buf,0,got);
                if(archive)lock(Gate)progress=(int)(output.Length*99/limit);
            }
            if(archive&&output.Length!=limit)throw new InvalidDataException("升级文件不完整");
            return archive?output.GetBuffer():output.ToArray();
        }
        throw new InvalidDataException("下载跳转次数异常");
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
                var archive=Fetch(available.Download,available.Size,true);
                available.Extract(archive,Path.Combine(root,"verified-"+Guid.NewGuid().ToString("N")));
            }
            File.WriteAllText(Path.Combine(root,"update-check.json"),Get());
            return state=="error"?41:0;
        }
        catch{return 42;}
    }
}
