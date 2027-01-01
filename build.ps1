[CmdletBinding()]
param(
    [string]$ToolRoot=$env:PULSE_TOOL_ROOT,
    [string]$OutDir,
    [switch]$Jit,
    [switch]$UpdateTest,
    [switch]$Release
)
$ErrorActionPreference='Stop'
$buildRoot=Join-Path $PSScriptRoot '.build'
if(!$OutDir){$OutDir=if($Release){Join-Path $PSScriptRoot 'dist'}elseif($Jit){Join-Path $buildRoot 'jit'}else{Join-Path $buildRoot 'pulse-candidate'}}
$OutDir=[IO.Path]::GetFullPath($OutDir)
$bin=Join-Path $OutDir 'Pulse.exe'
if(Test-Path -LiteralPath (Join-Path $OutDir 'data')){throw 'Choose a clean staging folder. Do not publish over an installation.'}
if($Release -and (Test-Path -LiteralPath "$PSScriptRoot\release.sha256")){throw 'The installed release is sealed. Build to a staging folder.'}
$subdir=if($UpdateTest){'upgrade-build'}elseif($Jit){'jit-build'}else{'native-build'}
$envNames=@('PATH','LIB','DOTNET_ROOT','DOTNET_CLI_TELEMETRY_OPTOUT','DOTNET_GENERATE_ASPNET_CERTIFICATE','DOTNET_CLI_HOME','DOTNET_NOLOGO','NUGET_PACKAGES')
$original=@{}
foreach($k in $envNames){$original[$k]=[Environment]::GetEnvironmentVariable($k)}
try{
    $env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE='0'
    $env:DOTNET_CLI_HOME=$buildRoot
    $env:DOTNET_NOLOGO='1'
    $extra=@()
    if($ToolRoot){
        $ToolRoot=(Resolve-Path -LiteralPath $ToolRoot).Path
        $env:DOTNET_ROOT="$ToolRoot\dotnet"
        $dotnet="$ToolRoot\dotnet\dotnet.exe"
        $env:NUGET_PACKAGES="$ToolRoot\packages"
        $vc=(Get-ChildItem -LiteralPath "$ToolRoot\vc\Contents\VC\Tools\MSVC" -Directory | Sort-Object Name -Descending | Select-Object -First 1).FullName
        $env:PATH="$env:DOTNET_ROOT;$vc\bin\Hostx64\x64;$env:PATH"
        # cmd.exe drops an inherited PATH above 8191 characters. NativeAOT
        # dispatches link.exe through cmd.exe even when PowerShell found it.
        if($env:PATH.Length -gt 8100){
            $env:PATH="$env:DOTNET_ROOT;$vc\bin\Hostx64\x64;$env:SystemRoot\System32;$env:SystemRoot"
        }
        $env:LIB="$vc\lib\x64;$ToolRoot\winlib\c\um\x64;$ToolRoot\winlib\c\ucrt\x64"
        $extra=@('-p:IlcUseEnvironmentalTools=true','--source',"$ToolRoot\feed")
    }else{
        $dotnet=(Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
        if(!(& $dotnet --list-sdks)){throw 'Install a .NET 8 SDK and the Visual Studio C++ desktop build tools.'}
    }
    if($UpdateTest){
        if($Jit -or $Release){throw 'Update testing must use a separate native output.'}
        $extra+=@('-p:Version=3.99.0','-p:DefineConstants=PULSE_UPDATE_TEST')
    }
    $aot=if($Jit){'false'}else{'true'}
    & $dotnet publish "$PSScriptRoot\Pulse.csproj" -c Release -r win-x64 -o $OutDir "-p:PublishAot=$aot" "-p:SelfContained=$aot" "-p:BaseIntermediateOutputPath=$buildRoot\$subdir\obj/" "-p:BaseOutputPath=$buildRoot\$subdir\bin/" "-p:PathMap=$PSScriptRoot=/_/Pulse" @extra
    if($LASTEXITCODE -ne 0){throw 'Pulse build failed'}
    Get-FileHash -LiteralPath $bin -Algorithm SHA256
}finally{
    foreach($k in $envNames){[Environment]::SetEnvironmentVariable($k,$original[$k])}
}
