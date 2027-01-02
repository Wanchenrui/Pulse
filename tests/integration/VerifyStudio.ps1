[CmdletBinding()]
param(
    [string]$Candidate,
    [switch]$Fixture,
    [switch]$VisualMatrix,
    [switch]$BrowserZoom,
    [switch]$Accessibility,
    [string]$WorkRoot,
    [string]$Dotnet='dotnet',
    [string]$OfflineFeed,
    [ValidateRange(6,180)][int]$MeasureSeconds=6,
    [switch]$AllowActiveGame,
    [switch]$SkipMaterials
)
$ErrorActionPreference='Stop'
$root=[IO.Path]::GetFullPath("$PSScriptRoot\..\..")
if(!$WorkRoot){$WorkRoot=Join-Path $root '.build'}
if($Candidate -and $Fixture){throw 'Use either -Fixture or -Candidate, not both.'}
$suites=@(@($VisualMatrix,$Accessibility,$BrowserZoom) | Where-Object {$_})
if($suites.Count -and !$Fixture){throw 'Visual, zoom and accessibility tests are for synthetic fixture data only.'}
if($suites.Count -gt 1){throw 'Use a separate fixture run for each browser suite.'}
$dir=[IO.Path]::GetFullPath((Join-Path $WorkRoot ('studio-'+[Guid]::NewGuid().ToString('N'))))
$folder=Join-Path $dir 'test-data'
New-Item -ItemType Directory -Path $folder -Force | Out-Null
$node=(Get-Command node.exe -ErrorAction Stop).Source
& $node -e "require.resolve('playwright')"
if($LASTEXITCODE -ne 0){throw 'Install Playwright for Node or set NODE_PATH to its module directory.'}
if($Accessibility){
    & $node -e "require.resolve('@axe-core/playwright')"
    if($LASTEXITCODE -ne 0){throw 'Install @axe-core/playwright or set NODE_PATH to its module directory.'}
}
$flags='--test --offscreen --open'
$browserArgs=@($dir,"--measure=$MeasureSeconds")
$run=$null
if($Fixture){
    # Synthetic parent. It links the production service but cannot touch a real task or updater.
    $extra=@()
    if($OfflineFeed){$extra=@('--source',$OfflineFeed)}
    & $Dotnet build "$root\tests\studio\StudioFixture.csproj" -c Release "-p:BaseIntermediateOutputPath=$dir\obj/" "-p:BaseOutputPath=$dir\bin/" -o $dir @extra
    if($LASTEXITCODE -ne 0){throw 'Failed to build the isolated test fixture.'}
    $test=Join-Path $dir 'StudioFixture.exe'
    $flags='--fixture'
    $browserArgs+='--fixture'
}else{
    # A copied candidate runs the separated daemon, HUD and Studio in .Test mode.
    # Refuse to interact with someone else's .Test session.
    $mutex=$null
    foreach($name in 'Local\PulseDesktop4.Test','Local\PulseDesktop4.Hud.Test'){
        if([Threading.Mutex]::TryOpenExisting($name,[ref]$mutex)){
            $mutex.Dispose()
            throw 'Another .Test session is already running. Leave it alone.'
        }
    }
    if($Candidate){
        $exe=(Get-Item -LiteralPath $Candidate -ErrorAction Stop).FullName
    }else{
        $exe=Join-Path $root 'dist\Pulse.exe'
        if((Get-FileHash -LiteralPath $exe).Hash -ne (Get-Content -LiteralPath "$root\release.sha256" -Raw).Trim()){throw 'Release hash mismatch.'}
    }
    # Use the very same binary under an unambiguous test process name.
    # Like Pulse.Soak, this does not request a handoff from a production copy.
    $test=Join-Path $dir 'Pulse.StudioTest.exe'
    Copy-Item -LiteralPath $exe -Destination $test
    $themes=Join-Path (Split-Path $exe -Parent) 'themes'
    if(Test-Path -LiteralPath $themes){Copy-Item -LiteralPath $themes -Destination $dir -Recurse}
    # A known game history for the replay test. No personal logs or game are required.
    $time=[DateTimeOffset]::Now.AddDays(-1)
    $time=$time.AddHours(12-$time.Hour)
    $stamp=$time.ToString('yyyyMMdd')
    $lines=[Collections.Generic.List[string]]::new()
    $lines.Add('Time,Scene,Alert,Source,fps,low,p99,spikes,hz,cpu,cpuTemp,gpu,gpuTemp,dpc,disk1Ms,disk2Ms,gameForeground')
    for($i=0;$i -lt 120;$i++){
        $lines.Add((@($time.ToString('o'),'Competitive',0,'前台提交',(210+$i%23),(135+$i%19),(6+($i%7)),($i%2),240,(22+$i%12),52,48,50,'0.2','0.3','0.4',1) -join ','))
        $time=$time.AddSeconds(5)
    }
    $lines|Set-Content -LiteralPath "$folder\hardware-$stamp.csv" -Encoding UTF8
}
function Wait-PulseController([bool]$Open){
    for($i=0;$i -lt 160;$i++){
        if((Test-Path -LiteralPath "$folder\test-url") -eq $Open){return}
        if($Open -and $run.HasExited){throw "Test session exited with code $($run.ExitCode)."}
        Start-Sleep -Milliseconds 125
    }
    throw "Studio did not enter the expected state. Check $folder."
}
try{
    Write-Host "Independent test results $dir"
    $run=Start-Process -WindowStyle Hidden -WorkingDirectory $dir -FilePath $test -ArgumentList $flags -PassThru
    Wait-PulseController $true
    if(!$Fixture){
        for($i=0;$i -lt 90;$i++){
            if(Test-Path -LiteralPath "$folder\status.json"){break}
            Start-Sleep -Milliseconds 200
        }
        $state=Get-Content -LiteralPath "$folder\status.json" -Raw -Encoding UTF8 | ConvertFrom-Json
        if($state.locked -or ($state.gamePresent -and !$AllowActiveGame)){throw 'Use the offline fixture or wait for an unlocked, idle desktop.'}
    }
    $driver=if($VisualMatrix){'StudioMatrix.cjs'}elseif($Accessibility){'StudioAccessibility.cjs'}elseif($BrowserZoom){'StudioZoom.cjs'}else{'Studio.cjs'}
    & $node (Join-Path $PSScriptRoot $driver) @browserArgs | Tee-Object -FilePath "$dir\studio.txt"
    if($LASTEXITCODE -ne 0){throw 'Studio checks failed.'}
    $elapsed=[Diagnostics.Stopwatch]::StartNew()
    Wait-PulseController $false
    $elapsed.Stop()
    Write-Host "Controller shutdown observed $($elapsed.ElapsedMilliseconds) ms after browser exit."
    if(Test-Path -LiteralPath "$folder\errors.log"){throw 'Unexpected errors. Check errors.log.'}
    Write-Host 'PASS on-demand controller closed after the page exited.'
}finally{
    if($run){
        if(!$run.HasExited -and $run.Path -eq $test){
            if(!$Fixture){
                $exit=Start-Process -WindowStyle Hidden -WorkingDirectory $dir -FilePath $test -ArgumentList '--test --offscreen --exit' -PassThru -Wait
                if($exit.ExitCode -ne 0){Write-Warning "Test exit returned $($exit.ExitCode)."}
            }elseif(Test-Path -LiteralPath "$folder\test-url"){
                [IO.File]::WriteAllText("$folder\fixture-stop","stop")
            }
            if(!$run.WaitForExit(18000)){throw 'No clean shutdown within 18 seconds.'}
        }
        $run.Dispose()
    }
}
