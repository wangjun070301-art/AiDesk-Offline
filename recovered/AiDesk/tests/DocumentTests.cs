using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using AiDesk;

internal static class DocumentTests
{
    public static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "AiDeskDocuments_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            CheckOcrStartup(root);
            CheckSpreadsheet(root);
            CheckCode(root);
            Console.WriteLine("  [PASS] OCR startup, sparse Excel rows, sheet selection and code checks");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void CheckOcrStartup(string root)
    {
        // Simulate a prewarmed process that has not opened its HTTP listener yet.
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        FieldInfo server = typeof(MinerU).GetField("ocrServerProcess", flags);
        MethodInfo ensure = typeof(MinerU).GetMethod("EnsureOcrServerRunning", flags);
        using (Process live = Process.GetCurrentProcess())
        using (var cancellation = new CancellationTokenSource(150))
        {
            server.SetValue(null, live);
            try
            {
                ensure.Invoke(null, new object[] { root, cancellation.Token, 0, null });
                throw new Exception("A pending OCR startup must wait for readiness or cancellation");
            }
            catch (TargetInvocationException ex)
            {
                if (!(ex.InnerException is OperationCanceledException)) throw;
            }
            finally { server.SetValue(null, null); }
        }
    }

    private static void CheckSpreadsheet(string root)
    {
        string src = Path.Combine(root, "data.xlsx");
        string edited = Path.Combine(root, "updated.xlsx");
        OfficeSuite.WriteSimpleXlsx(src, "Budget", new List<List<string>> { new List<string> { "Header" } });
        var edit = new OfficeSuite.CellEdit { CellRef = "B7", Value = "amount" };
        var edits = new List<OfficeSuite.CellEdit> { edit };
        OfficeSuite.ApplyXlsxPatch(src, edited, edits);
        if (!OfficeSuite.ReadXlsxAsMarkdown(edited).Contains("| 7 |  | amount |") ||
            !OfficeSuite.BuildHtmlPreview(edited).Contains("class='row-idx'>7</td>"))
            throw new Exception("Sparse B7 must stay on row 7 in model input and preview");

        edit.SheetName = "Missing";
        try { OfficeSuite.ApplyXlsxPatch(src, Path.Combine(root, "invalid.xlsx"), edits); }
        catch (InvalidOperationException ex) { if (ex.Message.Contains("Missing")) return; throw; }
        throw new Exception("A missing named sheet must not redirect edits to the first sheet");
    }

    private static void CheckCode(string root)
    {
        string action = "<code_action>{\"action\":\"create_file\",\"filename\":\"demo.py\",\"content\":\"pass\"}</code_action>";
        CodeActionOutcome skipped = CodeAgent.ProcessModelCodeActions(root, action, null);
        if (skipped.Errors.Count != 0 || skipped.VerificationLogs.Count != 0 ||
            skipped.CleanedResponse.Contains("通过") || !skipped.CleanedResponse.Contains("跳过"))
            throw new Exception("Saving without Python must not claim verification");

        string app = Path.GetFullPath(@"..\..\release\AiDesk-MinerU-Compact");
        if (string.IsNullOrEmpty(CodeAgent.FindBundledPython(app))) return;
        string script = Path.Combine(root, "脚本 demo.py");
        File.WriteAllText(script, "with open('runs.txt', 'a') as f: f.write('1')\n", new UTF8Encoding(false));
        string runs = Path.Combine(root, "runs.txt");
        if (!CodeAgent.VerifyCodeFile(app, script, false).Passed || File.Exists(runs))
            throw new Exception("Syntax check must not execute Python");
        if (!CodeAgent.VerifyCodeFile(app, script, true).Passed || File.ReadAllText(runs) != "1")
            throw new Exception("Requested Python execution must run exactly once");
        if (Directory.Exists(Path.Combine(root, "__pycache__")))
            throw new Exception("Verification must not leave bytecode next to the file");
        File.WriteAllText(script, "if :\n");
        if (CodeAgent.VerifyCodeFile(app, script, false).Passed || CodeAgent.VerifyCodeFile(app, script, true).Passed)
            throw new Exception("Both Python modes must report syntax errors");
    }
}
