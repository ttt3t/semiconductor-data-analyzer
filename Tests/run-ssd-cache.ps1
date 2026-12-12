$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$probe = Join-Path $repo 'bin/SsdCacheProbe'
New-Item -ItemType Directory -Path $probe -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'SsdCacheProbe.cs.txt') -Destination (Join-Path $probe 'Program.cs') -Force
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><NuGetAudit>false</NuGetAudit></PropertyGroup>
  <ItemGroup>
    <Compile Include="../../Models/*.cs" Exclude="../../Models/WaferDie.cs;../../Models/WaferMapPage.cs" />
    <Compile Include="../../Services/*.cs" Exclude="../../Services/HeatmapScale.cs;../../Services/IdleMemoryReclaimer.cs;../../Services/XlsxReportService.cs;../../Services/WindowLayoutPersistence.cs;../../Services/ManagementReportService.cs;../../Services/LayoutSettings.cs;../../Services/ManagementTrendService.cs;../../Services/MarkdownDocumentService.cs;../../Services/BinPalette.cs;../../Services/MapDataService.cs;../../Services/CumulativeMapService.cs;../../Services/ManagementAnalytics.cs;../../Services/TriStateGridSorting.cs;../../Services/IndependentWindow.cs" />
    <PackageReference Include="ClosedXML" Version="0.105.1" />
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath (Join-Path $probe 'Probe.csproj') -Encoding utf8
dotnet run --project (Join-Path $probe 'Probe.csproj') -c Release -- $probe
if ($LASTEXITCODE -ne 0) { throw "SSD cache probe failed ($LASTEXITCODE)" }
