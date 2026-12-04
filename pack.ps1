<#
  Builds the NuGet packages for the XrmToolBox Tool Library into .\artifacts
  and checks them against the "Nuget package checklist" of the Tool Library validation.

    powershell -ExecutionPolicy Bypass -File pack.ps1                       # all tools
    powershell -ExecutionPolicy Bypass -File pack.ps1 -Tool AuditManager    # one tool (folder name under src; several: A,B)
    powershell -ExecutionPolicy Bypass -File pack.ps1 -CheckUrls            # also checks that icon/project URLs are reachable

  Every tool has its own <Version> in src\<Tool>\<Tool>.csproj and is released on its own (README → Release).
#>
param(
    [string[]]$Tool,
    [string]$Output = (Join-Path $PSScriptRoot 'artifacts'),
    [switch]$CheckUrls
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
. (Join-Path $PSScriptRoot 'tools\ToolProjects.ps1')

$projects = @(Get-ToolProject -Root $PSScriptRoot -Name $Tool)
if ($projects.Count -eq 0) { throw 'No tools found under src\ (folder with <Tool>.csproj and <Tool>.nuspec).' }

Remove-Item $Output -Recurse -Force -ErrorAction SilentlyContinue
foreach ($project in $projects) {
    Write-Host "Packing $($project.Name) $($project.Version)"
    dotnet pack $project.Project -c Release -o $Output -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "dotnet pack failed for $($project.Name)." }
}

# README headings as GitHub anchors ("## Itsum Audit Manager" → itsum-audit-manager) – each tool's project url points to its section
$anchors = @(Select-String -Path (Join-Path $PSScriptRoot 'README.md') -Pattern '^#{1,6}\s+(.+?)\s*$' -Encoding UTF8 |
    ForEach-Object { $_.Matches[0].Groups[1].Value.ToLowerInvariant() -replace '[^\p{L}\p{Nd}\s_-]', '' -replace '\s', '-' })

$failed = 0
function Check([string]$package, [bool]$ok, [string]$text, [switch]$Warn) {
    if ($ok) { Write-Host "  PASS  $text" -ForegroundColor Green }
    elseif ($Warn) { Write-Host "  WARN  $text" -ForegroundColor Yellow }
    else { Write-Host "  FAIL  $text" -ForegroundColor Red; $script:failed++ }
}
function IsPlaceholder([string]$value) { return [string]::IsNullOrWhiteSpace($value) -or $value -match 'your-github-user|Your Name' }

foreach ($pkg in Get-ChildItem $Output -Filter *.nupkg) {
    Write-Host "`n$($pkg.Name)" -ForegroundColor Cyan
    $zip = [IO.Compression.ZipFile]::OpenRead($pkg.FullName)
    try {
        $entry = $zip.Entries | Where-Object { $_.FullName -like '*.nuspec' } | Select-Object -First 1
        $reader = New-Object IO.StreamReader($entry.Open())
        [xml]$nuspec = $reader.ReadToEnd()
        $reader.Dispose()
        $m = $nuspec.package.metadata

        $dlls = @($zip.Entries | Where-Object { $_.FullName -like '*.dll' })
        $pluginDlls = @($dlls | Where-Object { $_.FullName -match '^lib/net48/Plugins/[^/]+\.dll$' })

        $dllVersion = $null
        if ($pluginDlls.Count -gt 0) {
            $tmp = Join-Path ([IO.Path]::GetTempPath()) ('xtbcheck_' + [guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory $tmp | Out-Null
            $path = Join-Path $tmp $pluginDlls[0].Name
            [IO.Compression.ZipFileExtensions]::ExtractToFile($pluginDlls[0], $path)
            $dllVersion = [Reflection.AssemblyName]::GetAssemblyName($path).Version
            Remove-Item $tmp -Recurse -Force
        }

        Check $pkg.Name (-not (IsPlaceholder $m.iconUrl)) "Icon url: $($m.iconUrl)"
        Check $pkg.Name (-not (IsPlaceholder $m.projectUrl)) "Project url: $($m.projectUrl)"
        Check $pkg.Name ($pluginDlls.Count -eq 1) "Tool library in 'Plugins' folder: $(($pluginDlls | ForEach-Object FullName) -join ', ')"
        Check $pkg.Name ($dllVersion -ne $null -and [version]$m.version -eq $dllVersion) "Package version $($m.version) = DLL version $dllVersion"
        Check $pkg.Name ($dlls.Count -eq $pluginDlls.Count) "Only own assemblies in the package"
        Check $pkg.Name ($m.tags -match '\bXrmToolBox\b') "Tags contain 'XrmToolBox'"
        $deps = @($nuspec.package.metadata.dependencies.dependency)
        Check $pkg.Name (@($deps | Where-Object { $_.id -eq 'XrmToolBox' }).Count -eq 1 -and @($deps | Where-Object { $_.id -eq 'XrmToolBoxPackage' }).Count -eq 0) "Dependency on 'XrmToolBox' (not XrmToolBoxPackage)"
        Check $pkg.Name (-not (IsPlaceholder $m.authors)) "Authors: $($m.authors)"
        Check $pkg.Name (-not [string]::IsNullOrWhiteSpace($m.description) -and -not [string]::IsNullOrWhiteSpace($m.releaseNotes)) "Description + release notes"

        # nuget.org best practices (warnings on upload otherwise)
        $names = @($zip.Entries | ForEach-Object FullName)
        Check $pkg.Name (-not [string]::IsNullOrWhiteSpace($m.license.InnerText)) "License: $($m.license.InnerText)"
        Check $pkg.Name ($m.icon -and $names -contains $m.icon) "Embedded icon: $($m.icon)"
        Check $pkg.Name ($m.readme -and $names -contains $m.readme) "Embedded readme: $($m.readme)"
        Check $pkg.Name (-not [string]::IsNullOrWhiteSpace($m.repository.url)) "Repository: $($m.repository.url)"

        # Itsum conventions – so every tool is recognisable in the Tool Library
        Check $pkg.Name ($m.id -like 'Itsum.*') "Id: $($m.id) (Itsum.<Tool>)"
        Check $pkg.Name ($m.title -like 'Itsum *') "Title: $($m.title) (Itsum <Tool>)"
        Check $pkg.Name ($m.tags -match '\bItsum\b') "Tags contain 'Itsum'"
        $anchor = ([uri]$m.projectUrl).Fragment.TrimStart('#')
        Check $pkg.Name ($anchor -and $anchors -contains $anchor) "README has a section for the project url (#$anchor) – add a heading '## $($m.title)'"

        if ($CheckUrls) {
            foreach ($url in @($m.iconUrl, $m.projectUrl)) {
                try {
                    $r = Invoke-WebRequest -Uri $url -Method Head -UseBasicParsing -TimeoutSec 15
                    Check $pkg.Name ($r.StatusCode -eq 200) "Reachable: $url"
                }
                catch {
                    Check $pkg.Name $false "Reachable: $url ($($_.Exception.Message)) – push the repository (incl. docs/icons) first" -Warn
                }
            }
        }
    }
    finally {
        $zip.Dispose()
    }
}

Write-Host ''
if ($failed -gt 0) {
    Write-Host "$failed check(s) failed. RepositoryUrl/Authors: Directory.Build.props – Version: src\<Tool>\<Tool>.csproj – the rest: src\<Tool>\<Tool>.nuspec." -ForegroundColor Red
    exit 1
}
Write-Host "All package checks passed. Packages: $Output" -ForegroundColor Green
