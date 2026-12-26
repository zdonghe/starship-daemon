$script:DaemonPath = $env:STARSHIP_DAEMON_PATH

$clientDll = [System.IO.Path]::Combine($PSScriptRoot, 'StarshipDaemon.Client.dll')
try {
    $null = [System.Reflection.Assembly]::LoadFrom($clientDll)
    [StarshipDaemon.Client.PromptClient]::PrewarmInBackground()
} catch {
    if ($PSVersionTable.PSVersion -lt [version]'7.4') {
        throw 'starship-daemon requires PowerShell 7.4 or newer.'
    }
    throw "Failed to load StarshipDaemon.Client.dll from '$clientDll': $($_.Exception.Message)"
}

function Get-StarshipDaemonErrorMessage {
    param($Exception)
    $current = $Exception
    $fallback = $Exception
    while ($null -ne $current) {
        if ($current -is [StarshipDaemon.Client.StarshipDaemonException]) {
            return $current.Message
        }
        $fallback = $current
        $current = $current.InnerException
    }
    return $fallback.Message
}

if ($null -eq ${function:Invoke-Starship-PreCommand}) {
    function global:Invoke-Starship-PreCommand {}
}

function Start-StarshipDaemon {
    try {
        $path = $null
        $root = $null
        try {
            $current = $PWD
            if ($current.Provider.Name -eq 'FileSystem') {
                $path = $current.ProviderPath
                if ($null -ne $current.Drive) {
                    $root = $current.Drive.Root
                }
                if ([string]::IsNullOrEmpty($root)) {
                    $root = [System.IO.Path]::GetPathRoot($path)
                }
            }
        } catch {
        }
        [StarshipDaemon.Client.DaemonClient]::StartIfNeeded($script:DaemonPath, $path, $root)
    } catch {
        throw (Get-StarshipDaemonErrorMessage $_.Exception)
    }
}

function Stop-StarshipDaemon {
    try {
        $stopped = [StarshipDaemon.Client.DaemonClient]::Stop($script:DaemonPath)
    } catch {
        throw (Get-StarshipDaemonErrorMessage $_.Exception)
    }
    if (-not $stopped) {
        $processName = [System.IO.Path]::GetFileNameWithoutExtension($script:DaemonPath)
        Write-Warning "starship-daemon process '$processName' did not exit within 5 seconds."
    }
}

function Restart-StarshipDaemon {
    try {
        $path = $null
        $root = $null
        try {
            $current = $PWD
            if ($current.Provider.Name -eq 'FileSystem') {
                $path = $current.ProviderPath
                if ($null -ne $current.Drive) {
                    $root = $current.Drive.Root
                }
                if ([string]::IsNullOrEmpty($root)) {
                    $root = [System.IO.Path]::GetPathRoot($path)
                }
            }
        } catch {
        }
        $stopped = [StarshipDaemon.Client.DaemonClient]::Restart(
            $script:DaemonPath,
            $path,
            $root)
    } catch {
        throw (Get-StarshipDaemonErrorMessage $_.Exception)
    }
    if (-not $stopped) {
        $processName = [System.IO.Path]::GetFileNameWithoutExtension($script:DaemonPath)
        Write-Warning "starship-daemon process '$processName' did not exit within 5 seconds."
    }
}

function Clear-StarshipDaemonCache {
    try {
        [StarshipDaemon.Client.DaemonClient]::ClearCache()
    } catch {
        throw (Get-StarshipDaemonErrorMessage $_.Exception)
    }
}

function Get-StarshipDaemonTimings {
    param(
        [string]$Cwd = $PWD.ProviderPath,
        [int]$ExitCode = 0,
        [string]$Keymap = 'emacs'
    )
    try {
        if ([string]::IsNullOrEmpty($Cwd)) {
            $Cwd = $PWD.ProviderPath
        }
        $width = 120
        try {
            $width = [int]$Host.UI.RawUI.WindowSize.Width
        } catch {
        }
        return [StarshipDaemon.Client.DaemonClient]::GetTimings($Cwd, $ExitCode, $Keymap, $width)
    } catch {
        throw (Get-StarshipDaemonErrorMessage $_.Exception)
    }
}

function global:prompt {
    $origDollarQuestion = $global:?
    $origLastExitCode = $global:LASTEXITCODE

    try {
        Invoke-Starship-PreCommand
    } catch {
    }

    $exitCode = 0
    if (-not $origDollarQuestion) {
        if ($lastCmd = Get-History -Count 1) {
            $lastCmdletError = try {
                $global:error[0].InvocationInfo
            } catch {
                $null
            }
            if ($null -ne $lastCmdletError -and $lastCmd.CommandLine -eq $lastCmdletError.Line) {
                $exitCode = 1
            } else {
                $exitCode = $origLastExitCode
            }
        }
    }

    $result = $null
    try {
        $keymap = [StarshipDaemon.Client.KeymapDetector]::GetKeymap()
        $width = 120
        try {
            $width = [int]$Host.UI.RawUI.WindowSize.Width
        } catch {
        }
        $configPath = $env:STARSHIP_CONFIG
        $disableCache = $env:STARSHIP_DAEMON_CACHE -eq '0'
        $result = [StarshipDaemon.Client.PromptClient]::RenderPrompt(
            [string]$PWD.ProviderPath,
            [int]$exitCode,
            [string]$keymap,
            [int]$width,
            $configPath,
            [bool]$disableCache)
    } catch {
    }

    if (-not $result) {
        $loc = $executionContext.SessionState.Path.CurrentLocation
        $result = "PS $($loc.ProviderPath)> "
    }

    $result

    $global:LASTEXITCODE = $origLastExitCode

    if ($global:? -ne $origDollarQuestion) {
        if ($origDollarQuestion) {
            1 + 1
        } else {
            Write-Error '' -ErrorAction 'Ignore'
        }
    }
}

$env:VIRTUAL_ENV_DISABLE_PROMPT = 1
$env:STARSHIP_SHELL = 'pwsh'

$MyInvocation.MyCommand.ScriptBlock.Module.OnRemove = {
    try {
        [StarshipDaemon.Client.PromptClient]::ResetSession()
    } catch {
    }
}

Export-ModuleMember -Function global:prompt, Start-StarshipDaemon, Stop-StarshipDaemon, Restart-StarshipDaemon, Clear-StarshipDaemonCache, Get-StarshipDaemonTimings

if (-not $env:STARSHIP_DAEMON_NO_AUTOSTART) {
    try {
        $path = $null
        $root = $null
        if (-not [string]::IsNullOrEmpty($script:DaemonPath) -and
            $script:DaemonPath -notmatch '^(?:[A-Za-z]:[\\/]|\\\\|//)') {
            try {
                $current = $PWD
                if ($current.Provider.Name -eq 'FileSystem') {
                    $path = $current.ProviderPath
                    if ($null -ne $current.Drive) {
                        $root = $current.Drive.Root
                    }
                    if ([string]::IsNullOrEmpty($root)) {
                        $root = [System.IO.Path]::GetPathRoot($path)
                    }
                }
            } catch {
            }
        }
        [StarshipDaemon.Client.DaemonClient]::StartIfNeeded($script:DaemonPath, $path, $root)
    } catch {
        throw (Get-StarshipDaemonErrorMessage $_.Exception)
    }
}
