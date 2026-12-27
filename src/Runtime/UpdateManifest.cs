using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Pulse;

/// <summary>A release always represents one complete Windows x64 package. Neither the
/// network response nor the archive can choose an installation path or start command.</summary>
internal sealed class UpdateManifest
{
    internal const string PublicKey="MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEEkZ6gJJwuCcqs0rjF4QwjBsaBbmIiZHsfz5B6wrsCFUJ4Yhq38KrTs4htyweh1fIeqW5ootRqDZ6KZywOvY6Ug==";
    internal const string Releases="https://github.com/Wanchenrui/Pulse/releases";
    internal const string FeedName="Pulse-update.json";
    internal const int MaxManifest=32768,MaxArchive=64*1024*1024;
    internal static readonly string[] Files=["README.md","themes/obsidian-glass.json","themes/porcelain-light.json","themes/tactical-oled.json","Pulse.exe"];
    internal readonly Version Version;
    internal readonly string Notes,Name,Hash;
    internal readonly int Size;
    internal readonly byte[] Signed;
    internal string Download=>$"{Releases}/download/v{Version}/{Name}";
    internal string Page=>$"{Releases}/tag/v{Version}";

    UpdateManifest(JsonElement json,byte[] bytes)
    {
        ExactFields(json,"schema","version","archive","size","sha256","notes");
        if(json.GetProperty("schema").GetInt32()!=1)throw new InvalidDataException("升级协议版本不兼容");
        var v=json.GetProperty("version").GetString();
        if(!Version.TryParse(v,out Version)||Version.Major<4||Version.Build<0||Version.Revision!=-1||v!=Version.ToString(3))
            throw new InvalidDataException("无效的正式版本号");
        Name=$"Pulse-v{Version}-win-x64.zip";
        if(json.GetProperty("archive").GetString()!=Name)throw new InvalidDataException("升级包名称错误");
        Size=json.GetProperty("size").GetInt32();
        Hash=json.GetProperty("sha256").GetString();
        Notes=json.GetProperty("notes").GetString();
        if(Size is <65536 or >MaxArchive||Hash?.Length!=64||!Hash.All(Uri.IsHexDigit)||Notes==null||Notes.Length>4096)
            throw new InvalidDataException("升级说明或文件大小异常");
        Signed=bytes;
    }

