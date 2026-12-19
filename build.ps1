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
# Compared by real path (junctions resolved): an installed copy of the same exe elsewhere is left alone.
Add-Type -TypeDefinition @"
using System; using System.IO; using System.Text; using System.Runtime.InteropServices;
public static class BuildRealPath {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle h, StringBuilder path, uint size, uint flags);
    public static string Of(string file) {
        using (FileStream fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
            StringBuilder sb = new StringBuilder(1024);
            GetFinalPathNameByHandleW(fs.SafeFileHandle, sb, 1024, 0);
            return sb.ToString().ToLowerInvariant();
        }
    }
}
"@
if (Test-Path -LiteralPath $exe) {
    $real = [BuildRealPath]::Of($exe)
    Get-Process -Name MyFlashTest -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and [BuildRealPath]::Of($_.Path) -eq $real } |
        ForEach-Object { Write-Host "Stopping MyFlashTest pid $($_.Id)"; Stop-Process -Id $_.Id -Force; $_.WaitForExit(5000) | Out-Null }
}
$sources = @(Get-ChildItem -LiteralPath $src -Filter '*.cs' | ForEach-Object { $_.FullName })
& $csc /nologo /target:winexe /optimize+ /platform:anycpu "/out:$exe" "/win32manifest:$(Join-Path $src 'app.manifest')" `
    /r:System.Management.dll /r:Microsoft.VisualBasic.dll /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll $sources
if ($LASTEXITCODE -ne 0) { throw "build failed" }
Write-Host "Built $exe ($([long]((Get-Item $exe).Length / 1KB)) KB)"
