param(
    [ValidatePattern('^[a-zA-Z0-9_-]{1,40}$')][string]$Label='sample',
    [string]$WorkRoot,
    [string]$FFmpeg=$env:FFMPEG_PATH,
    [string]$Edge,
    [ValidateRange(1,10)][int]$Rounds=3,
    [ValidateRange(3,18)][int]$Seconds=15
)
$ErrorActionPreference='Stop'
if(!$WorkRoot){$WorkRoot=Join-Path $PSScriptRoot '..\..\..\.build\graphics\video'}
$work=(New-Item -ItemType Directory -Path $WorkRoot -Force).FullName
$run=(New-Item -ItemType Directory -Path (Join-Path $work ("$Label-"+(Get-Date -Format yyyyMMdd-HHmmss)))).FullName
if(!$Edge){$Edge=Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft\Edge\Application\msedge.exe'}
if(!(Test-Path -LiteralPath $Edge)){throw 'Provide the path to msedge.exe with -Edge.'}
$save=@{}
foreach($key in 'TEMP','TMP','NODE_PATH'){$save[$key]=[Environment]::GetEnvironmentVariable($key,'Process')}
function Read-PulseVideoState {
    $rows=@(Get-Process -Name Pulse -ErrorAction SilentlyContinue | Sort-Object StartTime | ForEach-Object {
        [pscustomobject]@{id=$_.Id;cpuSec=$_.CPU;kernelSec=$_.PrivilegedProcessorTime.TotalSeconds;version=$_.FileVersion}
    })
    [pscustomobject]@{utc=[DateTimeOffset]::UtcNow.ToString('o');foreground=[PulseVideoForeground]::GetForegroundWindow();pulse=$rows}
}
try {
    $env:TEMP=$env:TMP=(New-Item -Path "$work\tmp" -ItemType Directory -Force).FullName
    if(!('PulseVideoForeground' -as [type])){
        Add-Type -TypeDefinition 'using System;using System.Runtime.InteropServices;public static class PulseVideoForeground{[DllImport("user32.dll")]public static extern IntPtr GetForegroundWindow();}'
    }
    $clip=Join-Path $work 'pattern.mp4'
    if(!(Test-Path -LiteralPath $clip)){
        if(!$FFmpeg){$FFmpeg=(Get-Command ffmpeg -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source}
        & $FFmpeg -hide_banner -loglevel warning -nostdin -n -f lavfi -i 'testsrc2=size=1920x1080:rate=60:duration=24' -an -c:v libx264 -threads 4 -preset veryfast -pix_fmt yuv420p -profile:v high -level:v 4.2 -g 120 -keyint_min 120 -sc_threshold 0 -b:v 8M -maxrate 9M -bufsize 16M -movflags +faststart -map_metadata -1 $clip
        if($LASTEXITCODE){throw 'FFmpeg did not create the test clip.'}
        Start-Sleep -Seconds 2
    }
    $html=Join-Path $work 'pattern.html'
    if(!(Test-Path -LiteralPath $html)){Copy-Item -LiteralPath "$PSScriptRoot\pattern.html" -Destination $html}
    elseif((Get-FileHash -LiteralPath "$PSScriptRoot\pattern.html").Hash -ne (Get-FileHash -LiteralPath $html).Hash){
        throw 'The work directory contains a different pattern.html. Choose a fresh -WorkRoot.'
    }
    $sha=(Get-FileHash $clip -Algorithm SHA256).Hash
    $samples=@()
    Write-Host "Video results in $run"
    for($i=1;$i -le $Rounds;$i++){
        if($i -gt 1){Start-Sleep -Seconds 2}
        $out=Join-Path $run "run-$i.json"
        $before=Read-PulseVideoState
        & node "$PSScriptRoot\playback.cjs" $Edge $work $out $Seconds 3
        if($LASTEXITCODE){throw "Playback failed (round $i)"}
        $after=Read-PulseVideoState
        $r=Get-Content -LiteralPath $out -Encoding UTF8 -Raw | ConvertFrom-Json
        $samples+=[pscustomobject]@{
            trial=$i;start=$before.utc;end=$after.utc;foregroundSame=($before.foreground -eq $after.foreground)
            pulseBefore=$before.pulse;pulseAfter=$after.pulse;decoder=$r.environment.properties.kVideoDecoderName
            total=$r.total;dropped=$r.dropped;corrupt=$r.corrupt;callbackGapMs=$r.callbackGapMs
            submissionGapMs=$r.submissionGapMs;events=$r.events;skippedCallbacks=$r.skippedCallbacks
            estimatedPresentedFps=$r.estimatedPresentedFps
        }
        [pscustomobject]@{label=$Label;sha256=$sha;warmupSec=3;sampleSec=$Seconds;rounds=$samples} |
            ConvertTo-Json -Depth 10 | Set-Content -Path "$run\summary.json" -Encoding UTF8
    }
} finally {
    foreach($key in $save.Keys){[Environment]::SetEnvironmentVariable($key,$save[$key],'Process')}
}
