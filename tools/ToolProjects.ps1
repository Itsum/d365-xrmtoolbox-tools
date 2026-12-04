<#
  Shared by deploy.ps1, pack.ps1 and .github/workflows/publish.yml (dot-source it):
  every tool is a folder src\<Tool> with <Tool>.csproj and <Tool>.nuspec – new tools are picked up automatically.

    . .\tools\ToolProjects.ps1
    Get-ToolProject -Root .                       # all tools
    Get-ToolProject -Root . -Name AuditManager    # one tool (folder name under src), error if unknown
#>
function Get-ToolProject {
    param(
        [Parameter(Mandatory)][string]$Root,
        [string[]]$Name
    )
    $all = @(foreach ($dir in Get-ChildItem (Join-Path $Root 'src') -Directory | Sort-Object Name) {
        $csproj = Join-Path $dir.FullName "$($dir.Name).csproj"
        if (-not (Test-Path $csproj) -or -not (Test-Path (Join-Path $dir.FullName "$($dir.Name).nuspec"))) { continue }
        [xml]$xml = Get-Content $csproj -Raw
        $groups = @($xml.Project.PropertyGroup)
        $version = $groups | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1
        $assembly = $groups | ForEach-Object { $_.AssemblyName } | Where-Object { $_ } | Select-Object -First 1
        [pscustomobject]@{
            Name         = $dir.Name
            Project      = $csproj
            Version      = $version
            AssemblyName = $assembly
            Dll          = Join-Path $dir.FullName "bin\Release\net48\$assembly.dll"
        }
    })

    $names = @($Name | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    if ($names.Count -eq 0) { return $all }
    foreach ($n in $names) {
        $match = $all | Where-Object { $_.Name -eq $n }
        if (-not $match) { throw "Unknown tool '$n'. Tools: $(($all | ForEach-Object Name) -join ', ')" }
        $match
    }
}
