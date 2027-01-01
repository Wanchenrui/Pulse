param(
    [string]$ToolRoot = $env:PULSE_TOOL_ROOT,
    [string]$OutDir
)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath("$PSScriptRoot\..\..\..")
$out = if ($OutDir) { [IO.Path]::GetFullPath($OutDir) } else { "$repo\.build\frame-replay\controller" }
if ((Test-Path -LiteralPath "$out\Pulse.exe") -or (Test-Path -LiteralPath "$out\data")) {
    throw 'Choose a test output folder outside the installation.'
}
$source = Join-Path $out 'fixture'
New-Item -ItemType Directory -Path $source -Force | Out-Null

# This project never links the native job implementation. Keep its data contracts
# only. Refuse an unfamiliar source shape rather than compiling a partial fixture.
function Replace-ControllerAnchor([string]$text, [string]$anchor, [string]$substitute) {
    if (!$text.Contains($anchor)) { throw "Offline fixture no longer matches: $anchor" }
    return $text.Replace($anchor, $substitute)
}
$inputs = Get-ChildItem -File -Path "$repo\src\Core\*.cs","$repo\src\Brain\*.cs","$repo\src\Frames.cs",
    "$repo\src\Sensors\SensorSample.cs","$repo\src\Sensors\CpuCollector.cs","$repo\src\Sensors\HwInfoShared.cs"
$generated = @()
foreach ($inputFile in $inputs) {
    $name = $inputFile.Name
    $text = Get-Content -LiteralPath $inputFile.FullName -Raw -Encoding UTF8
    switch ($name) {
        'JobNative.cs' {
            $cut = $text.IndexOf('internal static unsafe class JobNative', [StringComparison]::Ordinal)
            if ($cut -lt 1) { throw 'Missing process contracts' }
            $text = $text.Substring(0, $cut)
            $name = 'JobContracts.cs'
        }
        'ProcessBook.cs' {
            $text = Replace-ControllerAnchor $text 'if (ProcessIdToSessionId(Environment.ProcessId, out uint here) != 0) session = here;' 'session = 1;'
        }
        'SceneClassifier.cs' {
            $text = Replace-ControllerAnchor $text 'internal static int Foreground()' 'internal static int Foreground() => 157; private static int UnusedNativeForeground()'
        }
        'LearningWindow.cs' {
            $text = Replace-ControllerAnchor $text 'count = head = used = 0;' 'if (Evaluating) ControllerReplay.ResetAt(reason); count = head = used = 0;'
        }
        'AdaptivePolicy.cs' {
            $decision = 'bool improved = r.Reward > floor + .04 && r.Weight >= .50;'
            $text = Replace-ControllerAnchor $text $decision ($decision + ' ControllerReplay.Assessed(r, improved, bad);')
        }
        'Scheduler.cs' {
            $text = Replace-ControllerAnchor $text 'Environment.TickCount64' 'ControllerReplay.Clock'
            foreach ($call in @('private void RollBackBatch(', 'internal void ReleaseByKind(')) {
                $start = $text.IndexOf($call, [StringComparison]::Ordinal)
                if ($start -lt 0) { throw "Missing $call" }
                $line = if ($call.Contains('RollBack')) { '{' } else { 'if (!any) return;' }
                $mark = $text.IndexOf($line, $start, [StringComparison]::Ordinal)
                if ($mark -lt 0 -or $mark - $start -gt 700) { throw "Missing release observation point in $call" }
                $argument = if ($call.Contains('RollBack')) { 'rule' } else { 'reason' }
                $text = $text.Insert($mark + $line.Length, " ControllerReplay.Released($argument);")
            }
        }
        'StateStore.cs' {
            $text = Replace-ControllerAnchor $text 'File.AppendAllText(' 'OfflineFiles.Append('
        }
    }
    # The test keeps journals, model updates and audit messages in memory.
    $text = $text.Replace('BrainFile.Replace(', 'OfflineFiles.Save(')
    if ($generated -contains $name) { throw "Duplicate input $name" }
    $generated += $name
    Set-Content -LiteralPath "$source\$name" -Value $text -Encoding UTF8
}
if ((Get-ChildItem -LiteralPath $source -File -Filter '*.cs' | Where-Object { $_.Name -notin $generated })) {
    throw 'Unexpected source file. Choose a fresh output folder.'
}

$saved = @{}
foreach ($key in 'PATH','DOTNET_ROOT','NUGET_PACKAGES','DOTNET_CLI_HOME','DOTNET_CLI_TELEMETRY_OPTOUT',
    'DOTNET_GENERATE_ASPNET_CERTIFICATE','DOTNET_NOLOGO','DOTNET_PROCESSOR_COUNT','DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER','UseSharedCompilation') {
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
    $env:DOTNET_CLI_HOME = $out
    $env:DOTNET_PROCESSOR_COUNT = '2'
    $env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = '1'
    $env:UseSharedCompilation = 'false'
    & $dotnet build "$PSScriptRoot\ControllerReplay.csproj" -c Release -r win-x64 -m:1 -p:SelfContained=false -p:UseSharedCompilation=false `
        "-p:FixtureSource=$source" "-p:BaseIntermediateOutputPath=$out\obj/" "-p:BaseOutputPath=$out\bin/" @feed
    if ($LASTEXITCODE -ne 0) { throw 'Controller test build failed' }
    $rows = & $dotnet "$out\bin\Release\net8.0\win-x64\ControllerReplay.dll"
    if ($LASTEXITCODE -ne 0 -or $rows.Count -ne 610) { throw 'Incomplete controller replay' }
    $rows | Set-Content -LiteralPath "$out\controller.csv" -Encoding UTF8
    Write-Output "Passed 81 scripted cases and 528 frame sequences. $out\controller.csv"
} finally {
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key], 'Process') }
}