    static void ExactFields(JsonElement obj,params string[] keys)
    {
        var required=new HashSet<string>(keys,StringComparer.Ordinal);
        foreach(var item in obj.EnumerateObject())
            if(!required.Remove(item.Name))throw new InvalidDataException("升级清单字段重复或未知");
        if(required.Count>0)throw new InvalidDataException("升级清单不完整");
    }
    internal static UpdateManifest Parse(byte[] bytes)
    {
#if PULSE_UPDATE_TEST
        string fixture=Path.Combine(App.Data,"fixture","test-public.der");
        if(App.Testing&&File.Exists(fixture))return Verify(bytes,UpdateInstaller.Read(fixture,512));
#endif
        return Verify(bytes,Convert.FromBase64String(PublicKey));
    }
    static UpdateManifest Verify(byte[] bytes,byte[] spki)
    {
        if(bytes.Length is <128 or >MaxManifest)throw new InvalidDataException("升级清单大小异常");
        using var doc=JsonDocument.Parse(bytes,new(){MaxDepth=3});
        ExactFields(doc.RootElement,"payload","signature");
        var data=doc.RootElement.GetProperty("payload").GetBytesFromBase64();
        var sig=doc.RootElement.GetProperty("signature").GetBytesFromBase64();
        using var key=ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(spki,out int used);
        if(used!=spki.Length||sig.Length!=64||!key.VerifyData(data,sig,HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new InvalidDataException("升级清单签名无效，已阻止安装");
        using var payload=JsonDocument.Parse(data,new(){MaxDepth=3});
        return new(payload.RootElement,bytes);
    }
    internal static bool Allowed(Uri u)=>u is {IsAbsoluteUri:true,Scheme:"https",IsDefaultPort:true,UserInfo:"",Fragment:""}&&
        u.IdnHost is "github.com" or "github-releases.githubusercontent.com" or "objects.githubusercontent.com" or "release-assets.githubusercontent.com";

    // Read once under a non-sharing writer lock and unpack from the verified bytes.
    internal void CheckArchive(byte[] bytes)
    {
        if(bytes.Length!=Size||!Convert.ToHexString(SHA256.HashData(bytes)).Equals(Hash,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("安装包大小或 SHA-256 校验失败");
    }
    internal void Extract(byte[] bytes,string target)
    {
        CheckArchive(bytes);
        using var zip=new ZipArchive(new MemoryStream(bytes,false),ZipArchiveMode.Read);
        var required=new HashSet<string>(Files,StringComparer.Ordinal);
        if(zip.Entries.Count!=required.Count)throw new InvalidDataException("安装包内容不完整");
        foreach(var item in zip.Entries)
        {
            if(!required.Remove(item.FullName)||item.Length<1||item.Length>(item.FullName=="Pulse.exe"?96*1024*1024:256*1024)
                ||((item.ExternalAttributes>>16)&0xF000) is not (0 or 0x8000)||(item.ExternalAttributes&0x400)!=0)
                throw new InvalidDataException("安装包文件不在发布清单内");
        }
        UpdateInstaller.Folder(target);
        UpdateInstaller.Folder(Path.Combine(target,"themes"));
        foreach(string name in Files)
        {
            var item=zip.GetEntry(name);
            using var source=item.Open();
            using var output=new FileStream(Path.Combine(target,name),FileMode.CreateNew,FileAccess.Write,FileShare.None);
            byte[] buffer=new byte[32768];
            long remaining=item.Length;
            while(remaining!=0)
            {
                int count=source.Read(buffer.AsSpan(0,(int)Math.Min(buffer.Length,remaining)));
                if(count==0)throw new InvalidDataException("安装包未下载完整");
                output.Write(buffer,0,count);remaining-=count;
            }
            if(source.ReadByte()!=-1)throw new InvalidDataException("释放文件大小异常");
            output.Flush(true);
        }
        string exe=Path.Combine(target,"Pulse.exe");
        using var image=new BinaryReader(File.OpenRead(exe));
        if(image.BaseStream.Length<65536||image.ReadUInt16()!=0x5A4D)throw new InvalidDataException("应用格式异常");
        image.BaseStream.Position=60;
        image.BaseStream.Position=image.ReadUInt32();
        if(image.ReadUInt32()!=0x4550||image.ReadUInt16()!=0x8664)throw new InvalidDataException("需要 Windows x64 应用");
        if(!MatchesVersion(exe))
            throw new InvalidDataException("程序版本与签名清单不一致");
    }

    [DllImport("version.dll",CharSet=CharSet.Unicode)]static extern uint GetFileVersionInfoSizeW(string path,out uint handle);
    [DllImport("version.dll",CharSet=CharSet.Unicode)]static extern unsafe bool GetFileVersionInfoW(string path,uint handle,uint size,byte* buffer);
    [DllImport("version.dll",CharSet=CharSet.Unicode)]static extern unsafe bool VerQueryValueW(byte* data,string block,out uint* value,out uint size);
    unsafe bool MatchesVersion(string path)
    {
        uint bytes=GetFileVersionInfoSizeW(path,out _);
        if(bytes is <52 or >1048576)return false;
        fixed(byte* p=new byte[bytes])
        {
            if(!GetFileVersionInfoW(path,0,bytes,p)||!VerQueryValueW(p,@"\",out uint* info,out uint length)||
                length<52||(byte*)info<p||(byte*)info>p+bytes-52||info[0]!=0xFEEF04BD)return false;
            return Version.Major==info[2]>>16&&Version.Minor==(info[2]&65535)&&Version.Build==info[3]>>16&&(info[3]&65535)==0;
        }
    }
    internal static void SelfTest(Action<bool,string> check)
    {
        // A disposable signer exercises the format without any access to a maintainer key.
        using var signer=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] spki=signer.ExportSubjectPublicKeyInfo();
        byte[] archive=new byte[65536];
        byte[] Envelope(string version,string name,string extra="")
        {
            string data="{\"schema\":1,\"version\":\""+version+"\",\"archive\":\""+name+"\",\"size\":65536,\"sha256\":\""+
                Convert.ToHexString(SHA256.HashData(archive))+"\",\"notes\":\"test\""+extra+"}";
            byte[] raw=Encoding.UTF8.GetBytes(data);
            return Encoding.UTF8.GetBytes("{\"payload\":\""+Convert.ToBase64String(raw)+"\",\"signature\":\""+
                Convert.ToBase64String(signer.SignData(raw,HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation))+"\"}");
        }
        static bool Rejected(Action a)
        {
            try{a();return false;}catch(InvalidDataException){return true;}
        }
        const string name="Pulse-v4.0.0-win-x64.zip";
        byte[] good=Envelope("4.0.0",name);
        var manifest=Verify(good,spki);
        manifest.CheckArchive(archive);
        check(manifest.Version.ToString()=="4.0.0"&&Allowed(new Uri(manifest.Download)),"signed release format roundtrip");
        check(Rejected(()=>Parse(good)),"untrusted signing key refused");
        archive[1234]=1;
        check(Rejected(()=>manifest.CheckArchive(archive)),"altered update bytes refused");
        check(Rejected(()=>Verify(Envelope("4.0.0","../Pulse.exe"),spki))&&Rejected(()=>Verify(Envelope("4.0.0",name,",\"size\":65536"),spki)),"noncanonical package and duplicate keys refused");
        check(Rejected(()=>Verify(Envelope("04.0.0",name),spki))&&Rejected(()=>Verify(Envelope("4.0.0.1",name),spki)),"stable versions use exactly three canonical components");
        check(!Allowed(new Uri("http://github.com"))&&!Allowed(new Uri("https://github.com.example.org"))&&
            !Allowed(new Uri("https://example.org@github.com/"))&&!Allowed(new Uri("https://github.com:4433/")),"update HTTPS origin restrictions");
    }
}
