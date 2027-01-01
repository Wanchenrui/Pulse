param(
    [switch]$Batch,
    [switch]$IdleRestore,
    [switch]$Dispatch,
    [switch]$MemoryPriority,
    [string]$ToolRoot = $env:PULSE_TOOL_ROOT,
    [string]$OutDir
)
$ErrorActionPreference = 'Stop'
$pulseRoot = [IO.Path]::GetFullPath("$PSScriptRoot\..\..")
$here = if ($OutDir) { [IO.Path]::GetFullPath($OutDir) } else { [IO.Path]::Combine($pulseRoot, '.build', 'brain-validation') }
if (Test-Path -LiteralPath (Join-Path $here 'data')) { throw 'Choose a clean test directory outside an installation.' }
$native = @()
$oldPath = $env:PATH
$oldLib = $env:LIB
$oldRoot = $env:DOTNET_ROOT
$oldNuget = $env:NUGET_PACKAGES
$oldCli = $env:DOTNET_CLI_HOME
$oldTelemetry = $env:DOTNET_CLI_TELEMETRY_OPTOUT
$oldCert = $env:DOTNET_GENERATE_ASPNET_CERTIFICATE
$oldLogo = $env:DOTNET_NOLOGO
try {
    if ($ToolRoot) {
        $tools = (Resolve-Path -LiteralPath $ToolRoot).Path
        $dotnet = "$tools\dotnet\dotnet.exe"
        $env:DOTNET_ROOT="$tools\dotnet"
        $env:NUGET_PACKAGES="$tools\packages"
        $vc=(Get-ChildItem -LiteralPath "$tools\vc\Contents\VC\Tools\MSVC" -Directory | Sort-Object Name -Descending | Select-Object -First 1).FullName
        $env:PATH="$env:DOTNET_ROOT;$vc\bin\Hostx64\x64;$oldPath"
        # NativeAOT invokes link.exe via cmd. Keep the same long-PATH guard as build.ps1.
        if ($env:PATH.Length -gt 8100) {
            $env:PATH="$env:DOTNET_ROOT;$vc\bin\Hostx64\x64;$env:SystemRoot\System32;$env:SystemRoot"
        }
        $env:LIB="$vc\lib\x64;$tools\winlib\c\um\x64;$tools\winlib\c\ucrt\x64"
        $native=@('-p:IlcUseEnvironmentalTools=true','--source',"$tools\feed")
    } else {
        $dotnet = (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
        if (-not (& $dotnet --list-sdks)) { throw 'Install a .NET 8 SDK and the Visual Studio C++ desktop build tools.' }
    }
    $env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE='0'
    $env:DOTNET_NOLOGO='1'
    $env:DOTNET_CLI_HOME=$here
    New-Item -ItemType Directory -Path $here -Force | Out-Null
    $exe = [IO.Path]::Combine($here,'native','BrainTests.exe')
    & $dotnet publish "$PSScriptRoot\BrainTests.csproj" -c Release -r win-x64 -o "$here\native" "-p:BaseIntermediateOutputPath=$here\obj/" "-p:BaseOutputPath=$here\bin/" "-p:PathMap=$pulseRoot=/_/Pulse" @native
    if ($LASTEXITCODE -ne 0) { throw "NativeAOT test build failed" }
    & $exe | Tee-Object -FilePath "$here\checks.txt"
    if ($LASTEXITCODE -ne 0) { throw "Brain invariant test failed" }
    if ($MemoryPriority) {
        & $exe --memory-priority | Tee-Object -FilePath "$here\memory-priority.txt"
        if ($LASTEXITCODE -ne 0) { throw "Isolated memory priority test failed" }
    }
    if ($IdleRestore) {
        & $exe --idle-restore | Tee-Object -FilePath "$here\idle-restore.txt"
        if ($LASTEXITCODE -ne 0) { throw "Isolated idle priority restoration failed" }
    }
    if ($Dispatch) {
        & $exe --dispatch | Set-Content -Encoding UTF8 -LiteralPath "$here\dispatch.csv"
        if ($LASTEXITCODE -ne 0) { throw "Isolated dispatch check incomplete. Inspect dispatch.csv before use." }
        Write-Output "Dispatch measurements at $here\dispatch.csv"
    }
    if ($Batch) {
        & $exe --batch | Tee-Object -FilePath "$here\batch.txt"
        if ($LASTEXITCODE -ne 0) { throw "Isolated batch test failed" }
    }
    Write-Output "Test results at $here"
} finally {
    $env:PATH=$oldPath
    $env:LIB=$oldLib
    $env:DOTNET_ROOT=$oldRoot
    $env:NUGET_PACKAGES=$oldNuget
    $env:DOTNET_CLI_HOME=$oldCli
    $env:DOTNET_CLI_TELEMETRY_OPTOUT=$oldTelemetry
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE=$oldCert
    $env:DOTNET_NOLOGO=$oldLogo
}
