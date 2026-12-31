# 编译脚本：用 Windows 自带的 .NET Framework C# 编译器生成单文件 exe（无需安装 SDK）
$ErrorActionPreference = "Stop"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$srcDir = $PSScriptRoot                        # ...\GitHub直连加速器\源代码
$toolDir = Split-Path -Parent $srcDir          # ...\GitHub直连加速器
$outDir = Split-Path -Parent $toolDir          # 项目根目录（交付 exe 的位置）
$refs = @("/r:System.dll", "/r:System.Core.dll", "/r:System.Drawing.dll", "/r:System.Windows.Forms.dll")
$common = @("/nologo", "/target:winexe", "/platform:anycpu", "/optimize+", "/codepage:65001")
$iconArg = @()
if (Test-Path (Join-Path $srcDir "app.ico")) { $iconArg = @("/win32icon:" + (Join-Path $srcDir "app.ico")) }

# 1) 自检版（asInvoker，便于非管理员自动化测试）
& $csc @common @refs @iconArg ("/out:" + (Join-Path $toolDir "GitHubAccel-selftest.exe")) ("/win32manifest:" + (Join-Path $srcDir "app.test.manifest")) (Join-Path $srcDir "Program.cs")
if ($LASTEXITCODE -ne 0) { throw "selftest build failed" }

# 2) 正式版（requireAdministrator，双击自动请求管理员权限）
& $csc @common @refs @iconArg ("/out:" + (Join-Path $outDir "GitHub直连加速器.exe")) ("/win32manifest:" + (Join-Path $srcDir "app.manifest")) (Join-Path $srcDir "Program.cs")
if ($LASTEXITCODE -ne 0) { throw "release build failed" }

Write-Output "build ok:"
Write-Output ("  " + (Join-Path $outDir "GitHub直连加速器.exe"))
Write-Output ("  " + (Join-Path $toolDir "GitHubAccel-selftest.exe"))
