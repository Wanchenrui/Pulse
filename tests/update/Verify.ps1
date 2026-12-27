#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Client,
    [string]$Package,
    [string]$Expected,
    [ValidateSet('upgrade','rollback','archive','manifest','public')][string[]]$Cases=@('upgrade','rollback','archive','manifest')
)
$ErrorActionPreference='Stop'
$root=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$clientPath=(Resolve-Path -LiteralPath $Client).Path
if((Get-Item -LiteralPath "$clientPath\Pulse.exe").VersionInfo.FileVersion -ne '3.99.0.0'){throw 'Use a disposable build from build.ps1 -UpdateTest.'}
if(!$Expected){$Expected=([xml](Get-Content -LiteralPath "$root\Pulse.csproj" -Raw)).Project.PropertyGroup.Version}
function Test-OwnPulse {
    param([string]$Path)
    foreach($proc in Get-Process -Name Pulse -ErrorAction SilentlyContinue){
        try{if($proc.Path -eq $Path){return $true}}finally{$proc.Dispose()}
    }
    return $false
}
foreach($kind in $Cases){
    $guard=$null
    foreach($name in 'Local\PulseDesktop4.Test','Local\PulseDesktop4.Hud.Test'){
        if([Threading.Mutex]::TryOpenExisting($name,[ref]$guard)){
            $guard.Dispose()
            throw 'Another isolated Pulse test is running.'
        }
    }
    $id=[Guid]::NewGuid().ToString('N')
    $install=Join-Path $root ('.build\verify-update\'+$kind+'-'+$id)
    $data=Join-Path $install 'test-data'
    $fixture=Join-Path $data 'fixture'
    [IO.Directory]::CreateDirectory($fixture)|Out-Null
    $exe=Join-Path $install 'Pulse.exe'
    Copy-Item -LiteralPath "$clientPath\Pulse.exe" -Destination $exe
    Copy-Item -LiteralPath "$clientPath\themes" -Destination $install -Recurse
    [IO.File]::WriteAllText("$install\README.md","original $id")
    [IO.File]::WriteAllText("$data\keep.txt",$id)
    [IO.File]::WriteAllText("$data\layout.json",'{"revision":138,"dock":"top","monitor":0,"brain":{"dryRun":true}}')
    $config=(Get-FileHash -LiteralPath "$data\layout.json").Hash
    $old=(Get-FileHash -LiteralPath $exe).Hash
    if($kind -ne 'public'){
        $source=(Resolve-Path -LiteralPath $Package).Path
        $name="Pulse-v$Expected-win-x64.zip"
        foreach($file in @('Pulse-update.json',$name)){Copy-Item -LiteralPath (Join-Path $source $file) -Destination $fixture}
        if(Test-Path -LiteralPath "$source\test-public.der"){Copy-Item -LiteralPath "$source\test-public.der" -Destination $fixture}
        if($kind -in 'manifest','archive'){
            $target=if($kind -eq 'manifest'){"$fixture\Pulse-update.json"}else{"$fixture\$name"}
            $bad=[IO.File]::ReadAllBytes($target)
            $offset=if($kind -eq 'manifest'){$bad.Length-18}else{1093}
            $bad[$offset]=if($bad[$offset] -eq 65){66}else{65}
            [IO.File]::WriteAllBytes($target,$bad)
        }
        if($kind -eq 'rollback'){[IO.File]::WriteAllText("$fixture\fail-after-launch",'1')}
    }
    [IO.File]::WriteAllText("$data\run-update",'1')
    $start=[Diagnostics.Stopwatch]::StartNew()
    Write-Host "Running $kind in $install"
    # No production namespace, real settings, remote controls or scheduled tasks are used.
    $proc=Start-Process -FilePath $exe -ArgumentList '--test --offscreen' -WindowStyle Hidden -PassThru
    try{
        $path=if($kind -in 'archive','manifest'){"$data\test-update.json"}else{"$data\update-result.txt"}
        while(!(Test-Path -LiteralPath $path)){
            if($start.Elapsed.TotalSeconds -gt $(if($kind -eq 'public'){3800}else{100}) -or (Test-Path -LiteralPath "$data\test-update.json")){
                if(Test-Path -LiteralPath "$data\test-update.json"){Get-Content -LiteralPath "$data\test-update.json"}
                Get-ChildItem -LiteralPath $install -Recurse -Filter 'update.log'|ForEach-Object {Get-Content -LiteralPath $_.FullName}
                throw "Missing $kind result"
            }
            Start-Sleep -Milliseconds 200
        }
        Start-Sleep -Milliseconds 300
        $result=Get-Content -LiteralPath $path -Raw
        if((Get-Content -LiteralPath "$data\keep.txt" -Raw) -ne $id -or (Get-FileHash -LiteralPath "$data\layout.json").Hash -ne $config){throw 'Application data changed'}
        if(!(Test-OwnPulse $exe)){throw 'No matching running process'}
        $updated=$kind -in 'upgrade','public'
        $new=(Get-FileHash -LiteralPath $exe).Hash
        $runtime=Get-Content -LiteralPath "$data\runtime.txt"
        $version=if($updated){$Expected}else{'3.99.0'}
        if(($updated -eq ($old -eq $new)) -or $runtime -notcontains "Version=$version" -or $runtime -notcontains 'DryRun=True' -or $runtime -notcontains 'LastError='){throw "Version, hash or health mismatch. $result"}
        if($kind -in 'archive','manifest'){
            if(($result|ConvertFrom-Json).state -ne 'error' -or $proc.HasExited -or (Test-Path -LiteralPath "$install\.pulse-update")){throw 'Invalid update reached installer'}
        }else{
            $prior=Get-ChildItem -LiteralPath "$install\.pulse-update" -Directory | Select-Object -First 1
            if((Get-FileHash -LiteralPath "$($prior.FullName)\previous\Pulse.exe").Hash -ne $old){throw 'Old executable backup mismatch'}
            if($kind -eq 'rollback' -and ($result -notlike '*已恢复至*' -or (Get-Content -LiteralPath "$install\README.md" -Raw) -ne "original $id")){throw "Missing verified rollback. $result"}
            if($updated -and $result -notlike '*启动检查通过*'){throw "Missing health confirmation. $result"}
        }
        Write-Host ("PASS {0} {1} {2:N2}s {3}" -f $kind,$version,$start.Elapsed.TotalSeconds,$new)
    }finally{
        if(Test-OwnPulse $exe){
            Start-Process -FilePath $exe -ArgumentList '--test --exit' -WindowStyle Hidden -Wait
            $end=[DateTime]::UtcNow.AddSeconds(20)
            while((Test-OwnPulse $exe) -and [DateTime]::UtcNow -lt $end){Start-Sleep -Milliseconds 150}
            if(Test-OwnPulse $exe){throw 'Test instance has not finished'}
        }
        $proc.Dispose()
    }
}
