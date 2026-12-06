param([string]$ReportPath = (Join-Path $PSScriptRoot 'benchmark.json.gz'))
$ErrorActionPreference = 'Stop'
if ($ReportPath.EndsWith('.gz')) {
    $inputStream = [IO.File]::OpenRead($ReportPath)
    $gzip = [IO.Compression.GZipStream]::new($inputStream, [IO.Compression.CompressionMode]::Decompress)
    $reader = [IO.StreamReader]::new($gzip)
    try { $report = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose(); $gzip.Dispose(); $inputStream.Dispose() }
} else {
    $report = Get-Content -LiteralPath $ReportPath -Raw | ConvertFrom-Json
}
if ($report.development -or $report.profilerEnabled -or $report.pairedPhaseTimingPasses) {
    throw 'Expected plain Release Player measurements without Profiler recording.'
}
if ($report.measurements.Count -ne 168) { throw 'Expected 7 workloads x 4 modes x 6 rounds.' }
foreach ($sample in $report.measurements) {
    if ($sample.stepTicks.Count -ne $sample.steps -or $sample.phaseTimingEnabled) { throw 'Incomplete plain samples.' }
    if (@($sample.stepTicks | Where-Object { $_ -lt 0 }).Count) { throw 'Negative duration.' }
    $mean = ($sample.stepTicks | Measure-Object -Average).Average * 1000 / $report.stopwatchFrequency
    if ([Math]::Abs($mean - $sample.meanMs) -gt 0.000000001) { throw 'Mean differs from raw samples.' }
}
foreach ($workload in ($report.measurements | Group-Object workload, population)) {
    $burst = @($workload.Group | Where-Object { $_.mode -ne 'CSharpRun' })
    if (@($burst.checksum | Sort-Object -Unique).Count -ne 1) { throw "Burst outputs differ: $($workload.Name)" }
}
$summary = foreach ($group in ($report.measurements | Group-Object workload, population, mode)) {
    if ($group.Count -ne 6 -or @($group.Group.checksum | Sort-Object -Unique).Count -ne 1) {
        throw "Rounds or outputs differ: $($group.Name)"
    }
    $means = @($group.Group.meanMs | Sort-Object)
    $ticks = @($group.Group | ForEach-Object { $_.stepTicks } | Sort-Object)
    [pscustomobject]@{
        Workload = $group.Group[0].workload
        Population = $group.Group[0].population
        Mode = $group.Group[0].mode
        Rounds = 6
        Samples = $ticks.Count
        MeanMs = ($means | Measure-Object -Average).Average
        MedianRoundMeanMs = ($means[2] + $means[3]) / 2
        P95Ms = $ticks[[int][Math]::Ceiling($ticks.Count * 0.95) - 1] * 1000 / $report.stopwatchFrequency
        Checksum = $group.Group[0].checksum
    }
}
$summary | Export-Csv (Join-Path $PSScriptRoot 'performance-summary.csv') -NoTypeInformation -Encoding utf8
$comparison = foreach ($group in ($summary | Group-Object Workload, Population)) {
    $old = @($group.Group | Where-Object Mode -eq 'BurstRunLegacyResolve')[0]
    $new = @($group.Group | Where-Object Mode -eq 'BurstRun')[0]
    [pscustomobject]@{
        Workload = $new.Workload
        Population = $new.Population
        LegacyMedianRoundMeanMs = $old.MedianRoundMeanMs
        ScanMedianRoundMeanMs = $new.MedianRoundMeanMs
        Speedup = $old.MedianRoundMeanMs / $new.MedianRoundMeanMs
        ReductionPercent = (1 - $new.MedianRoundMeanMs / $old.MedianRoundMeanMs) * 100
        Checksum = $new.Checksum
    }
}
$comparison | Export-Csv (Join-Path $PSScriptRoot 'resolve-comparison.csv') -NoTypeInformation -Encoding utf8
$validation = [pscustomobject]@{
    Measurements = $report.measurements.Count
    RawSamples = ($report.measurements.steps | Measure-Object -Sum).Sum
    PlainReleaseWithoutProfiler = $true
    AllThreeBurstModesMatch = $true
    RepeatedOutputsMatch = $true
    RawTimingMeansMatch = $true
    Scope = $report.scope
    ResolveScope = $report.resolveScope
}
$validation | ConvertTo-Json | Set-Content (Join-Path $PSScriptRoot 'validation.json') -Encoding utf8
$comparison | Format-Table -AutoSize
