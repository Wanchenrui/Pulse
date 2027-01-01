#nullable enable
using System;
using C = Pulse.CommitAccounts;
namespace Pulse;

internal static partial class Test
{
    private static unsafe void CommitAccountChecks()
    {
        const uint stride = 288, size = stride * 4;
        const ulong mib = 1048576;
        byte* data = stackalloc byte[(int)size];
        new Span<byte>(data, (int)size).Clear();
        static void Entry(byte* start, uint next, uint id, uint session, ulong charge, long resident, string name)
        {
            var row = (C.Process*)start;
            row->Next = next;
            row->Pid = id;
            row->Session = session;
            row->PrivateBytes = row->PagefileUsage = charge;
            row->WorkingSet = (ulong)(row->ResidentPrivate = resident);
            row->Name = (char*)(start + 256);
            row->NameBytes = row->MaxNameBytes = (ushort)(name.Length * 2);
            name.AsSpan().CopyTo(new Span<char>(row->Name, name.Length));
        }
        Entry(data, stride, 0, 0, 4096, 4096, "");
        Entry(data + stride, stride, 10, 0, 5000 * mib, 500L << 20, "VmmemWSL");
        Entry(data + 2 * stride, stride, 11, 0, mib, 800L << 20, "Compression");
        Entry(data + 3 * stride, 0, 12, 1, 6000 * mib, 2000L << 20, "vmmemWSL");
        C.Totals valid = C.Sum(data, size, 12) ?? throw new InvalidOperationException("valid process list lost");
        Check(valid.Count == 3 && valid.Private == 11001 * mib && valid.SessionZero == 5001 * mib &&
            valid.Wsl == 5000 * mib && valid.Resident == 3300 * mib,
            "all private bytes include services and WSL once, exclude idle and handle >4 GiB private usage");
        Check(C.Sum(data, size, 999) == null && C.Sum(data, size - 64, 12) == null,
            "missing self and truncated process records prevent a partial total");
        var vm = (C.Process*)(data + stride);
        vm->Name = (char*)(data + size);
        Check(C.Sum(data, size, 12) is { Wsl: null, Count: 3 }, "an invalid name leaves WSL unavailable without guessing");
        vm->Name = (char*)(data + stride + 256);
        vm->Name[0] = 'z';
        Check(C.Sum(data, size, 12) is { Wsl: 0 }, "no matching VM host is distinct from missing names");
        vm->Next = uint.MaxValue;
        Check(C.Sum(data, size, 12) == null, "out-of-range process links cannot escape the returned buffer");
        vm->Next = stride;
        vm->Threads = uint.MaxValue;
        Check(C.Sum(data, size, 12) == null, "an impossible thread count rejects the record");
        vm->Threads = 0;
        vm->ResidentPrivate = -1;
        Check(C.Sum(data, size, 12) == null, "negative private resident bytes invalidate the tally");
        vm->ResidentPrivate = 0;
        vm->PagefileUsage = vm->PrivateBytes / 4096;
        Check(C.Sum(data, size, 12) == null, "mixed byte and page units are rejected");
        vm->PagefileUsage = vm->PrivateBytes = ulong.MaxValue - 4095;
        Check(C.Sum(data, size, 12) == null, "summing multiple processes cannot overflow 64 bits");

        C.Public first = new()
        {
            Commit = 14000 * 256, Limit = 32000 * 256, Physical = 24000 * 256, Available = 9000 * 256,
            Kernel = 1600 * 256, Paged = 600 * 256, Nonpaged = 1000 * 256, Peak = 20000 * 256,
            Processes = 4, PageSize = 4096
        };
        C.Extended a = new()
        {
            Commit = (uint)first.Commit, Limit = (uint)first.Limit, Available = (uint)first.Available,
            Paged = (uint)first.Paged, Nonpaged = (uint)first.Nonpaged, Peak = (uint)first.Peak,
            Shared = 1024 * 256, Pfn = 350 * 256, SystemPageTables = 50 * 256
        };
        var last = first;
        var b = a;
        MachineCharge Read(uint bytes = 376, int build = 26300) =>
            C.Describe(first, last, a, b, bytes, bytes, build, valid, 1234)
            ?? throw new InvalidOperationException("valid public measurements were dropped");
        var c = Read();
        Check(c.Time == 1234 && c.Processes == 3 && c.TotalMiB == 14000 && c.PrivateMiB == 11001 &&
            c.ResidentMiB == 3300 && c.SessionZeroMiB == 5001 && c.WslMiB == 5000 &&
            c.GapMiB == 2999 && c.DriftMiB == 0 && c.PagedMiB == 600 && c.NonpagedMiB == 1000,
            "gap subtracts only whole-machine process private bytes and keeps resident figures separate");
        Check(c.SharedMiB == 1024 && c.PageTableMiB == 50 && c.PfnMiB == 350,
            "known native layouts expose independent shared, system page table and PFN counters");
        c = Read(344, 22631);
        Check(c.SharedMiB == 1024 && double.IsNaN(c.PfnMiB) && double.IsNaN(c.PageTableMiB),
            "shorter supported records have no PFN or page table rows");
        foreach (var (length, build) in new (uint, int)[] { (0,26300),(344,26300),(376,22631),(376,99999),(384,26300) })
        {
            c = Read(length,build);
            Check(double.IsNaN(c.SharedMiB) && double.IsNaN(c.PfnMiB) && double.IsNaN(c.PageTableMiB) &&
                c.GapMiB == 2999 && c.PagedMiB == 600, "unsupported native length/build keeps public measurements " + length + "/" + build);
        }
        b.Limit++;
        Check(double.IsNaN(Read().SharedMiB), "native counters must agree with the public commit limit");
        b = a;
        b.Shared = b.Pfn = b.SystemPageTables = ulong.MaxValue;
        c = Read();
        Check(double.IsNaN(c.SharedMiB) && double.IsNaN(c.PageTableMiB) && double.IsNaN(c.PfnMiB),
            "impossible extended values stay unknown");
        b = a;
        b.Commit += 5 * 256;
        c = Read();
        Check(c.DriftMiB == 5 && c.GapMiB == 2999, "the observed spread includes the intermediate samples");
        last.Limit++;
        Check(double.IsNaN(Read().GapMiB), "a changing commit limit invalidates the gap");
        last = first;
        last.Commit += 65 * 256;
        Check(double.IsNaN(Read().GapMiB) && Read().DriftMiB == 65, "commit movement beyond 64 MiB hides the gap");
        last.Commit = first.Commit = 11001 * 256;
        Check(double.IsNaN(Read().GapMiB), "a nonpositive residual must not become a claim about missing memory");
        last.PageSize = 0;
        Check(C.Describe(first,last,a,b,376,376,26300,valid,1234) == null, "do not guess units without a page size");
    }
}
