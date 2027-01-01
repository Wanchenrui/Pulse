[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$WorkRoot,
    [string]$ToolRoot=$env:PULSE_TOOL_ROOT,
    [switch]$Verify,
    [switch]$Endurance
)
$ErrorActionPreference='Stop'
if(!$ToolRoot){throw 'Supply the offline Pulse toolchain with -ToolRoot or PULSE_TOOL_ROOT.'}
$ToolRoot=(Resolve-Path -LiteralPath $ToolRoot).Path
$repo=(Resolve-Path -LiteralPath "$PSScriptRoot\..\..").Path
$WorkRoot=[IO.Path]::GetFullPath($WorkRoot)
if($WorkRoot -eq $repo -or $WorkRoot -match '[\\/](dist|data|test-data|demo-data)([\\/]|$)'){
    throw 'Use a separate, writable staging directory.'
}
if($Endurance){$Verify=$true}
if($Verify){$node=(Get-Command node.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source}
$dotnet="$ToolRoot\dotnet\dotnet.exe"
$vc=(Get-ChildItem -LiteralPath "$ToolRoot\vc\Contents\VC\Tools\MSVC" -Directory | Sort-Object Name -Descending | Select-Object -First 1).FullName
$project=[xml](Get-Content -LiteralPath "$repo\Pulse.csproj" -Encoding UTF8 -Raw)
$version=$project.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
$publish=Join-Path $WorkRoot 'publish'
$exe=Join-Path $publish 'Pulse.StudioDemo.exe'
$names=@('PATH','LIB','TEMP','TMP','DOTNET_ROOT','DOTNET_NOLOGO','DOTNET_CLI_HOME','DOTNET_CLI_TELEMETRY_OPTOUT','DOTNET_GENERATE_ASPNET_CERTIFICATE','NUGET_PACKAGES','NUGET_HTTP_CACHE_PATH','NUGET_PLUGINS_CACHE_PATH')
$original=@{}
foreach($key in $names){$original[$key]=[Environment]::GetEnvironmentVariable($key)}
try{
    $tmp=New-Item -ItemType Directory -Path "$WorkRoot\tmp" -Force
    $env:TEMP=$env:TMP=$tmp.FullName
    $env:DOTNET_ROOT="$ToolRoot\dotnet"
    $env:DOTNET_NOLOGO='1'
    $env:DOTNET_CLI_HOME=$WorkRoot
    $env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE='0'
    $env:NUGET_PACKAGES="$WorkRoot\packages"
    $env:NUGET_HTTP_CACHE_PATH="$WorkRoot\http-cache"
    $env:NUGET_PLUGINS_CACHE_PATH="$WorkRoot\plugin-cache"
    $env:PATH="$env:DOTNET_ROOT;$vc\bin\Hostx64\x64;$env:PATH"
    if($env:PATH.Length -gt 8100){
        $env:PATH="$env:DOTNET_ROOT;$vc\bin\Hostx64\x64;$env:SystemRoot\System32;$env:SystemRoot"
    }
    $env:LIB="$vc\lib\x64;$ToolRoot\winlib\c\um\x64;$ToolRoot\winlib\c\ucrt\x64"
    & $dotnet publish "$PSScriptRoot\StudioFixture.csproj" -c Release -r win-x64 -o $publish --source "$ToolRoot\feed" `
        '-p:StudioDemo=true' "-p:Version=$version" '-p:NuGetAudit=false' '-p:UseSharedCompilation=false' `
        '-p:IlcUseEnvironmentalTools=true' "-p:PathMap=$repo=/_/Pulse" `
        "-p:BaseIntermediateOutputPath=$WorkRoot\obj/" "-p:BaseOutputPath=$WorkRoot\bin/"
    if($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $exe -PathType Leaf)){throw 'Studio Demo build failed.'}
    if($Verify){
        $flags=@()
        if($Endurance){$flags+='--endurance'}
        & $node "$PSScriptRoot\Demo.cjs" $exe "$WorkRoot\checks" $version @flags
        if($LASTEXITCODE -ne 0){throw 'Studio Demo acceptance failed.'}
    }
    Get-FileHash -Algorithm SHA256 -LiteralPath $exe
}finally{
    foreach($key in $names){[Environment]::SetEnvironmentVariable($key,$original[$key])}
}
