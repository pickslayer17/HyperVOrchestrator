$ScriptTarget = "VM"
$ErrorActionPreference = "Stop"

$officeApp = "@@state.vm.officeApp@@".Trim()
if ("@@state.vm.isWeb@@" -eq "True") { $officeApp += "_Web" }
$value = [System.Environment]::GetEnvironmentVariable($officeApp, "Machine")

if ($value -eq "True") {
    Write-Host "environment variable already set: $officeApp=True"
    exit 2
}
Write-Host "environment variable not set."
exit 0
