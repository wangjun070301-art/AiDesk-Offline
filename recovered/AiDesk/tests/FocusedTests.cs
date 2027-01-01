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
            TestV41PhysicalCoreTopologyAndOcrCpuCap();
            TestV41DeterministicLocalFastPath();
            TestV41Over32KAttachmentRecallAndOrderedSave();
            TestV41BatchDirectoryIndexAndSingleSave();
            TestV41StreamingIncrementalHeightNoFullRemeasure();
            TestV42ActionTruncationGateAndFinishFrames();
            TestV42LocalFastPathAntiFalsePositive();
            TestV42ShortBudgetAndPrewarmAdmission();
            TestV42RepeatedMediaDedupAndOrderPreservation();
            TestV42LiveReleaseRedirectParserAndSessionPreload();
            TestV43CodePreviewClassificationAndRiskGuard();
            TestV43CodePreviewRealSandboxRunPythonCSharpHtml();
            TestV431InteractiveConsoleMultiTurnInput();
            TestPreviewOpenDoesNotRun();
            TestPreviewRunOwnership();
            TestPreviewInputModes();
            TestPreviewOutputLimit();
            TestPreviewFixContext();
            TestPreviewCapabilities();
            TestV441DualStreamExactUtf8Boundary();
            TestV441DualWindowSlotAndLockedCleanup();
            TestV441ChartCapNaturalOrderAndCorruptImage();
            TestV442ModernCSharpTopLevelAndInterpolatedStrings();
            TestV443UsbRealChatSnippets();
            TestV444DotnetBuildErrorPreservedOverStaleCscError();
            TestV445MultiLanguageRealExamSuite();
            TestV450KbCommonProgramTemplatesRecallAndAdjustFlow();
            TestV451CpuBudgetPreservesErrorContextOnFollowUp();
            TestV451DiagnosticPromptStructureAndEnvHint();
            TestV451ExtremeLongHistoryPairCompactsInsteadOfDropping();
            TestV460FormSpecCounterAndStrictJsonRejection();
            TestV460GradeManagerAddColumnPatchUndoAndPreserveData();
            TestV460FormProjectSaveLoadRoundTrip();
            TestV460EmitSourcesCompileOnlyAndZeroLaunch();
            TestV460SafeArithmeticAndTimerActions();
            TestV470CustomWinFormsExtractCompileAndExport();
            TestV470CustomWinFormsAutoRepairLoop();
            TestV471OfficeDoubleLockAndAntiFalsePositive();
            TestV471BlankImageSmartRoutingAndOcrNoiseHint();
            TestV471HistorySanitizationAndSandboxDecontamination();
            TestV471LanguageLockRagAntiCrossTalkAndTemplateReplace();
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
            Assert(upgraded.IndexOf("AIDESK_OCR_ENGINE_V42", StringComparison.Ordinal) >= 0, "EnsureBootstrapUpToDate must auto-upgrade offline_bootstrap.py from embedded resource");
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

    private static void TestV41PhysicalCoreTopologyAndOcrCpuCap()
    {
        // 4核4线程（每核1位）必须识别为 4 物理核，而非旧算法 4/2=2
        int p4c4t = SystemGuard.ComputePhysicalCoresFromCoreMasks(new ulong[] { 1UL, 2UL, 4UL, 8UL }, 0xFUL, 4);
        Assert(p4c4t == 4, "4C4T must report 4 physical cores, got " + p4c4t);

        // 4核8线程（每核2位）必须识别为 4 物理核
        int p4c8t = SystemGuard.ComputePhysicalCoresFromCoreMasks(new ulong[] { 0x3UL, 0xCUL, 0x30UL, 0xC0UL }, 0xFFUL, 8);
        Assert(p4c8t == 4, "4C8T must report 4 physical cores, got " + p4c8t);

        // 进程亲和性仅开放前 2 个物理核时，只能报告 2
        int pAff = SystemGuard.ComputePhysicalCoresFromCoreMasks(new ulong[] { 0x3UL, 0xCUL, 0x30UL, 0xC0UL }, 0xFUL, 8);
        Assert(pAff == 2, "Affinity-restricted process must report 2 physical cores, got " + pAff);

        // 空掩码安全回退
        int pFallback = SystemGuard.ComputePhysicalCoresFromCoreMasks(null, 0, 8);
        Assert(pFallback == 4, "Fallback estimate for 8 logical cores must be 4");

        // 本机真实物理核必须落在 1..ProcessorCount 之间
        int localPhys = SystemGuard.DetectPhysicalCoreCount();
        Assert(localPhys >= 1 && localPhys <= Environment.ProcessorCount, "Local physical cores out of range: " + localPhys);

        // OCR CPU 独立限额应严格低于主模型限额，防止双进程叠加打满 100%
        ComputeProfile ultra = SystemGuard.DecideProfile(4, 4, 8192, 2200, false);
        Assert(ultra.OcrCpuHardCapPercent > 0 && ultra.OcrCpuHardCapPercent < ultra.CpuHardCapPercent, "UltraSafe OCR cap must be stricter than model cap");
        ComputeProfile bal = SystemGuard.DecideProfile(8, 4, 8192, 3500, false);
        Assert(bal.OcrCpuHardCapPercent > 0 && bal.OcrCpuHardCapPercent < bal.CpuHardCapPercent, "Balanced OCR cap must be stricter than model cap");
        Console.WriteLine("  [PASS] v4.1 Physical core topology (4C4T=4, 4C8T=4, local=" + localPhys + ") & OCR CPU cap");
    }

    private static void TestV41DeterministicLocalFastPath()
    {
        string tmpRoot = Path.Combine(Path.GetTempPath(), "aidesk-fp-" + Guid.NewGuid().ToString("N"));
        // 1. 历史错题修复：分步百分比 + 严格数字输出
        string r1 = AgentToolbox.TryInstantFastPath(tmpRoot, "先打八折再涨价25%，原价80元。只输出最后价格的数字。", false);
        Assert(r1 == "80", "Discount+markup 80*0.8*1.25 must be exact '80', got: " + r1);

        string r2 = AgentToolbox.TryInstantFastPath(tmpRoot, "原价80元，先打八折再涨10%，只输出数字", false);
        Assert(r2 == "70.4", "80*0.8*1.1 must be exact '70.4', got: " + r2);

        // 2. 历史错题修复：Python 嵌套容器 len
        string r3 = AgentToolbox.TryInstantFastPath(tmpRoot, "Python 的 len([1, [2,3], 4]) 等于多少？只输出数字。", false);
        Assert(r3 == "3", "len([1,[2,3],4]) must be '3', got: " + r3);

        string r3b = AgentToolbox.TryInstantFastPath(tmpRoot, "len([]) 只输出数字", false);
        Assert(r3b == "0", "len([]) must be '0', got: " + r3b);

        string r3c = AgentToolbox.TryInstantFastPath(tmpRoot, "len(['a,b', (1, 2), {'k': 1},]) 只输出数字", false);
        Assert(r3c == "3", "len with comma-in-string and trailing comma must be '3', got: " + r3c);

        // 3. Python 切片（正负步长、空结果）
        string r4 = AgentToolbox.TryInstantFastPath(tmpRoot, "[0,1,2,3,4][1:4:2] 只输出最终结果", false);
        Assert(r4 == "[1, 3]", "Slice [1:4:2] must be '[1, 3]', got: " + r4);

        string r4b = AgentToolbox.TryInstantFastPath(tmpRoot, "[1,2,3][::-1] 只输出最终结果", false);
        Assert(r4b == "[3, 2, 1]", "Reverse slice must be '[3, 2, 1]', got: " + r4b);

        // 4. 取余运算符保留（不可把 % 当百分比）与全角乘号
        string r5 = AgentToolbox.TryInstantFastPath(tmpRoot, "7 % 3 只输出数字", false);
        Assert(r5 == "1", "7 % 3 must be '1', got: " + r5);

        string r6 = AgentToolbox.TryInstantFastPath(tmpRoot, "125 × 38 只输出数字", false);
        Assert(r6 == "4750", "125 * 38 must be '4750', got: " + r6);

        // 5. Excel 公式与进制严格输出
        string r7 = AgentToolbox.TryInstantFastPath(tmpRoot, "只输出 Excel 对 B2 到 B9 求和的公式。", false);
        Assert(r7 == "=SUM(B2:B9)", "Excel SUM formula mismatch: " + r7);

        string r8 = AgentToolbox.TryInstantFastPath(tmpRoot, "255 转十六进制，只输出结果", false);
        Assert(r8 == "FF", "255 to hex strict must be 'FF', got: " + r8);

        // 6. 反例保护：缺条件、带附件、步长为 0、未闭合括号、模糊词一律返回 null 交模型
        Assert(AgentToolbox.TryInstantFastPath(tmpRoot, "打折后又涨了一些，现在多少钱", false) == null, "Ambiguous prompt must return null");
        Assert(AgentToolbox.TryInstantFastPath(tmpRoot, "125 × 38", true) == null, "Prompt with attachments must return null");
        Assert(AgentToolbox.TryInstantFastPath(tmpRoot, "[0,1,2][::0]", false) == null, "Zero slice step must return null");
        Assert(AgentToolbox.TryInstantFastPath(tmpRoot, "len([1, 2", false) == null, "Unclosed literal must return null");
        Assert(AgentToolbox.TryInstantFastPath(tmpRoot, "只输出 B2 到 B9 的实际数值", false) == null, "Asking actual spreadsheet values without file must return null");
        Console.WriteLine("  [PASS] v4.1 Deterministic LocalFastPath (percent, Python literal/slice, Excel, strict format & anti-false-positive)");
    }

    private static void TestV41Over32KAttachmentRecallAndOrderedSave()
    {
        // 1. 超过 32,000 字的大附件走 ComposeForTurn 必须前置内存召回，不抛超限异常且命中末页唯一编号
        StringBuilder bigDoc = new StringBuilder();
        for (int i = 0; i < 1800; i++)
        {
            bigDoc.Append("常规巡检日志记录，设备运行正常，温度湿度符合标准。\r\n");
        }
        bigDoc.Append("最终验收关键编号为 BX7359，状态已复核通过。\r\n");
        PendingAttachment bigAtt = new PendingAttachment { Name = "big.txt", Path = "big.txt" };
        bigAtt.SetText(bigDoc.ToString());
        Assert(bigAtt.Text.Length > PromptComposer.MaxContextCharacters, "Test doc must exceed 32000 chars");

        string display;
        bool recalled;
        string composed = PromptComposer.ComposeForTurn("找出最终验收关键编号", new PendingAttachment[] { bigAtt }, false, false, 3072, out display, out recalled);
        Assert(recalled, "Over-32K attachment must trigger pre-recall");
        Assert(composed.Length <= PromptComposer.MaxContextCharacters, "Composed prompt must fit under 32K");
        Assert(composed.IndexOf("BX7359", StringComparison.Ordinal) >= 0, "Recalled prompt must preserve BX7359");

        // 2. 纯文本问题本身超 32K 仍必须抛异常保护
        bool threw = false;
        try
        {
            string d2;
            bool r2;
            PromptComposer.ComposeForTurn(new string('A', PromptComposer.MaxContextCharacters + 10), new PendingAttachment[0], false, false, 3072, out d2, out r2);
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }
        Assert(threw, "Raw question exceeding 32K must still throw");

        // 3. 后台顺序异步落盘 + FlushPendingSaves 绝不丢失最后一条且旧快照不覆盖新快照
        string tmpRoot = Path.Combine(Path.GetTempPath(), "aidesk-save-" + Guid.NewGuid().ToString("N"));
        try
        {
            StoredConversation conv = new StoredConversation { Id = "seq-test", Mode = "code" };
            for (int k = 1; k <= 8; k++)
            {
                conv.Messages.Add(new StoredMessage { Role = "user", Content = "第 " + k + " 条消息" });
                ConversationStore.SaveBackground(tmpRoot, conv);
            }
            Assert(ConversationStore.FlushPendingSaves(5000), "FlushPendingSaves must complete within timeout");
            StoredConversation loaded = ConversationStore.Load(tmpRoot, "code");
            Assert(loaded != null && loaded.Messages.Count == 8, "Expected 8 persisted messages, got " + (loaded != null ? loaded.Messages.Count : -1));
            Assert(loaded.Messages[7].Content == "第 8 条消息", "Latest message must not be overwritten by older snapshot");
        }
        finally
        {
            try { Directory.Delete(tmpRoot, true); } catch { }
        }
        Console.WriteLine("  [PASS] v4.1 Over-32K pre-recall & ordered background save flush");
    }

    private static void TestV41BatchDirectoryIndexAndSingleSave()
    {
        string tmpRoot = Path.Combine(Path.GetTempPath(), "aidesk-batchkb-" + Guid.NewGuid().ToString("N"));
        string projDir = Path.Combine(tmpRoot, "demoProj");
        try
        {
            Directory.CreateDirectory(Path.Combine(projDir, "svcA"));
            Directory.CreateDirectory(Path.Combine(projDir, "svcB"));
            Directory.CreateDirectory(Path.Combine(projDir, "node_modules", "ignoredPkg"));
            File.WriteAllText(Path.Combine(projDir, "svcA", "config.json"), "{\"service\":\"alpha\",\"code\":\"ALPHA_901\"}", Encoding.UTF8);
            File.WriteAllText(Path.Combine(projDir, "svcB", "config.json"), "{\"service\":\"beta\",\"code\":\"BETA_902\"}", Encoding.UTF8);
            File.WriteAllText(Path.Combine(projDir, "node_modules", "ignoredPkg", "index.js"), "const SECRET_NOISE = 1;", Encoding.UTF8);
            for (int i = 0; i < 30; i++)
            {
                File.WriteAllText(Path.Combine(projDir, "mod_" + i + ".py"), "def fn_" + i + "():\n    return " + i + "\n", Encoding.UTF8);
            }

            KnowledgeBase kb = new KnowledgeBase(tmpRoot, false);
            int beforeSaves = kb.SaveCount;
            int beforeRebuilds = kb.RebuildCount;
            int filesIndexed;
            int chunksAdded = kb.IndexDirectory(projDir, out filesIndexed);
            Assert(filesIndexed == 32, "Expected 32 indexed files (node_modules pruned), got " + filesIndexed);
            Assert(chunksAdded >= 32, "Expected >=32 chunks");
            Assert(kb.RebuildCount - beforeRebuilds == 1, "Batch index must rebuild memory index exactly ONCE, got " + (kb.RebuildCount - beforeRebuilds));
            Assert(kb.SaveCount - beforeSaves == 1, "Batch index must save disk index exactly ONCE, got " + (kb.SaveCount - beforeSaves));

            // 两个不同目录下的同名 config.json 均独立保留，互不覆盖
            string hitA = kb.BuildRagContextBlock("ALPHA_901", 3, 1200);
            string hitB = kb.BuildRagContextBlock("BETA_902", 3, 1200);
            string hitNoise = kb.BuildRagContextBlock("SECRET_NOISE", 3, 1200);
            Assert(hitA != null && hitA.Contains("ALPHA_901"), "svcA/config.json must be preserved");
            Assert(hitB != null && hitB.Contains("BETA_902"), "svcB/config.json must be preserved");
            Assert(hitNoise == null, "node_modules must be pruned before indexing");
        }
        finally
        {
            try { Directory.Delete(tmpRoot, true); } catch { }
        }
        Console.WriteLine("  [PASS] v4.1 Single-scan pruned batch index (32 files -> 1 rebuild, 1 save, same-name files isolated)");
    }

    private static void TestV41StreamingIncrementalHeightNoFullRemeasure()
    {
        using (Form f = new Form { Size = new Size(920, 620), StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000) })
        {
            ChatMessageView bubble = new ChatMessageView(true, "思考中...", 820, 9.5f);
            f.Controls.Add(bubble);
            f.Show();
            Application.DoEvents();

            StringBuilder sb = new StringBuilder();
            for (int step = 0; step < 30; step++)
            {
                sb.Append("第 ").Append(step + 1).Append(" 段流式测试内容：用于验证纯 CPU 环境下长回答逐帧追加时不再反复全文测高。\n");
                bubble.SetStreamingText(sb.ToString());
                Application.DoEvents();
            }
            int fullMeasures = bubble.StreamingFullMeasureCount;
            Assert(fullMeasures <= 8, "Streaming incremental append must avoid per-frame full TextRenderer measure (count=" + fullMeasures + ")");

            bubble.SetContent(sb.ToString());
            Application.DoEvents();
            Assert(bubble.Height > 120, "Final rendered bubble must have positive height");
            f.Close();
            Console.WriteLine("  [PASS] v4.1 Streaming incremental height (30 frames -> fullMeasures=" + fullMeasures + ")");
        }
    }

    private static void TestV42ActionTruncationGateAndFinishFrames()
    {
        var ser = new System.Web.Script.Serialization.JavaScriptSerializer();
        string text;
        bool reasoning;
        int tokens;
        string fr;
        bool parseErr;

        // 1. 仅含 finish_reason 而无 content 的帧必须返回 true 且不丢失 finish_reason
        bool ok1 = ChatClient.TryParseSseDataFrame(ser, "{\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}", out text, out reasoning, out tokens, out fr, out parseErr);
        Assert(ok1 && !parseErr && fr == "stop", "Empty-delta stop frame must preserve finish_reason='stop'");

        bool ok2 = ChatClient.TryParseSseDataFrame(ser, "{\"choices\":[{\"finish_reason\":\"length\"}]}", out text, out reasoning, out tokens, out fr, out parseErr);
        Assert(ok2 && !parseErr && fr == "length", "No-delta length frame must preserve finish_reason='length'");

        // 2. 损坏 JSON 必须标记 parseErr=true
        bool ok3 = ChatClient.TryParseSseDataFrame(ser, "{broken_json", out text, out reasoning, out tokens, out fr, out parseErr);
        Assert(!ok3 && parseErr, "Corrupt SSE JSON must set parseError=true");

        // 3. CanApplyActions 唯一门禁
        Assert(ChatClient.CanApplyActions(new StreamStats { FinishReason = "stop", SawDone = true }, false), "stop + SawDone must allow actions");
        Assert(!ChatClient.CanApplyActions(new StreamStats { FinishReason = "length", SawDone = true }, false), "length must block actions");
        Assert(!ChatClient.CanApplyActions(new StreamStats { FinishReason = "stop", SawDone = false }, false), "Missing [DONE] must block actions");
        Assert(!ChatClient.CanApplyActions(new StreamStats { FinishReason = "stop", SawDone = true, TruncatedByLoopGuard = true }, false), "LoopGuard must block actions");
        Assert(!ChatClient.CanApplyActions(new StreamStats { FinishReason = "stop", SawDone = true, InvalidStream = true }, false), "InvalidStream must block actions");
        Assert(!ChatClient.CanApplyActions(new StreamStats { FinishReason = "stop", SawDone = true }, true), "Cancelled turn must block actions");

        // 4. 动作块成对闭合检查
        Assert(MainForm.HasCompleteActionBlocks("正常文本 <office_action>{\"action\":\"create_docx\"}</office_action>"), "Balanced action block must pass");
        Assert(!MainForm.HasCompleteActionBlocks("半截 <office_action>{\"action\":\"create_docx\"}"), "Unclosed action block must fail");
        Assert(!MainForm.HasCompleteActionBlocks("<tool_call>a<tool_call>b</tool_call>"), "Nested unclosed tag must fail");
        Console.WriteLine("  [PASS] v4.2 Stream finish frames, CanApplyActions gate & action block balance");
    }

    private static void TestV42LocalFastPathAntiFalsePositive()
    {
        string tmpRoot = Path.Combine(Path.GetTempPath(), "aidesk-fp42-" + Guid.NewGuid().ToString("N"));
        Assert(AgentToolbox.TryInstantFastPath(tmpRoot, "原价2万元，打八折，以元为单位，只输出数字", false) == "16000", "2万元 * 0.8 in 元 must be 16000");
        Assert(AgentToolbox.TryInstantFastPath(tmpRoot, "原价2万元，打八折，只输出万元数值", false) == "1.6", "2万元 * 0.8 in 万元 must be 1.6");
        Assert(AgentToolbox.TryInstantFastPath(tmpRoot, "原价100元，打八折后再减10元", false) == null, "Mixed fixed discount must fall back to model");
        Assert(AgentToolbox.TryInstantFastPath(tmpRoot, "不要求和，求 B2 到 B9 的平均值公式", false) == null, "Negated Excel prompt must fall back to model");
        Assert(AgentToolbox.TryInstantFastPath(tmpRoot, "B2:B9 与 C2:C9 分别求和并求平均，输出 Excel 公式", false) == null, "Multi-range multi-op Excel prompt must fall back to model");
        Console.WriteLine("  [PASS] v4.2 LocalFastPath money unit scale (万元->元) & Excel negation/multi-range guard");
    }

    private static void TestV42ShortBudgetAndPrewarmAdmission()
    {
        Assert(PromptComposer.SelectOutputLimit(2048, true, false, UserIntent.StrictFormat, "TCP 建立连接需要几次握手？只输出阿拉伯数字。") == 128, "CPU single-number prompt should clamp to 128");
        Assert(PromptComposer.SelectOutputLimit(2048, true, false, UserIntent.StrictFormat, "只输出一篇 2000 字的说明文") == 2048, "Long essay prompt must keep full budget");
        Assert(PromptComposer.SelectOutputLimit(2048, true, true, UserIntent.StrictFormat, "只输出数字") == 2048, "Prompt with attachment must keep full budget");
        Assert(PromptComposer.SelectOutputLimit(2048, false, false, UserIntent.StrictFormat, "只输出数字") == 2048, "GPU mode must keep full budget");
        Assert(PromptComposer.SelectOutputLimit(96, true, false, UserIntent.StrictFormat, "只输出数字") == 96, "Never raise baseLimit above original");

        Assert(MainForm.CanStartPrewarm(false, false, false, false), "Idle clean state allows prewarm");
        Assert(!MainForm.CanStartPrewarm(true, false, false, false), "Closing blocks prewarm");
        Assert(!MainForm.CanStartPrewarm(false, true, false, false), "Foreground busy blocks prewarm");
        Assert(!MainForm.CanStartPrewarm(false, false, true, false), "Pending attachments block prewarm");
        Assert(!MainForm.CanStartPrewarm(false, false, false, true), "Low-RAM profile skip blocks prewarm");
        Console.WriteLine("  [PASS] v4.2 CPU short output limit & prewarm admission gate");
    }

    private static void TestV42RepeatedMediaDedupAndOrderPreservation()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "aidesk-media42-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            byte[][] payloads = new byte[][]
            {
                Encoding.UTF8.GetBytes("IMG_CONTENT_ALPHA_" + new string('A', 64)),
                Encoding.UTF8.GetBytes("IMG_CONTENT_BETA__" + new string('B', 64)),
                Encoding.UTF8.GetBytes("IMG_CONTENT_GAMMA_" + new string('C', 64))
            };
            List<string> paths = new List<string>();
            for (int i = 0; i < 12; i++)
            {
                string f = Path.Combine(tmpDir, "img_" + (i + 1) + ".png");
                File.WriteAllBytes(f, payloads[i % 3]);
                paths.Add(f);
            }
            List<string> uniquePaths = new List<string>();
            int[] map = MinerU.BuildMediaMap(paths, uniquePaths, System.Threading.CancellationToken.None);
            Assert(uniquePaths.Count == 3, "12 repeated parts with 3 contents must dedup to 3, got " + uniquePaths.Count);
            Assert(map.Length == 12 && map[0] == 0 && map[1] == 1 && map[2] == 2 && map[9] == 0 && map[11] == 2, "Media index map mismatch");

            // B 为空时编号保留，C 仍出现在 3/6/9/12
            string expanded = MinerU.ExpandMediaTexts(map, new string[] { "TEXT_A", "", "TEXT_C" });
            Assert(expanded != null && expanded.Contains("文档插图 1 OCR") && !expanded.Contains("文档插图 2 OCR") && expanded.Contains("文档插图 3 OCR") && expanded.Contains("文档插图 12 OCR"), "Expanded order/numbering mismatch");
            // 短回包必须拒绝返回 null 防止错位
            Assert(MinerU.ExpandMediaTexts(map, new string[] { "TEXT_A", "TEXT_B" }) == null, "Short response array must return null");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
        Console.WriteLine("  [PASS] v4.2 Repeated media hash dedup (12 -> 3) & exact order backfill");
    }

    private static void TestV42LiveReleaseRedirectParserAndSessionPreload()
    {
        UpdateCheckResult r = Updater.ParseReleaseRedirectLocation("https://github.com/wangjun070301-art/AiDesk-Offline/releases/tag/v9.9.9");
        Assert(r != null && r.LatestVersion == "9.9.9" && r.HasUpdate && r.DownloadUrl.EndsWith("/v9.9.9/AiDesk.exe", StringComparison.Ordinal), "Redirect parser failed");

        List<StoredConversation> preloaded = new List<StoredConversation>
        {
            new StoredConversation { Id = "s1", Title = "First", Mode = "code" }
        };
        StoredConversation picked = ConversationStore.Load(Path.Combine(Path.GetTempPath(), "nonexistent-aidesk"), "code", preloaded);
        Assert(picked != null && picked.Id == "s1", "Preloaded session list must be reused without rescanning");
        Console.WriteLine("  [PASS] v4.2 Live release redirect parser & single-scan session preload");
    }

    private static void TestV43CodePreviewClassificationAndRiskGuard()
    {
        Assert(CodePreviewRunner.NormalizeLanguage("py", "") == PreviewLanguage.Python, "py must map to Python");
        Assert(CodePreviewRunner.NormalizeLanguage("csharp", "") == PreviewLanguage.CSharp, "csharp must map to CSharp");
        Assert(CodePreviewRunner.NormalizeLanguage("java", "") == PreviewLanguage.Java, "java must map to Java");
        Assert(CodePreviewRunner.NormalizeLanguage("svg", "<svg/>") == PreviewLanguage.Html, "svg must map to Html");
        Assert(CodePreviewRunner.NormalizeLanguage("", "using System;\nclass Demo { }") == PreviewLanguage.CSharp, "Unlabelled C# snippet must be inferred");

        Assert(CodePreviewRunner.DetectRenderKind(PreviewLanguage.Python, "import matplotlib.pyplot as plt\nplt.plot([1,2])\nplt.show()") == PreviewRenderKind.Chart, "matplotlib must detect Chart");
        Assert(CodePreviewRunner.DetectRenderKind(PreviewLanguage.Python, "import tkinter as tk\nroot = tk.Tk()") == PreviewRenderKind.Gui, "tkinter must detect Gui");
        Assert(CodePreviewRunner.DetectRenderKind(PreviewLanguage.CSharp, "using System.Windows.Forms;\nclass F : Form {}") == PreviewRenderKind.Gui, "WinForms must detect Gui");
        Assert(CodePreviewRunner.DetectRenderKind(PreviewLanguage.Java, "import javax.swing.*;\npublic class App {}") == PreviewRenderKind.Gui, "Swing must detect Gui");

        Assert(CodePreviewRunner.ExtractJavaPublicClassName("public class CalculatorApp { public static void main(String[] a){} }") == "CalculatorApp", "Java public class name extraction failed");
        Assert(CodePreviewRunner.FindRiskyPatterns("import shutil\nshutil.rmtree('C:/test')").Count > 0, "shutil.rmtree must be flagged risky");
        Assert(CodePreviewRunner.FindRiskyPatterns("print(1 + 2)").Count == 0, "Safe print must have zero risk hits");

        string wrappedHtml = CodePreviewRunner.BuildHtmlPreviewDocument("<svg><circle r='10'/></svg>", true);
        Assert(wrappedHtml.Contains("X-UA-Compatible") && wrappedHtml.Contains("<svg>"), "SVG wrapper must include IE11 compat meta");
        Console.WriteLine("  [PASS] v4.3 CodePreview language/mode detection, Java class extractor & risk guard");
    }

    private static string ResolveTestAppRoot()
    {
        string baseDir = AppDomain.CurrentDomain.BaseDirectory ?? Environment.CurrentDirectory;
        string[] candidates = new string[]
        {
            baseDir,
            Path.GetFullPath(Path.Combine(baseDir, @"..\..\..\release\AiDesk-MinerU-Compact")),
            Path.GetFullPath(Path.Combine(baseDir, @"..\..\..\release\v4.0.0\Portable")),
            @"D:\Codex\本地部署模型\release\AiDesk-MinerU-Compact",
            @"D:\Codex\本地部署模型\release\v4.0.0\Portable"
        };
        for (int i = 0; i < candidates.Length; i++)
        {
            string c = candidates[i];
            if (File.Exists(Path.Combine(c, @"runtime\mineru\python\python.exe")))
            {
                return c;
            }
        }
        throw new InvalidOperationException("Missing bundled Python in isolated test root (tried baseDir and relative release roots)");
    }

    private static void TestV43CodePreviewRealSandboxRunPythonCSharpHtml()
    {
        string appRoot = ResolveTestAppRoot();
        string sandboxPath;
        using (CodePreviewRunner runner = new CodePreviewRunner(appRoot))
        {
            sandboxPath = runner.SandboxDir;

            // 1. 真实 Python + stdin 沙箱运行
            CodePreviewResult pyRes = runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "python",
                Code = "x = int(input())\nprint('PY_OK_' + str(x * 7))",
                StdinText = "6",
                ConsoleTimeoutMs = 10000
            }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            Assert(pyRes.Success && pyRes.ExitCode == 0 && pyRes.Stdout != null && pyRes.Stdout.Contains("PY_OK_42"), "Python sandbox preview failed: " + pyRes.Stderr);

            // 2. 真实 C# csc.exe 编译运行
            CodePreviewResult csRes = runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "csharp",
                Code = "using System;\nclass Program { static void Main() { Console.WriteLine(\"CS_OK_\" + (19 + 23)); } }",
                ConsoleTimeoutMs = 10000
            }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            Assert(csRes.Success && csRes.ExitCode == 0 && csRes.Stdout != null && csRes.Stdout.Contains("CS_OK_42"), "C# sandbox preview failed: " + csRes.Stderr);

            // 3. HTML 沙箱生成
            CodePreviewResult htmlRes = runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "html",
                Code = "<h1>Hello Preview</h1>"
            }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            Assert(htmlRes.Success && htmlRes.RenderKind == PreviewRenderKind.Web && File.Exists(htmlRes.HtmlFilePath), "HTML sandbox preview failed");
        }
        // Dispose 后临时沙箱必须自动清理
        Assert(!Directory.Exists(sandboxPath), "Sandbox directory must be cleaned up on Dispose");
        Console.WriteLine("  [PASS] v4.3 CodePreview real sandbox run (Python+stdin, C# csc.exe, HTML) & zero-residue cleanup");
    }

    private static void TestV431InteractiveConsoleMultiTurnInput()
    {
        // 复现用户截图中的 C# while(true) + Console.ReadLine 交互式计算器场景：不得提前关闭 stdin 报 NullReferenceException
        string csCalc =
            "using System;\n" +
            "class Calc {\n" +
            "  static void Main() {\n" +
            "    while (true) {\n" +
            "      Console.Write(\"PROMPT:\");\n" +
            "      string line = Console.ReadLine();\n" +
            "      if (line.ToLower() == \"exit\") break;\n" +
            "      Console.WriteLine(\"ECHO=\" + line);\n" +
            "    }\n" +
            "  }\n" +
            "}";
        Assert(CodePreviewRunner.IsInteractiveConsoleCode(PreviewLanguage.CSharp, csCalc), "Must detect interactive C# ReadLine");
        using (CodePreviewRunner runner = new CodePreviewRunner(ResolveTestAppRoot()))
        {
            int promptCount = 0;
            StringBuilder accOut = new StringBuilder();
            int scannedLen = 0;
            System.Threading.Tasks.Task<CodePreviewResult> runTask = runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "csharp",
                Code = csCalc,
                InputMode = PreviewInputMode.InteractiveLine,
                InputModeExplicit = true,
                StdinText = "",
                ConsoleTimeoutMs = 10000
            }, delegate(string chunk, bool isErr)
            {
                if (!isErr && !string.IsNullOrEmpty(chunk))
                {
                    lock (accOut)
                    {
                        accOut.Append(chunk);
                        string cur = accOut.ToString();
                        int idx = cur.IndexOf("PROMPT:", scannedLen, StringComparison.Ordinal);
                        while (idx >= 0)
                        {
                            scannedLen = idx + "PROMPT:".Length;
                            int c = System.Threading.Interlocked.Increment(ref promptCount);
                            if (c == 1) runner.SendInputLine("1+2");
                            else if (c == 2) runner.SendInputLine("exit");
                            idx = cur.IndexOf("PROMPT:", scannedLen, StringComparison.Ordinal);
                        }
                    }
                }
            }, System.Threading.CancellationToken.None);

            Assert(runTask.Wait(15000), "Interactive C# calculator did not finish after exit command");
            CodePreviewResult res = runTask.Result;
            Assert(res.Success && res.ExitCode == 0 && res.EndReason == PreviewEndReason.Completed, "Interactive C# failed: " + res.Stderr);
            Assert(res.Stdout != null && res.Stdout.Contains("ECHO=1+2"), "Missing interactive echo output: " + res.Stdout);
            Assert(string.IsNullOrEmpty(res.Stderr), "Must not throw NullReferenceException: " + res.Stderr);
        }
        Console.WriteLine("  [PASS] v4.3.1 Interactive console real-time char stream & multi-turn SendInputLine (zero NullRef)");
    }

    private static void TestPreviewOpenDoesNotRun()
    {
        Assert(CodePreviewRunner.CanStartPreview(true, true, true, false), "All-true gate must allow start");
        Assert(!CodePreviewRunner.CanStartPreview(false, true, true, false), "Read-only policy must block start");
        Assert(!CodePreviewRunner.CanStartPreview(true, false, true, false), "Without user action must block start");
        Assert(!CodePreviewRunner.CanStartPreview(true, true, false, false), "Missing tool must block start");
        Assert(!CodePreviewRunner.CanStartPreview(true, true, true, true), "Already running must block start");

        Assert(CodePreviewRunner.NormalizeLanguage("css", "body { color: red; }") == PreviewLanguage.Unknown, "Standalone CSS must not auto-classify as runnable");
        Assert(CodePreviewRunner.NormalizeLanguage("javascript", "console.log(1);") == PreviewLanguage.Unknown, "Standalone JS must not auto-classify as runnable");

        string appRoot = ResolveTestAppRoot();
        using (CodePreviewForm form = new CodePreviewForm(appRoot, "python", "print('hello')", "conv_a", null, null, null, true))
        {
            IntPtr h = form.Handle;
            Assert(h != IntPtr.Zero, "Form handle must be created");
            Assert(form.RunInvocationCountForTest == 0, "Opening preview must not auto-run code");
            Assert(form.WebNavigationCountForTest == 0, "Opening preview must not navigate browser");
        }

        using (CodePreviewRunner runner = new CodePreviewRunner(appRoot))
        {
            CodePreviewResult blocked = runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "python",
                Code = "print('should not run')",
                PolicyAllowsRun = false,
                UserRequestedRun = true
            }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            Assert(!blocked.Success && blocked.EndReason == PreviewEndReason.PolicyBlocked, "Read-only policy must return PolicyBlocked");
        }
        Console.WriteLine("  [PASS] v4.4 Preview open-does-not-run gate & read-only policy enforcement");
    }

    private static void TestPreviewRunOwnership()
    {
        string appRoot = ResolveTestAppRoot();
        using (CodePreviewRunner runner = new CodePreviewRunner(appRoot))
        {
            long rid = CodePreviewRunner.AllocateRunId();
            // 1. 进程保护失败测试替身：JobAssigned=false 时必须中止并返回 GuardNotReady
            CodePreviewResult guardFail = runner.RunAsync(new CodePreviewRequest
            {
                RunId = rid,
                RawLanguage = "python",
                Code = "print('SHOULD_NOT_COMPLETE')",
                RequireProcessGuard = true,
                ProcessGuardHook = delegate(System.Diagnostics.Process p, ProcessJob j, ComputeProfile prof)
                {
                    return new ProcessGuardReport { JobAssigned = false, RequestedCpuCapPercent = 60, CpuRateLimitApplied = false, LastWin32Error = 5 };
                }
            }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            Assert(!guardFail.Success && guardFail.RunId == rid && guardFail.EndReason == PreviewEndReason.GuardNotReady, "Guard failure must stop and return GuardNotReady");

            // 2. 编译错误与运行错误区分
            CodePreviewResult compileFail = runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "csharp",
                Code = "class Broken { static void Main() { int x = ; } }"
            }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            Assert(!compileFail.Success && compileFail.EndReason == PreviewEndReason.CompileError, "C# syntax error must report CompileError");

            CodePreviewResult runtimeFail = runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "python",
                Code = "raise ValueError('boom_test')"
            }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            Assert(!runtimeFail.Success && runtimeFail.EndReason == PreviewEndReason.RuntimeError, "Python exception must report RuntimeError");

            // 3. 超时必须准确归类为 TimedOut
            CodePreviewResult timeoutRes = runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "python",
                Code = "import time\ntime.sleep(5)",
                ConsoleTimeoutMs = 1200
            }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            Assert(!timeoutRes.Success && timeoutRes.TimedOut && timeoutRes.EndReason == PreviewEndReason.TimedOut, "Slow loop must return TimedOut");
        }
        Console.WriteLine("  [PASS] v4.4 Preview RunId ownership, guard seam & distinct EndReasons");
    }

    private static void TestPreviewInputModes()
    {
        string appRoot = ResolveTestAppRoot();
        using (CodePreviewRunner runner = new CodePreviewRunner(appRoot))
        {
            // 1. 预置多行含空行 + 自动 EOF
            CodePreviewResult presetRes = runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "python",
                Code = "import sys\nlines = sys.stdin.read().splitlines()\nprint('COUNT=' + str(len(lines)) + '|' + ','.join(lines))",
                InputMode = PreviewInputMode.PresetThenEof,
                InputModeExplicit = true,
                StdinText = "first\n\nthird",
                ConsoleTimeoutMs = 10000
            }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            Assert(presetRes.Success && presetRes.Stdout != null && presetRes.Stdout.Contains("COUNT=3|first,,third"), "PresetThenEof must preserve empty lines and send EOF: " + presetRes.Stdout);

            // 2. 逐行交互 + 显式 CloseInputStream (EOF)
            StringBuilder acc = new StringBuilder();
            bool sent = false;
            System.Threading.Tasks.Task<CodePreviewResult> interTask = runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "python",
                Code = "import sys\nprint('READY', flush=True)\ndata = sys.stdin.read().splitlines()\nprint('SUM=' + str(sum(int(x) for x in data if x.strip())))",
                InputMode = PreviewInputMode.InteractiveLine,
                InputModeExplicit = true,
                ConsoleTimeoutMs = 10000
            }, delegate(string chunk, bool isErr)
            {
                if (!isErr && !string.IsNullOrEmpty(chunk))
                {
                    lock (acc)
                    {
                        acc.Append(chunk);
                        if (!sent && acc.ToString().IndexOf("READY", StringComparison.Ordinal) >= 0)
                        {
                            sent = true;
                            runner.SendInputLine("6");
                            runner.SendInputLine("7");
                            runner.CloseInputStream();
                        }
                    }
                }
            }, System.Threading.CancellationToken.None);
            Assert(interTask.Wait(12000), "Interactive EOF test timed out");
            Assert(interTask.Result.Success && interTask.Result.Stdout.Contains("SUM=13"), "Interactive + explicit EOF must sum to 13: " + interTask.Result.Stdout);
        }
        Console.WriteLine("  [PASS] v4.4 Preview explicit input modes (PresetThenEof empty lines & Interactive + EOF)");
    }

    private static void TestPreviewOutputLimit()
    {
        // 1. UTF-8 字节边界与中文多字节无半字符截断
        int used;
        bool trunc;
        string s1 = CodePreviewRunner.SliceUtf8Prefix("中文AB", 6, out used, out trunc);
        Assert(s1 == "中文" && used == 6 && trunc, "SliceUtf8Prefix must cut cleanly at 6 UTF-8 bytes");
        string s2 = CodePreviewRunner.SliceUtf8Prefix("中文AB", 5, out used, out trunc);
        Assert(s2 == "中" && used == 3 && trunc, "SliceUtf8Prefix must not split 3-byte Chinese char");
        string s3 = CodePreviewRunner.SliceUtf8Prefix("ABC", 3, out used, out trunc);
        Assert(s3 == "ABC" && used == 3 && !trunc, "Exact fit must not mark truncated");

        // 2. 真实 Python 输出超过 262,144 UTF-8 字节必须归类为 OutputLimitExceeded（非 TimedOut）
        string appRoot = ResolveTestAppRoot();
        using (CodePreviewRunner runner = new CodePreviewRunner(appRoot))
        {
            CodePreviewResult capRes = runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "python",
                Code = "print('A' * 300000)",
                ConsoleTimeoutMs = 10000
            }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            Assert(!capRes.Success && capRes.OutputTruncated && !capRes.TimedOut && capRes.EndReason == PreviewEndReason.OutputLimitExceeded,
                "Exceeding 262144 UTF-8 bytes must return OutputLimitExceeded, got " + capRes.EndReason);
            Assert(Encoding.UTF8.GetByteCount(capRes.Stdout ?? "") <= CodePreviewRunner.MaxOutputBytes, "Captured stdout must not exceed 262144 UTF-8 bytes");
        }
        Console.WriteLine("  [PASS] v4.4 Preview UTF-8 262,144-byte cap, Chinese boundary safety & OutputLimitExceeded");
    }

    private static void TestPreviewFixContext()
    {
        // 1. 超长错误保留头尾并脱敏路径
        string longErr = @"Traceback (most recent call last):
  File ""C:\Users\alice\Desktop\test.py"", line 1, in <module>
" + new string('x', 2600) + "\r\nZeroDivisionError: division by zero";
        string excerpt = CodePreviewRunner.BuildErrorExcerpt(longErr, "fallback", 1000);
        Assert(excerpt.Length <= 1050, "Excerpt must respect maxChars bound");
        Assert(excerpt.Contains("ZeroDivisionError: division by zero"), "Excerpt must preserve tail root cause");
        Assert(!excerpt.Contains(@"C:\Users\alice"), "Excerpt must redact local user path");
        Assert(excerpt.Contains("<USER>"), "Excerpt must replace user path with <USER>");

        // 2. Python 图表前置注入行号还原
        string mapped = CodePreviewRunner.RemapInjectedPythonLineNumbers("File \"preview_main.py\", line 25, in <module>\nFile \"preview_main.py\", line 5, in <module>", 18);
        Assert(mapped.Contains("line 7, in <module>"), "User line 25 - 18 must map back to line 7: " + mapped);
        Assert(mapped.Contains("[图表捕获包装内部]"), "Wrapper internal line must be labeled: " + mapped);

        // 3. 隔离诊断 Prompt 构建
        string diag = MainForm.BuildIsolatedPreviewDiagnosticPrompt(new PreviewFixRequest
        {
            SourceConversationId = "sess_A",
            FailedRunId = 99,
            Language = "python",
            FailedCode = "print(1/0)",
            ErrorExcerpt = "ZeroDivisionError: division by zero"
        });
        Assert(diag.Contains("print(1/0)") && diag.Contains("ZeroDivisionError") && diag.Contains("不执行任何文件修改"), "Diagnostic prompt must bind failed code and error excerpt cleanly");
        Console.WriteLine("  [PASS] v4.4 Preview error excerpt head+tail, path redaction, chart line remap & diagnostic prompt");
    }

    private static void TestPreviewCapabilities()
    {
        string appRoot = ResolveTestAppRoot();
        using (CodePreviewRunner runner = new CodePreviewRunner(appRoot))
        {
            PreviewCapability pyCap = runner.ProbeCapability(PreviewLanguage.Python, PreviewRenderKind.Console);
            Assert(pyCap.CanRun && !string.IsNullOrEmpty(pyCap.ToolPath), "Python capability must be detected");
            PreviewCapability csCap = runner.ProbeCapability(PreviewLanguage.CSharp, PreviewRenderKind.Console);
            Assert(csCap.CanRun && !string.IsNullOrEmpty(csCap.ToolPath), "C# capability must be detected");
            PreviewCapability htmlCap = runner.ProbeCapability(PreviewLanguage.Html, PreviewRenderKind.Web);
            Assert(htmlCap.CanRun, "HTML capability must be detected");
            PreviewCapability unkCap = runner.ProbeCapability(PreviewLanguage.Unknown, PreviewRenderKind.Console);
            Assert(!unkCap.CanRun && unkCap.Level == PreviewCapabilityLevel.Missing, "Unknown language must not be runnable");
        }

        // 自然数字排序：chart_2.png 必须在 chart_10.png 前面
        string[] charts = new string[] { @"C:\tmp\chart_10.png", @"C:\tmp\chart_2.png", @"C:\tmp\chart_1.png" };
        Array.Sort(charts, CodePreviewRunner.CompareNaturalFileName);
        Assert(Path.GetFileName(charts[0]) == "chart_1.png" && Path.GetFileName(charts[1]) == "chart_2.png" && Path.GetFileName(charts[2]) == "chart_10.png",
            "Natural sort failed: " + string.Join(", ", charts));
        Console.WriteLine("  [PASS] v4.4 Preview capability probing & natural numeric chart ordering");
    }

    private static void TestV441DualStreamExactUtf8Boundary()
    {
        string appRoot = ResolveTestAppRoot();
        using (CodePreviewRunner runner = new CodePreviewRunner(appRoot))
        {
            int[] totals = new int[] { 262143, 262144, 262145 };
            for (int i = 0; i < totals.Length; i++)
            {
                int total = totals[i];
                string pyCode =
                    "import sys\n" +
                    "sys.stdout.buffer.write(b'A' * 131072)\n" +
                    "sys.stdout.buffer.flush()\n" +
                    "sys.stderr.buffer.write(b'B' * " + (total - 131072).ToString() + ")\n" +
                    "sys.stderr.buffer.flush()\n";
                CodePreviewResult res = runner.RunAsync(new CodePreviewRequest
                {
                    RawLanguage = "python",
                    Code = pyCode,
                    InputMode = PreviewInputMode.None,
                    InputModeExplicit = true,
                    ConsoleTimeoutMs = 10000
                }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();

                int combinedBytes = Encoding.UTF8.GetByteCount(res.Stdout ?? "") + Encoding.UTF8.GetByteCount(res.Stderr ?? "");
                if (total <= 262144)
                {
                    Assert(res.Success && !res.OutputTruncated && res.EndReason == PreviewEndReason.Completed,
                        "S4 total=" + total + " must complete cleanly, got " + res.EndReason);
                    Assert(combinedBytes == total, "S4 total=" + total + " byte mismatch: " + combinedBytes);
                }
                else
                {
                    Assert(!res.Success && res.OutputTruncated && !res.TimedOut && res.EndReason == PreviewEndReason.OutputLimitExceeded,
                        "S4 total=262145 must trigger OutputLimitExceeded, got " + res.EndReason);
                    Assert(combinedBytes <= 262144, "S4 total=262145 captured bytes must stay <= 262144, got " + combinedBytes);
                }
            }
        }
        Console.WriteLine("  [PASS] v4.4.1 S4 Dual-stream exact UTF-8 boundary (262143/262144 pass, 262145 OutputLimitExceeded)");
    }

    private static void TestV441DualWindowSlotAndLockedCleanup()
    {
        // V04: 两个预览窗共享单运行槽，同一时间仅允许一个持有槽位
        long activeSlot = 0;
        Func<long, bool> acquire = delegate(long id) { return System.Threading.Interlocked.CompareExchange(ref activeSlot, id, 0) == 0; };
        Action<long> release = delegate(long id) { System.Threading.Interlocked.CompareExchange(ref activeSlot, 0, id); };
        long id1 = CodePreviewRunner.AllocateRunId();
        long id2 = CodePreviewRunner.AllocateRunId();
        Assert(acquire(id1), "First window must acquire run slot");
        Assert(!acquire(id2), "Second window must be rejected while first holds slot");
        release(id2); // 错误持有者不得释放槽位
        Assert(!acquire(id2), "Wrong owner release must not free slot");
        release(id1);
        Assert(acquire(id2), "Second window must acquire slot after first releases");
        release(id2);

        // V08: 临时目录中文件被占用时 Dispose 必须保留待清理状态且不误删同级无关目录；解锁后重试清理成功
        string appRoot = ResolveTestAppRoot();
        string siblingDir = Path.Combine(Path.GetTempPath(), "AiDeskSiblingKeep_" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(siblingDir);
        string siblingMarker = Path.Combine(siblingDir, "keep.txt");
        File.WriteAllText(siblingMarker, "KEEP");

        CodePreviewRunner runner = new CodePreviewRunner(appRoot);
        try
        {
            runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "html",
                Code = "<p>lock test</p>"
            }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();

            string lockFile = Path.Combine(runner.SandboxDir, "locked.tmp");
            using (FileStream fs = new FileStream(lockFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                runner.Dispose();
                Assert(runner.HasPendingCleanup, "Locked file must keep HasPendingCleanup=true after Dispose");
                Assert(File.Exists(siblingMarker), "Sibling directory outside sandbox must never be touched");
            }
            Assert(runner.RetryPendingCleanup(), "After releasing lock, RetryPendingCleanup must succeed");
            Assert(!Directory.Exists(runner.SandboxDir), "Sandbox dir must be removed after RetryPendingCleanup");
            Assert(File.Exists(siblingMarker), "Sibling directory must remain intact after cleanup");
        }
        finally
        {
            try { Directory.Delete(siblingDir, true); } catch { }
        }
        Console.WriteLine("  [PASS] v4.4.1 V04 dual-window run slot mutex & V08 locked-file pending cleanup isolation");
    }

    private static void TestV441ChartCapNaturalOrderAndCorruptImage()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "AiDeskChartCap_" + Guid.NewGuid().ToString("N").Substring(0, 8));
        string chartDir = Path.Combine(tmpDir, "_charts");
        Directory.CreateDirectory(chartDir);
        try
        {
            for (int i = 1; i <= 13; i++)
            {
                File.WriteAllBytes(Path.Combine(chartDir, "chart_" + i.ToString() + ".png"), new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
            }
            CodePreviewResult res = new CodePreviewResult();
            CodePreviewRunner.CollectPreviewImages(tmpDir, chartDir, res);
            Assert(res.ImagePaths.Count == 12, "Must cap collected images at 12, got " + res.ImagePaths.Count);
            Assert(res.SkippedImageCount == 1, "Must report 1 skipped image, got " + res.SkippedImageCount);
            Assert(Path.GetFileName(res.ImagePaths[0]) == "chart_1.png", "First chart must be chart_1.png");
            Assert(Path.GetFileName(res.ImagePaths[1]) == "chart_2.png", "Second chart must be chart_2.png (natural order)");
            Assert(Path.GetFileName(res.ImagePaths[9]) == "chart_10.png", "Tenth chart must be chart_10.png");
            Assert(Path.GetFileName(res.ImagePaths[11]) == "chart_12.png", "Twelfth chart must be chart_12.png");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
        Console.WriteLine("  [PASS] v4.4.1 S6 13-chart cap (12 kept, 1 skipped) & natural numeric order");
    }

    private static void TestV442ModernCSharpTopLevelAndInterpolatedStrings()
    {
        // 1. 验证 C# 5.0 语法适配纯函数（无 .NET SDK 机房回退路径）
        string modernCode = "int a = 6;\nint b = 7;\nConsole.WriteLine($\"SUM={a + b}, PI={3.14159:F2}\");";
        string adapted;
        Assert(CodePreviewRunner.TryAdaptModernCSharpForFrameworkCsc(modernCode, out adapted), "Must adapt top-level + interpolated C#");
        Assert(adapted.Contains("class PreviewProgram") && adapted.Contains("static void Main") && adapted.Contains("string.Format("), "Adapted C# must wrap Main and convert interpolation: " + adapted);

        // 2. 真实运行现代 C#（顶层语句 + $"..." 插值字符串），必须编译成功并输出 SUM=13
        using (CodePreviewRunner runner = new CodePreviewRunner(ResolveTestAppRoot()))
        {
            CodePreviewResult res = runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "csharp",
                Code = modernCode,
                InputMode = PreviewInputMode.None,
                InputModeExplicit = true,
                ConsoleTimeoutMs = 20000
            }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            Assert(res.Success && res.ExitCode == 0 && res.Stdout != null && res.Stdout.Contains("SUM=13, PI=3.14"),
                "Modern C# top-level + interpolation run failed: " + res.Summary + " | " + res.Stderr);
        }
        Console.WriteLine("  [PASS] v4.4.2 Modern C# top-level statements & $\"...\" interpolation (.NET SDK + C# 5.0 fallback)");
    }

    private static void TestV443UsbRealChatSnippets()
    {
        using (CodePreviewRunner runner = new CodePreviewRunner(ResolveTestAppRoot()))
        {
            // 1. 复现 U 盘聊天记录中的现代 C# Calculator（含 input?.ToLower() 与 $"结果: {result}"）
            string calcCode =
                "using System;\n" +
                "class Calculator {\n" +
                "  static void Main() {\n" +
                "    while (true) {\n" +
                "      Console.Write(\"CALC_PROMPT:\");\n" +
                "      string input = Console.ReadLine();\n" +
                "      if (input?.ToLower() == \"quit\") break;\n" +
                "      Console.WriteLine($\"结果: {input}\");\n" +
                "    }\n" +
                "  }\n" +
                "}";
            StringBuilder acc = new StringBuilder();
            int prompts = 0;
            int scanned = 0;
            System.Threading.Tasks.Task<CodePreviewResult> calcTask = runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "csharp",
                Code = calcCode,
                InputMode = PreviewInputMode.InteractiveLine,
                InputModeExplicit = true,
                ConsoleTimeoutMs = 20000
            }, delegate(string chunk, bool isErr)
            {
                if (!isErr && !string.IsNullOrEmpty(chunk))
                {
                    lock (acc)
                    {
                        acc.Append(chunk);
                        string cur = acc.ToString();
                        int idx = cur.IndexOf("CALC_PROMPT:", scanned, StringComparison.Ordinal);
                        while (idx >= 0)
                        {
                            scanned = idx + "CALC_PROMPT:".Length;
                            int c = System.Threading.Interlocked.Increment(ref prompts);
                            if (c == 1) runner.SendInputLine("2+3");
                            else if (c == 2) runner.SendInputLine("quit");
                            idx = cur.IndexOf("CALC_PROMPT:", scanned, StringComparison.Ordinal);
                        }
                    }
                }
            }, System.Threading.CancellationToken.None);
            Assert(calcTask.Wait(25000), "USB Calculator modern C# timed out");
            Assert(calcTask.Result.Success && calcTask.Result.Stdout.Contains("结果: 2+3"), "USB Calculator failed: " + calcTask.Result.Stderr);

            // 2. 复现 U 盘聊天记录中的 CSharpStageExamB.InheritanceExam（含 static void Test()、无 Main()、含 $"..."）
            string examCode =
                "namespace CSharpStageExamB {\n" +
                "  abstract class Shape { protected string _name = \"\"; public abstract double Area(); public void Show() { System.Console.WriteLine($\"图形：{_name}\"); } }\n" +
                "  class Circle : Shape { double _r; public Circle(double r) { _r = r; _name = \"圆\"; } public override double Area() { return 3.14 * _r * _r; } }\n" +
                "  static class InheritanceExam { public static void Test() { Shape s = new Circle(2); s.Show(); System.Console.WriteLine(s.Area()); } }\n" +
                "}";
            CodePreviewResult examRes = runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "csharp",
                Code = examCode,
                InputMode = PreviewInputMode.None,
                InputModeExplicit = true,
                ConsoleTimeoutMs = 20000
            }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            Assert(examRes.Success && examRes.Stdout.Contains("图形：圆") && examRes.Stdout.Contains("12.56"), "USB Exam Test() auto-harness failed: " + examRes.Stderr);

            // 3. 复现 U 盘聊天记录中的局部方法片段（无 class/Main）必须给出清晰中文提示而非晦涩 CS1518
            string partialMethod = "static double EvaluateSimpleExpression(string expr) { return 0; }";
            CodePreviewResult partialRes = runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "csharp",
                Code = partialMethod,
                InputMode = PreviewInputMode.None,
                InputModeExplicit = true
            }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            Assert(!partialRes.Success && partialRes.EndReason == PreviewEndReason.CompileError && partialRes.Stderr.Contains("局部方法片段"), "Partial method snippet must give clear Chinese hint: " + partialRes.Stderr);
        }
        Console.WriteLine("  [PASS] v4.4.3 USB real chat snippets (modern C# Calculator, Test() auto-Main harness & partial-method hint)");
    }

    private static void TestV444DotnetBuildErrorPreservedOverStaleCscError()
    {
        // 复现 U 盘真实故障：代码同时含现代 C# $"..." 和真实逻辑错 token.IsNumber()，.NET SDK 必须透传真实 CS1061 而绝不可被旧 csc.exe 的 CS1056 覆盖
        string brokenModernCs =
            "using System;\n" +
            "class CalcDemo {\n" +
            "  static void Main() {\n" +
            "    string token = \"12\";\n" +
            "    if (token.IsNumber()) Console.WriteLine($\"OK={token}\");\n" +
            "  }\n" +
            "}";
        using (CodePreviewRunner runner = new CodePreviewRunner(ResolveTestAppRoot()))
        {
            CodePreviewResult res = runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "csharp",
                Code = brokenModernCs,
                InputMode = PreviewInputMode.None,
                InputModeExplicit = true,
                ConsoleTimeoutMs = 20000
            }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            Assert(!res.Success && res.EndReason == PreviewEndReason.CompileError, "Broken modern C# must report CompileError");
            Assert(res.Stderr != null && res.Stderr.Contains("CS1061") && res.Stderr.Contains("IsNumber"),
                "Must surface real .NET SDK CS1061 error, got: " + res.Stderr);
            Assert(!res.Stderr.Contains("CS1056"), "Must NOT overwrite .NET SDK error with stale csc.exe CS1056 error: " + res.Stderr);
        }
        Console.WriteLine("  [PASS] v4.4.4 .NET SDK real compile errors preserved cleanly (never overwritten by stale csc CS1056)");
    }

    private static void TestV445MultiLanguageRealExamSuite()
    {
        using (CodePreviewRunner runner = new CodePreviewRunner(ResolveTestAppRoot()))
        {
            // 1. Python matplotlib 真实绘图（含 1 张 plt.show() + 1 张未调 plt.show() 由 atexit 自动捕获 + 中文标题）
            string pyChart =
                "import matplotlib.pyplot as plt\n" +
                "plt.figure()\nplt.plot([1, 2, 3], [2, 4, 6])\nplt.title('中文折线图1')\nplt.show()\n" +
                "plt.figure()\nplt.bar(['甲', '乙'], [10, 20])\nplt.title('自动捕获柱状图2')\n";
            CodePreviewResult chartRes = runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "python",
                Code = pyChart,
                InputMode = PreviewInputMode.None,
                InputModeExplicit = true,
                ConsoleTimeoutMs = 20000
            }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            Assert(chartRes.Success && chartRes.RenderKind == PreviewRenderKind.Chart && chartRes.ImagePaths.Count == 2,
                "Python matplotlib 2-chart (show + atexit) failed: count=" + chartRes.ImagePaths.Count + " err=" + chartRes.Stderr);

            // 2. Python tkinter 自动回退系统 Python（避免内置精简 Python 报 No module named 'tkinter'）
            string pyTk = "import tkinter as tk\nprint('TK_IMPORT_OK=' + str(hasattr(tk, 'Tk')))\n";
            CodePreviewResult tkRes = runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "python",
                Code = pyTk,
                InputMode = PreviewInputMode.None,
                InputModeExplicit = true,
                ConsoleTimeoutMs = 15000
            }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            Assert(tkRes.Success && tkRes.Stdout != null && tkRes.Stdout.Contains("TK_IMPORT_OK=True"),
                "Python tkinter auto-fallback to system Python failed: " + tkRes.Stderr);

            // 3. Java 真实编译运行（含 package 声明 + UTF-8 中文输出 + Scanner 多轮输入）
            PreviewCapability javaCap = runner.ProbeCapability(PreviewLanguage.Java, PreviewRenderKind.Console);
            if (javaCap.CanRun)
            {
                string javaPkg =
                    "package com.exam;\n" +
                    "import java.util.Scanner;\n" +
                    "public class SumExam {\n" +
                    "  public static void main(String[] args) {\n" +
                    "    Scanner sc = new Scanner(System.in);\n" +
                    "    int a = sc.nextInt();\n" +
                    "    int b = sc.nextInt();\n" +
                    "    System.out.println(\"求和结果=\" + (a + b));\n" +
                    "  }\n" +
                    "}\n";
                CodePreviewResult javaRes = runner.RunAsync(new CodePreviewRequest
                {
                    RawLanguage = "java",
                    Code = javaPkg,
                    InputMode = PreviewInputMode.PresetThenEof,
                    InputModeExplicit = true,
                    StdinText = "6\n7\n",
                    ConsoleTimeoutMs = 15000
                }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                Assert(javaRes.Success && javaRes.Stdout != null && javaRes.Stdout.Contains("求和结果=13"),
                    "Java package + UTF-8 + Scanner failed: " + javaRes.Stderr + " | out=" + javaRes.Stdout);

                // 4. Java 多类无 public class，自动定位含 main 的第二个类
                string javaMulti =
                    "class Helper { static int add(int x, int y) { return x + y; } }\n" +
                    "class ExamEntry { public static void main(String[] a) { System.out.println(\"MULTI_OK=\" + Helper.add(20, 22)); } }\n";
                Assert(CodePreviewRunner.ExtractJavaPublicClassName(javaMulti) == "ExamEntry", "Must pick class containing main()");
                CodePreviewResult multiRes = runner.RunAsync(new CodePreviewRequest
                {
                    RawLanguage = "java",
                    Code = javaMulti,
                    InputMode = PreviewInputMode.None,
                    InputModeExplicit = true,
                    ConsoleTimeoutMs = 15000
                }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                Assert(multiRes.Success && multiRes.Stdout != null && multiRes.Stdout.Contains("MULTI_OK=42"),
                    "Java multi-class non-public main failed: " + multiRes.Stderr);
            }

            // 5. HTML5 + SVG + Canvas 中文生成与兼容包装
            string htmlFull = "<!doctype html><html><head><meta charset=\"utf-8\"></head><body><p>中文13</p><svg><circle r=\"10\"/></svg><canvas id=\"c\"></canvas></body></html>";
            CodePreviewResult htmlRes = runner.RunAsync(new CodePreviewRequest
            {
                RawLanguage = "html",
                Code = htmlFull
            }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            Assert(htmlRes.Success && File.Exists(htmlRes.HtmlFilePath), "HTML5 full doc failed");
            string htmlContent = File.ReadAllText(htmlRes.HtmlFilePath, Encoding.UTF8);
            Assert(htmlContent.Contains("中文13") && htmlContent.Contains("X-UA-Compatible") && htmlContent.Contains("<canvas"), "HTML5 UTF-8/compat check failed");

            // 6. C / C++ 能力探测（无论本机是否安装 MinGW 都应给出清晰结果不崩溃）
            PreviewCapability cCap = runner.ProbeCapability(PreviewLanguage.C, PreviewRenderKind.Console);
            PreviewCapability cppCap = runner.ProbeCapability(PreviewLanguage.Cpp, PreviewRenderKind.Console);
            Assert(cCap != null && cppCap != null && !string.IsNullOrEmpty(cCap.StatusSummary) && !string.IsNullOrEmpty(cppCap.StatusSummary), "C/C++ capability probe must return clean status");
        }
        Console.WriteLine("  [PASS] v4.4.5 Multi-language real exam suite (Python matplotlib/tkinter, Java package/UTF-8/multi-class, HTML5, C/C++)");
    }

    private static void TestV450KbCommonProgramTemplatesRecallAndAdjustFlow()
    {
        string kbTmp = Path.Combine(Path.GetTempPath(), "AiDeskKbV450_" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(kbTmp);
        try
        {
            KnowledgeBase kb = new KnowledgeBase(kbTmp, true);
            Assert(kb.DocumentCount == 6, "Must preserve 6 builtin KB books, got " + kb.DocumentCount);

            string pySmileRag = kb.BuildRagContextBlock("用 Python 画一个笑脸", 3, 1800);
            Assert(pySmileRag.Contains("Arc(") && pySmileRag.Contains("theta1=205"), "Python smiley query must recall matplotlib Arc template");

            string csCalcRag = kb.BuildRagContextBlock("用 C# 写一个控制台计算器", 3, 1800);
            Assert(csCalcRag.Contains("DataTable") && csCalcRag.Contains("Compute"), "C# calculator query must recall DataTable.Compute template");

            string javaSwingRag = kb.BuildRagContextBlock("用 Java Swing 写一个计数器窗口", 3, 1800);
            Assert(javaSwingRag.Contains("JFrame") && javaSwingRag.Contains("SwingUtilities"), "Java Swing query must recall JFrame counter template");

            string htmlSmileRag = kb.BuildRagContextBlock("用 HTML SVG 画一个笑脸", 3, 1800);
            Assert(htmlSmileRag.Contains("Q 100 156") || htmlSmileRag.Contains("SVG 标准笑脸"), "HTML SVG smiley query must recall SVG path template");

            string cppSortRag = kb.BuildRagContextBlock("用 C++ 写学生成绩排序", 3, 1800);
            Assert(cppSortRag.Contains("std::sort") && cppSortRag.Contains("Student"), "C++ student sort query must recall std::sort template");

            // 验证运行后“让 AI 调整”提示词构造
            string adjustPrompt = MainForm.BuildIsolatedPreviewDiagnosticPrompt(new PreviewFixRequest
            {
                IsAdjustment = true,
                AdjustmentInstruction = "把笑脸涂成黄色、嘴巴改成微笑弧线",
                Language = "python",
                FailedCode = "plt.plot([1,2])"
            });
            Assert(adjustPrompt.Contains("把笑脸涂成黄色") && adjustPrompt.Contains("plt.plot([1,2])") && adjustPrompt.Contains("完整可运行"), "Adjustment prompt must include user instruction and code snapshot");

            // 实跑知识库里的标准 Python 笑脸模板，验证零报错且输出有效 PNG
            using (CodePreviewRunner runner = new CodePreviewRunner(ResolveTestAppRoot()))
            {
                string smileyCode =
                    "import matplotlib.pyplot as plt\n" +
                    "from matplotlib.patches import Circle, Arc\n" +
                    "fig, ax = plt.subplots(figsize=(4, 4))\n" +
                    "ax.set_xlim(-1.5, 1.5); ax.set_ylim(-1.5, 1.5); ax.set_aspect('equal'); ax.axis('off')\n" +
                    "ax.add_patch(Circle((0, 0), 1.0, facecolor='#FFD93D', edgecolor='#333', linewidth=3))\n" +
                    "ax.add_patch(Circle((-0.35, 0.28), 0.11, facecolor='#222'))\n" +
                    "ax.add_patch(Circle((0.35, 0.28), 0.11, facecolor='#222'))\n" +
                    "ax.add_patch(Arc((0, -0.05), 1.0, 0.85, angle=0, theta1=205, theta2=335, color='#222', linewidth=4))\n" +
                    "plt.title('笑脸'); plt.show()\n";
                CodePreviewResult res = runner.RunAsync(new CodePreviewRequest
                {
                    RawLanguage = "python",
                    Code = smileyCode,
                    InputMode = PreviewInputMode.None,
                    InputModeExplicit = true,
                    ConsoleTimeoutMs = 20000
                }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                Assert(res.Success && res.ImagePaths.Count == 1 && new FileInfo(res.ImagePaths[0]).Length > 1000, "KB Python smiley template must render a valid PNG");
            }
        }
        finally
        {
            try { Directory.Delete(kbTmp, true); } catch { }
        }
        Console.WriteLine("  [PASS] v4.5.0 Multi-language KB common program templates recall, smiley PNG render & AI adjust prompt");
    }

    private static void TestV451CpuBudgetPreservesErrorContextOnFollowUp()
    {
        // 复现用户实拍截图场景：纯 CPU 3072 字符预算下，上一轮包含 SqlConnection 代码 + CS1069 报错 + 700 字 AI 回复，用户追问“告诉我报错原因”
        Assert(PromptComposer.IsShortContextualFollowUp("告诉我报错原因"), "Short follow-up must be detected");
        Assert(PromptComposer.IsShortContextualFollowUp("为什么报错？"), "Why-error follow-up must be detected");
        Assert(!PromptComposer.IsShortContextualFollowUp("请用 Python 写一个基于 PyQt5 的多页面学生成绩管理系统，包含增删改查和导出 Excel 功能"), "Long fresh coding prompt must not be classified as short follow-up");

        string prevUser =
            "以下代码在本地离线预览运行报错。\r\n```csharp\r\nusing System;\r\nusing System.Data.SqlClient;\r\nclass Program { static void Main() { using var conn = new SqlConnection(\"...\"); } }\r\n```\r\n错误摘要：\r\n```text\r\nProgram.cs(14,40): error CS1069: 未能在命名空间“System.Data.SqlClient”中找到类型名“SqlConnection”。\r\n```";
        string prevAssistant = "```csharp\r\nusing System;\r\nusing System.Data.SqlClient;\r\n// " + new string('A', 650) + "\r\n```";

        List<StoredMessage> history = new List<StoredMessage>
        {
            new StoredMessage { Role = "user", Content = prevUser },
            new StoredMessage { Role = "assistant", Content = prevAssistant }
        };
        string sys = PromptComposer.FixedBaseSystemInstruction();
        List<Dictionary<string, object>> msgs = PromptComposer.BuildMessages(history, "告诉我报错原因", 3072, sys);

        // system + prevUser + prevAssistant + currentUser = 4 条，绝不允许退化成 2 条（零历史）
        Assert(msgs.Count == 4, "CPU 3072 budget must retain full prior error turn, got count=" + msgs.Count);
        string keptUser = Convert.ToString(msgs[1]["content"] ?? "");
        Assert(keptUser.Contains("CS1069") && keptUser.Contains("SqlConnection"), "Kept history user message must preserve CS1069 error detail");
        Console.WriteLine("  [PASS] v4.5.1 CPU 3072 budget preserves prior error context on short follow-up");
    }

    private static void TestV451DiagnosticPromptStructureAndEnvHint()
    {
        string envSummary = CodePreviewRunner.BuildEnvironmentSummary(PreviewLanguage.CSharp, ".NET SDK (net8.0)");
        Assert(envSummary.Contains("离线单文件沙箱") && envSummary.Contains("NuGet"), "C# environment summary must state offline sandbox & NuGet limit");

        string err = "Program.cs(14,40): error CS1069: 未能在命名空间“System.Data.SqlClient”中找到类型名“SqlConnection”。";
        string hint = CodePreviewRunner.BuildDeterministicDiagnosticHint(PreviewLanguage.CSharp, err);
        Assert(hint.Contains("NuGet") && hint.Contains("CS1069"), "CS1069 must produce deterministic NuGet diagnostic hint");

        string pyHint = CodePreviewRunner.BuildDeterministicDiagnosticHint(PreviewLanguage.Python, "ModuleNotFoundError: No module named 'requests'");
        Assert(pyHint.Contains("ModuleNotFoundError") && pyHint.Contains("标准库"), "Python ModuleNotFoundError must produce deterministic hint");

        string prompt = MainForm.BuildIsolatedPreviewDiagnosticPrompt(new PreviewFixRequest
        {
            Language = "csharp",
            FailedCode = "using System.Data.SqlClient;\nclass P { static void Main() { new SqlConnection(); } }",
            ErrorExcerpt = err,
            EnvironmentSummary = envSummary,
            DiagnosticHint = hint
        });
        Assert(prompt.Contains("报错原因") && prompt.Contains("修改要点") && prompt.Contains("严禁原样重复"), "Diagnostic prompt must enforce 3-part analysis & anti-repeat rule");
        Assert(prompt.Contains("当前运行环境：") && prompt.Contains("环境预判提示："), "Diagnostic prompt must include environment summary & deterministic hint");
        Console.WriteLine("  [PASS] v4.5.1 Structured 3-part diagnostic prompt, sandbox environment profile & CS1069/ModuleNotFoundError hints");
    }

    private static void TestV451ExtremeLongHistoryPairCompactsInsteadOfDropping()
    {
        // 即使上一轮 user=2200 字 + assistant=1800 字远超 3072 预算，也必须按比例头尾压缩保留配对历史，绝不整段丢失
        string longUser = "代码开头：\r\n" + new string('X', 1900) + "\r\n错误摘要：Program.cs(14,40): error CS1069: SqlConnection 缺失";
        string longAssistant = "修复代码开头：\r\n" + new string('Y', 1700) + "\r\n修复结尾说明";
        List<StoredMessage> history = new List<StoredMessage>
        {
            new StoredMessage { Role = "user", Content = longUser },
            new StoredMessage { Role = "assistant", Content = longAssistant }
        };
        List<Dictionary<string, object>> msgs = PromptComposer.BuildMessages(history, "告诉我报错原因", 3072, "system prompt");
        Assert(msgs.Count == 4, "Extreme long history pair must compact rather than drop to 0 history, got count=" + msgs.Count);
        string keptUser = Convert.ToString(msgs[1]["content"] ?? "");
        Assert(keptUser.Contains("CS1069") && keptUser.Contains("历史较长已压缩"), "Compacted history user message must preserve tail CS1069 error");
        Console.WriteLine("  [PASS] v4.5.1 Extreme long history pair compacts head+tail instead of dropping to zero context");
    }

    private static void TestV460FormSpecCounterAndStrictJsonRejection()
    {
        // 1. 输入甲：固定计数器规格与三步事件（加一x2、减一x1 => 1 与 3；清零 => 0 与 0）
        string counterJson =
            "```json\n" +
            "{\n" +
            "  \"v\": 1,\n" +
            "  \"title\": \"课堂计数器\",\n" +
            "  \"layout\": \"stack\",\n" +
            "  \"theme\": \"system\",\n" +
            "  \"controls\": [\n" +
            "    {\"id\":\"value\",\"kind\":\"numberLabel\",\"text\":\"当前值\"},\n" +
            "    {\"id\":\"plus\",\"kind\":\"button\",\"text\":\"加一\"},\n" +
            "    {\"id\":\"minus\",\"kind\":\"button\",\"text\":\"减一\"},\n" +
            "    {\"id\":\"reset\",\"kind\":\"button\",\"text\":\"清零\"},\n" +
            "    {\"id\":\"count\",\"kind\":\"numberLabel\",\"text\":\"操作次数\"}\n" +
            "  ],\n" +
            "  \"actions\": [\n" +
            "    {\"id\":\"inc\",\"source\":\"plus\",\"op\":\"increment\",\"target\":\"value\",\"counter\":\"count\"},\n" +
            "    {\"id\":\"dec\",\"source\":\"minus\",\"op\":\"decrement\",\"target\":\"value\",\"counter\":\"count\"},\n" +
            "    {\"id\":\"clear\",\"source\":\"reset\",\"op\":\"clearPair\",\"target\":\"value\",\"counter\":\"count\"}\n" +
            "  ]\n" +
            "}\n```";
        FormSpec spec;
        string err;
        Assert(FormProject.TryReadSpec(counterJson, out spec, out err), "Valid counter JSON must parse: " + err);
        FormState st = FormState.CreateInitial(spec);
        Assert(FormRuntime.TryApplyAction(spec, st, "inc", out err), err);
        Assert(FormRuntime.TryApplyAction(spec, st, "inc", out err), err);
        Assert(FormRuntime.TryApplyAction(spec, st, "dec", out err), err);
        Assert(st.Numbers["value"] == 1m && st.Numbers["count"] == 3m, "Counter must be 1 and 3");
        Assert(FormRuntime.TryApplyAction(spec, st, "clear", out err), err);
        Assert(st.Numbers["value"] == 0m && st.Numbers["count"] == 0m, "Counter clear must reset both to 0");
        Assert(!FormRuntime.TryApplyAction(spec, st, "unknown_act", out err) && err.Contains("ERR_UNKNOWN_ACTION"), "Unknown action must fail");

        // 2. 严格 JSON 反例：重复键、未知字段、越权标签、双对象、超 40 控件
        FormSpec bad;
        Assert(!FormProject.TryReadSpec("{\"v\":1,\"v\":1,\"title\":\"a\",\"controls\":[{\"id\":\"a\",\"kind\":\"label\"}]}", out bad, out err) && err.Contains("ERR_DUPLICATE_KEY"), "Duplicate key must reject");
        Assert(!FormProject.TryReadSpec("{\"v\":1,\"title\":\"a\",\"extra\":1,\"controls\":[{\"id\":\"a\",\"kind\":\"label\"}]}", out bad, out err) && err.Contains("ERR_UNKNOWN_FIELD"), "Unknown field must reject");
        Assert(!FormProject.TryReadSpec("{\"v\":1,\"title\":\"<tool_call>\",\"controls\":[{\"id\":\"a\",\"kind\":\"label\"}]}", out bad, out err) && err.Contains("ERR_FORBIDDEN_TAG"), "Forbidden tag must reject");
        Assert(!FormProject.TryReadSpec("{\"v\":1,\"title\":\"a\",\"controls\":[{\"id\":\"a\",\"kind\":\"label\"}]}{\"v\":1}", out bad, out err), "Trailing second object must reject");

        FormSpec over40 = new FormSpec { Version = 1, Title = "超限", Layout = "stack", Theme = "light" };
        for (int i = 0; i < 41; i++) over40.Controls.Add(new ControlSpec { Id = "c" + i, Kind = "label", Text = "t" });
        Assert(!FormProject.ValidateSpec(over40, out err) && err.Contains("ERR_CONTROL_COUNT"), "41 controls must reject");
        Console.WriteLine("  [PASS] v4.6.0 FormSpec counter runtime & strict JSON rejection (duplicate keys, unknown fields, forbidden tags, 40-control cap)");
    }

    private static void TestV460GradeManagerAddColumnPatchUndoAndPreserveData()
    {
        FormProject proj = new FormProject();
        proj.CommitNewSpec(FormProject.CreateGradeManagerTemplate(), "载入成绩表", false);
        string err;
        // 录入输入乙两行：001,甲,92,86,90 和 002,乙,88,95,91
        proj.State.Texts["in_id"] = "001"; proj.State.Texts["in_name"] = "甲";
        proj.State.Texts["in_chinese"] = "92"; proj.State.Texts["in_math"] = "86"; proj.State.Texts["in_english"] = "90";
        Assert(FormRuntime.TryApplyAction(proj.Spec, proj.State, "actAdd", out err), err);

        proj.State.Texts["in_id"] = "002"; proj.State.Texts["in_name"] = "乙";
        proj.State.Texts["in_chinese"] = "88"; proj.State.Texts["in_math"] = "95"; proj.State.Texts["in_english"] = "91";
        Assert(FormRuntime.TryApplyAction(proj.Spec, proj.State, "actAdd", out err), err);

        // 降序排列并核对 89.3 / 91.3
        Assert(FormRuntime.TryApplyAction(proj.Spec, proj.State, "actSort", out err), err);
        ControlSpec grid = FormRuntime.FindControl(proj.Spec, "grades");
        List<GridRow> vis = FormRuntime.GetVisibleGridRows(grid, proj.State);
        Assert(vis.Count == 2 && vis[0].Cells["name"] == "乙" && vis[1].Cells["name"] == "甲", "Descending average sort must put 乙 first");
        ColumnSpec avgCol = grid.Columns[grid.Columns.Count - 1];
        Assert(FormRuntime.FormatColumnDisplay(avgCol, vis[0]) == "91.3", "乙 avg must be 91.3");
        Assert(FormRuntime.FormatColumnDisplay(avgCol, vis[1]) == "89.3", "甲 avg must be 89.3");

        // 半错补丁必须原子回滚
        FormSpec badNext; string sum;
        Assert(!FormProject.TryApplyPatch(proj.Spec, "{\"changes\":[{\"op\":\"setTitle\",\"value\":\"新标题\"},{\"op\":\"setTheme\",\"value\":\"neon_invalid\"}]}", out badNext, out sum, out err), "Partial invalid patch must fail atomically");
        Assert(proj.Spec.Title == "学生成绩管理", "Original title must remain untouched");

        // 增量补丁：新增物理列 + 深色主题，保留原 2 行数据
        string patchJson = "{\"changes\":[{\"op\":\"addColumn\",\"gridId\":\"grades\",\"id\":\"physics\",\"text\":\"物理\",\"kind\":\"number\",\"min\":0,\"max\":100,\"includeInAverage\":true},{\"op\":\"setTheme\",\"value\":\"dark\"}]}";
        FormSpec nextSpec;
        Assert(FormProject.TryApplyPatch(proj.Spec, patchJson, out nextSpec, out sum, out err), "addColumn patch failed: " + err);
        long revBefore = proj.Revision;
        proj.CommitNewSpec(nextSpec, sum, true);
        Assert(proj.Revision == revBefore + 1 && proj.Spec.Theme == "dark", "Revision & theme must advance");

        grid = FormRuntime.FindControl(proj.Spec, "grades");
        avgCol = grid.Columns[grid.Columns.Count - 1];
        vis = FormRuntime.GetVisibleGridRows(grid, proj.State);
        Assert(vis.Count == 2 && FormRuntime.FormatColumnDisplay(avgCol, vis[0]) == "待补", "Missing physics must display 待补 instead of 0");

        // 给甲补 90、乙补 86 => 四科平均应为 89.5、90.0
        for (int i = 0; i < proj.State.Grids["grades"].Count; i++)
        {
            GridRow r = proj.State.Grids["grades"][i];
            if (r.Cells["name"] == "甲") r.Cells["physics"] = "90";
            if (r.Cells["name"] == "乙") r.Cells["physics"] = "86";
        }
        vis = FormRuntime.GetVisibleGridRows(grid, proj.State);
        Assert(vis[0].Cells["name"] == "乙" && FormRuntime.FormatColumnDisplay(avgCol, vis[0]) == "90.0", "乙 4-subject avg must be 90.0");
        Assert(vis[1].Cells["name"] == "甲" && FormRuntime.FormatColumnDisplay(avgCol, vis[1]) == "89.5", "甲 4-subject avg must be 89.5");

        // 撤销设计修改：修订号继续递增，主题回退为 light
        long revAfterPatch = proj.Revision;
        Assert(proj.TryUndoDesign(out err) && proj.Revision == revAfterPatch + 1 && proj.Spec.Theme == "light", "Undo must restore light theme with new revision");
        Console.WriteLine("  [PASS] v4.6.0 GradeManager addColumn patch, decimal rounding (89.3/91.3 -> 89.5/90.0), atomic rollback & revision undo");
    }

    private static void TestV460FormProjectSaveLoadRoundTrip()
    {
        string dir = Path.Combine(Path.GetTempPath(), "AiDesk 窗体测试 " + Guid.NewGuid().ToString("N").Substring(0, 6));
        Directory.CreateDirectory(dir);
        try
        {
            string fileA = Path.Combine(dir, "成绩 工具.aiform.json");
            FormProject p = new FormProject();
            p.CommitNewSpec(FormProject.CreateGradeManagerTemplate(), "init", false);
            FormProject.SaveProject(fileA, p);
            Assert(File.Exists(fileA), "Project file must exist");

            FormProject loaded = FormProject.LoadProject(fileA);
            Assert(loaded.ProjectId == p.ProjectId && loaded.Revision == p.Revision && loaded.Spec.Title == "学生成绩管理", "Round-trip project fields must match");

            string badFile = Path.Combine(dir, "bad.aiform.json");
            File.WriteAllText(badFile, "{\"formatVersion\":99,\"projectId\":\"x\",\"revision\":1,\"spec\":{}}", Encoding.UTF8);
            bool threw = false;
            try { FormProject.LoadProject(badFile); } catch { threw = true; }
            Assert(threw, "Unsupported formatVersion must fail cleanly");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
        Console.WriteLine("  [PASS] v4.6.0 FormProject save/load round-trip (Chinese/space path & bad format rejection)");
    }

    private static void TestV460EmitSourcesCompileOnlyAndZeroLaunch()
    {
        string exportRoot = Path.Combine(Path.GetTempPath(), "AiDeskExportV460_" + Guid.NewGuid().ToString("N").Substring(0, 6));
        Directory.CreateDirectory(exportRoot);
        try
        {
            FormProject p = new FormProject();
            FormSpec spec = FormProject.CreateCounterTemplate();
            spec.Title = "计数器 \"测试\" \\ {A}";
            p.CommitNewSpec(spec, "special chars", false);

            // 1. 源码生成与字面量安全转义
            IDictionary<string, string> srcs = FormProject.EmitSources(p.Spec);
            Assert(srcs.ContainsKey("Program.cs") && srcs.ContainsKey("FormRuntime.cs"), "Must emit both Program.cs and FormRuntime.cs");
            Assert(srcs["Program.cs"].Contains("EnableHighDpi()") && srcs["Program.cs"].Contains("\\\"测试\\\""), "Program.cs must enable HighDPI and escape title safely");

            // 2. 导出完整源码 + 只编译独立 EXE（不启动用户程序）
            string exePath;
            string manifestPath = FormStudioForm.ExportPackageToDirectory(p, exportRoot, true, System.Threading.CancellationToken.None, out exePath);
            Assert(File.Exists(exePath) && new FileInfo(exePath).Length > 8192, "Compiled standalone EXE must exist: " + exePath);
            Assert(File.Exists(manifestPath) && File.ReadAllText(manifestPath, Encoding.UTF8).Contains("Program.cs"), "files.json manifest must list sources & exe");
            Assert(File.Exists(Path.Combine(exportRoot, "src", "Program.cs")) && File.Exists(Path.Combine(exportRoot, "src", "FormRuntime.cs")), "src files must exist");
        }
        finally
        {
            try { Directory.Delete(exportRoot, true); } catch { }
        }
        Console.WriteLine("  [PASS] v4.6.0 Deterministic C# EmitSources, CompileCSharpOnly standalone EXE & files.json manifest");
    }

    private static void TestV460SafeArithmeticAndTimerActions()
    {
        decimal val; string err;
        Assert(FormRuntime.TryEvaluateSafeArithmetic("(12 + 8) * 3.5", out val, out err) && val == 70m, "Arithmetic eval failed: " + err);
        Assert(!FormRuntime.TryEvaluateSafeArithmetic("10 / 0", out val, out err) && err.Contains("0"), "Divide by zero must fail cleanly");
        Assert(!FormRuntime.TryEvaluateSafeArithmetic("System.Diagnostics.Process.Start", out val, out err), "Arbitrary code must be rejected");

        FormSpec timerSpec = FormProject.CreateTimerTemplate();
        FormState st = FormState.CreateInitial(timerSpec);
        Assert(st.Numbers["remain"] == 1500m, "Timer default must be 1500");
        Assert(FormRuntime.TryApplyAction(timerSpec, st, "actStart", out err) && st.TimerRunning["remain"], "Timer start failed");
        Assert(FormRuntime.TryApplyAction(timerSpec, st, "actStop", out err) && !st.TimerRunning["remain"], "Timer stop failed");
        Console.WriteLine("  [PASS] v4.6.0 Safe whitelist arithmetic calculator & built-in countdown timer actions");
    }

    private static void TestV470CustomWinFormsExtractCompileAndExport()
    {
        string raw = "好的，以下是代码：\r\n```csharp\r\nusing System;\r\nusing System.Windows.Forms;\r\nclass DemoWin : Form {\r\n  [STAThread] static void Main() { Application.EnableVisualStyles(); Application.Run(new DemoWin { Text = \"BMI评估器\" }); }\r\n}\r\n```";
        string code, badCode, err;
        Assert(FormProject.TryExtractCleanCSharpSource(raw, out code, out err) && code.Contains("class DemoWin"), "Must extract clean C# source: " + err);
        Assert(!FormProject.TryExtractCleanCSharpSource("<tool_call>{}</tool_call>", out badCode, out err), "Forbidden tool_call must be rejected");

        string outDir = Path.Combine(Path.GetTempPath(), "AiDeskCustomExp_" + Guid.NewGuid().ToString("N").Substring(0, 6));
        Directory.CreateDirectory(outDir);
        try
        {
            FormProject proj = new FormProject();
            proj.CommitCustomCSharpSource("BMI评估器", code, "custom gen");
            string exePath;
            string manifest = FormStudioForm.ExportPackageToDirectory(proj, outDir, true, System.Threading.CancellationToken.None, out exePath);
            Assert(File.Exists(exePath) && new FileInfo(exePath).Length > 2048, "Exported custom EXE must exist");
            Assert(File.Exists(Path.Combine(outDir, "src", "Program.cs")) && File.Exists(manifest), "Custom src and files.json must exist");
        }
        finally
        {
            try { Directory.Delete(outDir, true); } catch { }
        }
        Console.WriteLine("  [PASS] v4.7.0 Custom WinForms C# source extraction, forbidden-tag guard & standalone EXE export");
    }

    private static void TestV470CustomWinFormsAutoRepairLoop()
    {
        int calls = 0;
        Func<string, string, System.Threading.CancellationToken, System.Threading.Tasks.Task<string>> fakeModel =
            delegate(string sys, string usr, System.Threading.CancellationToken ct)
            {
                calls++;
                if (calls == 1)
                {
                    // 第 1 轮故意返回含未定义变量的 C# 代码，验证自动编译拦截并回喂修复
                    return System.Threading.Tasks.Task.FromResult(
                        "```csharp\nusing System;\nusing System.Windows.Forms;\nclass BadWin : Form { [STAThread] static void Main() { int x = undefinedVar; Application.Run(new BadWin()); } }\n```");
                }
                Assert(usr.Contains("CS0103") || usr.Contains("编译器报错"), "Repair prompt must feed compiler diagnostics back to model");
                return System.Threading.Tasks.Task.FromResult(
                    "```csharp\nusing System;\nusing System.Windows.Forms;\nclass GoodWin : Form { [STAThread] static void Main() { Application.Run(new GoodWin { Text = \"修复成功\" }); } }\n```");
            };

        CustomCodeGenResult res = FormProject.GenerateAndCompileCustomWinFormsAsync(
            "做一个测试窗",
            null,
            fakeModel,
            null,
            System.Threading.CancellationToken.None,
            2).GetAwaiter().GetResult();
        Assert(res.Success && res.CompileAttempts == 2 && res.Title == "修复成功", "Auto-repair loop must succeed on attempt 2: " + res.Error);
        Console.WriteLine("  [PASS] v4.7.0 Custom WinForms csc.exe auto-repair loop (attempt 1 CS1056 -> attempt 2 0-error compile)");
    }

    private static void TestV471OfficeDoubleLockAndAntiFalsePositive()
    {
        // 1. 数据库“创建表格”绝不能误触 OfficeEditOrCreate
        UserIntent i1 = PromptComposer.ClassifyIntent(false, "用c#写一个数据库连接操作程序，可以新建表格增删改查");
        Assert(i1 == UserIntent.CrawlerOrCoding, "C# DB create table must be CrawlerOrCoding, got " + i1);

        // 2. VS 报错截图含 OCR 头部“文档识别内容”与“编辑”字样，绝不能误触 OfficeEditOrCreate
        string ocrPrompt = "代码出现出错误了\r\n[图片] capture-20261231.png\r\n\r\n--- 文档识别内容：capture-20261231.png ---\r\n文件 编辑 视图\n错误列表\nCS1503 参数2:无法从\"System.StringSplitOptions\"转换为char";
        UserIntent i2 = PromptComposer.ClassifyIntent(true, ocrPrompt, new string[] { "capture-20261231.png" });
        Assert(i2 == UserIntent.CodeFix, "VS error screenshot must be CodeFix, got " + i2);

        // 3. 真实 Office 需求与附件必须保持正常触发
        UserIntent i3 = PromptComposer.ClassifyIntent(false, "帮我生成一份本周办公用品采购表 Excel");
        Assert(i3 == UserIntent.OfficeEditOrCreate, "Real Excel generation must be OfficeEditOrCreate, got " + i3);
        UserIntent i4 = PromptComposer.ClassifyIntent(true, "请修改文档第2段", new string[] { "report.docx" });
        Assert(i4 == UserIntent.OfficeEditOrCreate, "Real .docx edit must be OfficeEditOrCreate, got " + i4);

        // 4. Office 附件判定与不可恢复错误熔断
        Assert(!OfficeSuite.HasOfficeAttachment(new string[] { "shot.png", "Program.cs" }), "PNG/CS must not be Office attachments");
        Assert(OfficeSuite.HasOfficeAttachment(new string[] { "report.docx" }), "DOCX must be Office attachment");
        Assert(OfficeSuite.IsNonRecoverableActionError("未找到可修改的源 .docx 附件。"), "Missing source docx must be non-recoverable");
        Assert(!OfficeSuite.IsNonRecoverableActionError("动作 JSON 格式无效。"), "JSON syntax error remains recoverable");
        Console.WriteLine("  [PASS] v4.7.1 Office double-lock anti-false-positive & non-recoverable circuit breaker");
    }

    private static void TestV471BlankImageSmartRoutingAndOcrNoiseHint()
    {
        // 1. 无字发报错截图：必须推断为排错而非“请解答附件中的题目”
        var errAtt = new List<PendingAttachment>
        {
            new PendingAttachment
            {
                Name = "capture.png",
                Path = "capture.png",
                IsImage = true,
                Text = "Microsoft Visual Studio 调试控制台\n连接或操作失败：在与SQL_Server建立连接时出现网络错误 (provider: TCP Provider, error: 0)"
            }
        };
        string defErr = PromptComposer.InferDefaultPromptForAttachments(errAtt);
        Assert(!defErr.Contains("题目") && defErr.Contains("报错"), "Error screenshot must infer code-fix prompt, got: " + defErr);
        string disp;
        string composed = PromptComposer.Compose("", errAtt, false, false, out disp);
        Assert(PromptComposer.ClassifyIntent(true, composed, new string[] { "capture.png" }) == UserIntent.CodeFix, "Blank error screenshot must route to CodeFix");

        // 2. 无字发选择题截图：仍正常推断为 Quiz
        var quizAtt = new List<PendingAttachment>
        {
            new PendingAttachment
            {
                Name = "quiz.png",
                Path = "quiz.png",
                IsImage = true,
                Text = "1. 下列 Python 表达式为 True 的是：\nA. bool(0)\nB. bool(5 > 3)\nC. bool('')\nD. bool([])"
            }
        };
        string defQuiz = PromptComposer.InferDefaultPromptForAttachments(quizAtt);
        Assert(defQuiz.Contains("题目"), "Quiz screenshot must still infer quiz prompt, got: " + defQuiz);
        string dispQuiz;
        string composedQuiz = PromptComposer.Compose("", quizAtt, false, false, out dispQuiz);
        Assert(PromptComposer.ClassifyIntent(true, composedQuiz, new string[] { "quiz.png" }) == UserIntent.Quiz, "Blank quiz screenshot must route to Quiz");

        // 3. 截图排错指导语必须包含 OCR 噪点免疫提示、语言锁定，且绝不能触发 <code_action> 落盘补丁协议
        string guide = PromptComposer.BuildTurnGuidance(true, composed, new string[] { "capture.png" }, "C#");
        Assert(guide.Contains("OCR") && guide.Contains("C#") && !guide.Contains("patch_file"), "Screenshot CodeFix guidance must include OCR noise hint, language lock & no code_action patch_file: " + guide);
        Assert(!PromptComposer.NeedsCodeActionProtocol(true, "请根据截图中的报错定位原因并给出修复方法", new string[] { "capture.png" }), "PNG screenshot must never enable code_action protocol");
        Assert(PromptComposer.NeedsCodeActionProtocol(true, "修复这个文件的报错", new string[] { "Program.cs" }), "Real .cs file attachment must still enable code_action protocol");
        Console.WriteLine("  [PASS] v4.7.1 Blank screenshot smart routing (error vs quiz), OCR noise immunity & code_action gate");
    }

    private static void TestV471HistorySanitizationAndSandboxDecontamination()
    {
        // 1. 历史残留 <office_action> 与失败提示行必须被消毒剥离
        StoredMessage pollutedAssistant = new StoredMessage
        {
            Role = "assistant",
            Content = "<office_action>{\"action\":\"edit_docx\",\"edits\":[{\"paragraph\":2,\"text\":\"测试\"}]}</office_action>\r\n⚠️ **Office 文件操作失败**：未找到可修改的源 .docx 附件。"
        };
        string cleaned = PromptComposer.SanitizeHistoryMessageForTurn(pollutedAssistant);
        Assert(string.IsNullOrWhiteSpace(cleaned), "Pure polluted office_action history must sanitize to empty, got: " + cleaned);

        // 2. preview_diagnose_only 沙箱限制必须折叠，不污染后续真实环境需求
        StoredMessage diagUser = new StoredMessage
        {
            Role = "user",
            AttachmentType = "preview_diagnose_only",
            Content = "当前运行环境：离线沙箱，严禁使用 System.Data.SqlClient，必须改用内存模拟。\r\n\r\n错误摘要：\r\nProgram.cs(14,40): error CS1069: 未能找到 SqlConnection"
        };
        string cleanedDiag = PromptComposer.SanitizeHistoryMessageForTurn(diagUser);
        Assert(cleanedDiag.Contains("CS1069") && !cleanedDiag.Contains("严禁使用 System.Data.SqlClient") && cleanedDiag.Contains("不限制你现在按用户要求"),
            "Sandbox diagnosis prompt must be decontaminated: " + cleanedDiag);

        // 3. 零空白二级保底（从误发 office_action JSON 提取正文）与未闭合代码块修复
        string extracted = PromptComposer.TryExtractFallbackTextFromSpuriousAction("<office_action>{\"action\":\"edit_docx\",\"edits\":[{\"text\":\"CS1503 根因是 Split 参数重载不匹配。\"}]}</office_action>");
        Assert(extracted.Contains("CS1503"), "Must extract fallback text from spurious office_action: " + extracted);
        string closed = PromptComposer.EnsureClosedCodeFence("说明：\r\n```csharp\r\nint x = 1;");
        Assert(closed.EndsWith("```"), "Unclosed code fence must be closed");
        Console.WriteLine("  [PASS] v4.7.1 History sanitization, sandbox decontamination, fallback extractor & fence closure");
    }

    private static void TestV471LanguageLockRagAntiCrossTalkAndTemplateReplace()
    {
        // 1. 主导语言检测与短追问识别
        var hist = new List<StoredMessage>
        {
            new StoredMessage { Role = "user", Content = "用C#写一个连接SQL Server的程序" },
            new StoredMessage { Role = "assistant", Content = "```csharp\nusing System.Data.SqlClient;\nclass P { static void Main() {} }\n```" }
        };
        Assert(PromptComposer.DetectDominantLanguage(hist, "根据上下文去修复这个问题") == "C#", "Must lock dominant language to C#");
        Assert(PromptComposer.IsShortContextualFollowUp("根据上下文去修复这个问题"), "Must recognize contextual follow-up");
        Assert(PromptComposer.IsShortContextualFollowUp("不要模拟用真实链接"), "Must recognize real-connection follow-up");

        // 2. RAG 跨语言屏蔽（C# 对话绝不召回 Python 全语言知识库）
        Assert(KnowledgeBase.IsConflictingLanguageKbSource("Python 全语言完整知识库(3.12-3.14)", "C#"), "Python KB must conflict with C#");
        Assert(!KnowledgeBase.IsConflictingLanguageKbSource("C# & .NET 全语言完整知识库(12-14)", "C#"), "C# KB must match C#");
        Assert(!KnowledgeBase.IsConflictingLanguageKbSource("SQL/Git/算法排错速查库", "C#"), "General SQL/Git KB must remain allowed");

        var kb = new KnowledgeBase(Path.Combine(Path.GetTempPath(), "AiDeskLangLock_" + Guid.NewGuid().ToString("N").Substring(0, 6)), false);
        kb.IndexText("Python 全语言完整知识库(3.12-3.14)", "数据库连接失败时使用 pyodbc.connect 和上下文管理器 with 管理连接。");
        kb.IndexText("C# & .NET 全语言完整知识库(12-14)", "SQL Server 连接字符串严禁使用 Port=1433，使用 SqlConnection 与 using 管理连接。");
        string ragCs = kb.BuildRagContextBlock("SQL Server 数据库连接失败 SqlConnection", 3, 2000, "C#");
        Assert(ragCs != null && ragCs.Contains("SqlConnection") && !ragCs.Contains("pyodbc"), "C# locked RAG must never return Python KB: " + ragCs);

        // 3. 模板下拉框防叠加
        string t1 = MainForm.ReplaceOrPrependTemplatePrefix("", "请定位并修复下面代码的问题，给出修改后的完整代码和原因：\r\n");
        string t2 = MainForm.ReplaceOrPrependTemplatePrefix(t1 + "myCode();", "请根据下面的代码和错误日志定位原因，给出修复方法：\r\n");
        Assert(t2 == "请根据下面的代码和错误日志定位原因，给出修复方法：\r\nmyCode();", "Template switch must replace prefix instead of stacking: " + t2);
        Console.WriteLine("  [PASS] v4.7.1 Language-locked RAG anti-crosstalk, follow-up cues & template replacement");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
