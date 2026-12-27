using System.Diagnostics;
using System.Text.Json;
namespace Pulse;
static class Migration
{
    static string Old=>Path.Combine(App.Data,"legacy");
    public static int Import(){
        var path=Path.Combine(Old,"运行状态.txt");
        if(!File.Exists(path)||DateTime.UtcNow-File.GetLastWriteTimeUtc(path)>TimeSpan.FromSeconds(30))return 20;
        var map=new Dictionary<string,string>();
        foreach(string line in File.ReadLines(path)){
            int i=line.IndexOf('=');
            if(i>0)map[line[..i]]=line[(i+1)..];
        }
        if(map.GetValueOrDefault("BarVersion")!="20261219.3"||map.GetValueOrDefault("SmartPausedMinutes")!="0"||
           map.GetValueOrDefault("SmartWorkers")!="0"||File.Exists(Path.Combine(Old,"smart-cooling.flag")))return 21;
        if(!bool.TryParse(map.GetValueOrDefault("SmartCooling"),out var cooling)||
            !bool.TryParse(map.GetValueOrDefault("SmartGames"),out var games)||
            !bool.TryParse(map.GetValueOrDefault("SmartLive"),out var media))return 22;
        var file=Path.Combine(App.Data,"layout.json");
        var c=File.Exists(file)?JsonSerializer.Deserialize(File.ReadAllText(file),Json.Default.Settings):new Settings();
        if(c==null||c.Validate()!=null)return 23;
        if(!File.Exists(file)){
            string prefs=Path.Combine(Old,"preferences.txt");
            if(File.Exists(prefs)){
                var lines=File.ReadAllLines(prefs);
                if(lines.Length>=4&&bool.TryParse(lines[3],out bool logging))c.Logging=logging;
            }
        }
        // Do not implicitly activate custom rules, probes or capture while migrating.
        foreach(var rule in c.Brain.Rules)rule.DryRun=true;
        c.Brain.DryRun=false;c.Brain.Thermal=cooling;c.Brain.Games=games;c.Brain.Media=media;
        c.Optics=false;c.Direct=c.Proxy="";
        App.Config=c;
        return App.Save(c)==null?0:24;
    }
    public static int CheckHeatHandoff(){
        var path=Path.Combine(App.Data,"smart-power.wal");
        if(!File.Exists(path))return 0;
        try{
            var data=BrainFile.Read(path);
            if(data.Length!=5||data[0]!='G'||data[1]!='2'||data[2]!=1||data[3] is <1 or >3||data[4] is <1 or >3)return 33;
            var current=new WindowsHeatPlans().Active();
            if(current==HeatPlan.Unknown)return 33;
            if(current is HeatPlan.Cool or HeatPlan.Moderate &&
                (data[3]==(byte)current||data[4]==(byte)current))return 32;
            return 0;
        }catch{return 33;}
    }
    public static int Prepare(){
        var plan=new WindowsHeatPlans();
        var before=plan.Active();
        if(before!=HeatPlan.Balanced||!WindowsHeatPlans.Matches(before)||!WindowsHeatPlans.Matches(HeatPlan.Cool))return 25;
        if(!WindowsHeatPlans.EnsureModerate()||!WindowsHeatPlans.Matches(HeatPlan.Moderate))return 26;
        return plan.Active()==before?0:27;
    }
}
