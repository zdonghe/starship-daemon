param(
    [string]$DaemonExe = $env:STARSHIP_DAEMON_TEST_EXE,
    [string]$ClientDll,
    [int]$Samples = 5,
    [int]$WarmIterations = 200,
    [string[]]$Hosts = @('pwsh'),
    [switch]$NoPreload,
    [string]$JsonPath
)

$ErrorActionPreference = 'Stop'
function Resolve-PSPathArgument {
    param([string]$Value)
    return $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Value)
}

$script:RepoRoot = Split-Path $PSScriptRoot -Parent
$script:ChildScript = Join-Path $PSScriptRoot 'startup-child.ps1'
$script:ModuleSource = Join-Path $script:RepoRoot 'starship-daemon.psm1'
if ($DaemonExe) {
    $DaemonExe = Resolve-PSPathArgument $DaemonExe
}
if ($JsonPath) {
    $JsonPath = Resolve-PSPathArgument $JsonPath
}
if (-not $ClientDll) {
    $ClientDll = Join-Path $script:RepoRoot 'client\publish\StarshipDaemon.Client.dll'
} else {
    $ClientDll = Resolve-PSPathArgument $ClientDll
}
$script:Invariant = [System.Globalization.CultureInfo]::InvariantCulture

if (-not [System.IO.File]::Exists($ClientDll)) {
    throw "Client DLL not found at '$ClientDll'. Run: dotnet publish client\StarshipDaemon.Client.csproj -c Release -r win-x64 --self-contained false -p:PublishReadyToRun=true -o client\publish"
}
if (-not [System.IO.File]::Exists($script:ModuleSource)) {
    throw "Module not found at '$($script:ModuleSource)'"
}

# Old run directories are cleaned best effort before loading the DLL. Loaded
# assemblies stay locked until this process exits, so the current run's unique
# stage is left for the next run to remove.
$stageRoot = Join-Path ([System.IO.Path]::GetTempPath()) 'starship-daemon-startup-stages'
if ([System.IO.Directory]::Exists($stageRoot)) {
    Get-ChildItem -LiteralPath $stageRoot -Directory |
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
}
$null = [System.IO.Directory]::CreateDirectory($stageRoot)
$stage = Join-Path $stageRoot ("run-" + [guid]::NewGuid().ToString('N'))
$null = [System.IO.Directory]::CreateDirectory($stage)
$module = Join-Path $stage 'starship-daemon.psm1'
$dll = Join-Path $stage 'StarshipDaemon.Client.dll'
$configPath = Join-Path $stage 'starship.toml'
Copy-Item -LiteralPath $script:ModuleSource -Destination $module
Copy-Item -LiteralPath $ClientDll -Destination $dll
[System.IO.File]::WriteAllText($configPath, "add_newline = false`n")

function Format-Number {
    param([double]$Value)
    return $Value.ToString('0.###', $script:Invariant)
}

function Get-Median {
    param([double[]]$Values)
    $sorted = [double[]]$Values.Clone()
    [Array]::Sort($sorted)
    $middle = [int]($sorted.Length / 2)
    if ($sorted.Length % 2 -eq 0) {
        return ($sorted[$middle - 1] + $sorted[$middle]) / 2
    }
    return $sorted[$middle]
}

