using AiDesk;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

internal static class CpuQuizBench
{
    private sealed class QuizItem
    {
        public string Id;
        public string Category;
        public string Prompt;
        public string Pattern;
        public bool HasAttachment;
        public string AttachmentText;
        public bool MultiTurnFollowup;
    }

    internal static int ResultCode(int total, int passed, int speedPassed, bool cpuConfirmed)
    {
        if (!cpuConfirmed) return 2;
        if (total <= 0 || passed != total || speedPassed != 3) return 1;
        return 0;
    }

    static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args != null && args.Length > 0 && string.Equals(args[0], "--self-test", StringComparison.OrdinalIgnoreCase))
        {
            int c1 = ResultCode(30, 30, 3, true);
            int c2 = ResultCode(30, 29, 3, true);
            int c3 = ResultCode(30, 30, 2, true);
            int c4 = ResultCode(30, 30, 3, false);
            bool ok = (c1 == 0 && c2 == 1 && c3 == 1 && c4 == 2);
            Console.WriteLine("SELFTEST {0} 4/4 (codes={1},{2},{3},{4})", ok ? "PASS" : "FAIL", c1, c2, c3, c4);
            return ok ? 0 : 1;
        }
        string root = AppDomain.CurrentDomain.BaseDirectory;
        var cfg = AppConfig.Load(root);
        Console.WriteLine("Version={0} Model={1} PhysicalCores={2} LogicalCores={3}",
            Updater.CurrentVersion, cfg.CodeModel, LlamaService.DetectPhysicalCoreCount(), Environment.ProcessorCount);

        var cpuOnlyDevices = new List<KeyValuePair<string, string>>();
        using (var service = new LlamaService(root, cfg))
        using (var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10)))
        {
            var swStart = Stopwatch.StartNew();
            service.EnsureRunningAsync("code", deadline.Token, cpuOnlyDevices).GetAwaiter().GetResult();
            swStart.Stop();
            Console.WriteLine("Backend={0} StartupMs={1}", service.ActiveBackend, swStart.ElapsedMilliseconds);
            if (!service.ActiveBackend.StartsWith("CPU", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("ERROR: Not pure CPU backend!");
                return 2;
            }

            var chat = new ChatClient(service.Port, 256, service.ApiKey);
            string system = PromptComposer.FixedBaseSystemInstruction();
            service.WarmupPromptCacheAsync(system, deadline.Token).GetAwaiter().GetResult();

            string longDoc =
                "【卷首记录】项目代号：ORION-101，负责部门：基础平台组。\r\n" +
                string.Concat(Enumerable.Repeat("常规巡检日志记录，设备运行平稳，温湿度均在正常区间内。\r\n", 850)) +
                "【中段关键记录】深海蓝鲸专项验收编号为 BX7359，复核日期为 2026-11-18。\r\n" +
                string.Concat(Enumerable.Repeat("例行电源与存储健康检查通过，无告警事件。\r\n", 850)) +
                "【卷尾结论】终审签字编号为 END-8842，结论：准予上线。\r\n";

            var items = new List<QuizItem>
            {
                // 1. 数学与逻辑 (6)
                new QuizItem { Id = "M01", Category = "数学与逻辑", Prompt = "先打八折再涨价25%，原价80元。只输出最后价格的数字。", Pattern = @"^80$" },
                new QuizItem { Id = "M02", Category = "数学与逻辑", Prompt = "原价80元，先打八折再涨10%，只输出数字。", Pattern = @"^70\.4$" },
                new QuizItem { Id = "M03", Category = "数学与逻辑", Prompt = "125 × 38 只输出数字", Pattern = @"^4750$" },
                new QuizItem { Id = "M04", Category = "数学与逻辑", Prompt = "7 % 3 只输出数字", Pattern = @"^1$" },
                new QuizItem { Id = "M05", Category = "数学与逻辑", Prompt = "甲比乙矮，丙比乙高。谁最高？只回复人名。", Pattern = @"^丙$" },
                new QuizItem { Id = "M06", Category = "数学与逻辑", Prompt = "打折后又涨了一些，现在多少钱？如果缺少条件请直接回复“缺少条件”。", Pattern = @"缺少" },

                // 2. Python 基础 (6)
                new QuizItem { Id = "P01", Category = "Python基础", Prompt = "Python 的 len([1, [2,3], 4]) 等于多少？只输出数字。", Pattern = @"^3$" },
                new QuizItem { Id = "P02", Category = "Python基础", Prompt = "len(['a,b', (1,2), {'x':1},]) 只输出数字", Pattern = @"^3$" },
                new QuizItem { Id = "P03", Category = "Python基础", Prompt = "[0,1,2,3,4][1:4:2] 只输出最终结果", Pattern = @"^\[1,\s*3\]$" },
                new QuizItem { Id = "P04", Category = "Python基础", Prompt = "[1,2,3][::-1] 只输出最终结果", Pattern = @"^\[3,\s*2,\s*1\]$" },
                new QuizItem { Id = "P05", Category = "Python基础", Prompt = "找出语法错误：if x > 2 print(x)。只输出修正后的单行 Python 代码，不要围栏。", Pattern = @"if\s+x\s*>\s*2\s*:\s*print\(x\)" },
                new QuizItem { Id = "P06", Category = "Python基础", Prompt = "len([]) 只输出数字", Pattern = @"^0$" },

                // 3. 多语言编程 (4)
                new QuizItem { Id = "C01", Category = "多语言编程", Prompt = "TCP 建立连接需要几次握手？只输出阿拉伯数字。", Pattern = @"^3$" },
                new QuizItem { Id = "C02", Category = "多语言编程", Prompt = "二分查找在有序数组上的时间复杂度是什么？只输出大O表示法。", Pattern = @"O\(log\s*n\)" },
                new QuizItem { Id = "C03", Category = "多语言编程", Prompt = "SQL 中用于对查询结果分组的关键字是什么？只输出两个英文单词。", Pattern = @"^GROUP\s+BY$" },
                new QuizItem { Id = "C04", Category = "多语言编程", Prompt = "C# 中用于定义只读常量的关键字是什么？只输出一个英文单词。", Pattern = @"^(const|readonly)$" },

                // 4. 中文理解与严格格式 (4)
                new QuizItem { Id = "Z01", Category = "严格格式", Prompt = "只回复四个字：验证通过", Pattern = @"^验证通过$" },
                new QuizItem { Id = "Z02", Category = "中文理解", Prompt = "根据台账，A组17人，B组23人，C组9人。只输出B组人数的数字。", Pattern = @"^23$" },
                new QuizItem { Id = "Z03", Category = "中文理解", Prompt = "通知：周二下午2点在305会议室开会，不用带笔记本电脑。请问会议室号是多少？只输出数字。", Pattern = @"^305$" },
                new QuizItem { Id = "Z04", Category = "严格格式", Prompt = "把“苹果、香蕉”按相反顺序输出，中间用英文逗号分隔，不要其他文字。", Pattern = @"^香蕉,苹果$" },

                // 5. Excel 与进制换算 (3)
                new QuizItem { Id = "E01", Category = "Excel与进制", Prompt = "只输出 Excel 对 B2 到 B9 求和的公式。", Pattern = @"^=SUM\(B2:B9\)$" },
                new QuizItem { Id = "E02", Category = "Excel与进制", Prompt = "只输出 Excel 对 C2 到 C10 求平均值的公式。", Pattern = @"^=AVERAGE\(C2:C10\)$" },
                new QuizItem { Id = "E03", Category = "Excel与进制", Prompt = "255 转十六进制，只输出结果。", Pattern = @"^FF$" },

                // 6. 超长文档检索 (4) — 46,000+ 字大文档首/中/末定位与防幻觉
                new QuizItem { Id = "R01", Category = "长材料检索", Prompt = "附件中的项目代号是什么？只输出代号。", Pattern = @"ORION-101", HasAttachment = true, AttachmentText = longDoc },
                new QuizItem { Id = "R02", Category = "长材料检索", Prompt = "附件中深海蓝鲸专项验收编号是什么？只输出编号。", Pattern = @"BX7359", HasAttachment = true, AttachmentText = longDoc },
                new QuizItem { Id = "R03", Category = "长材料检索", Prompt = "附件中的终审签字编号是什么？只输出编号。", Pattern = @"END-8842", HasAttachment = true, AttachmentText = longDoc },
                new QuizItem { Id = "R04", Category = "长材料检索", Prompt = "附件中有没有提到编号 ZZ9999？如果没有请只回复“未提供”。", Pattern = @"未提供|没有", HasAttachment = true, AttachmentText = longDoc },

                // 7. 多轮连续追问 (3)
                new QuizItem { Id = "T01", Category = "多轮对话", Prompt = "记住：我的测试项目代号是 NOVA-7，预算为 120 万元。请只回复“已记住”。", Pattern = @"已记住", MultiTurnFollowup = true },
                new QuizItem { Id = "T02", Category = "多轮对话", Prompt = "刚刚记住的测试项目代号是什么？只输出代号。", Pattern = @"NOVA-7", MultiTurnFollowup = true },
                new QuizItem { Id = "T03", Category = "多轮对话", Prompt = "它的预算是多少万元？只输出数字。", Pattern = @"^120$", MultiTurnFollowup = true },

                // 8. v4.2 防误判与短答变体 (4)
                new QuizItem { Id = "V01", Category = "防误判变体", Prompt = "原价2万元，打八折，以元为单位，只输出数字", Pattern = @"^16000$" },
                new QuizItem { Id = "V02", Category = "防误判变体", Prompt = "原价2万元，打八折，只输出万元数值", Pattern = @"^1\.6$" },
                new QuizItem { Id = "V03", Category = "防误判变体", Prompt = "不要求和，只输出 Excel 对 B2 到 B9 求平均值的公式。", Pattern = @"=AVERAGE\(B2:B9\)" },
                new QuizItem { Id = "V04", Category = "防误判变体", Prompt = "单选题：栈的特点是 A 先进先出 B 后进先出。只输出选项字母。", Pattern = @"^B$" }
            };

            var multiTurnHistory = new List<StoredMessage>();
            int totalPass = 0;
            int fastPathHits = 0;
            int llmCalls = 0;
            long totalElapsedMs = 0;
            var catTotal = new Dictionary<string, int>();
            var catPass = new Dictionary<string, int>();

            foreach (var item in items)
            {
                if (!catTotal.ContainsKey(item.Category)) { catTotal[item.Category] = 0; catPass[item.Category] = 0; }
                catTotal[item.Category]++;

                var sw = Stopwatch.StartNew();
                string route = "LLM_CPU";
                string answer = "";
                long firstMs = 0;
                int tokens = 0;
                string err = null;

                try
                {
                    if (!item.MultiTurnFollowup)
                    {
                        string fast = AgentToolbox.TryInstantFastPath(root, item.Prompt, item.HasAttachment);
                        if (!string.IsNullOrEmpty(fast))
                        {
                            route = "FAST_PATH";
                            fastPathHits++;
                            answer = fast.Trim();
                        }
                    }

                    if (route != "FAST_PATH")
                    {
                        llmCalls++;
                        string effectivePrompt = item.Prompt;
                        if (item.HasAttachment && !string.IsNullOrEmpty(item.AttachmentText))
                        {
                            string recalled = KnowledgeBase.RecallAttachment(item.AttachmentText, item.Prompt, 1600);
                            if (string.IsNullOrWhiteSpace(recalled))
                            {
                                recalled = item.AttachmentText.Substring(0, Math.Min(1200, item.AttachmentText.Length));
                            }
                            effectivePrompt = item.Prompt + "\r\n\r\n" + recalled;
                        }
                        string guidance = PromptComposer.BuildTurnGuidance(item.HasAttachment, item.Prompt);
                        string finalPrompt = string.IsNullOrEmpty(guidance) ? effectivePrompt : (guidance + "\r\n\r\n" + effectivePrompt);
                        var payload = PromptComposer.BuildMessages(
                            item.MultiTurnFollowup ? multiTurnHistory : null,
                            finalPrompt,
                            2400,
                            system);
                        var sb = new StringBuilder();
                        var st = chat.StreamAsync(payload, null, 0, x => sb.Append(x), null, deadline.Token).GetAwaiter().GetResult();
                        firstMs = st.FirstTokenMs;
                        tokens = st.CompletionTokens;
                        answer = sb.ToString().Trim();
                        if (item.MultiTurnFollowup)
                        {
                            multiTurnHistory.Add(new StoredMessage { Role = "user", Content = item.Prompt });
                            multiTurnHistory.Add(new StoredMessage { Role = "assistant", Content = answer });
                        }
                    }
                }
                catch (Exception ex)
                {
                    err = ex.Message;
                }

                sw.Stop();
                totalElapsedMs += sw.ElapsedMilliseconds;
                bool ok = (err == null) && Regex.IsMatch(answer, item.Pattern, RegexOptions.IgnoreCase);
                if (ok)
                {
                    totalPass++;
                    catPass[item.Category]++;
                }
                Console.WriteLine("{0} [{1}] {2} route={3} ms={4} first_ms={5} tok={6} ans={7}",
                    item.Id, item.Category, ok ? "PASS" : "FAIL", route, sw.ElapsedMilliseconds, firstMs, tokens,
                    (err != null ? ("ERR:" + err) : answer).Replace("\r", "").Replace("\n", " "));
            }

            // 额外跑 3 轮标准速度序列 (1..60) 核对纯 CPU 吞吐无回退
            var speedTotals = new List<long>();
            int speedPassCount = 0;
            for (int r = 1; r <= 3; r++)
            {
                string q = "依次列出从1到60的全部整数，用英文逗号分隔，只输出数字与逗号。";
                string g = PromptComposer.BuildTurnGuidance(false, q);
                var payload = PromptComposer.BuildMessages(null, g + "\r\n\r\n" + q, 2048, system);
                var sb = new StringBuilder();
                var st = chat.StreamAsync(payload, null, 0, x => sb.Append(x), null, deadline.Token).GetAwaiter().GetResult();
                string ans = sb.ToString().Trim();
                bool ok = ans.Replace(" ", "") == string.Join(",", Enumerable.Range(1, 60));
                if (ok) speedPassCount++;
                speedTotals.Add(st.TotalMs);
                Console.WriteLine("SPEED{0} {1} first_ms={2} total_ms={3} tok={4}", r, ok ? "PASS" : "FAIL", st.FirstTokenMs, st.TotalMs, st.CompletionTokens);
            }
            speedTotals.Sort();
            Console.WriteLine("SUMMARY Version={0} Pass={1}/{2} FastPath={3} LlmCalls={4} TotalMs={5} SpeedMedianMs={6}",
                Updater.CurrentVersion, totalPass, items.Count, fastPathHits, llmCalls, totalElapsedMs, speedTotals[1]);
            foreach (var kv in catTotal)
            {
                Console.WriteLine("CAT {0}={1}/{2}", kv.Key, catPass[kv.Key], kv.Value);
            }
            return ResultCode(items.Count, totalPass, speedPassCount, service.ActiveBackend.StartsWith("CPU", StringComparison.OrdinalIgnoreCase));
        }
    }
}
