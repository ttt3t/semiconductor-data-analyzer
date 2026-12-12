#Requires -Version 7.0
param([string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$version = ([xml](Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
if (!$OutputDirectory) { $OutputDirectory = Join-Path $repo "bin/packages/V$version" }
$destination = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
$work = Join-Path $repo ('bin/pack/' + [guid]::NewGuid().ToString('N'))
$skill = Join-Path $repo 'Skills/csv-analyzer'
$skillText = [IO.File]::ReadAllText((Join-Path $skill 'SKILL.md')).Replace('](references/', '](')
if (!$skillText.Contains("version: `"$version`"")) { throw 'SKILL.md version differs from Directory.Build.props' }
$desktop = 'SemiconductorCsvAnalyzer.exe'
$cli = 'SemiconductorCsvAnalyzer.Cli.exe'
$docs = @('cli-workflows.md', 'ini-layout.md')
$names = @($desktop, $cli, '数据分析.lnk', '数据管理.lnk', 'SKILL.md') + $docs
$wsh = New-Object -ComObject WScript.Shell

foreach ($mode in @('framework-dependent', 'self-contained')) {
    $name = "SemiconductorCsvAnalyzer-V$version-win-x64-desktop-$mode"
    $stage = Join-Path $work $mode
    $package = [IO.Directory]::CreateDirectory((Join-Path $stage $name)).FullName
    $standalone = ($mode -eq 'self-contained').ToString().ToLowerInvariant()
    foreach ($exe in @($desktop, $cli)) {
        $project = if ($exe -eq $desktop) { 'SemiconductorCsvAnalyzer.csproj' } else { 'Cli/SemiconductorCsvAnalyzer.Cli.csproj' }
        $publish = Join-Path $work "$mode-$exe-publish"
        dotnet publish (Join-Path $repo $project) -c Release -r win-x64 --self-contained $standalone -o $publish `
            -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=false `
            -p:DebugType=None -p:DebugSymbols=false --nologo
        if ($LASTEXITCODE) { throw "Publish failed for $exe ($mode)" }
        $binary = Get-Item -LiteralPath (Join-Path $publish $exe)
        if ($binary.VersionInfo.FileVersion -ne "$version.0") { throw "Unexpected version of $exe" }
        Copy-Item -LiteralPath $binary.FullName -Destination $package
    }
    [IO.File]::WriteAllText((Join-Path $package 'SKILL.md'), $skillText)
    foreach ($file in $docs) {
        if (!$skillText.Contains("]($file")) { throw "Missing Skill link to $file" }
        Copy-Item -LiteralPath (Join-Path $skill "references/$file") -Destination $package
    }
    foreach ($label in @('数据分析','数据管理')) {
        # WScript.Shell uses the local ANSI code page for .lnk file names on some Windows hosts.
        $tempLink = Join-Path $package 'entry.lnk'
        $link = $wsh.CreateShortcut($tempLink)
        $link.TargetPath = Join-Path $package $desktop
        $link.Arguments = if ($label -eq '数据分析') { '--analyzer' } else { '' }
        $link.Save()
        Rename-Item -LiteralPath $tempLink -NewName "$label.lnk"
    }

    $archive = Join-Path $destination "$name.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($stage, $archive)
    $extract = Join-Path $work "verify $mode/解压测试"
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $extract)
    $unpacked = Join-Path $extract $name
    $entries = Get-ChildItem -LiteralPath $unpacked -Force
    if (@(Get-ChildItem -LiteralPath $extract -Force).Count -ne 1 -or
        (Compare-Object $names $entries.Name) -or $entries.PSIsContainer.Contains($true)) {
        throw "Archive layout differs from the seven expected files for $mode"
    }
    foreach ($label in @('数据分析','数据管理')) {
        $file = Join-Path $unpacked "$label.lnk"
        # Verify the portable Unicode relative path and argument flag after extraction.
        $bytes = [IO.File]::ReadAllBytes($file)
        $flags = [BitConverter]::ToUInt32($bytes, 20)
        $text = [Text.Encoding]::Unicode.GetString($bytes) + [Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1)
        if (($flags -band 0x88) -ne 0x88 -or !$text.Contains(".\$desktop") -or
            [bool]($flags -band 0x20) -ne ($label -eq '数据分析') -or
            $text.Contains('--analyzer') -ne ($label -eq '数据分析')) {
            throw "Incorrect relative target or arguments in $file"
        }
    }
    $help = & (Join-Path $unpacked $cli) --help
    if ($LASTEXITCODE -or !($help -match 'export-temperature')) { throw "CLI check failed for $mode" }
    Write-Host "Verified $archive"
    Write-Host "SHA256 $((Get-FileHash -LiteralPath $archive).Hash)"
}
