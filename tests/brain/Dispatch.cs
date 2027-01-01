#nullable enable
using System.Diagnostics;

namespace Pulse;

// Optional mechanism check, independent of the game admission & reward tests.
// Two private workers. Only the background worker can receive a priority hint.
// This workload sets the placement of its own threads for a bounded burst.
// The scheduler does not choose the thread placements in this experiment.
internal static partial class Test
{
    private const string DispatchChild = """
import sys, ctypes as c, time
k=c.WinDLL('kernel32',use_last_error=True)
set_cpu=k.SetThreadAffinityMask
set_cpu.argtypes=(c.c_void_p,c.c_size_t);set_cpu.restype=c.c_size_t
k.GetCurrentThread.restype=c.c_void_p
current=k.GetCurrentThread()
getcpu=k.GetCurrentProcessorNumber
clock=time.perf_counter_ns
hz=c.c_longlong();qpc=c.c_longlong()
assert k.QueryPerformanceFrequency(c.byref(hz)) and hz.value>0

def delay(until):
    remaining=until-clock()
    if remaining>0: time.sleep(remaining/1e9)

def run(cpu,stamp):
    # Map the common QPC release into this interpreter's local clock.
    samples=[]
    for _ in range(7):
        a=clock()
        assert k.QueryPerformanceCounter(c.byref(qpc))
        b=clock()
        samples.append((b-a,(a+b)//2+(stamp-qpc.value)*1000000000//hz.value))
    start=min(samples)[1]
    assert 0<start-clock()<200000000
    prior=set_cpu(current,1<<cpu)
    assert prior
    try:
        delay(start)
        assert getcpu()==cpu
        x=7
        if sys.argv[1]=='background':
            quanta=0;end=start+200000000
            late=clock()-start
            while clock()<end:
                for v in range(384): x=(x+v)&65535
                quanta+=1
            return [late,quanta,x]
        measurements=[]
        for i in range(1,19):
            release=start+i*10000000
            delay(release)
            a=clock()
            for v in range(4096): x=(x+v)&65535
            measurements.extend([a-release,clock()-release])
        return measurements
    finally:
        assert set_cpu(current,prior)
print('ready',flush=True)
for message in sys.stdin:
    print(*run(*map(int,message.split())),flush=True)
""";

