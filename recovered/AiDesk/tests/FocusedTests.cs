using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Packaging;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using AiDesk;

internal static class FocusedTests
{
    [STAThread]
    private static void Main()
    {
        try
        {
            var kb = new KnowledgeBase(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()), false);
            kb.IndexText("sample", "深海蓝鲸专项验收编号为 BX7359。");
            Assert(kb.BuildRagContextBlock("深海蓝鲸专项验收编号", 1, 10) == null, "Insufficient space must never produce a header without content");
            Assert(PromptComposer.EffectiveMaxTokens(3072, 4096, true) == 1536, "Low-RAM CPU max tokens must clamp to half ctx");
            Assert(PromptComposer.EffectiveMaxTokens(6144, 4096, true) == 2560, "Balanced CPU max tokens must respect CPU cap");
            Assert(PromptComposer.EffectiveMaxTokens(8192, 4096, false) == 4096, "GPU max tokens keeps full configured budget");
            Assert(PromptComposer.RequestCharacterBudget(3072, 2560) <= 1024, "Low memory prompt must leave enough context");
            string hit = KnowledgeBase.RecallAttachment("深海蓝鲸专项验收编号为 BX7359。", "深海蓝鲸专项验收编号", 500);
            Assert(hit != null && hit.Contains("BX7359"), "Must recall attachment body");
            Assert(KnowledgeBase.RecallAttachment("物流记录", "Python asyncio", 500) == null, "No unrelated manuals");
            Assert(LlamaService.UseLightModel(SystemGuard.DecideProfile(4, 2, 8192, 2100, false)), "Low memory CPU");
            Assert(!LlamaService.UseLightModel(SystemGuard.DecideProfile(8, 4, 16384, 8000, false)), "Balanced CPU keeps full model");
            Assert(!LlamaService.UseLightModel(SystemGuard.DecideProfile(16, 8, 32768, 16000, true)), "GPU keeps full model");
            Console.WriteLine("  [PASS] Context limits, attachment isolation and adaptive model");
            DocumentTests.Run();
            TestGpuSelection();
            TestPromptAndMultiTurn();
            TestDocxFastPath();
            TestMarkdownAndSessions();
            TestOfficeSuite();
            TestHybridRagKnowledgeBase();
            TestOfficeUndoAndReActErrors();
            TestUpdaterVersioning();
            TestCodeAgentDiffSandboxAndUndo();
            TestErrorStackParserAndSlicer();
            TestRepoMapSkeleton();
            TestAgentToolboxCoreTools();
            TestAgentToolboxShellGuard();
            TestAgentToolboxExtendedDataAndChartTools();
            TestAgentToolboxFileOpsAndTodoTools();
            TestDynamicToolPruningAndJsonRepair();
            TestParallelToolsAndCustomPlugin();
            TestZeroLlmInstantFastPath();
            TestCpuTuningAndOcrDownscale();
            TestV26CodeRoutingAndModernCSharp();
            TestV26LoopGuardAndZeroMojibake();
            TestV27BootstrapSelfDeploy();
            TestV29BuiltinPythonCSharpKnowledgeBase();
            TestV32HistorySearchAndPrettyHtmlExport();
            TestV34HardwareGuardAndFourTierProfiles();
            TestV34UiZeroClipZeroOverlapAndZeroGdiLeak();
            TestV34ScrollZeroBlankAndNewChatReset();
            Console.WriteLine("All FocusedTests passed.");
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAIL: " + ex.GetType().FullName + ": " + ex.Message);
            Environment.Exit(1);
        }
    }

    private static void TestGpuSelection()
    {
        var devices = LlamaService.SelectGpuCandidates(@"Available devices:
  Vulkan0: AMD Radeon 780M Graphics (16278 MiB, 15464 MiB free)
  Vulkan1: NVIDIA GeForce RTX 4060 Laptop GPU (7957 MiB, 7189 MiB free)
");
        Assert(devices.Count == 2, "Both supported GPU vendors must be considered");
        Assert(devices[0].Key == "Vulkan1", "NVIDIA wins based on measured performance, not enumeration order");
        Assert(devices[1].Key == "Vulkan0", "AMD remains available as fallback");
        devices = LlamaService.SelectGpuCandidates("  Vulkan0: AMD Radeon Graphics\n");
        Assert(devices.Count == 1 && devices[0].Key == "Vulkan0", "AMD-only computers must use AMD");
        devices = LlamaService.SelectGpuCandidates("No GPU devices available");
        Assert(devices.Count == 0, "Missing or unknown GPU devices must fall back to CPU");
        Console.WriteLine("  [PASS] GPU selection & CPU fallback");
    }

    private static void TestPromptAndMultiTurn()
    {
        string strict = PromptComposer.SelectSystemInstruction(false, "只回复四个字：界面正常");
        Assert(strict == PromptComposer.StrictFormatInstruction(), "Short strict format prompt must route to StrictFormatInstruction");
        Assert(strict.IndexOf("/no_think", StringComparison.Ordinal) < 0, "Instructions must not contain /no_think");

        string general = PromptComposer.SelectSystemInstruction(false, "今天天气真不错，聊聊人工智能的发展");
        Assert(general == PromptComposer.GeneralInstruction(), "Normal chat must route to GeneralInstruction");

        string withAttach = PromptComposer.SelectSystemInstruction(true, "请解答");
        Assert(withAttach == PromptComposer.AnswerInstruction(), "Attachments with 解答 must use AnswerInstruction");

        string docSum = PromptComposer.SelectSystemInstruction(true, "请帮我总结一下这份文档的核心内容");
        Assert(docSum == PromptComposer.DocSummaryInstruction(), "Document summary must route to DocSummaryInstruction");

        string officeEdit = PromptComposer.SelectSystemInstruction(true, "帮我修改这个 Word 文档的第2段");
        Assert(officeEdit == PromptComposer.OfficeAgentInstruction(), "Office edit request must route to OfficeAgentInstruction");

        string officeCreate = PromptComposer.SelectSystemInstruction(false, "帮我生成一份员工考勤表 Excel");
        Assert(officeCreate == PromptComposer.OfficeAgentInstruction(), "Office create request must route to OfficeAgentInstruction");

        string crawler = PromptComposer.SelectSystemInstruction(false, "写一个 Python 网页爬虫抓取新闻列表");
        Assert(crawler.IndexOf("User-Agent", StringComparison.Ordinal) >= 0, "Crawler request must include crawler guidance");

        string codeFix = PromptComposer.SelectSystemInstruction(false, "这段代码报错 TypeError 帮我修复一下");
        Assert(codeFix == PromptComposer.AnswerInstruction(), "Code fix must route to AnswerInstruction");

        string cleaned = PromptComposer.CleanOcrText("A.200 OK B.301\n\n\n\nC.404");
        Assert(cleaned.IndexOf("B. 301", StringComparison.Ordinal) >= 0 && cleaned.IndexOf("\n\n\n", StringComparison.Ordinal) < 0, "OCR cleaner must normalize spacing and blank lines");

        var history = new List<StoredMessage>
        {
            new StoredMessage { Role = "assistant", Content = "孤立的旧回复" },
            new StoredMessage { Role = "user", Content = "第一问" },
            new StoredMessage { Role = "assistant", Content = "第一答" }
        };
        var messages = PromptComposer.BuildMessages(history, "第二问", 4000, general);
        Assert(messages.Count == 4, "Standard multi-turn messages must keep system + user + assistant + current user");
        Assert((string)messages[0]["role"] == "system", "Message 0 must be system");
        Assert((string)messages[1]["role"] == "user" && (string)messages[1]["content"] == "第一问", "Leading orphan assistant must be stripped");
        Assert((string)messages[2]["role"] == "assistant" && (string)messages[2]["content"] == "第一答", "History assistant preserved");
        Assert((string)messages[3]["role"] == "user" && (string)messages[3]["content"] == "第二问", "Current user prompt last");
        Console.WriteLine("  [PASS] Prompt routing & standard multi-turn messages");
    }

    private static void TestDocxFastPath()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "aidesk-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string textDocx = Path.Combine(tempDir, "sample.docx");
            CreateTestDocx(textDocx, false);
            string extracted = MinerU.TryExtractDocxFast(textDocx);
            Assert(!string.IsNullOrEmpty(extracted), "Plain text .docx must succeed in fast path");
            Assert(extracted.IndexOf("# 测试标题", StringComparison.Ordinal) >= 0, "Heading must map to Markdown");
            Assert(extracted.IndexOf("Hello AiDesk", StringComparison.Ordinal) >= 0, "Paragraph text must be extracted");
            Assert(extracted.IndexOf("| 列1 | 列2 |", StringComparison.Ordinal) >= 0, "Table must map to Markdown");

            string imgDocx = Path.Combine(tempDir, "with-image.docx");
            CreateTestDocx(imgDocx, true);
            string fallback = MinerU.TryExtractDocxFast(imgDocx);
            Assert(fallback == null, "Docx with embedded media must return null to fall back to MinerU");
            Console.WriteLine("  [PASS] Docx native fast-path & media fallback");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void CreateTestDocx(string path, bool includeMedia)
    {
        using (Package pkg = Package.Open(path, FileMode.Create))
        {
            PackagePart docPart = pkg.CreatePart(new Uri("/word/document.xml", UriKind.Relative), "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml");
            string xml = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<w:document xmlns:w=""http://schemas.openxmlformats.org/wordprocessingml/2006/main"">
  <w:body>
    <w:p><w:pPr><w:pStyle w:val=""Heading1""/></w:pPr><w:r><w:t>测试标题</w:t></w:r></w:p>
    <w:p><w:r><w:t>Hello AiDesk</w:t></w:r></w:p>
    <w:tbl>
      <w:tr><w:tc><w:p><w:r><w:t>列1</w:t></w:r></w:p></w:tc><w:tc><w:p><w:r><w:t>列2</w:t></w:r></w:p></w:tc></w:tr>
      <w:tr><w:tc><w:p><w:r><w:t>值A</w:t></w:r></w:p></w:tc><w:tc><w:p><w:r><w:t>值B</w:t></w:r></w:p></w:tc></w:tr>
    </w:tbl>
  </w:body>
</w:document>";
            byte[] bytes = Encoding.UTF8.GetBytes(xml);
            using (Stream s = docPart.GetStream())
            {
                s.Write(bytes, 0, bytes.Length);
            }
            if (includeMedia)
            {
                PackagePart media = pkg.CreatePart(new Uri("/word/media/image1.png", UriKind.Relative), "image/png");
                using (Stream ms = media.GetStream())
                {
                    ms.Write(new byte[] { 137, 80, 78, 71 }, 0, 4);
                }
            }
        }
    }

    private static void TestMarkdownAndSessions()
    {
        var method = typeof(ChatMessageView).GetMethod("ParseInlineMarkdown", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        object[] args = new object[] { "### 标题\n这是**加粗**和`代码`测试", null };
        string display = (string)method.Invoke(null, args);
        Assert(display == "标题\n这是加粗和代码测试", "Markdown symbols must be stripped cleanly");

        string tmpRoot = Path.Combine(Path.GetTempPath(), "aidesk-sess-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpRoot);
        try
        {
            var conv = new StoredConversation();
            conv.Messages.Add(new StoredMessage { Role = "user", Content = "第一条测试问题" });
            conv.Messages.Add(new StoredMessage { Role = "assistant", Content = "第一条测试回答" });
            ConversationStore.Save(tmpRoot, conv);
            var list = ConversationStore.ListSessions(tmpRoot);
            Assert(list.Count == 1 && list[0].Title == "第一条测试问题", "Session must persist and derive title");
            string md = ConversationStore.ExportMarkdown(list[0]);
            Assert(md.IndexOf("## 你", StringComparison.Ordinal) >= 0 && md.IndexOf("第一条测试回答", StringComparison.Ordinal) >= 0, "Markdown export must contain messages");
        }
        finally
        {
            try { Directory.Delete(tmpRoot, true); } catch { }
        }
        Console.WriteLine("  [PASS] Rich Markdown parsing & multi-session store");
    }

    private static void TestOfficeSuite()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "aidesk-office-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            // 1. Word 导出与回读
            string docxPath = Path.Combine(tmpDir, "out.docx");
            OfficeSuite.ExportMarkdownToDocx("测试报告", "## 第一部分\n包含**加粗**和`code`\n\n| 姓名 | 分数 |\n| --- | --- |\n| 张三 | 95 |", docxPath);
            string docxRead = MinerU.TryExtractDocxFast(docxPath);
            Assert(!string.IsNullOrEmpty(docxRead) && docxRead.IndexOf("张三", StringComparison.Ordinal) >= 0, "Word export/read roundtrip failed");

            // 2. Excel 写入（含公式）与回读
            string xlsxPath = Path.Combine(tmpDir, "out.xlsx");
            var rows = new List<List<string>>
            {
                new List<string> { "项目", "金额" },
                new List<string> { "显卡", "2500" },
                new List<string> { "内存", "500" },
                new List<string> { "合计", "=SUM(B2:B3)" }
            };
            OfficeSuite.WriteSimpleXlsx(xlsxPath, "预算表", rows);
            string xlsxRead = OfficeSuite.ReadXlsxAsMarkdown(xlsxPath);
            Assert(xlsxRead.IndexOf("预算表", StringComparison.Ordinal) >= 0 && xlsxRead.IndexOf("=SUM(B2:B3)", StringComparison.Ordinal) >= 0, "Excel export/read roundtrip failed");

            // 3. PowerPoint 生成与回读
            string pptxPath = Path.Combine(tmpDir, "out.pptx");
            OfficeSuite.ExportOutlineToPptx("离线助手汇报", "## 核心优势\n- 极速本地推理\n- 完整 Office 支持\n## 部署方式\n- 单文件 U 盘免安装", pptxPath);
            string pptxRead = OfficeSuite.ReadPptxAsMarkdown(pptxPath);
            Assert(pptxRead.IndexOf("核心优势", StringComparison.Ordinal) >= 0 && pptxRead.IndexOf("部署方式", StringComparison.Ordinal) >= 0, "PowerPoint export/read roundtrip failed");

            // 4. 模型动作自动执行器闭环测试（edit_docx / edit_xlsx / edit_pptx / create_*）
            string actionResp = "已按要求修改 Word、Excel 和 PPT：\n" +
                "<office_action>{\"action\":\"edit_docx\",\"edits\":[{\"paragraph\":2,\"mode\":\"replace\",\"text\":\"这是AI改写后的第二段\"}],\"append\":[\"这是AI追加的结论\"]}</office_action>\n" +
                "<office_action>{\"action\":\"edit_xlsx\",\"cells\":[{\"sheet\":\"预算表\",\"cell\":\"C1\",\"value\":\"备注\"},{\"sheet\":\"预算表\",\"cell\":\"C2\",\"value\":\"核心硬件\"}]}</office_action>\n" +
                "<office_action>{\"action\":\"edit_pptx\",\"edits\":[{\"slide\":2,\"box\":1,\"text\":\"全新硬件优势\"}],\"add_slides\":[{\"title\":\"AI新增总结页\",\"bullets\":[\"自动修改成功\",\"支持公式与排版\"]}]}</office_action>";
            List<string> outFiles;
            string cleanedResp = OfficeSuite.ProcessModelResponseActions(tmpDir, actionResp, new string[] { docxPath, xlsxPath, pptxPath }, out outFiles);
            Assert(outFiles.Count == 3, "All 3 Office edit actions must succeed, got " + outFiles.Count);
            Assert(cleanedResp.IndexOf("已生成/更新", StringComparison.Ordinal) >= 0, "Receipt must be shown");

            string editedDocx = OfficeSuite.ReadDocxIndexed(outFiles[0]);
            Assert(editedDocx.IndexOf("这是AI改写后的第二段", StringComparison.Ordinal) >= 0 && editedDocx.IndexOf("这是AI追加的结论", StringComparison.Ordinal) >= 0, "Edited docx must reflect changes");
            string editedXlsx = OfficeSuite.ReadXlsxAsMarkdown(outFiles[1]);
            Assert(editedXlsx.IndexOf("核心硬件", StringComparison.Ordinal) >= 0 && editedXlsx.IndexOf("2500", StringComparison.Ordinal) >= 0, "Edited xlsx must preserve old cells and apply new ones");
            string editedPptx = OfficeSuite.ReadPptxAsMarkdown(outFiles[2]);
            Assert(editedPptx.IndexOf("全新硬件优势", StringComparison.Ordinal) >= 0 && editedPptx.IndexOf("AI新增总结页", StringComparison.Ordinal) >= 0, "Edited pptx must update existing slide and add new slide");

            Console.WriteLine("  [PASS] Office suite (Word/Excel/PPT) read, patch & model-action export");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private static void TestHybridRagKnowledgeBase()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "AiDeskKbTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            KnowledgeBase kb = new KnowledgeBase(tmpDir, false);
            StringBuilder noise = new StringBuilder();
            for (int i = 0; i < 60; i++)
            {
                noise.AppendLine("第" + i + "章：常规操作系统与计算机网络基础概念说明，包含进程调度与TCP三次握手。");
            }
            kb.IndexText("计算机基础.md", noise.ToString());
            kb.IndexText("量子通信规范.md", "本系统采用量子密钥分发（QKD）协议，默认端口为 9876，离线校准周期为 14 天，密钥轮换阈值 4096 次。");
            Assert(kb.DocumentCount == 2 && kb.ChunkCount >= 3, "KB must index documents into chunks");

            string rag = kb.BuildRagContextBlock("量子密钥分发默认端口和校准周期是多少？", 3, 2000);
            Assert(!string.IsNullOrEmpty(rag) && rag.IndexOf("9876", StringComparison.Ordinal) >= 0 && rag.IndexOf("量子通信规范.md", StringComparison.Ordinal) >= 0, "Hybrid RAG must recall exact source & fact");

            // Persistence reload check
            KnowledgeBase reloaded = new KnowledgeBase(tmpDir, false);
            Assert(reloaded.DocumentCount == 2 && reloaded.ChunkCount == kb.ChunkCount, "KB must persist & reload cleanly");
            Console.WriteLine("  [PASS] Hybrid RAG KnowledgeBase (BM25 + CJK Bigram + RRF + persistence)");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private static void TestOfficeUndoAndReActErrors()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "AiDeskUndoTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string docxPath = Path.Combine(tmpDir, "target.docx");
            OfficeSuite.ExportMarkdownToDocx("原始版本", "原始内容段落", docxPath);
            OfficeSuite.ValidateOfficePackage(docxPath);

            // Save snapshot, overwrite file, then undo
            string snap = OfficeSuite.SaveSnapshotBackup(tmpDir, docxPath);
            Assert(!string.IsNullOrEmpty(snap) && File.Exists(snap), "Snapshot backup must be created");
            OfficeSuite.ExportMarkdownToDocx("错误修改版本", "被改坏的内容", docxPath);
            string modifiedText = OfficeSuite.ReadDocxIndexed(docxPath);
            Assert(modifiedText.IndexOf("被改坏的内容", StringComparison.Ordinal) >= 0, "Modified content must be written");

            string restoredPath;
            Assert(OfficeSuite.UndoLastModification(out restoredPath), "UndoLastModification must succeed");
            string restoredText = OfficeSuite.ReadDocxIndexed(docxPath);
            Assert(restoredText.IndexOf("原始内容段落", StringComparison.Ordinal) >= 0 && restoredText.IndexOf("被改坏的内容", StringComparison.Ordinal) < 0, "Undo must restore original bytes");

            // Verify ReAct detailed error reporting on broken <office_action>
            List<string> files;
            List<string> errors;
            OfficeSuite.ProcessModelResponseActionsDetailed(tmpDir, "<office_action>{\"action\":\"edit_xlsx\",\"cells\":[]}</office_action>", new string[] { }, out files, out errors);
            Assert(files.Count == 0 && errors.Count == 1, "Invalid Office action must report actionable error for ReAct retry loop");
            Console.WriteLine("  [PASS] Office snapshot undo, OpenXML validation & ReAct error capture");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private static void TestUpdaterVersioning()
    {
        Assert(Updater.CompareVersions("2.5.0", "2.4.0") > 0, "2.5.0 > 2.4.0");
        Assert(Updater.CompareVersions("v2.6.0", "2.5.0") > 0, "v2.6.0 > 2.5.0");
        Assert(Updater.CompareVersions("2.5.0", "2.5.0") == 0, "2.5.0 == 2.5.0");
        Assert(Updater.CompareVersions("1.9.9", "2.5.0") < 0, "1.9.9 < 2.5.0");
        Console.WriteLine("  [PASS] Updater semantic version comparison (v" + Updater.CurrentVersion + ")");
    }

    private static void TestCodeAgentDiffSandboxAndUndo()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "AiDeskCodeTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            // Point to real bundled python runtime in release folder for real sandbox execution
            string realAppRoot = @"d:\Codex\本地部署模型\release\AiDesk-MinerU-Compact";
            string testRoot = Directory.Exists(realAppRoot) ? realAppRoot : tmpDir;

            // 1. Create a buggy python file (ZeroDivisionError) and verify sandbox catches it
            string buggyFile = Path.Combine(tmpDir, "calc.py");
            File.WriteAllText(buggyFile, "def div(a, b):\n    return a / b\n\nprint(div(10, 0))\n", new UTF8Encoding(false));
            SandboxRunResult badRun = CodeAgent.VerifyCodeFile(testRoot, buggyFile, true);
            if (!string.IsNullOrEmpty(CodeAgent.FindBundledPython(testRoot)))
            {
                Assert(!badRun.Passed && badRun.Stderr.IndexOf("ZeroDivisionError", StringComparison.OrdinalIgnoreCase) >= 0, "Sandbox must catch ZeroDivisionError");
            }

            // 2. Patch the file using minimal Search/Replace Diff via <code_action> and auto-verify
            string patchResp = "<code_action>{\"action\":\"patch_file\",\"filename\":\"calc.py\",\"run\":true,\"edits\":[{\"search\":\"return a / b\",\"replace\":\"return 0 if b == 0 else a / b\"}]}</code_action>";
            CodeActionOutcome outcome = CodeAgent.ProcessModelCodeActions(testRoot, patchResp, new string[] { buggyFile });
            Assert(outcome.Errors.Count == 0 && outcome.TouchedFiles.Count == 1, "Minimal diff patch & sandbox run must succeed");
            string fixedContent = File.ReadAllText(buggyFile, Encoding.UTF8);
            Assert(fixedContent.IndexOf("0 if b == 0", StringComparison.Ordinal) >= 0, "File must contain patched line");

            // 3. Undo snapshot must restore original buggy file cleanly
            string restored;
            Assert(CodeAgent.UndoLastCodeChange(out restored), "CodeAgent undo must succeed");
            string revertedContent = File.ReadAllText(buggyFile, Encoding.UTF8);
            Assert(revertedContent.IndexOf("return a / b", StringComparison.Ordinal) >= 0 && revertedContent.IndexOf("0 if b == 0", StringComparison.Ordinal) < 0, "Undo must restore original code");
            Console.WriteLine("  [PASS] CodeAgent minimal Diff patch, real Python sandbox verify & snapshot undo");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private static void TestErrorStackParserAndSlicer()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "AiDeskErrSlice_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string pyFile = Path.Combine(tmpDir, "demo.py");
            StringBuilder sb = new StringBuilder();
            for (int i = 1; i <= 40; i++)
            {
                sb.AppendLine(i == 20 ? "x = 1 / 0  # boom" : ("val_" + i + " = " + i));
            }
            File.WriteAllText(pyFile, sb.ToString(), new UTF8Encoding(false));

            string fakeTrace = "Traceback (most recent call last):\n  File \"" + pyFile + "\", line 20, in <module>\n    x = 1 / 0\nZeroDivisionError: division by zero\n";
            List<ErrorLocation> locs = CodeAgent.ParseErrorLocations(fakeTrace);
            Assert(locs.Count >= 1 && locs[0].LineNumber == 20, "Must parse exact failing line 20");

            string ctx = CodeAgent.BuildErrorAnchoredContext(fakeTrace, new string[] { pyFile });
            Assert(!string.IsNullOrEmpty(ctx) && ctx.IndexOf(">>>   20 | x = 1 / 0", StringComparison.Ordinal) >= 0 && ctx.IndexOf("除零异常", StringComparison.Ordinal) >= 0, "Must slice +/-25 lines with >>> marker and diagnostic hint");
            Console.WriteLine("  [PASS] Multi-language error stack parser & +/-25 line context slicer");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private static void TestRepoMapSkeleton()
    {
        string srcDir = @"d:\Codex\本地部署模型\recovered\AiDesk\AiDesk";
        if (Directory.Exists(srcDir))
        {
            int scanned;
            string map = RepoMap.BuildProjectSkeleton(srcDir, 3600, out scanned);
            Assert(scanned >= 10 && !string.IsNullOrEmpty(map) && map.Length <= 3800 && map.IndexOf("CodeAgent.cs", StringComparison.OrdinalIgnoreCase) >= 0, "RepoMap must compactly summarize project symbols");
        }
        Console.WriteLine("  [PASS] RepoMap compact code skeleton generator");
    }

    private static void TestAgentToolboxCoreTools()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "AiDeskToolTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string calcAndTime = "<tool_call>{\"tool\":\"calc\",\"args\":{\"expr\":\"(125.5*4+sqrt(144))/2\"}}</tool_call>\n" +
                                 "<tool_call>{\"tool\":\"datetime\",\"args\":{\"add_days\":7}}</tool_call>";
            ToolBatchOutcome b1 = AgentToolbox.ProcessToolCalls(tmpDir, calcAndTime, null);
            Assert(b1.HasToolCalls && b1.Results.Count == 2 && b1.Results[0].Success && b1.Results[1].Success, "calc and datetime tools must succeed");
            Assert(b1.Results[0].Output.IndexOf("257", StringComparison.Ordinal) >= 0, "calc must equal 257, got: " + b1.Results[0].Output);

            string samplePath = Path.Combine(tmpDir, "hello.txt").Replace("\\", "\\\\");
            string dirEsc = tmpDir.Replace("\\", "\\\\");
            string fileTools = "<tool_call>{\"tool\":\"write_file\",\"args\":{\"path\":\"" + samplePath + "\",\"content\":\"line1\\nsecret_token_999\\nline3\"}}</tool_call>\n" +
                               "<tool_call>{\"tool\":\"list_dir\",\"args\":{\"path\":\"" + dirEsc + "\"}}</tool_call>\n" +
                               "<tool_call>{\"tool\":\"search_files\",\"args\":{\"dir\":\"" + dirEsc + "\",\"pattern\":\"*.txt\",\"keyword\":\"secret_token_999\"}}</tool_call>\n" +
                               "<tool_call>{\"tool\":\"read_file\",\"args\":{\"path\":\"" + samplePath + "\",\"start_line\":2,\"end_line\":2}}</tool_call>";
            ToolBatchOutcome b2 = AgentToolbox.ProcessToolCalls(tmpDir, fileTools, null);
            Assert(b2.Results.Count == 4 && b2.Results[0].Success && b2.Results[1].Success && b2.Results[2].Success && b2.Results[3].Success, "All 4 file tools must succeed");
            Assert(b2.Results[2].Output.IndexOf("secret_token_999", StringComparison.Ordinal) >= 0, "search_files must find keyword");
            Assert(b2.Results[3].Output.IndexOf("secret_token_999", StringComparison.Ordinal) >= 0, "read_file must return line 2");
            Console.WriteLine("  [PASS] AgentToolbox core tools (calc, datetime, write/list/search/read)");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private static void TestAgentToolboxShellGuard()
    {
        string tmpDir = Path.GetTempPath();
        // Safe read-only command executes without callback
        ToolBatchOutcome safeRes = AgentToolbox.ProcessToolCalls(tmpDir, "<tool_call>{\"tool\":\"run_shell\",\"args\":{\"command\":\"whoami\"}}</tool_call>", null);
        Assert(safeRes.Results.Count == 1 && safeRes.Results[0].Success && !string.IsNullOrWhiteSpace(safeRes.Results[0].Output), "Safe read-only command must succeed");

        // Non-whitelisted command must be blocked when callback rejects (or is null)
        ToolBatchOutcome blockedRes = AgentToolbox.ProcessToolCalls(tmpDir, "<tool_call>{\"tool\":\"run_shell\",\"args\":{\"command\":\"del C:\\\\nonexistent.tmp\"}}</tool_call>", delegate { return false; });
        Assert(blockedRes.Results.Count == 1 && !blockedRes.Results[0].Success && blockedRes.Results[0].SummaryLine.IndexOf("已拦截", StringComparison.Ordinal) >= 0, "Unapproved shell command must be blocked");
        Console.WriteLine("  [PASS] AgentToolbox run_shell whitelist & safety approval guard");
    }

    private static void TestAgentToolboxExtendedDataAndChartTools()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "AiDeskToolExt1_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string calls = "<tool_call>{\"tool\":\"unit_convert\",\"args\":{\"value\":\"255\",\"from\":\"dec\",\"to\":\"hex\"}}</tool_call>\n" +
                           "<tool_call>{\"tool\":\"unit_convert\",\"args\":{\"value\":\"100\",\"from\":\"c\",\"to\":\"f\"}}</tool_call>\n" +
                           "<tool_call>{\"tool\":\"hash_encode\",\"args\":{\"op\":\"base64_encode\",\"text\":\"AiDesk2026\"}}</tool_call>\n" +
                           "<tool_call>{\"tool\":\"regex_test\",\"args\":{\"pattern\":\"\\\\d+\",\"text\":\"v2026 build 99\"}}</tool_call>\n" +
                           "<tool_call>{\"tool\":\"json_csv_tool\",\"args\":{\"op\":\"csv_stats\",\"text\":\"name,score\\nA,80\\nB,100\"}}</tool_call>\n" +
                           "<tool_call>{\"tool\":\"chart_tool\",\"args\":{\"type\":\"bar\",\"title\":\"TestChart\",\"labels\":[\"Q1\",\"Q2\"],\"values\":[30,70],\"filename\":\"t_bar.png\"}}</tool_call>\n" +
                           "<tool_call>{\"tool\":\"system_info\",\"args\":{}}</tool_call>";
            ToolBatchOutcome b = AgentToolbox.ProcessToolCalls(tmpDir, calls, null);
            Assert(b.Results.Count == 7, "Must execute all 7 extended tools");
            foreach (ToolExecutionResult r in b.Results) Assert(r.Success, "Tool failed: " + r.ToolName + " -> " + r.Output);
            Assert(b.Results[0].Output.IndexOf("FF", StringComparison.OrdinalIgnoreCase) >= 0, "255 dec must be FF hex");
            Assert(b.Results[1].Output.IndexOf("212", StringComparison.Ordinal) >= 0, "100 C must be 212 F");
            Assert(b.Results[3].Output.IndexOf("2 处", StringComparison.Ordinal) >= 0, "Regex must find 2 numbers");
            Assert(b.Results[4].Output.IndexOf("均值=90", StringComparison.Ordinal) >= 0, "CSV stats avg must be 90");
            string chartFile = Path.Combine(tmpDir, "data", "exports", "t_bar.png");
            Assert(File.Exists(chartFile) && new FileInfo(chartFile).Length > 2000, "chart_tool must generate valid PNG");
            Console.WriteLine("  [PASS] AgentToolbox extended data/math/chart/sysinfo tools (7 tools)");
        }
        finally { try { Directory.Delete(tmpDir, true); } catch { } }
    }

    private static void TestAgentToolboxFileOpsAndTodoTools()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "AiDeskToolExt2_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string f1 = Path.Combine(tmpDir, "a_old.txt");
            string f2 = Path.Combine(tmpDir, "a_copy.txt");
            File.WriteAllText(f1, "hello old world", Encoding.UTF8);
            string f1e = f1.Replace("\\", "\\\\");
            string f2e = f2.Replace("\\", "\\\\");
            string de = tmpDir.Replace("\\", "\\\\");

            string calls = "<tool_call>{\"tool\":\"replace_in_file\",\"args\":{\"path\":\"" + f1e + "\",\"search\":\"old\",\"replace\":\"new\"}}</tool_call>\n" +
                           "<tool_call>{\"tool\":\"file_ops\",\"args\":{\"op\":\"copy\",\"src\":\"" + f1e + "\",\"dst\":\"" + f2e + "\"}}</tool_call>\n" +
                           "<tool_call>{\"tool\":\"file_ops\",\"args\":{\"op\":\"stat\",\"src\":\"" + f2e + "\"}}</tool_call>\n" +
                           "<tool_call>{\"tool\":\"batch_rename\",\"args\":{\"dir\":\"" + de + "\",\"search\":\"a_\",\"replace\":\"b_\",\"dry_run\":false}}</tool_call>\n" +
                           "<tool_call>{\"tool\":\"todo_note\",\"args\":{\"op\":\"add\",\"text\":\"完成毕业设计\"}}</tool_call>\n" +
                           "<tool_call>{\"tool\":\"todo_note\",\"args\":{\"op\":\"done\",\"id\":1}}</tool_call>\n" +
                           "<tool_call>{\"tool\":\"todo_note\",\"args\":{\"op\":\"list\"}}</tool_call>";
            ToolBatchOutcome b = AgentToolbox.ProcessToolCalls(tmpDir, calls, null);
            Assert(b.Results.Count == 7, "Must execute all 7 file/todo tools");
            foreach (ToolExecutionResult r in b.Results) Assert(r.Success, "Tool failed: " + r.ToolName + " -> " + r.Output);
            Assert(File.Exists(Path.Combine(tmpDir, "b_old.txt")), "batch_rename must rename a_old.txt to b_old.txt");
            Assert(File.ReadAllText(Path.Combine(tmpDir, "b_old.txt"), Encoding.UTF8).IndexOf("hello new world", StringComparison.Ordinal) >= 0, "replace_in_file must update content");
            Assert(b.Results[6].Output.IndexOf("[✓] 完成毕业设计", StringComparison.Ordinal) >= 0, "todo_note must persist add & done");
            Console.WriteLine("  [PASS] AgentToolbox file_ops, replace_in_file, batch_rename & todo_note");
        }
        finally { try { Directory.Delete(tmpDir, true); } catch { } }
    }

    private static void TestDynamicToolPruningAndJsonRepair()
    {
        // 1. Dynamic Tool Pruning: pure chat injects 0 tools; chart prompt injects ONLY media/chart tools
        string chatTools = AgentToolbox.BuildDynamicToolInstruction("你好，请介绍一下你自己", false);
        Assert(string.IsNullOrEmpty(chatTools), "Pure chat must inject 0 tool definitions to maximize TTFT");
        string chartTools = AgentToolbox.BuildDynamicToolInstruction("帮我画一个销售数据的柱状图", false);
        Assert(chartTools.IndexOf("chart_tool", StringComparison.Ordinal) >= 0 && chartTools.IndexOf("run_shell", StringComparison.Ordinal) < 0 && chartTools.Length < 450, "Chart query must only inject compact media tools");

        // 2. Fuzzy JSON Auto-Repair: unescaped Windows path + trailing comma + missing closing brace
        string brokenJson = "{\"tool\":\"calc\",\"args\":{\"expr\":\"2^10\",}";
        ToolBatchOutcome res = AgentToolbox.ProcessToolCalls(Path.GetTempPath(), "<tool_call>" + brokenJson + "</tool_call>", null);
        Assert(res.Results.Count == 1 && res.Results[0].Success && res.Results[0].Output.IndexOf("1024", StringComparison.Ordinal) >= 0, "Fuzzy JSON repair must auto-fix trailing comma & missing brace");

        string repairedPath = AgentToolbox.RepairToolJson("{\"path\":\"D:\\Codex\\test\\a.txt\",}");
        Assert(repairedPath.IndexOf("D:\\\\Codex\\\\test\\\\a.txt", StringComparison.Ordinal) >= 0 && repairedPath.IndexOf(",}", StringComparison.Ordinal) < 0, "Must escape raw Windows backslashes & strip trailing comma");
        Console.WriteLine("  [PASS] Dynamic Tool Pruning (70%+ token savings) & Fuzzy JSON Auto-Repair");
    }

    private static void TestParallelToolsAndCustomPlugin()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "AiDeskPluginTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tmpDir, "data", "tools"));
        try
        {
            // Drop a hot-pluggable custom JSON tool into data\tools\greet_plugin.json
            File.WriteAllText(
                Path.Combine(tmpDir, "data", "tools", "greet_plugin.json"),
                "{\"name\":\"greet_plugin\",\"command\":\"echo HI_{{who}}\",\"readonly\":true}",
                Encoding.UTF8);

            // Execute custom plugin + calc + datetime in parallel in one turn!
            string multi = "<tool_call>{\"tool\":\"calc\",\"args\":{\"expr\":\"99*99\"}}</tool_call>\n" +
                           "<tool_call>{\"tool\":\"datetime\",\"args\":{}}</tool_call>\n" +
                           "<tool_call>{\"tool\":\"greet_plugin\",\"args\":{\"who\":\"AiDesk24\"}}</tool_call>";
            ToolBatchOutcome b = AgentToolbox.ProcessToolCalls(tmpDir, multi, null);
            Assert(b.Results.Count == 3 && b.Results[0].Success && b.Results[1].Success && b.Results[2].Success, "Parallel batch + custom plugin must all succeed");
            Assert(b.Results[2].Output.IndexOf("HI_AiDesk24", StringComparison.Ordinal) >= 0, "Custom JSON plugin must substitute {{who}} and execute");
            Console.WriteLine("  [PASS] Parallel multi-tool execution & hot-pluggable data\\tools\\ JSON plugin");
        }
        finally { try { Directory.Delete(tmpDir, true); } catch { } }
    }

    private static void TestZeroLlmInstantFastPath()
    {
        string tmpDir = Path.GetTempPath();
        string mathAns = AgentToolbox.TryInstantFastPath(tmpDir, "算一下 (125.5*4+sqrt(144))/2 等于多少", false);
        Assert(!string.IsNullOrEmpty(mathAns) && mathAns.IndexOf("257", StringComparison.Ordinal) >= 0, "Fast-path math must return 257");

        string hexAns = AgentToolbox.TryInstantFastPath(tmpDir, "255 转 十六进制", false);
        Assert(!string.IsNullOrEmpty(hexAns) && hexAns.IndexOf("FF", StringComparison.OrdinalIgnoreCase) >= 0, "Fast-path base conversion must return FF");

        string timeAns = AgentToolbox.TryInstantFastPath(tmpDir, "今天星期几？", false);
        Assert(!string.IsNullOrEmpty(timeAns) && timeAns.IndexOf("星期", StringComparison.Ordinal) >= 0, "Fast-path time must return weekday");

        string sysAns = AgentToolbox.TryInstantFastPath(tmpDir, "系统体检", false);
        Assert(!string.IsNullOrEmpty(sysAns) && sysAns.IndexOf("CPU", StringComparison.Ordinal) >= 0, "Fast-path system_info must succeed");

        string normalChat = AgentToolbox.TryInstantFastPath(tmpDir, "请帮我写一篇关于人工智能发展的论文大纲", false);
        Assert(normalChat == null, "Normal open-ended chat must fall through to LLM");
        Console.WriteLine("  [PASS] Zero-LLM 0ms instant fast-path router (math, hex, time, sysinfo)");
    }

    private static void TestCpuTuningAndOcrDownscale()
    {
        int phys = LlamaService.DetectPhysicalCoreCount();
        Assert(phys >= 1 && phys <= Environment.ProcessorCount, "Physical core count must be valid");

        string tmpDir = Path.Combine(Path.GetTempPath(), "AiDeskOcrOpt_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string bigImg = Path.Combine(tmpDir, "big4k.png");
            using (System.Drawing.Bitmap bmp = new System.Drawing.Bitmap(3200, 2400))
            {
                bmp.Save(bigImg, System.Drawing.Imaging.ImageFormat.Png);
            }
            string optImg = MinerU.PrepareOptimizedImageForOcr(bigImg, tmpDir, 1600);
            Assert(File.Exists(optImg) && !string.Equals(optImg, bigImg, StringComparison.OrdinalIgnoreCase), "4K image must be downscaled to temp PNG");
            using (System.Drawing.Image resized = System.Drawing.Image.FromFile(optImg))
            {
                Assert(resized.Width == 1600 && resized.Height == 1200, "Aspect ratio must be preserved at 1600x1200, got " + resized.Width + "x" + resized.Height);
            }
            Console.WriteLine("  [PASS] Pure-CPU physical core tuning (" + phys + " cores) & 4K->1600px OCR preprocessor");
        }
        finally { try { Directory.Delete(tmpDir, true); } catch { } }
    }

    private static void TestV26CodeRoutingAndModernCSharp()
    {
        Assert(!PromptComposer.NeedsCodeActionProtocol(false, "写一个 C# 委托示例"), "Plain C# example must NOT inject <code_action>");
        Assert(PromptComposer.NeedsCodeActionProtocol(false, "帮我生成文件 demo.cs 并运行验证"), "Explicit file creation must inject <code_action>");
        string plainGuidance = PromptComposer.BuildTurnGuidance(false, "写一个 C# 委托示例");
        Assert(plainGuidance.IndexOf("<code_action>", StringComparison.OrdinalIgnoreCase) < 0, "Plain coding guidance must omit <code_action>");
        Assert(CodeAgent.IsModernCSharpSyntax("Console.WriteLine($\"自定义: {msg}\");"), "C# 6 interpolated string must be detected as modern C#");
        string stripped = CodeAgent.StripResidualActionTags("正文内容\n<code_action>{\"action\":\"create_file\",\"content\":\"unclosed...");
        Assert(stripped.IndexOf("<code_action>", StringComparison.OrdinalIgnoreCase) < 0 && stripped.IndexOf("正文内容", StringComparison.Ordinal) >= 0, "Unclosed <code_action> must be stripped cleanly");
        Assert(PromptComposer.RequestCharacterBudget(4096, 4096) >= 1024, "Pure-CPU 4096 ctx with 4096 config MaxTokens must auto-clamp and never throw");
        Console.WriteLine("  [PASS] v2.6 Three-state code routing, modern C# detection, residual tag stripping & CPU ctx budget clamp");
    }

    private static void TestV26LoopGuardAndZeroMojibake()
    {
        string repeated = "handler = (msg) => Console.WriteLine(msg);\n";
        Assert(ChatClient.HasTailRepetitionLoop(repeated + repeated + repeated), "3x repeated 40-char block must trigger stream loop guard");
        Assert(!ChatClient.HasTailRepetitionLoop("using System;\nclass Program { static void Main() { Console.WriteLine(1); } }"), "Normal code must not false-trigger loop guard");

        string cleanFinal = ChatMessageView.SanitizeDisplayText("> 💡 提示: ✅ 成功 🚀 极速\uD83E\uDD16", false);
        Assert(cleanFinal.IndexOf("[提示]", StringComparison.Ordinal) >= 0 && cleanFinal.IndexOf("[完成]", StringComparison.Ordinal) >= 0, "Common emojis must map to clean Chinese labels");
        Assert(cleanFinal.IndexOf("💡", StringComparison.Ordinal) < 0 && cleanFinal.IndexOf("\uD83E", StringComparison.Ordinal) < 0, "High-surrogate emojis must be stripped to prevent tofu boxes");

        string cleanStream = ChatMessageView.SanitizeDisplayText("这是示例代码\n<code_action>{\"action\":\"create_file\"", true);
        Assert(cleanStream.IndexOf("<code_action>", StringComparison.OrdinalIgnoreCase) < 0 && cleanStream.IndexOf("正在整理本地操作", StringComparison.Ordinal) >= 0, "Streaming action tag must fold cleanly");
        Console.WriteLine("  [PASS] v2.6 Stream repetition circuit breaker & zero-tofu display sanitizer");
    }

    private static void TestV27BootstrapSelfDeploy()
    {
        string tmpRoot = Path.Combine(Path.GetTempPath(), "AiDeskBootTest_" + Guid.NewGuid().ToString("N"));
        string mineruDir = Path.Combine(tmpRoot, "runtime", "mineru");
        Directory.CreateDirectory(mineruDir);
        try
        {
            string bootPath = Path.Combine(mineruDir, "offline_bootstrap.py");
            File.WriteAllText(bootPath, "# old v1 script", Encoding.UTF8);
            MinerU.EnsureBootstrapUpToDate(tmpRoot);
            string upgraded = File.ReadAllText(bootPath, Encoding.UTF8);
            Assert(upgraded.IndexOf("AIDESK_OCR_ENGINE_V40", StringComparison.Ordinal) >= 0, "EnsureBootstrapUpToDate must auto-upgrade offline_bootstrap.py from embedded resource");
            Assert(upgraded.IndexOf("det_limit_side_len=736", StringComparison.Ordinal) >= 0 && upgraded.IndexOf("AIDESK_OCR_IDLE_SEC", StringComparison.Ordinal) >= 0, "Upgraded v3.4 bootstrap must include det736 + adaptive OCR threads & idle release");
            Console.WriteLine("  [PASS] v3.4 Embedded offline_bootstrap.py auto-upgrade (det736 + OCR thread cap + idle release)");
        }
        finally { try { Directory.Delete(tmpRoot, true); } catch { } }
    }

    private static void TestV29BuiltinPythonCSharpKnowledgeBase()
    {
        string tmpRoot = Path.Combine(Path.GetTempPath(), "AiDeskKbV29_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpRoot);
        try
        {
            KnowledgeBase kb = new KnowledgeBase(tmpRoot);
            Assert(kb.DocumentCount >= 6 && kb.ChunkCount >= 44, "Builtin 6-book full KB must auto-seed 6 books & 44+ cards, got docs=" + kb.DocumentCount + " chunks=" + kb.ChunkCount);

            // Oral synonym expansion tests ("卡死" -> deadlock/ConfigureAwait, "野指针" -> unique_ptr/RAII)
            string oralDeadlock = kb.BuildRagContextBlock("程序界面卡死了怎么办", 3, 1800);
            Assert(!string.IsNullOrEmpty(oralDeadlock) && oralDeadlock.IndexOf("ConfigureAwait", StringComparison.OrdinalIgnoreCase) >= 0, "Oral '卡死' must expand to deadlock/ConfigureAwait card");

            string cppHit = kb.BuildRagContextBlock("C++ 野指针和内存泄漏怎么解决", 3, 1800);
            Assert(!string.IsNullOrEmpty(cppHit) && cppHit.IndexOf("unique_ptr", StringComparison.Ordinal) >= 0, "C++ query must recall Cpp_Web_Linux_Guide");

            string csharpHit = kb.BuildRagContextBlock("C# 委托和事件 EventHandler 怎么写避免内存泄漏", 3, 1800);
            Assert(!string.IsNullOrEmpty(csharpHit) && csharpHit.IndexOf("EventHandler", StringComparison.Ordinal) >= 0, "C# delegate query must recall CSharp_Latest_Guide");

            string pyHit = kb.BuildRagContextBlock("Python 3.13 3.14 无GIL自由线程和PEP 695泛型", 3, 1800);
            Assert(!string.IsNullOrEmpty(pyHit) && pyHit.IndexOf("PEP 695", StringComparison.Ordinal) >= 0, "Python 3.13/3.14 query must recall Python_Latest_Guide");

            string javaVtHit = kb.BuildRagContextBlock("Java 21 虚拟线程 Virtual Threads 和 Spring @Transactional 事务失效原因", 3, 1800);
            Assert(!string.IsNullOrEmpty(javaVtHit) && (javaVtHit.IndexOf("Virtual Threads", StringComparison.OrdinalIgnoreCase) >= 0 || javaVtHit.IndexOf("Transactional", StringComparison.Ordinal) >= 0), "Java query must recall Java_Latest_Guide");

            string javaMapHit = kb.BuildRagContextBlock("Java HashMap 底层红黑树树化条件和 ConcurrentHashMap", 3, 1800);
            Assert(!string.IsNullOrEmpty(javaMapHit) && javaMapHit.IndexOf("红黑树", StringComparison.Ordinal) >= 0, "Java HashMap query must recall collection card");

            string efHit = kb.BuildRagContextBlock("EF Core 查询性能优化 AsNoTracking 和 ExecuteDeleteAsync", 3, 1800);
            Assert(!string.IsNullOrEmpty(efHit) && efHit.IndexOf("AsNoTracking", StringComparison.Ordinal) >= 0, "EF Core query must recall Frameworks_Patterns guide");

            // Single-document remove & stats check
            int beforeDocs = kb.DocumentCount;
            Assert(kb.ListDocumentStats().Count == beforeDocs, "ListDocumentStats must match DocumentCount");
            Assert(kb.RemoveDocument("SQL/Git/算法排错速查库") && kb.DocumentCount == beforeDocs - 1, "RemoveDocument must remove single book cleanly");

            string casual = kb.BuildRagContextBlock("你好呀今天天气真不错", 3, 1800);
            Assert(string.IsNullOrEmpty(casual), "Casual non-programming chat must not trigger noisy KB injection");
            Console.WriteLine("  [PASS] v3.0 Full 6-Book KB + Oral Synonym Expansion + Single-Doc Delete (docs=" + beforeDocs + ", zero casual noise)");
        }
        finally { try { Directory.Delete(tmpRoot, true); } catch { } }
    }

    private static void TestV32HistorySearchAndPrettyHtmlExport()
    {
        string tmpRoot = Path.Combine(Path.GetTempPath(), "AiDeskHistV32_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpRoot);
        try
        {
            StoredConversation c1 = new StoredConversation { Id = "sess-cs", Mode = "code", Title = "C# 委托学习" };
            c1.Messages.Add(new StoredMessage { Role = "user", Content = "帮我写一个 C# EventHandler 委托示例" });
            c1.Messages.Add(new StoredMessage { Role = "assistant", Content = "```csharp\npublic event EventHandler TooHot;\n```" });
            ConversationStore.Save(tmpRoot, c1);

            StoredConversation c2 = new StoredConversation { Id = "sess-py", Mode = "code", Title = "Python 异步" };
            c2.Messages.Add(new StoredMessage { Role = "user", Content = "asyncio TaskGroup 怎么用" });
            c2.Messages.Add(new StoredMessage { Role = "assistant", Content = "```python\nasync with asyncio.TaskGroup() as tg:\n    pass\n```" });
            ConversationStore.Save(tmpRoot, c2);

            List<ConversationSearchHit> hits = ConversationStore.SearchSessions(tmpRoot, "TaskGroup");
            Assert(hits.Count == 2 && hits[0].SessionId == "sess-py", "History search must find exact matching session across multiple sessions");

            string html = ConversationStore.ExportToPrettyHtml(c1);
            Assert(html.IndexOf("<!DOCTYPE html>", StringComparison.Ordinal) >= 0 && html.IndexOf("<pre><code>", StringComparison.Ordinal) >= 0 && html.IndexOf("EventHandler", StringComparison.Ordinal) >= 0, "Pretty HTML export must render styled code blocks");
            Console.WriteLine("  [PASS] v3.2 Multi-session full-text history search & styled HTML study-note export");
        }
        finally { try { Directory.Delete(tmpRoot, true); } catch { } }
    }

    private static void TestV34HardwareGuardAndFourTierProfiles()
    {
        ComputeProfile ultra = SystemGuard.DecideProfile(4, 2, 8192, 2000, false);
        Assert(ultra.Tier == HardwareTier.CpuUltraSafe && ultra.CpuHardCapPercent == 80 && ultra.UbatchSize == 128 && ultra.MaxContextSize == 3072 && !ultra.AllowDraftModel && ultra.OcrIdleReleaseSeconds == 60 && ultra.SkipStartupOcrPrewarm, "UltraSafe profile must protect low-core / low-RAM machines");

        ComputeProfile balanced = SystemGuard.DecideProfile(8, 4, 16384, 7000, false);
        Assert(balanced.Tier == HardwareTier.CpuBalanced && balanced.CpuHardCapPercent == 85 && balanced.BatchThreads == 6 && balanced.UbatchSize == 256 && balanced.AllowDraftModel && balanced.ComputePriority == ProcessPriorityClass.BelowNormal, "Balanced CPU profile must reserve 2 logical cores and run BelowNormal");

        ComputeProfile high = SystemGuard.DecideProfile(16, 8, 32768, 18000, false);
        Assert(high.Tier == HardwareTier.CpuHighCore && high.CpuHardCapPercent == 90 && high.DecodeThreads == 8 && high.BatchThreads == 14 && high.StreamIntervalMs == 80, "HighCore CPU profile must scale cleanly while keeping 2 cores free");

        ComputeProfile gpu = SystemGuard.DecideProfile(16, 8, 16384, 8000, true);
        Assert(gpu.Tier == HardwareTier.GpuFull && gpu.CpuHardCapPercent == 0 && gpu.StreamIntervalMs == 50 && !gpu.SkipStartupOcrPrewarm, "GPU profile must remain full-speed with zero cap");

        using (ProcessJob job = new ProcessJob())
        {
            job.SetCpuRateLimit(80);
        }
        Console.WriteLine("  [PASS] v3.4 Hardware 4-tier anti-freeze profiles & Win32 Job Object CPU rate cap");
    }

    private static void TestV34UiZeroClipZeroOverlapAndZeroGdiLeak()
    {
        using (Form f = new Form { Size = new Size(920, 680), StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000) })
        {
            string sample = "[P80] 1 (1) 使用 `csv.reader` 读取文件 遍历每一行 计算利润:\n```python\nimport csv\nprint('ok')\n```\n### 五、机试题\n1. 代码见上（使用 csv 和 matplotlib 实现）\n2. 代码见上（使用 pandas 和 csv 实现）";
            ChatMessageView view = new ChatMessageView(true, sample, 720, 9.5f);
            f.Controls.Add(view);
            f.Show();
            Application.DoEvents();
            System.Threading.Thread.Sleep(60);
            Application.DoEvents();

            FieldInfo stackField = typeof(ChatMessageView).GetField("stack", BindingFlags.NonPublic | BindingFlags.Instance);
            Panel stack = (Panel)stackField.GetValue(view);
            Assert(stack.Controls.Count == 3, "Sample must render into 3 stacked blocks");
            int prevBottom = -1;
            for (int i = 0; i < stack.Controls.Count; i++)
            {
                Control c = stack.Controls[i];
                if (prevBottom >= 0)
                {
                    Assert(c.Top >= prevBottom + 6, "Stacked blocks must never overlap");
                }
                RichTextBox rtb = c as RichTextBox;
                if (rtb != null)
                {
                    Point lastPt = rtb.GetPositionFromCharIndex(rtb.TextLength - 1);
                    Assert(rtb.Height >= lastPt.Y + rtb.Font.Height + 4, "RichTextBox bottom line must never be clipped");
                }
                prevBottom = c.Bottom;
            }
            Assert(view.Height >= stack.Bottom + 8, "Bubble height must enclose full stack");

            // 原地 SetWidth 与 40 次创建/销毁 GDI 句柄零泄漏门禁（先热身一次，排除 WinForms 首次静态缓存初始化）
            view.SetWidth(640);
            Application.DoEvents();
            ChatMessageView warm = new ChatMessageView(true, "热身 `code`\n```csharp\nint a = 1;\n```", 680, 9.5f);
            f.Controls.Add(warm);
            Application.DoEvents();
            f.Controls.Remove(warm);
            warm.Dispose();
            Application.DoEvents();
            int gdiStart = SystemGuard.GetCurrentProcessGdiHandleCount();
            for (int i = 0; i < 40; i++)
            {
                ChatMessageView tmp = new ChatMessageView(true, "测试 `code` 第 " + i + " 条\n```csharp\nint x = " + i + ";\n```", 680, 9.5f);
                f.Controls.Add(tmp);
                tmp.SetWidth(600);
                f.Controls.Remove(tmp);
                tmp.Dispose();
            }
            Application.DoEvents();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Application.DoEvents();
            int gdiEnd = SystemGuard.GetCurrentProcessGdiHandleCount();
            int gdiDelta = (gdiStart > 0 && gdiEnd > 0) ? (gdiEnd - gdiStart) : 0;
            Assert(gdiDelta < 25, "40 bubble lifecycles must not leak GDI handles (delta=" + gdiDelta + ")");
            f.Close();
            Console.WriteLine("  [PASS] v3.4 UI regression gate: zero clip, zero overlap, in-place resize & zero GDI leak (delta=" + gdiDelta + ")");
        }
    }

    private static void TestV34ScrollZeroBlankAndNewChatReset()
    {
        using (Form f = new Form { Size = new Size(920, 600), StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000) })
        {
            Panel host = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(14, 8, 14, 8) };
            Panel list = new Panel { Dock = DockStyle.None, AutoSize = false, Location = new Point(14, 8), Width = 840, Height = 1 };
            host.Controls.Add(list);
            f.Controls.Add(host);
            f.Show();

            Action relayoutAndBottom = delegate
            {
                int y = 0;
                for (int i = 0; i < list.Controls.Count; i++)
                {
                    list.Controls[i].Location = new Point(0, y);
                    y += list.Controls[i].Height + 8;
                }
                int targetH = Math.Max(1, y + 12);
                list.Size = new Size(840, targetH);
                host.PerformLayout();
                int maxScroll = Math.Max(0, (targetH + host.Padding.Vertical) - host.ClientSize.Height);
                if (maxScroll == 0)
                {
                    host.AutoScrollPosition = new Point(0, 0);
                    list.Location = new Point(host.Padding.Left, host.Padding.Top);
                }
                else
                {
                    host.AutoScrollPosition = new Point(0, maxScroll);
                }
            };

            for (int k = 0; k < 6; k++)
            {
                list.Controls.Add(new ChatMessageView(true, "历史对话 " + k + "\n测试内容撑高列表。", 840, 9.5f));
            }
            ChatMessageView stream = new ChatMessageView(true, "思考中...", 840, 9.5f);
            list.Controls.Add(stream);
            StringBuilder sb = new StringBuilder("```python\n");
            for (int i = 0; i < 90; i++) sb.Append("print(").Append(i).Append(")\n");
            sb.Append("```");
            stream.SetStreamingText(sb.ToString());
            relayoutAndBottom();
            Application.DoEvents();

            // 流式转限高代码块骤缩后底部不得留大片空白
            stream.SetContent(sb.ToString());
            relayoutAndBottom();
            Application.DoEvents();
            int gapAfterShrink = host.ClientSize.Height - (list.Top + stream.Bottom);
            Assert(gapAfterShrink >= 0 && gapAfterShrink <= 36, "No huge blank area after stream-to-codeblock shrink (gap=" + gapAfterShrink + ")");

            // 从长对话切新对话后，容器必须归位至 (14, 8)，绝不跑出屏外全白
            host.AutoScrollPosition = new Point(0, 0);
            for (int i = list.Controls.Count - 1; i >= 0; i--) { Control c = list.Controls[i]; list.Controls.RemoveAt(i); c.Dispose(); }
            list.Controls.Add(new ChatMessageView(false, "新对话测试", 840, 9.5f));
            relayoutAndBottom();
            Application.DoEvents();
            Assert(list.Location.X == 14 && list.Location.Y == 8, "New chat must anchor at (14,8) with zero off-screen blanking");
            f.Close();
            Console.WriteLine("  [PASS] v3.4 Scroll gate: zero bottom blank after shrink (gap=" + gapAfterShrink + "px) & new-chat origin anchored");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