function Invoke-BenchmarkChild {
    param(
        [string]$HostExe,
        [string]$Mode,
        [string]$PipeName,
        [string]$DaemonPath,
        [int]$Iterations,
        [switch]$NonInteractive,
        [switch]$SkipPreload
    )
    $output = Join-Path $stage ("result-" + [guid]::NewGuid().ToString('N') + '.txt')
    $arguments = '-NoProfile '
    if ($NonInteractive) {
        $arguments += '-NonInteractive '
    }
    $arguments += "-File `"$script:ChildScript`" -Mode $Mode -ModulePath `"$module`" -ClientDll `"$dll`" " +
        "-ConfigPath `"$configPath`" -PipeName `"$PipeName`" -WarmIterations $Iterations -OutputPath `"$output`""
    if ($DaemonPath) {
        $arguments += " -DaemonPath `"$DaemonPath`""
    }
    if ($NoPreload -or $SkipPreload) {
        $arguments += ' -NoPreload'
    }

    $startInfo = [System.Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = $HostExe
    $startInfo.Arguments = $arguments
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $process = [System.Diagnostics.Process]::Start($startInfo)
    try {
        if (-not $process.WaitForExit(30000)) {
            $process.Kill()
            throw "benchmark child timed out for mode '$Mode'"
        }
        if ($process.ExitCode -ne 0) {
            throw "benchmark child failed for mode '$Mode' with exit code $($process.ExitCode)"
        }
    } finally {
        $process.Dispose()
    }

    if (-not [System.IO.File]::Exists($output)) {
        throw "benchmark child produced no result for mode '$Mode'"
    }
    $values = @{}
    foreach ($line in [System.IO.File]::ReadAllLines($output)) {
        $parts = $line.Split('=', 2)
        if ($parts.Length -eq 2) {
            $values[$parts[0]] = $parts[1]
        }
    }
    return $values
}

function Wait-PipeReady {
    param([string]$PipeName, [int]$TimeoutMilliseconds = 10000)
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMilliseconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        $pipe = $null
        try {
            $pipe = [System.IO.Pipes.NamedPipeClientStream]::new('.', $PipeName)
            $pipe.Connect(100)
            return $true
        } catch {
        } finally {
            if ($null -ne $pipe) {
                $pipe.Dispose()
            }
        }
        [System.Threading.Thread]::Sleep(25)
    }
    return $false
}

function Get-ProcessCount {
    param([string]$Name)
    $processes = [System.Diagnostics.Process]::GetProcessesByName($Name)
    try {
        return $processes.Count
    } finally {
        foreach ($process in $processes) {
            $process.Dispose()
        }
    }
}

function Wait-ProcessCount {
    param([string]$Name, [int]$Expected, [int]$TimeoutMilliseconds = 5000)
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMilliseconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ((Get-ProcessCount $Name) -eq $Expected) {
            return $true
        }
        [System.Threading.Thread]::Sleep(25)
    }
    return (Get-ProcessCount $Name) -eq $Expected
}

function Stop-ProcessesByName {
    param([string]$Name)
    foreach ($process in [System.Diagnostics.Process]::GetProcessesByName($Name)) {
        try {
            if (-not $process.HasExited) {
                $process.Kill()
                $null = $process.WaitForExit(5000)
            }
        } catch {
        } finally {
            $process.Dispose()
        }
    }
}

$hostSpecs = @()
foreach ($name in $Hosts) {
    $command = Get-Command -Name $name -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -ne $command) {
        $hostSpecs += [pscustomobject]@{ Name = $name; Path = $command.Source }
    } else {
        Write-Warning "Skipping '$name': executable not found"
    }
}

$liveProcess = $null
$liveProcessName = $null
$livePipe = $null
$autoCopy = $null
$autoProcessName = $null
$canUseDaemon = $false
$results = [System.Collections.Generic.List[object]]::new()

try {
    if ($DaemonExe -and [System.IO.File]::Exists($DaemonExe)) {
        $suffix = [guid]::NewGuid().ToString('N').Substring(0, 8)
        $liveProcessName = "sd-bench-live-$suffix"
        $liveCopy = Join-Path $stage ($liveProcessName + '.exe')
        Copy-Item -LiteralPath $DaemonExe -Destination $liveCopy
        $livePipe = "starship-daemon-bench-live-$suffix"

        $startInfo = [System.Diagnostics.ProcessStartInfo]::new()
        $startInfo.FileName = $liveCopy
        $startInfo.WorkingDirectory = $env:SystemRoot
        $startInfo.UseShellExecute = $false
        $startInfo.CreateNoWindow = $true
        $startInfo.EnvironmentVariables['STARSHIP_DAEMON_PIPE'] = $livePipe
        $startInfo.EnvironmentVariables['STARSHIP_CONFIG'] = $configPath
        $startInfo.EnvironmentVariables.Remove('STARSHIP_DAEMON_CACHE')
        $startInfo.EnvironmentVariables.Remove('STARSHIP_DAEMON_THROTTLE')
        $liveProcess = [System.Diagnostics.Process]::Start($startInfo)
        $canUseDaemon = Wait-PipeReady -PipeName $livePipe
        if (-not $canUseDaemon) {
            Write-Warning "Daemon '$DaemonExe' did not open its pipe; daemon prompt and auto-start scenarios are skipped"
        } else {
            $autoProcessName = "sd-bench-auto-$suffix"
            $autoCopy = Join-Path $stage ($autoProcessName + '.exe')
            Copy-Item -LiteralPath $DaemonExe -Destination $autoCopy
        }
    } else {
        Write-Warning 'Daemon executable not provided; daemon prompt and auto-start scenarios are skipped'
    }

    foreach ($hostSpec in $hostSpecs) {
        $hostLabel = $hostSpec.Name

        # Warm the filesystem and daemon render cache before timing each host.
        $warmupPipe = "sd-bench-$([guid]::NewGuid().ToString('N'))"
        $null = Invoke-BenchmarkChild -HostExe $hostSpec.Path -Mode 'assembly-load' -PipeName $warmupPipe
        $null = Invoke-BenchmarkChild -HostExe $hostSpec.Path -Mode 'import-noauto' -PipeName $warmupPipe
        if ($canUseDaemon) {
            $null = Invoke-BenchmarkChild -HostExe $hostSpec.Path -Mode 'first-prompt' -PipeName $livePipe
            $null = Invoke-BenchmarkChild -HostExe $hostSpec.Path -Mode 'import-auto' -PipeName $warmupPipe -DaemonPath $autoCopy
            if (Wait-ProcessCount -Name $autoProcessName -Expected 1) {
                Stop-ProcessesByName $autoProcessName
                $null = Wait-ProcessCount -Name $autoProcessName -Expected 0
            }
        }

        $loadSamples = for ($sample = 0; $sample -lt $Samples; $sample++) {
            $pipeName = "sd-bench-$([guid]::NewGuid().ToString('N'))"
            $value = Invoke-BenchmarkChild -HostExe $hostSpec.Path -Mode 'assembly-load' -PipeName $pipeName
            [double]::Parse($value['value'], $script:Invariant)
        }
        $results.Add([pscustomobject]@{ Host = $hostLabel; Scenario = 'Assembly load'; Stat = 'median'; Milliseconds = Get-Median $loadSamples })

        $importDisabledSamples = for ($sample = 0; $sample -lt $Samples; $sample++) {
            $pipeName = "sd-bench-$([guid]::NewGuid().ToString('N'))"
            $value = Invoke-BenchmarkChild -HostExe $hostSpec.Path -Mode 'import-noauto' -PipeName $pipeName
            [double]::Parse($value['value'], $script:Invariant)
        }
        $results.Add([pscustomobject]@{ Host = $hostLabel; Scenario = 'Module import (no autostart)'; Stat = 'median'; Milliseconds = Get-Median $importDisabledSamples })

        $nonInteractiveSamples = for ($sample = 0; $sample -lt $Samples; $sample++) {
            $pipeName = "sd-bench-$([guid]::NewGuid().ToString('N'))"
            $value = Invoke-BenchmarkChild -HostExe $hostSpec.Path -Mode 'import-noauto' -PipeName $pipeName -NonInteractive -SkipPreload
            [double]::Parse($value['value'], $script:Invariant)
        }
        $results.Add([pscustomobject]@{ Host = $hostLabel; Scenario = 'Module import (noninteractive)'; Stat = 'median'; Milliseconds = Get-Median $nonInteractiveSamples })

        if ($canUseDaemon) {
            $importRunningSamples = for ($sample = 0; $sample -lt $Samples; $sample++) {
                $value = Invoke-BenchmarkChild -HostExe $hostSpec.Path -Mode 'import-auto' -PipeName $livePipe -DaemonPath $liveCopy
                [double]::Parse($value['value'], $script:Invariant)
            }
            $results.Add([pscustomobject]@{ Host = $hostLabel; Scenario = 'Module import (auto-start, daemon running)'; Stat = 'median'; Milliseconds = Get-Median $importRunningSamples })

            $baselineSamples = for ($sample = 0; $sample -lt $Samples; $sample++) {
                $value = Invoke-BenchmarkChild -HostExe $hostSpec.Path -Mode 'baseline-prompt' -PipeName $livePipe
                [double]::Parse($value['value'], $script:Invariant)
            }
            $baselinePrompt = Get-Median $baselineSamples
            $results.Add([pscustomobject]@{ Host = $hostLabel; Scenario = 'Baseline prompt (first call)'; Stat = 'median'; Milliseconds = $baselinePrompt })

            $firstSamples = for ($sample = 0; $sample -lt $Samples; $sample++) {
                $value = Invoke-BenchmarkChild -HostExe $hostSpec.Path -Mode 'first-prompt' -PipeName $livePipe
                [double]::Parse($value['value'], $script:Invariant)
            }
            $firstPrompt = Get-Median $firstSamples
            $results.Add([pscustomobject]@{ Host = $hostLabel; Scenario = 'First prompt'; Stat = 'median'; Milliseconds = $firstPrompt })
            $results.Add([pscustomobject]@{ Host = $hostLabel; Scenario = 'First prompt over baseline'; Stat = 'median'; Milliseconds = $firstPrompt - $baselinePrompt })

            $warmValue = Invoke-BenchmarkChild -HostExe $hostSpec.Path -Mode 'warm-prompt' -PipeName $livePipe -Iterations $WarmIterations
            $results.Add([pscustomobject]@{ Host = $hostLabel; Scenario = 'Warm prompt'; Stat = 'median'; Milliseconds = [double]::Parse($warmValue['median'], $script:Invariant) })
            $results.Add([pscustomobject]@{ Host = $hostLabel; Scenario = 'Warm prompt'; Stat = 'p95'; Milliseconds = [double]::Parse($warmValue['p95'], $script:Invariant) })

            $autoStartSamples = for ($sample = 0; $sample -lt $Samples; $sample++) {
                $pipeName = "sd-bench-$([guid]::NewGuid().ToString('N'))"
                $value = Invoke-BenchmarkChild -HostExe $hostSpec.Path -Mode 'import-auto' -PipeName $pipeName -DaemonPath $autoCopy
                if (-not (Wait-ProcessCount -Name $autoProcessName -Expected 1)) {
                    throw 'auto-start benchmark did not launch a daemon process'
                }
                Stop-ProcessesByName $autoProcessName
                $null = Wait-ProcessCount -Name $autoProcessName -Expected 0
                [double]::Parse($value['value'], $script:Invariant)
            }
            $results.Add([pscustomobject]@{ Host = $hostLabel; Scenario = 'Module import (auto-start, missing daemon)'; Stat = 'median'; Milliseconds = Get-Median $autoStartSamples })
        }
    }
} finally {
    if ($liveProcess) {
        try {
            if (-not $liveProcess.HasExited) {
                $liveProcess.Kill()
                $null = $liveProcess.WaitForExit(5000)
            }
        } catch {
        }
        $liveProcess.Dispose()
    }
    if ($liveProcessName) {
        Stop-ProcessesByName $liveProcessName
    }
    if ($autoProcessName) {
        Stop-ProcessesByName $autoProcessName
    }
    # $stage is intentionally retained: StarshipDaemon.Client.dll is loaded in this
    # process and cannot be deleted. The next run clears and recreates the fixed path.
}

$display = $results | ForEach-Object {
    [pscustomobject]@{
        Host = $_.Host
        Scenario = $_.Scenario
        Stat = $_.Stat
        Milliseconds = Format-Number $_.Milliseconds
    }
}
$display | Format-Table -AutoSize | Out-String -Width 200 | Write-Host

$json = $results | ConvertTo-Json -Depth 3
if ($JsonPath) {
    [System.IO.File]::WriteAllText($JsonPath, $json)
}
