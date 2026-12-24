using AiDesk;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

internal static class Benchmark
{
    static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        string root = AppDomain.CurrentDomain.BaseDirectory;
        var cfg = AppConfig.Load(root);
        if (args.Length > 1) cfg.CodeModel = args[1];
        Console.WriteLine("Version {0} model {1}", Updater.CurrentVersion, cfg.CodeModel);
        if (args[0] == "recall") return MeasureRecall();
        var devices = new List<KeyValuePair<string, string>>();
        if (args[0] != "CPU")
        {
            var info = new ProcessStartInfo(Path.Combine(root, @"runtime\llama\llama-server.exe"), "--list-devices") {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
            };
            using (var probe = Process.Start(info))
                devices.Add(LlamaService.SelectGpuCandidates(probe.StandardOutput.ReadToEnd())
                    .First(d => d.Value.StartsWith(args[0], StringComparison.Ordinal)));
        }
        using (var service = new LlamaService(root, cfg))
        using (var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5)))
        {
            var sw = Stopwatch.StartNew();
            service.EnsureRunningAsync("code", deadline.Token, devices).GetAwaiter().GetResult();
            Console.WriteLine("Backend {0} startup_ms {1}", service.ActiveBackend, sw.ElapsedMilliseconds);
            if (!service.ActiveBackend.StartsWith(args[0], StringComparison.Ordinal)) return 2;
            var chat = new ChatClient(service.Port, 256, service.ApiKey);
            string system = PromptComposer.FixedBaseSystemInstruction();
            service.WarmupPromptCacheAsync(system, deadline.Token).GetAwaiter().GetResult();
            string[,] cases = {
                {"只回复四个字：验证通过", "^验证通过$"},
                {"TCP 建立连接需要几次握手？只输出阿拉伯数字。", "^3$"},
                {"Python 的 len([1, [2,3], 4]) 等于多少？只输出数字。", "^3$"},
                {"只输出 Excel 对 B2 到 B9 求和的公式。", @"^=SUM\(B2:B9\)$"},
                {"根据台账，A组17人，B组23人，C组9人。只输出B组人数的数字。", "^23$"},
                {"先打八折再涨价25%，原价80元。只输出最后价格的数字。", "^80$"},
                {"找出语法错误：if x > 2 print(x)。只输出修正后的单行 Python 代码，不要围栏。", @"^if\s+x\s*>\s*2\s*:\s*print\(x\)$"},
                {"甲比乙矮，丙比乙高。谁最高？只回复人名。", "^丙$"}
            };
            int hits = 0;
            for (int i = 0; i < cases.GetLength(0) + 3; ++i)
            {
                bool speed = i >= cases.GetLength(0);
                string q = speed ? "依次列出从1到60的全部整数，用英文逗号分隔，只输出数字与逗号。" : cases[i,0];
                string guidance = PromptComposer.BuildTurnGuidance(false, q);
                var payload = PromptComposer.BuildMessages(null,
                    string.IsNullOrEmpty(guidance) ? q : guidance + "\r\n\r\n" + q, 2048, system);
                var output = new StringBuilder();
                var s = chat.StreamAsync(payload, null, 0, x => output.Append(x), null, deadline.Token).GetAwaiter().GetResult();
                string answer = output.ToString().Trim();
                bool ok = speed ? answer.Replace(" ", "") == string.Join(",", Enumerable.Range(1,60))
                    : Regex.IsMatch(answer, cases[i,1], RegexOptions.IgnoreCase);
                if (ok && !speed) hits++;
                Console.WriteLine("{0} {1} first_ms={2} total_ms={3} tokens={4} answer={5}",
                    speed ? "speed" : "case" + (i+1), ok ? "PASS":"FAIL",
                    s.FirstTokenMs, s.TotalMs, s.CompletionTokens, answer.Replace("\r","").Replace("\n"," "));
            }
            Console.WriteLine("Score {0}/{1}", hits, cases.GetLength(0));
        }
        return 0;
    }

    static int MeasureRecall()
    {
        string text = string.Concat(Enumerable.Repeat("物流记录，核对货物数量及签收人。\n", 800))
            + "深海蓝鲸专项验收编号为 BX7359。\n" + string.Concat(Enumerable.Repeat("检查运输日期与温度并留档。\n", 720));
        const string question = "深海蓝鲸专项验收编号";
        var method = typeof(KnowledgeBase).GetMethod("RecallAttachment", BindingFlags.NonPublic | BindingFlags.Static);
        for (int i=0; i<8; i++)
        {
            var sw = Stopwatch.StartNew();
            string result;
            if (method != null) result = (string)method.Invoke(null, new object[] { text, question, 3000 });
            else
            {
                var kb = new KnowledgeBase(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
                kb.IndexText("超长附件内容", text);
                result = kb.BuildRagContextBlock(question, 8, 3000);
                kb.Clear();
            }
            sw.Stop();
            bool hit = result != null && result.Contains("BX7359");
            Console.WriteLine("recall chars={0} ms={1:F3} hit={2}", text.Length, sw.Elapsed.TotalMilliseconds, hit);
            if (!hit) return 3;
        }
        return 0;
    }
}
