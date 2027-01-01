param(
    [ValidateSet('all','etw','render','shell')][string]$Suite='all',
    [ValidateRange(80,300)][int[]]$Rates=@(240,120),
    [string]$PulseRoot,
    [string]$ToolRoot,
    [string]$OutRoot,
    [switch]$Jit,
    [switch]$BuildOnly,
    [switch]$Residency,
    [switch]$Idle,
    [switch]$Previews
)
$ErrorActionPreference='Stop'
if(!$PulseRoot){$PulseRoot="$PSScriptRoot\..\.."}
$PulseRoot=(Resolve-Path -LiteralPath $PulseRoot).Path
if(!$ToolRoot){$ToolRoot=$env:PULSE_TOOL_ROOT}
if($ToolRoot){$ToolRoot=(Resolve-Path -LiteralPath $ToolRoot).Path}
if(!$OutRoot){$OutRoot=Join-Path $PulseRoot '.build\graphics\replay'}
$OutRoot=[IO.Path]::GetFullPath($OutRoot)
$run=Join-Path $OutRoot ((Get-Date -Format 'yyyyMMdd-HHmmss')+'-'+[guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Path $run | Out-Null
$utf=[Text.UTF8Encoding]::new($false)
$extra=@()
$save=@{}
foreach($key in 'PATH','LIB','DOTNET_ROOT','NUGET_PACKAGES','DOTNET_CLI_HOME','DOTNET_GENERATE_ASPNET_CERTIFICATE','DOTNET_CLI_TELEMETRY_OPTOUT','DOTNET_NOLOGO'){
    $save[$key]=[Environment]::GetEnvironmentVariable($key,'Process')
}

function Read-PulseTraceName {
    @(logman.exe query -ets | Where-Object {$_ -match '^(PersonalPerformanceBar\.FPS\.|Pulse4\.Present\.|PulseLab\.Present\.)'} | ForEach-Object {($_ -split '\s+')[0]}) -join ', '
}
function Build-PulseProbe([string]$Kind) {
    $stage=Join-Path $run $Kind
    New-Item -ItemType Directory -Path $stage | Out-Null
    Copy-Item -LiteralPath "$PSScriptRoot\GraphicsProbe.csproj" -Destination $stage
    Get-ChildItem -LiteralPath "$PSScriptRoot\$Kind" -Filter '*.cs' -File | Copy-Item -Destination $stage
    if($Kind -eq 'etw'){
        # Refuse to run against production names. Only add partial for inspection,
        # and replace only the prefix. The fixture contributes a private channel.
        $source=[IO.File]::ReadAllText("$PulseRoot\src\Frames.cs")
        $ctor='(?m)^\s*using\(var p=Process\.GetCurrentProcess\(\)\)sessionName="Pulse4\.Present\."\+p\.SessionId\+App\.Channel;'
        if([regex]::Matches($source,$ctor).Count -ne 1){throw 'Unexpected session constructor'}
        $source=$source.Replace('"Pulse4.Present."','"PulseLab.Present."')
        $source=$source.Replace('internal sealed class PresentListener:IDisposable','internal sealed partial class PresentListener:IDisposable')
        if($source.Contains('Pulse4.Present.') -or !$source.Contains('PulseLab.Present.')){throw 'Session isolation failed'}
        [IO.File]::WriteAllText("$stage\PresentListenerProbe.g.cs",$source,$utf)
    }
    Push-Location -LiteralPath $stage
    try{
        if($Jit){
            & $dotnet build GraphicsProbe.csproj -c Release "-p:PulseRoot=$PulseRoot" "-p:ProbeSuite=$Kind" @extra
        }else{
            & $dotnet publish GraphicsProbe.csproj -c Release -o dist "-p:PulseRoot=$PulseRoot" "-p:ProbeSuite=$Kind" '-p:PublishAot=true' @extra
        }
        if($LASTEXITCODE -ne 0){throw "Build failed for $Kind"}
    }finally{Pop-Location}
}
function Invoke-PulseProbe([string]$Kind,[string]$Selector){
    $stage=Join-Path $run $Kind
    if($BuildOnly){return}
    $lines=@("Date: $(Get-Date -Format o)","NativeAOT: $(!$Jit)")
    if($Kind -eq 'etw'){
        $lines+="Frames.cs SHA256: $((Get-FileHash -Algorithm SHA256 -LiteralPath "$PulseRoot\src\Frames.cs").Hash)"
        $lines+="Existing: $(Read-PulseTraceName)"
    }else{
        $sources=@("$PulseRoot\src\Graphics","$PulseRoot\themes","$PSScriptRoot\$Kind")
        if($Kind -eq 'shell'){
            $sources+=@("$PulseRoot\src\Hud","$PulseRoot\src\Shell.cs","$PulseRoot\src\Interaction.cs","$PulseRoot\src\Native.cs")
            $sources+=@("$PulseRoot\src\Catalog.cs","$PulseRoot\src\Model.cs")
        }
        foreach($file in (Get-ChildItem -LiteralPath $sources -File | Sort-Object Name)){
            $lines+="$($file.Name) SHA256: $((Get-FileHash -Algorithm SHA256 -LiteralPath $file.FullName).Hash)"
        }
    }
    Push-Location -LiteralPath $stage
    try{
        if($Jit){$result=& $dotnet .\bin\Release\net8.0\win-x64\GraphicsProbe.dll $Selector}
        else{$result=& .\dist\GraphicsProbe.exe $Selector}
        $code=$LASTEXITCODE
        $lines+=$result
        if($Kind -eq 'etw'){$lines+="Remaining: $(Read-PulseTraceName)"}
        [IO.File]::WriteAllLines("$stage\proof-$Selector.txt",[string[]]$lines,$utf)
        $lines
        if($code -ne 0){throw "Probe failed for $Kind / $Selector ($code)"}
    }finally{Pop-Location}
}
try{
    $env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE='0'
    $env:DOTNET_CLI_HOME=$OutRoot
    $env:DOTNET_NOLOGO='1'
    if($ToolRoot){
        $env:DOTNET_ROOT="$ToolRoot\dotnet"
        $dotnet="$ToolRoot\dotnet\dotnet.exe"
        $env:NUGET_PACKAGES="$ToolRoot\packages"
        $extra=@('--source',"$ToolRoot\feed")
        if(!$Jit){
            $vc=(Get-ChildItem -LiteralPath "$ToolRoot\vc\Contents\VC\Tools\MSVC" -Directory | Sort-Object Name -Descending | Select-Object -First 1).FullName
            $env:PATH="$env:DOTNET_ROOT;$vc\bin\Hostx64\x64;$env:PATH"
            # cmd.exe ignores inherited PATH values over its length limit.
            # The portable native toolchain only needs its own directories
            # and Windows. The outer finally restores the caller's PATH.
            if($env:PATH.Length -gt 8191){
                $env:PATH="$env:DOTNET_ROOT;$vc\bin\Hostx64\x64;$env:SystemRoot\System32;$env:SystemRoot"
            }
            $env:LIB="$vc\lib\x64;$ToolRoot\winlib\c\um\x64;$ToolRoot\winlib\c\ucrt\x64"
            $extra+='-p:IlcUseEnvironmentalTools=true'
        }
    }else{
        $dotnet=(Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
        if(!(& $dotnet --list-sdks)){throw 'Install the .NET 8 SDK and, for NativeAOT, the Visual Studio C++ desktop build tools.'}
    }
    if($Suite -in 'all','etw'){
        Build-PulseProbe 'etw'
        foreach($hz in $Rates){ Invoke-PulseProbe 'etw' "$hz" }
    }
    if($Suite -in 'all','render'){
        Build-PulseProbe 'render'
        $mode=if($Previews){'previews'}else{'render'}
        Invoke-PulseProbe 'render' $mode
    }
    if($Suite -in 'all','shell'){
        Build-PulseProbe 'shell'
        $mode=if($Residency){'residency'}elseif($Idle){'idle'}elseif($Previews -and $Suite -eq 'shell'){'visual'}else{'interaction'}
        Invoke-PulseProbe 'shell' $mode
    }
}finally{
    foreach($key in $save.Keys){[Environment]::SetEnvironmentVariable($key,$save[$key],'Process')}
    Write-Output "Results in $run"
}
