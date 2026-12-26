param(
    [Parameter(Mandatory)][ValidateSet('assembly-load', 'baseline-prompt', 'import-noauto', 'import-auto', 'first-prompt', 'warm-prompt')]
    [string]$Mode,
    [Parameter(Mandatory)][string]$ModulePath,
    [Parameter(Mandatory)][string]$ClientDll,
    [string]$DaemonPath,
    [string]$ConfigPath,
    [Parameter(Mandatory)][string]$PipeName,
    [int]$WarmIterations = 200,
    [switch]$NoPreload,
    [Parameter(Mandatory)][string]$OutputPath
)

$ErrorActionPreference = 'Stop'
$script:Invariant = [System.Globalization.CultureInfo]::InvariantCulture

function Format-Milliseconds {
    param([double]$Value)
    return $Value.ToString('0.###', $script:Invariant)
}

$env:STARSHIP_DAEMON_PIPE = $PipeName
$env:STARSHIP_DAEMON_CACHE = $null
$env:STARSHIP_DAEMON_THROTTLE = $null
if ($ConfigPath) {
    $env:STARSHIP_CONFIG = $ConfigPath
}

if (-not $NoPreload -and $Mode -ne 'assembly-load') {
    # Interactive shells normally have PSReadLine loaded before the profile runs.
    # The module itself never imports it; this isolates profile startup cost.
    Import-Module PSReadLine -ErrorAction SilentlyContinue
    $null = 1 + 1
}

if ($Mode -eq 'assembly-load') {
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    $null = [System.Reflection.Assembly]::LoadFrom($ClientDll)
    $watch.Stop()
    [System.IO.File]::WriteAllText($OutputPath, 'value=' + (Format-Milliseconds $watch.Elapsed.TotalMilliseconds))
    exit 0
}

if ($Mode -eq 'baseline-prompt') {
    function global:prompt { "PS $($executionContext.SessionState.Path.CurrentLocation.ProviderPath)> " }
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    $null = prompt
    $watch.Stop()
    [System.IO.File]::WriteAllText($OutputPath, 'value=' + (Format-Milliseconds $watch.Elapsed.TotalMilliseconds))
    exit 0
}

if ($Mode -eq 'import-auto') {
    $env:STARSHIP_DAEMON_NO_AUTOSTART = $null
    $env:STARSHIP_DAEMON_PATH = $DaemonPath
} else {
    $env:STARSHIP_DAEMON_NO_AUTOSTART = '1'
    $env:STARSHIP_DAEMON_PATH = $null
}

if ($Mode -in 'import-noauto', 'import-auto') {
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    Import-Module $ModulePath -Force
    $watch.Stop()
    [System.IO.File]::WriteAllText($OutputPath, 'value=' + (Format-Milliseconds $watch.Elapsed.TotalMilliseconds))
    exit 0
}

Import-Module $ModulePath -Force

if ($Mode -eq 'first-prompt') {
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    $rendered = prompt
    $watch.Stop()
    if (($rendered.StartsWith('PS ') -and $rendered.EndsWith('> ')) -or
        [StarshipDaemon.Client.PromptClient]::IsLatchedDown) {
        throw 'first prompt fell back instead of reaching the benchmark daemon'
    }
    [System.IO.File]::WriteAllText($OutputPath, 'value=' + (Format-Milliseconds $watch.Elapsed.TotalMilliseconds))
    exit 0
}

if ($Mode -eq 'warm-prompt') {
    $warm = prompt
    if (($warm.StartsWith('PS ') -and $warm.EndsWith('> ')) -or
        [StarshipDaemon.Client.PromptClient]::IsLatchedDown) {
        throw 'warm prompt fell back instead of reaching the benchmark daemon'
    }

    $times = [System.Collections.Generic.List[double]]::new()
    $watch = [System.Diagnostics.Stopwatch]::new()
    for ($index = 0; $index -lt $WarmIterations; $index++) {
        $watch.Restart()
        $rendered = prompt
        $watch.Stop()
        if (($rendered.StartsWith('PS ') -and $rendered.EndsWith('> ')) -or
            [StarshipDaemon.Client.PromptClient]::IsLatchedDown) {
            throw 'warm prompt fell back during the timed loop'
        }
        $times.Add($watch.Elapsed.TotalMilliseconds)
    }

    $sorted = $times.ToArray()
    [Array]::Sort($sorted)
    $middle = [int]($sorted.Length / 2)
    if ($sorted.Length % 2 -eq 0) {
        $median = ($sorted[$middle - 1] + $sorted[$middle]) / 2
    } else {
        $median = $sorted[$middle]
    }
    $p95Index = [Math]::Min($sorted.Length - 1, [int][Math]::Ceiling($sorted.Length * 0.95) - 1)
    $text = 'median=' + (Format-Milliseconds $median) + "`n" + 'p95=' + (Format-Milliseconds $sorted[$p95Index])
    [System.IO.File]::WriteAllText($OutputPath, $text)
    exit 0
}

throw "unsupported mode: $Mode"
