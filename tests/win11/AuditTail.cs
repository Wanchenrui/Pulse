using System.Text;
using System.Text.Json;

namespace Pulse;

internal static partial class Regression
{
    private static void AuditTail()
    {
        var folder = Directory.CreateTempSubdirectory("Pulse-Audit-");
        string file = Path.Combine(folder.FullName, "DecisionTrace.jsonl");
        try
        {
            void Check(string label, int n, int width, string suffix)
            {
                var row = new DecisionTrace { Rule = "USER_CONTEXT", Evidence = [new string('x', width)] };
                using (var output = new StreamWriter(file, false, Encoding.UTF8))
                {
                    for (int i = 1; i <= n; i++)
                    {
                        row.Count = i;
                        output.WriteLine(JsonSerializer.Serialize(row, Json.Default.DecisionTrace));
                    }
                    output.Write(suffix);
                }
                using var audit = new BrainAudit(folder.FullName);
                var rows = audit.History();
                bool exact = rows.Length == Math.Min(100, n) && rows.Select((r, i) =>
                    r.Count == n - i && r.Rule == row.Rule && r.Evidence.SequenceEqual(row.Evidence)).All(v => v);
                Test("审计回放", label, !audit.Failed && exact, $"恢复 {rows.Length} 条");
            }
            Check("短文件保留全部记录", 8, 100, "");
            Check("从尾部恢复最近 100 条有效记录，忽略破损末行", 410, 200, "{\"Rule\":");
            Check("长记录需要向前补读，结果无遗漏或重复", 133, 1400, "");
            Check("有效记录不足 100 条时跳过超长行并保留更早历史", 37, 150, new string('x', 101000));
            var point = new[] { 113, 172, 161, 706, 491, 625, 2048, 0, 0, 30, 0 };
            var replay = new FeedbackReplay { Version=1, Points=[point], MediaGap=[11508,100] };
            var sample = new DecisionTrace { Rule="USER_CONTEXT", Evidence=[new string('x',6000)], Replay=replay };
            string text = JsonSerializer.Serialize(sample, Json.Default.DecisionTrace);
            using (var output = new StreamWriter(file,false,new UTF8Encoding(false)))
                for(int i=0; i<=1024*1024/(text.Length+1); i++) output.Write(text+"\n");
            using (var audit = new BrainAudit(folder.FullName))
                audit.Add("USER_PAUSE","让路检查已暂停","测试",false,[]);
            using var restored = new BrainAudit(folder.FullName);
            var tail = restored.History();
            Test("审计回放","文件轮换后恢复超出旧单行限制的反馈并保留字节上限",
                tail.Length is >2 and <=100 && tail[0].Rule=="USER_PAUSE" &&
                tail[1].Replay is { Version:1, MediaGap:[11508,100] } prior && prior.Points[0].SequenceEqual(point) &&
                tail[1].Evidence[0].Length==6000 && new FileInfo(file).Length<540000,$"恢复 {tail.Length} 条");
        }
        finally
        {
            File.Delete(file);
            folder.Delete();
        }
    }
}
