#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Pulse;

internal static unsafe class SensorUtil
{
    internal static int Backoff(int failure) => failure switch { 0=>2000,1=>5000,2=>15000,_=>60000 };
    [DllImport("kernel32.dll")] internal static extern int CloseHandle(nint handle);
    [DllImport("kernel32.dll")] private static extern int ProcessIdToSessionId(uint process,out uint session);
    [DllImport("kernel32.dll")] private static extern nint OpenProcess(uint rights,int inherit,uint process);
    [DllImport("kernel32.dll",ExactSpelling=true)] private static extern int QueryFullProcessImageNameW(nint process,int flags,char* name,ref uint length);

    internal static string Short(ReadOnlySpan<char> value, int max=36)
    {
        value=value.Trim();
        if(value.Length==0) return "";
        int n=Math.Min(max,Math.Min(value.Length,128));
        if(n<value.Length && n>0 && char.IsHighSurrogate(value[n-1])) n--;
        Span<char> clean=stackalloc char[n];
        for(int i=0;i<n;i++) clean[i]=char.IsControl(value[i]) || value[i] is '\u202a' or '\u202b' or '\u202d' or '\u202e' or '\u2066' or '\u2067' or '\u2068' ? ' ' : value[i];
        return new string(clean.Trim());
    }

    // Query image name only. Never request access to VM, thread, affinity or write operations.
    internal static string Image(uint id, bool full=false)
    {
        if(id==4 && !full) return "System";
        if(id<8 || ProcessIdToSessionId(id,out uint sess)==0 || ProcessIdToSessionId((uint)Environment.ProcessId,out uint here)==0 || sess!=here) return "";
        nint handle=OpenProcess(0x1000,0,id);
        if(handle==0) return "";
        try
        {
            char* text=stackalloc char[1024];
            uint n=1024;
            if(QueryFullProcessImageNameW(handle,0,text,ref n)==0 || n==0 || n>1024) return "";
            ReadOnlySpan<char> path=new(text,(int)n);
            return full ? new string(path) : Short(Path.GetFileNameWithoutExtension(path),28);
        }
        finally {CloseHandle(handle);}
    }
}
