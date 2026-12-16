<#
.SYNOPSIS
  Builds MyFlashTest.exe with the C# compiler that ships with Windows (.NET Framework 4.8): nothing to install.
.EXAMPLE
  build.ps1      -> out\MyFlashTest.exe
#>
$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$src = Join-Path $PSScriptRoot 'src'
$out = Join-Path $PSScriptRoot 'out'
New-Item -ItemType Directory -Force -Path $out | Out-Null
$exe = Join-Path $out 'MyFlashTest.exe'
# the exe being built must not be running: its window and its tests are stopped (the tests can be resumed).
# Recognised by the file, not the path: it may have been started through a junction or another drive letter.
$old = Get-Item -LiteralPath $exe -ErrorAction SilentlyContinue
Get-Process -Name MyFlashTest -ErrorAction SilentlyContinue |
    Where-Object { $old -and $_.Path -and ($f = Get-Item -LiteralPath $_.Path -ErrorAction SilentlyContinue) -and
        $f.Length -eq $old.Length -and $f.LastWriteTimeUtc -eq $old.LastWriteTimeUtc } |
    ForEach-Object { Write-Host "Stopping MyFlashTest pid $($_.Id)"; Stop-Process -Id $_.Id -Force; $_.WaitForExit(5000) | Out-Null }
$sources = @(Get-ChildItem -LiteralPath $src -Filter '*.cs' | ForEach-Object { $_.FullName })
& $csc /nologo /target:winexe /optimize+ /platform:anycpu "/out:$exe" "/win32manifest:$(Join-Path $src 'app.manifest')" `
    /r:System.Management.dll /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll $sources
if ($LASTEXITCODE -ne 0) { throw "build failed" }
Write-Host "Built $exe ($([long]((Get-Item $exe).Length / 1KB)) KB)"
