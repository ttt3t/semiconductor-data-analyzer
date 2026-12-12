param(
    [ValidateRange(100, 7800000)][int]$Rows = 50000,
    [ValidateRange(16, 10000)][int]$Tests = 128,
    [ValidateRange(1, 100)][int]$Repeat = 3,
    [ValidateSet('memory','ssd','points','management-memory','management-ssd','management-ft-memory','management-ft-ssd')]
    [string[]]$Modes = @('memory','ssd','points','management-memory','management-ssd','management-ft-memory','management-ft-ssd'),
    [string]$Baseline = 'V2.1.9',
    [switch]$SplitSiteNames,
    [switch]$MultiResult,
    [switch]$BaselineOnly
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$run = Join-Path $repo ("bin/PerformanceProbe/" + [Guid]::NewGuid().ToString('N'))
$archive = Join-Path $run 'baseline.zip'
$old = Join-Path $run 'source'
New-Item -Path $run -ItemType Directory -Force | Out-Null
git -C $repo archive --format=zip --output=$archive $Baseline Models Services Controls/ScatterRaster.cs
if ($LASTEXITCODE) { throw 'Cannot read the requested baseline' }
Expand-Archive -LiteralPath $archive -DestinationPath $old

function Build-PerformanceProbe([string]$Label, [string]$Source, [string]$Symbols) {
    $dir = Join-Path $run $Label
    New-Item -Path $dir -ItemType Directory -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'PerformanceProbe.cs.txt') -Destination (Join-Path $dir 'Program.cs')
    $basePath = [System.Security.SecurityElement]::Escape($Source)
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><NuGetAudit>false</NuGetAudit>
    <DefineConstants>$Symbols</DefineConstants>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="$basePath/Controls/ScatterRaster.cs" />
    <Compile Include="$basePath/Models/*.cs" Exclude="$basePath/Models/WaferDie.cs;$basePath/Models/WaferMapPage.cs" />
    <Compile Include="$basePath/Services/*.cs" Exclude="$basePath/Services/HeatmapScale.cs;$basePath/Services/IdleMemoryReclaimer.cs;$basePath/Services/XlsxReportService.cs;$basePath/Services/WindowLayoutPersistence.cs;$basePath/Services/ManagementReportService.cs;$basePath/Services/LayoutSettings.cs;$basePath/Services/ManagementTrendService.cs;$basePath/Services/MarkdownDocumentService.cs;$basePath/Services/BinPalette.cs;$basePath/Services/MapDataService.cs;$basePath/Services/CumulativeMapService.cs;$basePath/Services/ManagementAnalytics.cs;$basePath/Services/TriStateGridSorting.cs;$basePath/Services/IndependentWindow.cs" />
    <PackageReference Include="ClosedXML" Version="0.105.1" />
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath (Join-Path $dir 'Probe.csproj') -Encoding utf8
    dotnet build (Join-Path $dir 'Probe.csproj') -c Release -o (Join-Path $dir 'out') --nologo -v:q
    if ($LASTEXITCODE) { throw "Build failed for $Label" }
}
Build-PerformanceProbe 'old' $old 'BASELINE'
$builds = @('old')
if (!$BaselineOnly) {
    Build-PerformanceProbe 'new' $repo ''
    $builds += 'new'
}
Write-Host "Results in $run"
$labels = if ($SplitSiteNames) { 'split' } else { 'common' }
if ($MultiResult) { $labels += '-mpr' }
dotnet (Join-Path $run 'old/out/Probe.dll') $run generate $Rows $Tests $labels
if ($LASTEXITCODE) { throw 'Failed to generate test data' }
$results = Join-Path $run 'results.jsonl'
for ($i=1; $i -le $Repeat; $i++) {
    if ($i % 2 -eq 0) { [array]::Reverse($builds) }
    foreach ($mode in $Modes) {
        foreach ($build in $builds) {
            $result = dotnet (Join-Path $run "$build/out/Probe.dll") $run $mode $Rows $Tests $build $i $labels
            if ($LASTEXITCODE) { throw "Probe failed for $build $mode" }
            $result | Add-Content -LiteralPath $results -Encoding utf8
            Write-Host $result
        }
    }
    if ($i % 2 -eq 0) { [array]::Reverse($builds) }
}
$all = Get-Content -LiteralPath $results -Encoding utf8 | ForEach-Object { $_ | ConvertFrom-Json }
foreach ($group in @($all | Group-Object { $_.Mode -replace '(memory|ssd)$','analysis' })) {
    if (@($group.Group.Digest | Select-Object -Unique).Count -ne 1) { throw "Output mismatch for $($group.Name)" }
}
Write-Host "Verified matching results across modes and builds. $results"
