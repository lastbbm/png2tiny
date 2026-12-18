$ErrorActionPreference = 'Stop'

$framework = Join-Path ([Environment]::GetFolderPath('Windows')) 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$wpf = Join-Path $framework 'WPF'
$sources = Join-Path $PSScriptRoot 'src'
$dist = Join-Path $PSScriptRoot 'dist'
$exe = Join-Path $dist 'png2tiny.exe'

New-Item -ItemType Directory -Path $dist -Force | Out-Null
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /debug- /codepage:65001 /utf8output `
    '/reference:System.dll' '/reference:System.Core.dll' '/reference:System.Drawing.dll' '/reference:System.Windows.Forms.dll' `
    '/reference:System.Xaml.dll' '/reference:System.IO.Compression.dll' `
    "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\WindowsBase.dll" `
    "/win32manifest:$sources\PNGOptimizer.manifest" "/out:$exe" `
    "$sources\PNGOptimizer.cs" "$sources\ToolSetup.cs"
if ($LASTEXITCODE -ne 0) { throw 'png2tiny compilation failed.' }

Write-Output $exe
