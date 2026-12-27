using System.Net;
using System.Net.Http.Headers;

namespace Pulse;

internal static partial class Regression
{
    sealed class FakeRelease(Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> send):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancel)=>send(request,cancel);
    }

    static void Transfers()
    {
        const int block=ReleaseTransfer.BlockSize;
        byte[] content=new byte[block*8+137];
        new Random(44).NextBytes(content);
        var original=new Uri(UpdateManifest.Releases+"/download/v4.0.1/Pulse-v4.0.1-win-x64.zip");
        var cdn=new Uri("https://release-assets.githubusercontent.com/unit-test");
        static (int,int) Bounds(HttpRequestMessage request)
        {
            var r=request.Headers.Range.Ranges.Single();
            return ((int)r.From.Value,(int)r.To.Value);
        }
        HttpResponseMessage Part(HttpRequestMessage request,int truncate=0)
        {
            var (from,to)=Bounds(request);
            var part=new ByteArrayContent(content,from,to+1-from-truncate);
            part.Headers.ContentRange=new ContentRangeHeaderValue(from,to,content.Length);
            part.Headers.ContentLength=to+1-from;
            return new(HttpStatusCode.PartialContent){Content=part};
        }
        static HttpResponseMessage Redirect(Uri to)
        {
            var response=new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location=to;
            return response;
        }
        static bool Invalid(Func<HttpRequestMessage,HttpResponseMessage> send,Uri source,int length)
        {
            using var c=new HttpClient(new FakeRelease((req,_)=>Task.FromResult(send(req))));
            try{new ReleaseTransfer(c,source,length,true).Fetch(default).GetAwaiter().GetResult();return false;}
            catch(InvalidDataException){return true;}
        }

        int waiting=0,peak=0,redirects=0,progress=0,overflow=0,resumed=0;
        int[] hits=new int[9];
        using(var client=new HttpClient(new FakeRelease(async (request,token)=>
        {
            var (start,end)=Bounds(request);
            int index=start/block;
            if(request.RequestUri==original){Interlocked.Increment(ref redirects);return Redirect(cdn);}
            int n=Interlocked.Increment(ref hits[index]);
            int active=Interlocked.Increment(ref waiting);
            try
            {
                lock(hits)peak=Math.Max(active,peak);
                await Task.Delay(index%2==0?6:12,token);
                if(index==1&&n==1)return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                if(index==3&&n==1)return new HttpResponseMessage(HttpStatusCode.Forbidden);
                if(index==5&&n==1)return Part(request,17);
                if(index==5&&n==2)resumed=end-start+1;
                return Part(request);
            }
            finally{Interlocked.Decrement(ref waiting);}
        })))
        {
            var actual=new ReleaseTransfer(client,original,content.Length,true,count=>
            {
                lock(hits)
                {
                    progress=Math.Max(progress,count);
                    if(count>content.Length)overflow++;
                }
            }).Fetch(default).GetAwaiter().GetResult();
            Test("远程升级","乱序分段与最后一段",actual.SequenceEqual(content),actual.Length+" B");
            Test("远程升级","重试保留已完成分段且不重复计量",
                hits.SequenceEqual(new[]{1,2,1,2,1,2,1,1,1})&&redirects==4&&progress==content.Length&&overflow==0,
                string.Join(',',hits)+" · "+progress+" B");
            Test("远程升级","只续传短缺字节",resumed==17,resumed+" B");
            Test("远程升级","限制并发下载数",peak is >=2 and <=3,peak.ToString());
        }

        using(var c=new HttpClient(new FakeRelease((_,_)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(content)}))))
        {
            var full=new ReleaseTransfer(c,original,content.Length,true).Fetch(default).GetAwaiter().GetResult();
            Test("远程升级","首个请求兼容整包响应",full.SequenceEqual(content),full.Length.ToString());
        }
        bool badRange=Invalid(req=>
        {
            var result=Part(req);
            result.Content.Headers.ContentRange=new ContentRangeHeaderValue(1,block,content.Length);
            return result;
        },original,content.Length);
        bool changed=Invalid(req=>Bounds(req).Item1==0?Part(req):new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(content)},original,content.Length);
        Test("远程升级","拒绝偏移不符与中途切换整包",badRange&&changed,"已检查分段起点和响应类型");
        bool foreign=Invalid(_=>Redirect(new Uri("https://example.org/download")),original,content.Length);
        bool cycle=Invalid(_=>Redirect(original),original,content.Length);
        Test("远程升级","拒绝外部跳转与循环跳转",foreign&&cycle,"逐次核对");
        const string catalog="""
            {"tag_name":"v4.0.1","prerelease":false,"draft":false,"assets":[
              {"name":"Pulse-v4.0.1-win-x64.zip","size":88243,"state":"uploaded","id":11,"url":"https://example.org/archive"},
              {"name":"Pulse-update.json","size":506,"state":"uploaded","id":21}]}
            """;
        var data=ReleaseCatalog.Parse(System.Text.Encoding.UTF8.GetBytes(catalog));
        bool official=data.ArchiveEndpoint=="https://api.github.com/repos/Wanchenrui/Pulse/releases/assets/11"&&
            ReleaseCatalog.Accepts(new(data.FeedEndpoint))&&!ReleaseCatalog.Accepts(new(data.FeedEndpoint+"/extra"))&&
            !ReleaseCatalog.Accepts(new(data.FeedEndpoint+"?redirect=1"))&&
            !ReleaseCatalog.Accepts(new("https://api.github.com/repos/user/project/releases/assets/11"));
        Test("远程升级","只按固定仓库与数字附件编号生成地址",official,"忽略外部 URL");
        static bool Bad(string text)
        {
            try{ReleaseCatalog.Parse(System.Text.Encoding.UTF8.GetBytes(text));return false;}
            catch(InvalidDataException){return true;}
        }
        Test("远程升级","拒绝草稿、预发布、版本不符或缺失的附件",
            Bad(catalog.Replace("false","true"))&&Bad(catalog.Replace("v4.0.1-win","v4.0.2-win"))&&
            Bad(catalog.Replace("Pulse-update.json","missing"))&&Bad(catalog.Replace("uploaded","starter")),
            "发布元数据校验");
        bool accept=false;
        using(var c=new HttpClient(new FakeRelease((req,_)=>
        {
            accept=req.Headers.Accept.ToString()=="application/octet-stream";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(content,0,512)});
        })))
        {
            var feed=new ReleaseTransfer(c,new Uri(data.FeedEndpoint),UpdateManifest.MaxManifest,false).Fetch(default).GetAwaiter().GetResult();
            Test("远程升级","以二进制格式请求公开附件",accept&&feed.Length==512,feed.Length.ToString());
        }
        using var stop=new CancellationTokenSource();
        using(var c=new HttpClient(new FakeRelease((req,_)=>Task.FromResult(Part(req)))))
        {
            bool cancelled=false;
            try{new ReleaseTransfer(c,original,content.Length,true,_=>stop.Cancel()).Fetch(stop.Token).GetAwaiter().GetResult();}
            catch(OperationCanceledException){cancelled=true;}
            Test("远程升级","下载中取消",cancelled,"未移交安装");
        }
        using(var c=new HttpClient(new FakeRelease((req,_)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content=new ByteArrayContent(content,0,436)
        }))))
        {
            var feed=new ReleaseTransfer(c,original,UpdateManifest.MaxManifest,false).Fetch(default).GetAwaiter().GetResult();
            Test("远程升级","清单按真实长度解析",feed.Length==436&&feed.SequenceEqual(content.Take(436)),feed.Length.ToString());
        }
    }
}
