using System.Text.Json;

namespace Pulse;

/// <summary>Only public GitHub asset IDs from the fixed repository. Neither
/// metadata URL fields nor release notes are interpreted as download URLs.</summary>
internal readonly record struct ReleaseCatalog(string Tag,long Feed,long Zip,int ZipSize)
{
    const string Prefix="https://api.github.com/repos/Wanchenrui/Pulse/releases/";
    internal const string Latest=Prefix+"latest";
    const string Assets=Prefix+"assets/";
    internal const int Limit=128*1024;
    internal string FeedEndpoint=>Assets+Feed;
    internal string ArchiveEndpoint=>Assets+Zip;

    internal static bool Accepts(Uri uri)
    {
        if(!uri.IsAbsoluteUri)return false;
        string path=uri.AbsoluteUri;
        if(path==Latest)return true;
        return path.StartsWith(Assets,StringComparison.Ordinal)&&
            long.TryParse(path.AsSpan(Assets.Length),out long id)&&id>0&&path==Assets+id;
    }

    internal static ReleaseCatalog Parse(byte[] input)
    {
        using var doc=JsonDocument.Parse(input,new(){MaxDepth=12});
        var root=doc.RootElement;
        string tag=root.GetProperty("tag_name").GetString();
        if(root.GetProperty("draft").GetBoolean()||root.GetProperty("prerelease").GetBoolean()||
            tag is not {Length:>=6 and <=48}||tag[0]!='v'||!Version.TryParse(tag[1..],out var v)||
            v.Build<0||v.Revision!=-1||tag!="v"+v.ToString(3))throw new InvalidDataException("未找到有效的正式版");
        long json=0,zip=0;
        int size=0;
        string file="Pulse-"+tag+"-win-x64.zip";
        foreach(var item in root.GetProperty("assets").EnumerateArray())
        {
            string name=item.GetProperty("name").GetString();
            if(name!=UpdateManifest.FeedName&&name!=file)continue;
            long id=item.GetProperty("id").GetInt64();
            int length=item.GetProperty("size").GetInt32();
            if(id<1||item.GetProperty("state").GetString()!="uploaded")throw new InvalidDataException("发布附件尚未就绪");
            if(name==file&&zip==0&&length is >=65536 and <=UpdateManifest.MaxArchive){zip=id;size=length;}
            else if(name==UpdateManifest.FeedName&&json==0&&length is >=128 and <=UpdateManifest.MaxManifest)json=id;
            else throw new InvalidDataException("发布附件大小或数量不符");
        }
        if(zip==0||json==0||zip==json)throw new InvalidDataException("正式版缺少必要的附件");
        return new(tag,json,zip,size);
    }

    internal void Match(UpdateManifest item)
    {
        if(Tag!="v"+item.Version||ZipSize!=item.Size)throw new InvalidDataException("发布信息与签名清单不符，请稍后重试");
    }
}
