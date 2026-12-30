@echo off
setlocal
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set WPF=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\WPF
if not exist build mkdir build
if exist build\arguments.rsp del /q build\arguments.rsp
dir /s /b AiDesk\*.cs > build\sources.txt
echo %CD%\Properties\AssemblyInfo.cs >> build\sources.txt
for /f "delims=" %%f in (build\sources.txt) do echo "%%f" >> build\arguments.rsp
%CSC% /nologo /utf8output /target:winexe /platform:anycpu /optimize+ /out:build\AiDesk.exe /resource:"offline_bootstrap.py",AiDesk.offline_bootstrap.py /resource:"AiDesk\FormRuntime.cs",AiDesk.Templates.FormRuntime.cs /resource:"..\..\release\AiDesk-MinerU-Compact\data\kb\builtin\Python_Latest_Guide.md",AiDesk.kb.Python_Latest_Guide.md /resource:"..\..\release\AiDesk-MinerU-Compact\data\kb\builtin\CSharp_Latest_Guide.md",AiDesk.kb.CSharp_Latest_Guide.md /resource:"..\..\release\AiDesk-MinerU-Compact\data\kb\builtin\Java_Latest_Guide.md",AiDesk.kb.Java_Latest_Guide.md /resource:"..\..\release\AiDesk-MinerU-Compact\data\kb\builtin\Cpp_Web_Linux_Guide.md",AiDesk.kb.Cpp_Web_Linux_Guide.md /resource:"..\..\release\AiDesk-MinerU-Compact\data\kb\builtin\Python_CSharp_Frameworks_Patterns.md",AiDesk.kb.Python_CSharp_Frameworks_Patterns.md /resource:"..\..\release\AiDesk-MinerU-Compact\data\kb\builtin\Dev_General_Guide.md",AiDesk.kb.Dev_General_Guide.md /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll /reference:System.Net.Http.dll /reference:System.Web.Extensions.dll /reference:System.Xml.dll /reference:"%WPF%\WindowsBase.dll" @build\arguments.rsp
if errorlevel 1 exit /b 1
%CSC% /nologo /utf8output /target:exe /out:build\FocusedTests.exe /reference:build\AiDesk.exe /reference:System.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll /reference:"%WPF%\WindowsBase.dll" tests\FocusedTests.cs tests\DocumentTests.cs
if errorlevel 1 exit /b 1
build\FocusedTests.exe
