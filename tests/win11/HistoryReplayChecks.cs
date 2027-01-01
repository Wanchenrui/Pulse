using System.Text.Json;

namespace Pulse;

internal static partial class Regression
{
    static void HistoryReplayChecks()
    {
        void Check(string label,bool ok)=>Test("研究回放",label,ok,ok?"通过":"检查读数及其来源");
        static JsonElement At(JsonElement series,string key,int i)=>
            series.TryGetProperty(key,out var values)?values[i]:default;
        var start=new DateTimeOffset(DateTime.Today.AddDays(-1).AddHours(12));
        var history=new GameHistory();
        var sample=new Sample{Scene="Competitive",GamePresent=true,GameForeground=true,
            ForegroundFrames=true,ForegroundPid=19,FrameCount=240,Fps=144.327,Commit=94.99972,Dpc=.00037,
            Pool=843.12,Forecast=21.73};
        for(int i=0;i<305;i++){
            sample.Time=start.AddSeconds(i).ToUnixTimeMilliseconds();
            sample.P99=i==106?9.936:i==257?9.944:8;
            history.Push(sample);
        }
        void CheckPeak(string json,string source){
            using var doc=JsonDocument.Parse(json);
            var series=doc.RootElement.GetProperty("series");
            var p99=series.GetProperty("p99").EnumerateArray().Select(x=>x.GetDouble()).ToArray();
            Check(source+"保留最慢帧位置与小数精度",p99.Length==300&&p99[101]==9.936&&p99[252]==9.944&&
                Array.IndexOf(p99,p99.Max())==252&&At(series,"commit",252).GetDouble()<95&&
                At(series,"dpc",252).GetDouble()==.00037&&!series.TryGetProperty("p50",out _)&&
                At(series,"pool",252).GetDouble()==843.12&&At(series,"forecast",252).GetDouble()==21.73);
        }
        CheckPeak(history.Encode(false),"内存回放");
        // No user logs are scanned. Even the controller's yesterday fallback
        // resolves inside this fresh private directory.
        string prior=App.Data,folder=Directory.CreateTempSubdirectory("PulseHistory-").FullName;
        string path=Path.Combine(folder,"hardware-"+start.ToString("yyyyMMdd")+".csv");
        try{
            App.Data=folder;
            string Row(int sec,string cells)=>start.AddSeconds(sec).ToString("O")+",Competitive,前台提交,1,"+cells+",843.123456789,21.73\n";
            File.WriteAllText(path,"Time,Scene,Source,gameForeground,fps,p50,p95,p99,phiStutter,mediaFps,mediaP99,pool,forecast\n"+
                Row(7,"121,3.115,5.333,9.936,0.00037,26,")+
                Row(1,"120,3,5,9.944,0,59,21")+
                Row(11,"126,4,6,10,0.03,60,17")+
                Row(17,"128,,,,,24,")+
                Row(21,"130,5,8,11,0.02,30,18")+
                Row(21,"132,,,9.94400017,,25,"));
            using(var eventDoc=JsonDocument.Parse(Archive.Replay(start.ToUnixTimeMilliseconds()))){
                var series=eventDoc.RootElement.GetProperty("series");
                var at=eventDoc.RootElement.GetProperty("offsetMs");
                Check("事件按真实采样时间配对所有前台分位数与卡顿能量",
                    At(series,"p50",60).GetDouble()==3.115&&At(series,"p95",60).GetDouble()==5.333&&
                    At(series,"phiStutter",60).GetDouble()==.00037&&
                    new[]{"fps","p50","p95","p99","phiStutter"}.All(k=>At(at,k,60).GetInt32()==7000));
                Check("短样本清除旧分位数与时间，播放帧独立配对",
                    At(series,"fps",61).GetDouble()==128&&At(series,"mediaFps",60).GetDouble()==26&&
                    At(series,"mediaP99",60).ValueKind==JsonValueKind.Null&&
                    new[]{"p50","p95","p99","phiStutter"}.All(k=>At(series,k,61).ValueKind==JsonValueKind.Null&&
                        At(at,k,61).ValueKind==JsonValueKind.Null));
            }
            using(var gameDoc=JsonDocument.Parse(GameHistory.Fallback())){
                var series=gameDoc.RootElement.GetProperty("series");
                Check("乱序游戏日志保留原始精度，重复记录整行替换",
                    At(series,"p50",1).GetDouble()==3.115&&At(series,"p95",1).GetDouble()==5.333&&
                    At(series,"phiStutter",1).GetDouble()==.00037&&At(series,"p99",3).GetDouble()==9.94400017&&
                    At(series,"p50",3).ValueKind==JsonValueKind.Null&&At(series,"phiStutter",3).ValueKind==JsonValueKind.Null&&
                    At(series,"pool",1).GetDouble()==843.123456789&&At(series,"forecast",1).GetDouble()==21.73);
            }
            history.SaveIfIdle(sample,true,true);
            Check("原有二进制主文件和补充记录格式保持不变",
                new FileInfo(Path.Combine(folder,"last-game.bin")).Length==12+300*(8+29*4)&&
                new FileInfo(Path.Combine(folder,"last-game.extra")).Length==40+300*28);
            CheckPeak(GameHistory.Fallback(),"重启回放");
        }finally{
            App.Data=prior;
            File.Delete(path);
            foreach(string name in new[]{"last-game.bin","last-game.extra"}){
                File.Delete(Path.Combine(folder,name));
                File.Delete(Path.Combine(folder,name+".tmp"));
            }
            Directory.Delete(folder,false);
        }
    }
}
