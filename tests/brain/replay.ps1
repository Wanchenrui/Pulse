param(
    [string]$Reference420,
    [switch]$Extended,
    [string]$ToolRoot = $env:PULSE_TOOL_ROOT,
    [string]$OutDir,
    [switch]$Cadence
)
$ErrorActionPreference = 'Stop'
if ($Cadence -and ($Reference420 -or $Extended)) { throw 'Run -Cadence separately on the current source.' }
$root = [IO.Path]::GetFullPath("$PSScriptRoot\..\..")
$here = if ($OutDir) { [IO.Path]::GetFullPath($OutDir) } else { [IO.Path]::Combine($root, '.build', 'brain-replay') }
if ((Test-Path -LiteralPath "$here\data") -or (Test-Path -LiteralPath "$here\Pulse.exe")) {
    throw 'Choose a clean output directory outside an installation.'
}
$builds = [ordered]@{}
if ($Reference420) {
    $reference = (Resolve-Path -LiteralPath $Reference420).Path
    $project = [xml](Get-Content -LiteralPath "$reference\Pulse.csproj" -Encoding UTF8 -Raw)
    if ($project.SelectSingleNode('/Project/PropertyGroup/Version').InnerText -ne '4.2.0') {
        throw 'Reference420 must point to a trusted 4.2.0 source tree.'
    }
    $builds.baseline = "$reference\src"
}
$builds.candidate = "$root\src"
$saved = @{}
foreach ($key in 'PATH','DOTNET_ROOT','NUGET_PACKAGES','DOTNET_CLI_HOME','DOTNET_CLI_TELEMETRY_OPTOUT','DOTNET_GENERATE_ASPNET_CERTIFICATE','DOTNET_NOLOGO') {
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
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = '0'
    $env:DOTNET_NOLOGO = '1'
    $env:DOTNET_CLI_HOME = $here
    New-Item -ItemType Directory -Path $here -Force | Out-Null
    foreach ($side in $builds.Keys) {
        $source = $builds[$side]
        $referenceBuild = $side -eq 'baseline'
        $argsForBuild = @(
            'build', "$PSScriptRoot\BrainTests.csproj", '--no-incremental', '-c', 'Release', '-r', 'win-x64',
            '-p:Replay=true', "-p:Reference420=$referenceBuild", "-p:PulseSource=$source",
            '-p:PublishAot=false', '-p:SelfContained=false',
            "-p:BaseIntermediateOutputPath=$here\$side\obj/", "-p:BaseOutputPath=$here\$side\bin/"
        )
        if ($Cadence) { $argsForBuild += '-p:Cadence=true' }
        & $dotnet @argsForBuild @feed
        if ($LASTEXITCODE -ne 0) { throw "Build failed for $side" }
        $options = @()
        $expected = 48000
        if ($Extended) { $options = @('--extended'); $expected = 384000 }
        $rows = & $dotnet "$here\$side\bin\Release\net8.0\win-x64\BrainTests.dll" @options
        if ($LASTEXITCODE -ne 0) { $rows; throw "Replay failed for $side" }
        $result = $rows | ConvertFrom-Csv
        if ($Cadence) {
            if ($result.Count -ne 48 -or ($result | Measure-Object -Property trials -Sum).Sum -ne 19840) {
                throw 'Incomplete cadence replay'
            }
            $rows | Set-Content -LiteralPath "$here\cadence.csv" -Encoding UTF8
            Write-Output "Cadence checks at $here\cadence.csv"
            continue
        }
        if ($result.Count -ne 24 -or ($result | Measure-Object -Property trials -Sum).Sum -ne $expected) {
            throw "Incomplete replay for $side"
        }
        $path = if ($Extended) { "$here\$side.extended.csv" } else { "$here\$side.csv" }
        $rows | Set-Content -LiteralPath $path -Encoding UTF8
        Write-Output "$expected synthetic trials in $path"
    }
} finally {
    foreach ($key in $saved.Keys) {
        [Environment]::SetEnvironmentVariable($key, $saved[$key], 'Process')
    }
}