    private static int DispatchProbe()
    {
        var topology=OsCapabilities.Current.Topology;
        var small=topology.Entries
            .Where(cpu=>cpu.EfficiencyClass<topology.MaxEfficiencyClass&&!cpu.Parked&&cpu.LogicalIndex<64)
            .DistinctBy(cpu=>cpu.CoreIndex).Select(cpu=>(int)cpu.LogicalIndex).ToArray();
        Assert(small.Length>=2&&topology.LogicalProcessorCount>=8,"Need two available E cores and at least 8 logical processors.");
        int gate=SceneClassifier.Foreground();
        Assert(gate>0,"A visible interactive desktop is required.");
        var folder=Session(Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var interpreter=Interpreter();
        Process Create(string role)
        {
            var si = new ProcessStartInfo(interpreter)
            {
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,
                RedirectStandardOutput=true,WorkingDirectory=folder
            };
            foreach(string a in new[]{"-I","-S","-B","-c",DispatchChild,role})si.ArgumentList.Add(a);
            return Process.Start(si)??throw new InvalidOperationException("Cannot start private probe.");
        }
        static string Read(Process p)=>p.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult()
            ??throw new InvalidOperationException("Probe exited early.");
        static void Close(Process p)
        {
            p.StandardInput.Close();
            Assert(p.WaitForExit(5000)&&p.ExitCode==0,"Probe did not close normally.");
        }

        using var background=Create("background");
        try
        {
            using var probe=Create("probe");
            try
            {
                Assert(Read(background)=="ready"&&Read(probe)=="ready","Workers are not ready.");
                var row=new JobRecord(background.Id,background.StartTime.ToFileTimeUtc(),Path.GetFileName(interpreter));
                Assert(row.ImagePath().Equals(interpreter,StringComparison.OrdinalIgnoreCase)&&gate!=probe.Id&&gate!=background.Id,
                    "Unexpected child identity.");
                var store=new LeaseStore(folder);
                // Each row of the balanced order puts all four conditions in
                // every position once per cycle, covering all adjacent pairs.
                int[][] square=[[0,1,3,2],[1,2,0,3],[2,3,1,0],[3,0,2,1]];
                var budget=Stopwatch.StartNew();
                Console.WriteLine("block,slot,shared,yielded,taskCpu,backgroundCpu,quanta,backgroundLateNs,index,wakeNs,finishNs");
                for(int b=-1;b<24;b++)
                {
                    // Keep the same task placement within a block. Reverse
                    // the symmetric CPU pair in alternating blocks.
                    int taskCpu=small[^(1+(b<0?0:(b/4+b)%2))];
                    int otherCpu=taskCpu==small[^1]?small[^2]:small[^1];
                    for(int j=0;j<4;j++)
                    {
                        int condition=square[(b+4)%4][j];
                        bool shared=condition<2,yielded=(condition&1)!=0;
                        int bgCpu=shared?taskCpu:otherCpu;
                        Thread.Sleep(260);
                        background.Refresh();probe.Refresh();
                        Assert(budget.Elapsed.TotalSeconds<100&&SceneClassifier.Foreground()==gate&&
                            !background.HasExited&&!probe.HasExited&&background.StartTime.ToFileTimeUtc()==row.Birth&&
                            background.PriorityClass==ProcessPriorityClass.Normal&&probe.PriorityClass==ProcessPriorityClass.Normal,
                            "Context, initial priorities or ownership changed; discarding the run.");
                        JobLease? lease=null;
                        string work,shortTasks;
                        try
                        {
                            if(yielded)
                            {
                                lease=JobNative.Prepare(row,[],Environment.TickCount64,softOnly:true)
                                    ??throw new InvalidOperationException("Cannot prepare the priority-only hint.");
                                Assert(lease.Pid==background.Id&&lease.Birth==row.Birth&&lease.OwnedMask==JobChange.Priority&&
                                    lease.Path.Equals(interpreter,StringComparison.OrdinalIgnoreCase),"Wrong hint scope.");
                                lease.PendingAcquisition=true;
                                Assert(store.Save([lease])&&JobNative.Apply(lease,gate)==JobResult.Ok&&JobNative.Inspect(lease)==JobResult.Ok,
                                    "Priority hint failed.");
                                lease.PendingAcquisition=false;
                                Assert(store.Save([lease]),"Cannot save private hint.");
                                background.Refresh();
                                Assert(background.PriorityClass==ProcessPriorityClass.BelowNormal,"Priority read-back failed.");
                            }
                            long stamp=Stopwatch.GetTimestamp()+Stopwatch.Frequency/16;
                            background.StandardInput.WriteLine($"{bgCpu} {stamp}");
                            probe.StandardInput.WriteLine($"{taskCpu} {stamp}");
                            work=Read(background);
                            shortTasks=Read(probe);
                            Assert(SceneClassifier.Foreground()==gate,"Foreground changed during a burst.");
                            if(lease!=null)Assert(JobNative.Inspect(lease)==JobResult.Ok,"Priority changed during a burst.");
                        }
                        finally
                        {
                            if(lease!=null&&lease.Applied!=JobChange.None)
                            {
                                Assert(JobNative.Restore(lease)==JobResult.Ok,"Priority hint restoration failed.");
                                background.Refresh();
                                Assert(background.PriorityClass==ProcessPriorityClass.Normal&&store.Save([]),
                                    "Unable to verify restoration.");
                            }
                        }
                        long[] worker=work.Split(' ').Select(long.Parse).ToArray();
                        long[] task=shortTasks.Split(' ').Select(long.Parse).ToArray();
                        Assert(worker.Length==3&&worker[1]>0&&task.Length==36,"Incomplete measurements.");
                        if(b<0)continue;
                        for(int i=0;i<18;i++)
                            Console.WriteLine($"{b},{j},{(shared?1:0)},{(yielded?1:0)},{taskCpu},{bgCpu},{worker[1]},{worker[0]},{i},{task[i*2]},{task[i*2+1]}");
                    }
                }
            }
            finally{Close(probe);}
        }
        finally{Close(background);}
        return 0;
    }
}
