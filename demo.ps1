<#
.SYNOPSIS
  Opens the MyFlashTest window built by build.ps1 in demo mode: made-up drives and fast made-up tests, nothing is written.
#>
$exe = Join-Path $PSScriptRoot 'out\MyFlashTest.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "Not built yet: run build.ps1 first" }
Start-Process -FilePath $exe -ArgumentList '--demo'
