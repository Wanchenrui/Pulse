#requires -Version 7.4
[CmdletBinding()]
param(
    [string]$Candidate,
    [string]$OutRoot,
    [ValidateRange(1,10)][double]$MaxP99Ms=1.5
)
$ErrorActionPreference='Stop'
$root=[IO.Path]::GetFullPath("$PSScriptRoot\..\..")
if(!$Candidate){$Candidate=Join-Path $root '.build\pulse-candidate\Pulse.exe'}
if(!$OutRoot){$OutRoot=Join-Path $root '.build'}
$exe=Get-Item -LiteralPath $Candidate
if($exe.PSIsContainer -or $exe.Name -ne 'Pulse.exe' -or (Test-Path -LiteralPath "$($exe.DirectoryName)\Pulse.dll")){throw 'Supply a NativeAOT Pulse.exe path.'}
$guard=$null
foreach($name in 'Local\PulseDesktop4.Soak','Local\PulseDesktop4.Hud.Soak'){
    if([Threading.Mutex]::TryOpenExisting($name,[ref]$guard)){
        $guard.Dispose()
        throw 'A soak session is already running.'
    }
}
$dir=[IO.Path]::GetFullPath((Join-Path $OutRoot ('soak-'+[Guid]::NewGuid().ToString('N'))))
$data=Join-Path $dir 'soak-data'
[IO.Directory]::CreateDirectory($data)|Out-Null
# Keep both isolated test processes distinct from the installed command-line entry point.
$trial=Join-Path $dir 'Pulse.Soak.exe'
Copy-Item -LiteralPath $exe.FullName -Destination $trial
Copy-Item -LiteralPath (Join-Path $exe.DirectoryName 'themes') -Destination $dir -Recurse
[IO.File]::WriteAllText("$data\layout.json",'{"lite":false,"monitor":0,"direct":"","proxy":"","brain":{"dryRun":true}}')
$hash=(Get-FileHash -LiteralPath $trial).Hash
Write-Host "Testing $hash in $dir"
$elapsed=[Diagnostics.Stopwatch]::StartNew()
$p=Start-Process -FilePath $trial -WorkingDirectory $dir -ArgumentList '--test --soak --via-explorer' -WindowStyle Hidden -PassThru
try{
    while(!$p.WaitForExit(15000)){
        if($elapsed.Elapsed.TotalSeconds -gt 1900){throw 'Timed out. Check whether the machine slept or the session was locked.'}
        $watch=@()
        foreach($proc in Get-Process -Name 'Pulse.Soak' -ErrorAction SilentlyContinue){
            try{
                if($proc.Path -ne $trial){continue}
                $watch+=[pscustomobject]@{elapsed=[int]$elapsed.Elapsed.TotalSeconds;id=$proc.Id;
                    component=if($p.Id -eq $proc.Id){'producer'}else{'hud'};seconds=$proc.TotalProcessorTime.TotalSeconds;
                    kernel=$proc.PrivilegedProcessorTime.TotalSeconds;handles=$proc.HandleCount;
                    privateBytes=$proc.PrivateMemorySize64;workingSet=$proc.WorkingSet64}
            }finally{$proc.Dispose()}
        }
        if($watch.Count){$watch|Export-Csv -LiteralPath "$dir\resources.csv" -Append}
    }
    if($p.ExitCode -ne 0){throw "Soak process returned $($p.ExitCode)."}
}finally{
    if(!$p.HasExited -and $p.Path -eq $trial){
        Start-Process -FilePath $trial -ArgumentList '--test --soak --exit' -WindowStyle Hidden -Wait
        if(!$p.WaitForExit(24000)){Write-Warning 'Test instance did not exit. It has not been forcibly stopped.'}
    }
    $p.Dispose()
}
$elapsed.Stop()
$rows=Import-Csv -LiteralPath "$data\fast.csv"
if($rows.Count -lt 1){throw 'Fast-loop measurements missing.'}
[double[]]$work=$rows.work_ms
[double[]]$intervals=$rows.interval_ms
[Array]::Sort($work)
[Array]::Sort($intervals)
$p99=[int][Math]::Ceiling(.99*$work.Length)-1
$values=@{}
foreach($line in Get-Content -LiteralPath "$data\runtime.txt"){
    $item=$line.Split('=',2)
    if($item.Count -eq 2){$values[$item[0]]=$item[1]}
}
$result=[ordered]@{
    version=$values.Version;sha256=$hash;seconds=$elapsed.Elapsed.TotalSeconds;
    samples=[int]$values.Samples;fastTicks=$work.Length;workP99Ms=$work[$p99];workPeakMs=$work[-1];
    intervalP99Ms=$intervals[$p99];intervalPeakMs=$intervals[-1];lateTicks=[int]$values.FastLate;
    steadyAllocBytes=[long]$values.FastSteadyB;draws=[long]$values.Draws;backend=$values.ETW;
    lite=$values.Lite;fallback=$values.GraphicsFallback;dryRun=$values.DryRun;pending=$values.Pending;error=$values.LastError
}
$issues=@()
if($result.seconds -lt 1800 -or $work.Length -lt 17000 -or $result.samples -lt 1700){$issues+='duration or sample count'}
if($work[$p99] -ge $MaxP99Ms -or $intervals[$p99] -ge 150){$issues+='fast loop latency'}
if($values.Lite -ne 'False' -or $values.GraphicsFallback -ne 'False'){$issues+='render mode'}
if($values.DryRun -ne 'True' -or $values.Pending -ne '0' -or $values.Leases -ne '0'){$issues+='scheduling state'}
if(!$values.ContainsKey('LastError') -or $values.LastError -or (Test-Path -LiteralPath "$data\errors.log")){$issues+='runtime diagnostics'}
$result['issues']=$issues
$result|ConvertTo-Json|Set-Content -LiteralPath "$dir\summary.json"
[pscustomobject]$result
if($issues.Count){throw "Soak did not pass ($($issues -join ', ')). See $dir."}
Write-Host "PASS 30-minute offscreen soak. Raw records and summary in $dir."
