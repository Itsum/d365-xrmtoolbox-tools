<#
  Builds all tools (Release) and copies them into an XrmToolBox Plugins folder – for testing before publishing.
  Close XrmToolBox first (otherwise the DLLs are locked).

  Your normal XrmToolBox:
    powershell -ExecutionPolicy Bypass -File deploy.ps1

  Separate sandbox (does not touch your normal XrmToolBox; starts it with /overridepath):
    powershell -ExecutionPolicy Bypass -File deploy.ps1 -Sandbox "C:\XtbSandbox" -XrmToolBoxExe "C:\Tools\XrmToolBox\XrmToolBox.exe"
#>
param(
    [string]$PluginsPath = (Join-Path $env:APPDATA 'MscrmTools\XrmToolBox\Plugins'),
    [string]$Sandbox,
    [string]$XrmToolBoxExe
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

if (Get-Process XrmToolBox -ErrorAction SilentlyContinue) {
    Write-Warning 'XrmToolBox is running – close it first, otherwise the DLLs cannot be replaced.'
    return
}

dotnet build (Join-Path $root 'ItsumTools.sln') -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }

if ($Sandbox) { $PluginsPath = Join-Path $Sandbox 'Plugins' }
New-Item -ItemType Directory -Force $PluginsPath | Out-Null

# every tool under src\ (folder with <Tool>.csproj + <Tool>.nuspec) – new tools are picked up automatically
. (Join-Path $root 'tools\ToolProjects.ps1')
foreach ($tool in Get-ToolProject -Root $root) {
    Copy-Item $tool.Dll $PluginsPath -Force
    Write-Host "Copied: $(Split-Path $tool.Dll -Leaf) $($tool.Version) -> $PluginsPath"
}

# the tools were called D365Tools.* before – the old DLLs would show both tools twice in XrmToolBox
foreach ($old in 'D365Tools.AuditManager.dll', 'D365Tools.TranslationManager.dll') {
    $path = Join-Path $PluginsPath $old
    if (Test-Path $path) {
        Remove-Item $path -Force
        Write-Host "Removed the old $old (renamed to Itsum.*)" -ForegroundColor Yellow
    }
}

if ($Sandbox -and $XrmToolBoxExe) {
    Write-Host "Starting XrmToolBox with /overridepath:$Sandbox (own plugins, settings and connections)"
    Start-Process $XrmToolBoxExe -ArgumentList "/overridepath:`"$Sandbox`""
}
else {
    Write-Host 'Done. Start XrmToolBox – the tools are listed as “Itsum …”.' -ForegroundColor Green
}
