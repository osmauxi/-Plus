$ErrorActionPreference = 'Stop'
$report = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'phase-timings.json') -Raw | ConvertFrom-Json
if (!$report.pairedPhaseTimingPasses -or $report.development -or $report.profilerEnabled) {
    throw 'Expected paired measurements from a Release Player without Profiler recording.'
}
if ($report.measurements.Count -ne 252) { throw 'Expected 252 measurements.' }
$frequency = [double]$report.stopwatchFrequency
$phaseFields = @('prepareTicks', 'executeOrScheduleTicks', 'completeTicks', 'resolveTicks')
$pairs = @($report.measurements | Group-Object workload, population, mode, round)
foreach ($pair in $pairs) {
    if ($pair.Count -ne 2) { throw "Missing paired pass: $($pair.Name)" }
    $plain = @($pair.Group | Where-Object { !$_.phaseTimingEnabled })
    $instrumented = @($pair.Group | Where-Object phaseTimingEnabled)
    if ($plain.Count -ne 1 -or $instrumented.Count -ne 1 -or $plain[0].checksum -ne $instrumented[0].checksum) {
        throw "Paired outputs differ: $($pair.Name)"
    }
    $sample = $instrumented[0]
    foreach ($field in $phaseFields) {
        if ($sample.$field.Count -ne $sample.steps) { throw "Incomplete $field samples." }
    }
    for ($i = 0; $i -lt $sample.steps; $i++) {
        [long]$sum = 0
        foreach ($field in $phaseFields) {
            [long]$ticks = $sample.$field[$i]
            if ($ticks -lt 0) { throw 'Negative phase duration.' }
            $sum += $ticks
        }
        if ($sum -gt $sample.stepTicks[$i]) { throw 'Phase intervals exceed the enclosing Step.' }
    }
}
$summary = foreach ($group in ($report.measurements | Group-Object workload, population, mode)) {
    $plain = @($group.Group | Where-Object { !$_.phaseTimingEnabled })
    $instrumented = @($group.Group | Where-Object phaseTimingEnabled)
    if ($plain.Count -ne 6 -or $instrumented.Count -ne 6) { throw 'Expected six rounds in each timing condition.' }
    $plainMean = ($plain.meanMs | Measure-Object -Average).Average
    $instrumentedMean = ($instrumented.meanMs | Measure-Object -Average).Average
    $plainSorted = @($plain.meanMs | Sort-Object)
    $instrumentedSorted = @($instrumented.meanMs | Sort-Object)
    $plainTicks = @($plain | ForEach-Object { $_.stepTicks } | Sort-Object)
    $instrumentedTicks = @($instrumented | ForEach-Object { $_.stepTicks } | Sort-Object)
    $prepare = ($instrumented.meanPrepareMs | Measure-Object -Average).Average
    $execute = ($instrumented.meanExecuteOrScheduleMs | Measure-Object -Average).Average
    $complete = ($instrumented.meanCompleteMs | Measure-Object -Average).Average
    $resolve = ($instrumented.meanResolveMs | Measure-Object -Average).Average
    $other = ($instrumented.meanUnattributedMs | Measure-Object -Average).Average
    if ([Math]::Abs($instrumentedMean - ($prepare + $execute + $complete + $resolve + $other)) -gt 0.000000001) {
        throw 'Segment means do not add to the enclosing Step.'
    }
    [pscustomobject]@{
        Workload = $plain[0].workload
        Population = $plain[0].population
        Mode = $plain[0].mode
        Rounds = 6
        SamplesPerCondition = $plainTicks.Count
        PlainMeanMs = $plainMean
        InstrumentedMeanMs = $instrumentedMean
        MeanPairedDifferenceMs = $instrumentedMean - $plainMean
        InstrumentedToPlainRatio = $instrumentedMean / $plainMean
        PlainMedianRoundMeanMs = ($plainSorted[2] + $plainSorted[3]) / 2
        InstrumentedMedianRoundMeanMs = ($instrumentedSorted[2] + $instrumentedSorted[3]) / 2
        PlainP95Ms = $plainTicks[[int][Math]::Ceiling($plainTicks.Count * 0.95) - 1] * 1000 / $frequency
        InstrumentedP95Ms = $instrumentedTicks[[int][Math]::Ceiling($instrumentedTicks.Count * 0.95) - 1] * 1000 / $frequency
        PrepareMeanMs = $prepare
        ExecuteOrScheduleMeanMs = $execute
        CompleteMeanMs = $complete
        ResolveMeanMs = $resolve
        UnattributedMeanMs = $other
        ResolveShare = $resolve / $instrumentedMean
        Checksum = (@($group.Group.checksum | Sort-Object -Unique) -join ',')
    }
}
$summary | Export-Csv -LiteralPath (Join-Path $PSScriptRoot 'phase-summary.csv') -NoTypeInformation -Encoding utf8
[pscustomobject]@{
    Measurements = $report.measurements.Count
    Pairs = $pairs.Count
    TimedSteps = ($report.measurements.steps | Measure-Object -Sum).Sum
    Cases = @($summary).Count
    PairedHashesMatch = $true
    PhaseLengthsAndIntervalsValid = $true
    Frequency = $frequency
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $PSScriptRoot 'validation.json') -Encoding utf8
$summary | ForEach-Object {
    '{0} {1} {2}: plain={3:F6}ms measured={4:F6}ms prepare={5:F6} execute={6:F6} complete={7:F6} resolve={8:F6} other={9:F6} ratio={10:F2}' -f `
        $_.Workload, $_.Population, $_.Mode, $_.PlainMeanMs, $_.InstrumentedMeanMs, $_.PrepareMeanMs, `
        $_.ExecuteOrScheduleMeanMs, $_.CompleteMeanMs, $_.ResolveMeanMs, $_.UnattributedMeanMs, $_.InstrumentedToPlainRatio
}
