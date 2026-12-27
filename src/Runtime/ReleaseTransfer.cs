using System.Net;
using System.Net.Http.Headers;

namespace Pulse;

/// <summary>
/// Anonymous GitHub release transfers. Keep completed ranges in memory during
/// this attempt. No persisted partial downloads, proxy credentials or asset URLs.
/// UpdateManifest still verifies the entire archive before any file is installed.
/// </summary>
internal sealed class ReleaseTransfer
{
    internal const int BlockSize=128*1024;
    const int Workers=3,Attempts=7;
    static bool Allowed(Uri address)=>UpdateManifest.Allowed(address)||ReleaseCatalog.Accepts(address);
    readonly HttpClient client;
    readonly Action<int> report;
    readonly Uri origin;
    readonly byte[] bytes;
    readonly bool archive;
    int transferred;

    internal ReleaseTransfer(HttpClient client,Uri origin,int size,bool archive,Action<int> report=null)
    {
        if(!Allowed(origin)||size<=0||size>(archive?UpdateManifest.MaxArchive:
            origin.AbsoluteUri==ReleaseCatalog.Latest?ReleaseCatalog.Limit:UpdateManifest.MaxManifest))
            throw new InvalidDataException("无效的发布地址或大小");
        this.client=client;
        this.origin=origin;
        this.report=report;
        this.archive=archive;
        bytes=new byte[size];
    }

