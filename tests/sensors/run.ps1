param(
    [switch] $Live,
    [switch] $Load,
    [switch] $FullGpu,
    [switch] $RequireEtw,
    [string] $ToolRoot = $env:PULSE_TOOL_ROOT,
    [ValidateRange(0, 3600)] [int] $Seconds = 0,
    [ValidateRange(0, 1800)] [int] $CompareEngines = 0,
    [string] $OutDir
)
$ErrorActionPreference = 'Stop'
$pulseRoot = [IO.Path]::GetFullPath("$PSScriptRoot\..\..")
$tools = $ToolRoot
$run = if ($OutDir) { [IO.Path]::GetFullPath($OutDir) } else { Join-Path $pulseRoot '.build\sensors-validation' }
$dotnet = "$tools\dotnet\dotnet.exe"
$options = @()
$before = @{}
foreach ($k in 'PATH','LIB','DOTNET_ROOT','NUGET_PACKAGES','DOTNET_CLI_HOME','DOTNET_NOLOGO','DOTNET_CLI_TELEMETRY_OPTOUT','DOTNET_GENERATE_ASPNET_CERTIFICATE') {
    $before[$k] = [Environment]::GetEnvironmentVariable($k,'Process')
}
try {
    if ($tools) {
    if (-not (Test-Path -LiteralPath $dotnet)) {
        throw "Offline .NET 8 NativeAOT toolchain not found at $dotnet (refusing to fall back to system dotnet)."
    }
    $env:DOTNET_ROOT = "$tools\dotnet"
    $env:NUGET_PACKAGES = "$tools\packages"
    $vc = (Get-ChildItem -LiteralPath "$tools\vc\Contents\VC\Tools\MSVC" -Directory | Select-Object -First 1).FullName
    $env:PATH = "$env:DOTNET_ROOT;$vc\bin\Hostx64\x64;$env:PATH"
    # NativeAOT uses cmd to run the linker. Follow the build and brain test
    # scripts when a long inherited PATH would hide the local MSVC tools.
    if ($env:PATH.Length -gt 8100) {
        $env:PATH = "$env:DOTNET_ROOT;$vc\bin\Hostx64\x64;$env:SystemRoot\System32;$env:SystemRoot"
    }
    $env:LIB = "$vc\lib\x64;$tools\winlib\c\um\x64;$tools\winlib\c\ucrt\x64"
    $options = @('-p:IlcUseEnvironmentalTools=true','--source',"$tools\feed")
    } else {
        $dotnet=(Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    }
    $env:DOTNET_CLI_HOME = $run
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = '0'
    $env:DOTNET_NOLOGO = '1'
    New-Item -ItemType Directory -Force -Path $run | Out-Null
    # Reuse the real ETW subscriber under a unique name, never stopping an existing trace.
    $original = [IO.File]::ReadAllText("$PSScriptRoot\..\..\src\Frames.cs")
    $check = $original.Replace('"Pulse4.Present."','"Pulse.SensorCheck."+Environment.ProcessId+"."')
    if ($check -eq $original) { throw "Check the isolated session name before testing." }
    [IO.File]::WriteAllText("$run\CheckFrames.cs", $check, [Text.UTF8Encoding]::new($false))
    & $dotnet publish "$PSScriptRoot\SensorTests.csproj" -c Release -r win-x64 -o "$run\native" "-p:BaseIntermediateOutputPath=$run\obj/" "-p:BaseOutputPath=$run\bin/" "-p:TestFrames=$run\CheckFrames.cs" @options
    if ($LASTEXITCODE -ne 0) { throw 'Sensor test build failed' }
    $exe = "$run\native\SensorTests.exe"
    & $exe | Tee-Object -FilePath "$run\checks.txt"
    if ($LASTEXITCODE -ne 0) { throw 'Sensor invariants failed' }
    if ($CompareEngines -gt 0) {
        & $exe --compare-engines $CompareEngines | Tee-Object -FilePath "$run\engines.txt"
        if ($LASTEXITCODE -ne 0) { throw 'GPU Engine comparison failed' }
    }
    if ($Live -or $RequireEtw -or $Load -or $FullGpu -or $Seconds -gt 0) {
        $length = [Math]::Max(22,$Seconds)
        $arguments = @('--live', $length)
        if ($RequireEtw) { $arguments += '--require-etw' }
        if ($Load) { $arguments += '--load' }
        if ($FullGpu) { $arguments += '--nvml' }
        & $exe @arguments | Tee-Object -FilePath "$run\live.txt"
        if ($LASTEXITCODE -ne 0) { throw 'Live sensor checks failed' }
    }
    Write-Output "Checks saved to $run"
}
finally {
    foreach ($item in $before.GetEnumerator()) {
        [Environment]::SetEnvironmentVariable($item.Key,$item.Value,'Process')
    }
}
