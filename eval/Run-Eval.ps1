[CmdletBinding()]
param(
    [int]$Port = 18099
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$appDir = Join-Path $repoRoot 'release\AiDesk-MinerU-Compact'
$llamaExe = Join-Path $appDir 'runtime\llama\llama-server.exe'
$modelPath = Join-Path $appDir 'models\qwen3-4b-instruct-2507-q4_k_m.gguf'
$reportPath = Join-Path $repoRoot 'eval\last-report.md'

Write-Host '======================================================' -ForegroundColor Cyan
Write-Host '       AiDesk v2.0 自动化工程回归评测套件 (Eval)       ' -ForegroundColor Cyan
Write-Host '======================================================' -ForegroundColor Cyan

# 1. 运行 8 项单元测试
Write-Host "`n[1/3] 编译并运行 8 项核心单元测试..." -ForegroundColor Cyan
$unitOut = & cmd.exe /c (Join-Path $repoRoot 'recovered\AiDesk\build.cmd') 2>&1
if ($LASTEXITCODE -ne 0) {
    $unitOut | Write-Host
    throw '单元测试或编译失败！'
}
$passLines = @($unitOut | Where-Object { $_ -match '\[PASS\]' })
$passLines | ForEach-Object { Write-Host $_ -ForegroundColor Green }

# 2. 启动带 KV q8_0 量化的真实 llama-server 推理评测
Write-Host "`n[2/3] 启动真实 llama-server (-ctk q8_0 -ctv q8_0 --flash-attn auto)..." -ForegroundColor Cyan
$apiKey = 'eval-' + [Guid]::NewGuid().ToString('N').Substring(0, 12)
$env:GGML_VK_DISABLE_COOPMAT = '1'
$env:GGML_VK_DISABLE_COOPMAT2 = '1'
$args = @(
    '--model', "`"$modelPath`"",
    '--host', '127.0.0.1',
    '--port', "$Port",
    '--api-key', $apiKey,
    '--ctx-size', '16384',
    '--batch-size', '2048',
    '--ubatch-size', '512',
    '--parallel', '1',
    '--no-webui', '--no-warmup', '--cache-prompt',
    '--gpu-layers', 'all',
    '--flash-attn', 'auto', '--fit', 'off',
    '-ctk', 'q8_0', '-ctv', 'q8_0'
)
$proc = Start-Process -FilePath $llamaExe -ArgumentList ($args -join ' ') -WorkingDirectory (Split-Path $llamaExe) -PassThru -WindowStyle Hidden
$ready = $false
$swStart = [Diagnostics.Stopwatch]::StartNew()
for ($i = 0; $i -lt 120; $i++) {
    Start-Sleep -Milliseconds 250
    try {
        $h = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/health" -TimeoutSec 2
        if ($h.status -eq 'ok') { $ready = $true; break }
    } catch { }
}
$swStart.Stop()
if (-not $ready) {
    if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
    throw 'llama-server (-ctk q8_0 -ctv q8_0) 启动超时！'
}
Write-Host ("  模型加载就绪（KV Q8_0 模式）：{0:N2}s" -f $swStart.Elapsed.TotalSeconds) -ForegroundColor Green

$cases = @(
    @{ Name = '严格指令遵循'; System = '严格按要求输出，不添加解释。'; Prompt = '只输出三个字：已通过'; Expected = '已通过'; Temp = 0.1 },
    @{ Name = '中文常识准确度'; System = '简洁准确回答。'; Prompt = 'TCP 协议建立连接需要几次握手？只答数字和名称。'; Expected = '3|三'; Temp = 0.1 },
    @{ Name = '代码生成可用性'; System = '你是资深开发者。'; Prompt = '用 Python 写一个两数相加函数 add(a, b)，只给代码块。'; Expected = 'def add\('; Temp = 0.15 },
    @{ Name = 'Office JSON 合规率'; System = '当需要生成Word文档时，必须输出 <office_action>{"action":"create_docx","filename":"test.docx","title":"标题","markdown":"内容"}</office_action>'; Prompt = '帮我生成一个名为 report.docx 的 Word 文档，标题为月度总结。'; Expected = '<office_action>'; Temp = 0.1 }
)

$results = @()
$passedCases = 0
$totalTps = 0.0
try {
    Write-Host "`n[3/3] 执行 4 类真实推理评测用例..." -ForegroundColor Cyan
    foreach ($c in $cases) {
        $body = @{
            model = 'qwen3-4b'
            temperature = $c.Temp
            max_tokens = 256
            messages = @(
                @{ role = 'system'; content = $c.System },
                @{ role = 'user'; content = $c.Prompt }
            )
        } | ConvertTo-Json -Depth 5
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $resp = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/v1/chat/completions" -Method Post -Headers @{ Authorization = "Bearer $apiKey" } -ContentType 'application/json; charset=utf-8' -Body ([System.Text.Encoding]::UTF8.GetBytes($body)) -TimeoutSec 60
        $sw.Stop()
        $text = [string]$resp.choices[0].message.content
        $ok = $text -match $c.Expected
        $tps = if ($resp.timings -and $resp.timings.predicted_per_second) { [double]$resp.timings.predicted_per_second } else { 0.0 }
        $totalTps += $tps
        if ($ok) { $passedCases++ }
        $status = if ($ok) { 'PASS' } else { 'FAIL' }
        Write-Host ("  [{0}] {1} | {2:N0}ms | {3:N1} t/s" -f $status, $c.Name, $sw.ElapsedMilliseconds, $tps) -ForegroundColor $(if ($ok) { 'Green' } else { 'Red' })
        $results += [pscustomobject]@{ Name = $c.Name; Status = $status; Ms = [int]$sw.ElapsedMilliseconds; Tps = [math]::Round($tps, 1); Output = ($text -replace "`r?`n", ' ') }
    }
} finally {
    if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
}

$avgTps = [math]::Round($totalTps / [math]::Max(1, $cases.Count), 1)
$md = @()
$md += "# AiDesk v2.0 自动化回归评测报告"
$md += ""
$md += "- 运行时间：$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
$md += '- 推理参数：`-ctk q8_0 -ctv q8_0 --flash-attn auto --fit off --ctx-size 16384`'
$md += "- 冷启动加载：**$([math]::Round($swStart.Elapsed.TotalSeconds, 2))s**"
$md += "- 单元测试：**$($passLines.Count)/$($passLines.Count) PASS**"
$md += "- 真实推理评测：**$passedCases/$($cases.Count) PASS**（平均生成速度：**$avgTps t/s**）"
$md += ""
$md += "| 评测项 | 状态 | 耗时 (ms) | 速度 (t/s) |"
$md += "| :--- | :---: | :---: | :---: |"
foreach ($r in $results) {
    $md += "| $($r.Name) | **$($r.Status)** | $($r.Ms) | $($r.Tps) |"
}
$md -join "`r`n" | Set-Content -LiteralPath $reportPath -Encoding UTF8
Write-Host ("`n评测报告已生成：{0}（通过率：{1}/{2}，均速：{3} t/s）" -f $reportPath, $passedCases, $cases.Count, $avgTps) -ForegroundColor Cyan
if ($passedCases -lt $cases.Count) { exit 1 }
