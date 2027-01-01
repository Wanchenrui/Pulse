param(
    [string]$ReferencePath = "$PSScriptRoot\..\..\.build\frame-replay\4.2.0\frames-1200.csv",
    [string]$CandidatePath = "$PSScriptRoot\..\..\.build\frame-replay\4.3.0\frames-1200.csv"
)
$ErrorActionPreference = 'Stop'
$groups = [ordered]@{
    NoEffect = @('even','oneStall','sparse','packets','highJitter','tail4','trialMove','predictable','afterOne')
    GainWithStalls = @('sparseGain','packetsGain')
    Gain = @('improve')
    Slowdown = @('worse')
    Gradual = @('ramp')
}
$tables = [ordered]@{
    '4.2' = @(Import-Csv -LiteralPath $ReferencePath)
    '4.3' = @(Import-Csv -LiteralPath $CandidatePath)
}
$n = 0
foreach ($key in $tables.Keys) {
    $rows = $tables[$key]
    if ($rows.Count -ne 14) { throw "Expected 14 scenarios for $key" }
    foreach ($group in $groups.Keys) {
        foreach ($case in $groups[$group]) {
            $found = @($rows | Where-Object { $_.scenario -ceq $case })
            if ($found.Count -ne 1) { throw "Expected one row for $key/$case" }
            $row = $found[0]
            foreach ($field in 'trials','baselineAccepted','baselineRejected','scored','positive','negative','severe') {
                if ($row.$field -notmatch '^[0-9]+$') { throw "Invalid $field in $key/$case" }
            }
            if (!$n) { $n = [int]$row.trials }
            if ($n -lt 1 -or [int]$row.trials -ne $n -or
                [int]$row.baselineAccepted + [int]$row.baselineRejected -ne $n -or
                [int]$row.scored -gt [int]$row.baselineAccepted -or
                [int]$row.severe -gt [int]$row.baselineAccepted -or
                [int]$row.positive + [int]$row.negative -gt [int]$row.scored) {
                throw "Mismatched trials or impossible counts in $key/$case"
            }
        }
    }
}
function Get-FramePercentage([int]$count, [int]$denominator) {
    if ($denominator -gt 0) { [Math]::Round(100.0 * $count / $denominator, 2, [MidpointRounding]::AwayFromZero) }
}
foreach ($group in $groups.Keys) {
    foreach ($key in $tables.Keys) {
        $rows = $tables[$key] | Where-Object { $_.scenario -cin $groups[$group] }
        $totals = @{}
        foreach ($field in 'trials','baselineRejected','scored','positive','negative','severe') {
            $totals[$field] = [int]($rows | Measure-Object -Property $field -Sum).Sum
        }
        [pscustomobject]@{
            Group = $group
            Version = $key
            Attempts = $totals.trials
            Scored = $totals.scored
            Positive = $totals.positive
            Negative = $totals.negative
            Unscored = $totals.trials - $totals.scored
            RejectedAtStart = $totals.baselineRejected
            Severe = $totals.severe
            PositivePct = Get-FramePercentage $totals.positive $totals.trials
            PositiveOfScoredPct = Get-FramePercentage $totals.positive $totals.scored
            NegativePct = Get-FramePercentage $totals.negative $totals.trials
            NegativeOfScoredPct = Get-FramePercentage $totals.negative $totals.scored
        }
    }
}
