<#
.SYNOPSIS
  Opens the MyFlashTest window built by build.ps1 (out\MyFlashTest.exe), with the real drives.
#>
$exe = Join-Path $PSScriptRoot 'out\MyFlashTest.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "Not built yet: run build.ps1 first" }
Start-Process -FilePath $exe
