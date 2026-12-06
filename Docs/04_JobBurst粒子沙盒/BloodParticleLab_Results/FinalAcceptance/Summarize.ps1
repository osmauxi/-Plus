$ErrorActionPreference = 'Stop'
$report = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'benchmark.json') -Raw | ConvertFrom-Json
if ($report.development -or $report.profilerEnabled -or $report.pairedPhaseTimingPasses) {
    throw 'Expected a Release comparison without Profiler or phase instrumentation.'
}
if ($report.measurements.Count -ne 126) { throw 'Expected 126 measurements.' }
$summary = foreach ($group in ($report.measurements | Group-Object workload, population, mode)) {
    $items = @($group.Group)
    if ($items.Count -ne 6) { throw 'Expected six rounds per case.' }
    $checksums = @($items.checksum | Sort-Object -Unique)
    if ($checksums.Count -ne 1) { throw 'Repeated checksum changed.' }
    $means = @($items.meanMs | Sort-Object)
    $ticks = @($items | ForEach-Object { $_.stepTicks } | Sort-Object)
    foreach ($item in $items) {
        if ($item.stepTicks.Count -ne $item.steps) { throw 'Incomplete samples.' }
        $mean = ($item.stepTicks | Measure-Object -Average).Average * 1000 / $report.stopwatchFrequency
        if ([Math]::Abs($mean - $item.meanMs) -gt 0.000000001) { throw 'Raw samples disagree with reported mean.' }
    }
    [pscustomobject]@{
        Workload = $items[0].workload
        Population = $items[0].population
        Mode = $items[0].mode
        Rounds = $items.Count
        Samples = $ticks.Count
        MeanMs = ($items.meanMs | Measure-Object -Average).Average
        MedianRoundMeanMs = ($means[2] + $means[3]) / 2
        P95Ms = $ticks[[int][Math]::Ceiling($ticks.Count * 0.95) - 1] * 1000 / $report.stopwatchFrequency
        MaxMs = $ticks[-1] * 1000 / $report.stopwatchFrequency
        Checksum = $checksums[0]
    }
}
$summary | Export-Csv -LiteralPath (Join-Path $PSScriptRoot 'performance-summary.csv') -Encoding utf8 -NoTypeInformation
[pscustomobject]@{
    Measurements = $report.measurements.Count
    Cases = @($summary).Count
    TimedSteps = ($report.measurements.steps | Measure-Object -Sum).Sum
    RepeatedChecksumsMatch = $true
    RawMeansVerified = $true
    DefaultExecution = 'Synchronous Burst Run'
    ParallelPath = 'Benchmark selects runJobsSynchronously=false explicitly'
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $PSScriptRoot 'validation.json') -Encoding utf8
$summary | ForEach-Object {
    '{0} {1} {2}: medianRoundMean={3:F6}ms p95={4:F6}ms hash={5}' -f `
        $_.Workload, $_.Population, $_.Mode, $_.MedianRoundMeanMs, $_.P95Ms, $_.Checksum
}
