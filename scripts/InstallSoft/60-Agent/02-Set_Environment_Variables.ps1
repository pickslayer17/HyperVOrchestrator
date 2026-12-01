$ScriptTarget = "VM"
$ErrorActionPreference = "Stop"

$officeApp = "@@state.vm.officeApp@@".Trim()
if (-not $officeApp) { throw "office app is empty" }
if ("@@state.vm.isWeb@@" -eq "True") { $officeApp += "_Web" }

[System.Environment]::SetEnvironmentVariable($officeApp, "True", "Machine")

Write-Host "environment variable set: $officeApp=True (Machine)"
