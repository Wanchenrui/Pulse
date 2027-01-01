param(
    [string]$SourceRoot,
    [string]$ToolRoot = $env:PULSE_TOOL_ROOT,
    [string]$OutDir,
    [ValidateRange(1, 12000)][int]$Trials = 1200
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath("$PSScriptRoot\..\..")
if (!$SourceRoot) { $SourceRoot = $root }
$source = (Resolve-Path -LiteralPath $SourceRoot).Path
$project = [xml](Get-Content -LiteralPath "$source\Pulse.csproj" -Encoding UTF8 -Raw)
$version = $project.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
if ($version -notmatch '^(4\.2\.0|4\.3\.\d+)$') { throw 'Expected a trusted Pulse 4.2.0 or 4.3 source tree.' }
$reference = $version -eq '4.2.0'
$out = if ($OutDir) { [IO.Path]::GetFullPath($OutDir) } else { "$root\.build\frame-replay" }
$here = [IO.Path]::Combine($out, $version)
foreach ($dir in $out, $here) {
    if ((Test-Path -LiteralPath "$dir\data") -or (Test-Path -LiteralPath "$dir\Pulse.exe")) {
        throw 'Choose an output folder outside the installation.'
    }
}

$saved = @{}
foreach ($key in 'PATH','DOTNET_ROOT','NUGET_PACKAGES','DOTNET_CLI_HOME','DOTNET_CLI_TELEMETRY_OPTOUT',
    'DOTNET_GENERATE_ASPNET_CERTIFICATE','DOTNET_NOLOGO') {
    $saved[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
}
try {
    $feed = @()
    if ($ToolRoot) {
        $tools = (Resolve-Path -LiteralPath $ToolRoot).Path
        $dotnet = "$tools\dotnet\dotnet.exe"
        $env:DOTNET_ROOT = "$tools\dotnet"
        $env:PATH = "$env:DOTNET_ROOT;$env:PATH"
        $env:NUGET_PACKAGES = "$tools\packages"
        $feed = @('--source', "$tools\feed")
    } else {
        $dotnet = (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    }
    New-Item -ItemType Directory -Path $here -Force | Out-Null
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = '0'
    $env:DOTNET_NOLOGO = '1'
    $env:DOTNET_CLI_HOME = $here
    $build = @(
        'build', "$PSScriptRoot\FrameReplay.csproj", '--no-incremental', '-c', 'Release', '-r', 'win-x64',
        '-p:UseSharedCompilation=false', '-p:SelfContained=false', "-p:Reference420=$reference",
        "-p:PulseSource=$source\src", "-p:BaseIntermediateOutputPath=$here\obj/", "-p:BaseOutputPath=$here\bin/"
    )
    & $dotnet @build @feed
    if ($LASTEXITCODE -ne 0) { throw "Build failed for $version" }
    $rows = & $dotnet "$here\bin\Release\net8.0\win-x64\FrameReplay.dll" $Trials
    if ($LASTEXITCODE -ne 0) { $rows; throw "Frame replay failed for $version" }
    $counts = $rows | ConvertFrom-Csv
    if ($counts.Count -ne 14 -or ($counts | Measure-Object -Property trials -Sum).Sum -ne (14 * $Trials)) {
        throw "Incomplete frame replay for $version"
    }
    $path = "$here\frames-$Trials.csv"
    $rows | Set-Content -LiteralPath $path -Encoding UTF8
    Write-Output "Pulse $version, $($Trials * 14) synthetic trials in $path"
} finally {
    foreach ($item in $saved.Keys) { [Environment]::SetEnvironmentVariable($item, $saved[$item], 'Process') }
}