    internal static byte[] Get(string url,int size,bool archive,CancellationToken cancellation,Action<int> progress)
    {
        using var handler=new SocketsHttpHandler
        {
            AllowAutoRedirect=false,UseCookies=false,ConnectTimeout=TimeSpan.FromSeconds(12),
            MaxConnectionsPerServer=Workers,MaxResponseDrainSize=0
        };
        using var client=new HttpClient(handler){Timeout=Timeout.InfiniteTimeSpan};
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(archive?1800:ReleaseCatalog.Accepts(new Uri(url))?28:55));
        return new ReleaseTransfer(client,new Uri(url),size,archive,progress).Fetch(deadline.Token).GetAwaiter().GetResult();
    }

    internal async Task<byte[]> Fetch(CancellationToken stop)
    {
        // Accept a server without range support only for the first response.
        var first=await ReadRange(origin,0,archive?Math.Min(BlockSize,bytes.Length):bytes.Length,stop).ConfigureAwait(false);
        if(!archive)return bytes.AsSpan(0,first.Count).ToArray();
        if(first.Count==bytes.Length)return bytes;
        using var group=CancellationTokenSource.CreateLinkedTokenSource(stop);
        int next=first.Count;
        Exception failure=null;
        async Task Worker()
        {
            try
            {
                while(true)
                {
                    group.Token.ThrowIfCancellationRequested();
                    int start=Interlocked.Add(ref next,BlockSize)-BlockSize;
                    if(start>=bytes.Length)break;
                    await ReadRange(first.Address,start,Math.Min(BlockSize,bytes.Length-start),group.Token).ConfigureAwait(false);
                }
            }
            catch(Exception e)
            {
                if(Interlocked.CompareExchange(ref failure,e,null)==null)group.Cancel();
            }
        }
        await Task.WhenAll(Worker(),Worker(),Worker()).ConfigureAwait(false);
        stop.ThrowIfCancellationRequested();
        if(failure!=null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        if(transferred!=bytes.Length)throw new InvalidDataException("升级文件不完整");
        return bytes;
    }

    static bool Temporary(Exception e,bool redirected)=>e switch
    {
        HttpRequestException h=>h.StatusCode==null||h.StatusCode==HttpStatusCode.RequestTimeout||
            (int)h.StatusCode>=500||(redirected&&h.StatusCode==HttpStatusCode.Forbidden),
        IOException or OperationCanceledException=>true,
        _=>false
    };

    async Task<(Uri Address,int Count)> ReadRange(Uri source,int start,int count,CancellationToken stop)
    {
        // Retries overwrite only this chunk. Keep its high-water mark so that
        // retrying part of a range cannot overcount received bytes.
        int high=0;
        int offset=0;
        for(int attempt=0;;attempt++)
        {
            stop.ThrowIfCancellationRequested();
            var address=attempt==0?source:origin;
            using var idle=CancellationTokenSource.CreateLinkedTokenSource(stop);
            bool canResume=offset>0;
            try
            {
                for(int hops=0;hops<6;hops++)
                {
                    if(!Allowed(address))throw new InvalidDataException("更新地址不在 GitHub 发布域名内");
                    using var request=new HttpRequestMessage(HttpMethod.Get,address);
                    request.Headers.UserAgent.ParseAdd("Pulse/"+UpdateService.Current);
                    if(ReleaseCatalog.Accepts(address))
                        request.Headers.Accept.ParseAdd(address.AbsoluteUri==ReleaseCatalog.Latest?"application/vnd.github+json":"application/octet-stream");
                    if(archive)request.Headers.Range=new RangeHeaderValue(start+offset,start+count-1);
                    idle.CancelAfter(TimeSpan.FromSeconds(30));
                    using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,idle.Token).ConfigureAwait(false);
                    var code=response.StatusCode;
                    if(code is HttpStatusCode.Moved or HttpStatusCode.Found or HttpStatusCode.SeeOther or
                        HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                    {
                        var next=response.Headers.Location??throw new InvalidDataException("GitHub 没有返回下载地址");
                        address=next.IsAbsoluteUri?next:new Uri(address,next);
                        continue;
                    }
                    if(code!=HttpStatusCode.OK&&code!=HttpStatusCode.PartialContent)
                        throw new HttpRequestException("GitHub release unavailable",null,code);
                    var headers=response.Content.Headers;
                    if(headers.ContentEncoding.Count!=0)throw new InvalidDataException("更新文件编码异常");
                    int expected=count-offset;
                    if(code==HttpStatusCode.PartialContent)
                    {
                        canResume=true;
                        var range=headers.ContentRange;
                        if(!archive||range==null||!string.Equals(range.Unit,"bytes",StringComparison.OrdinalIgnoreCase)||
                            range.From!=start+offset||range.To!=start+count-1||range.Length!=bytes.Length)
                            throw new InvalidDataException("下载分段与请求不符");
                    }
                    else
                    {
                        if(start+offset!=0||headers.ContentRange!=null)throw new InvalidDataException("下载分段已变化，请重新检查更新");
                        expected=bytes.Length;
                    }
                    long? length=headers.ContentLength;
                    if(length is long n&&(n<1||n>expected||archive&&n!=expected))
                        throw new InvalidDataException("升级文件长度异常");
                    using var input=await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
                    int read=0;
                    while(read<expected)
                    {
                        idle.CancelAfter(TimeSpan.FromSeconds(30));
                        int got=await input.ReadAsync(bytes.AsMemory(start+offset+read,Math.Min(32768,expected-read)),idle.Token).ConfigureAwait(false);
                        if(got==0)break;
                        read+=got;
                        if(archive&&offset+read>high)
                        {
                            int current=Interlocked.Add(ref transferred,offset+read-high);
                            high=offset+read;
                            report?.Invoke(current);
                        }
                    }
                    if((length!=null&&read!=length)||archive&&read!=expected)
                        throw new EndOfStreamException("下载提前结束");
                    if(read==expected&&length==null&&await input.ReadAsync(new byte[1].AsMemory(),idle.Token).ConfigureAwait(false)!=0)
                        throw new InvalidDataException("升级文件超过大小限制");
                    // A failed full-file fallback may have written beyond this
                    // range. Future workers will overwrite all unverified bytes.
                    if(high>offset+read)Interlocked.Add(ref transferred,offset+read-high);
                    return (address,offset+read);
                }
                throw new InvalidDataException("下载跳转次数异常");
            }
            catch(Exception e) when(!stop.IsCancellationRequested&&attempt+1<(archive?Attempts:3)&&Temporary(e,address!=origin))
            {
                // A range can resume exactly at the next byte. When a full
                // response was offered instead, retry the initial request.
                if(archive&&canResume&&high<count)offset=high;
                await Task.Delay(400<<Math.Min(attempt,4),stop).ConfigureAwait(false);
            }
        }
    }
}
