$script:DaemonPath = $env:STARSHIP_DAEMON_PATH
$script:LastStarshipConfig = $null
$script:DaemonPipe = $null
$script:RespBuf = $null
$script:DaemonDown = $false

$script:DaemonPipeName = if ($env:STARSHIP_DAEMON_PIPE) {
    $env:STARSHIP_DAEMON_PIPE
} else {
    "starship-daemon"
}
$script:LastBuildKey = $null
$script:LastBuildBuf = $null
if (-not (Test-Path function:Invoke-Starship-PreCommand)) {
    function global:Invoke-Starship-PreCommand {}
}

$script:FrameSrc = @"
using System;
using System.Text;
public static class StarshipFrame {
    static void W32(byte[] b, int o, uint v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24); }
    static void W16(byte[] b, int o, ushort v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); }
    public static byte[] Build(string cwd, int exitCode, string keymap, int width, string config, byte disableCache, byte kind = 1) {
        byte[] cb = Encoding.UTF8.GetBytes(cwd);
        if (cb.Length > 32768) return null;
        byte[] kb = keymap == null ? new byte[0] : Encoding.UTF8.GetBytes(keymap);
        byte[] cf = config == null ? new byte[0] : Encoding.UTF8.GetBytes(config);
        int bl = 17 + cb.Length + kb.Length + cf.Length;
        byte[] buf = new byte[5 + bl];
        buf[0] = kind;
        W32(buf, 1, (uint)bl);
        int o = 5;
        W32(buf, o, (uint)cb.Length); o += 4;
        Buffer.BlockCopy(cb, 0, buf, o, cb.Length); o += cb.Length;
        W32(buf, o, unchecked((uint)exitCode)); o += 4;
        W16(buf, o, (ushort)kb.Length); o += 2;
        Buffer.BlockCopy(kb, 0, buf, o, kb.Length); o += kb.Length;
        W32(buf, o, (uint)width); o += 4;
        W16(buf, o, (ushort)cf.Length); o += 2;
        Buffer.BlockCopy(cf, 0, buf, o, cf.Length); o += cf.Length;
        buf[o] = disableCache;
        return buf;
    }
    public static string Parse(byte[] b, int read) {
        if (read < 4) return null;
        int len = (int)(b[0] | (b[1] << 8) | (b[2] << 16) | (b[3] << 24));
        if (len <= 0 || len > 65531 || read < 4 + len) return null;
        return Encoding.UTF8.GetString(b, 4, len);
    }
}
"@
$frameHash = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($script:FrameSrc))).Replace('-', '')
$frameAsm = Join-Path $PSScriptRoot "StarshipFrame-$frameHash.dll"
try {
    if (Test-Path -LiteralPath $frameAsm) {
        Add-Type -Path $frameAsm
    } else {
        Add-Type -TypeDefinition $script:FrameSrc -OutputAssembly $frameAsm
        Add-Type -Path $frameAsm
    }
} catch {
    Remove-Item -LiteralPath $frameAsm -Force -ErrorAction SilentlyContinue
    if ($null -eq ('StarshipFrame' -as [type])) {
        Add-Type -TypeDefinition $script:FrameSrc
    }
}

# A process's cwd stays open for its lifetime, so the daemon must not start in a
# repo or that repo cannot be deleted.
function Get-StarshipDaemonWorkingDir {
    param([string[]]$Candidates = @($env:SystemRoot, $env:TEMP, $env:TMP))
    foreach ($dir in $Candidates) {
        if ([string]::IsNullOrWhiteSpace($dir)) { continue }
        $item = Get-Item -LiteralPath $dir -Force -ErrorAction SilentlyContinue
        if ($item -isnot [System.IO.FileSystemInfo] -or -not $item.PSIsContainer) { continue }
        # Walk up on $item.FullName, not $dir: the raw value may be relative, and
        # Start-Process would resolve it against this shell's cwd.
        $p = $item.FullName
        while ($p -and -not (Test-Path -LiteralPath ([System.IO.Path]::Combine($p, '.git')) -ErrorAction SilentlyContinue)) {
            $p = [System.IO.Path]::GetDirectoryName($p)
        }
        if (-not $p) { return $item.FullName }
    }
}

function Test-FullyQualifiedPath {
    param([string]$Path)
    return $Path -match '^(?:[A-Za-z]:[\\/]|\\\\|//)'
}

function Start-StarshipDaemon {
    $script:DaemonDown = $false
    if ([string]::IsNullOrEmpty($script:DaemonPath)) {
        return
    }
    $procName = [System.IO.Path]::GetFileNameWithoutExtension($script:DaemonPath)
    $procPattern = [System.Management.Automation.WildcardPattern]::Escape($procName)
    $mutex = $null
    try {
        $mutex = [System.Threading.Mutex]::new($false, "Local\starship-daemon-launch")
        try {
            $null = $mutex.WaitOne()
        } catch {}
        if ((Get-Process -Name $procPattern -ErrorAction SilentlyContinue).Count -eq 0) {
            # Start-Process resolves a bare FilePath through PATH, and root-relative
            # paths against the caller's drive, so make the path fully qualified
            # before changing the child cwd.
            $daemonPath = $script:DaemonPath
            if (-not (Test-FullyQualifiedPath $daemonPath)) {
                if ($daemonPath -notmatch '[\\/:]') {
                    $name = [System.Management.Automation.WildcardPattern]::Escape($daemonPath)
                    $cmd = Get-Command -Name $name -CommandType Application -ErrorAction SilentlyContinue |
                        Select-Object -First 1
                    if ($cmd) { $daemonPath = $cmd.Source }
                }
                if (-not (Test-FullyQualifiedPath $daemonPath)) {
                    $file = Get-Item -LiteralPath $daemonPath -Force -ErrorAction SilentlyContinue
                    if ($file -is [System.IO.FileInfo]) { $daemonPath = $file.FullName }
                }
            }
            $splat = @{ FilePath = $daemonPath; WindowStyle = 'Hidden' }
            $park = Get-StarshipDaemonWorkingDir
            # A path we could not resolve keeps its old launch behavior.
            if ($park -and (Test-FullyQualifiedPath $daemonPath)) {
                $splat.WorkingDirectory = $park
            }
            $null = Start-Process @splat
        }
    } finally {
        if ($null -ne $mutex) {
            try {
                $mutex.ReleaseMutex()
            } catch {}
            $mutex.Dispose()
        }
    }
}

function Get-StarshipRespBuf {
    if ($null -eq $script:RespBuf) {
        $script:RespBuf = [byte[]]::new(65536)
    }
    return ,$script:RespBuf
}

function Get-StarshipPrompt {
    param([int]$ExitCode, [string]$Keymap, [int]$Width)

    if ($script:DaemonDown) {
        return $null
    }

    $pipe = $script:DaemonPipe
    if ($null -eq $pipe) {
        $pipeName = $script:DaemonPipeName
        $p = $null
        try {
            $p = [System.IO.Pipes.NamedPipeClientStream]::new(".", $pipeName)
            $p.Connect(250)
            $p.ReadMode = [System.IO.Pipes.PipeTransmissionMode]::Message
            $pipe = $p
        } catch {
            if ($null -ne $p) {
                $p.Dispose()
            }
            $script:DaemonDown = $true
            return $null
        }
        $script:DaemonPipe = $pipe
    }

    $cwd = $PWD.ProviderPath

    $currentCfg = $null
    $cfgChanged = $false
    $result = $null
    $ioFailed = $false
    try {
        $currentCfg = $env:STARSHIP_CONFIG
        $cfgChanged = $currentCfg -ne $script:LastStarshipConfig
        $config = if ($cfgChanged) {
            $currentCfg
        } else {
            $null
        }
        $disableCache = 0
        if ($env:STARSHIP_DAEMON_CACHE -eq "0") {
            $disableCache = 1
        }

        $buildKey = "$cwd|$ExitCode|$Keymap|$Width|$config|$disableCache"
        if ($buildKey -ne $script:LastBuildKey) {
            $script:LastBuildKey = $buildKey
            $script:LastBuildBuf = [StarshipFrame]::Build($cwd, $ExitCode, $Keymap, $Width, $config, [byte]$disableCache)
        }
        $request = $script:LastBuildBuf
        if ($null -eq $request) {
            return $null
        }

        $ioFailed = $true
        $pipe.Write($request, 0, $request.Length)

        $respBuf = Get-StarshipRespBuf
        $task = $pipe.ReadAsync($respBuf, 0, $respBuf.Length)
        if (-not $task.Wait(5000)) {
            throw [System.TimeoutException]::new("starship-daemon read timed out")
        }
        $read = $task.Result
        $result = [StarshipFrame]::Parse($respBuf, $read)
        $ioFailed = $false
    } catch {
        if ($DebugPreference -notin 'Stop', 'Inquire') {
            Write-Debug "Get-StarshipPrompt: $_"
        }
    }

    if ($ioFailed) {
        $pipe.Dispose()
        $script:DaemonPipe = $null
        $script:DaemonDown = $true
        return $null
    }

    if ($null -eq $result -and -not $pipe.IsMessageComplete) {
        $pipe.Dispose()
        $script:DaemonPipe = $null
    }

    if ($cfgChanged) {
        $script:LastStarshipConfig = $currentCfg
    }
    return $result
}

function Get-StarshipDaemonTimings {
    param(
        [string]$Cwd = $PWD.ProviderPath,
        [int]$ExitCode = 0,
        [string]$Keymap = "emacs"
    )

    $pipe = $script:DaemonPipe
    if ($null -eq $pipe) {
        $pipe = try {
            $pipeName = $script:DaemonPipeName
            $p = [System.IO.Pipes.NamedPipeClientStream]::new(".", $pipeName)
            try {
                $p.Connect(2000)
                $p.ReadMode = [System.IO.Pipes.PipeTransmissionMode]::Message
                $p
            } catch {
                $p.Dispose()
                throw
            }
        } catch {
            throw "starship-daemon is not reachable on pipe '$pipeName'. Start it with Start-StarshipDaemon."
        }
        $script:DaemonPipe = $pipe
    }

    $ioFailed = $false
    try {
        if ([string]::IsNullOrEmpty($Cwd)) {
            $Cwd = $PWD.ProviderPath
        }
        $width = 120
        try {
            $width = $Host.UI.RawUI.WindowSize.Width
        } catch {}
        $config = $env:STARSHIP_CONFIG

        $request = [StarshipFrame]::Build($Cwd, $ExitCode, $Keymap, $width, $config, [byte]0, [byte]2)
        if ($null -eq $request) {
            throw "failed to encode timings request"
        }

        $respBuf = Get-StarshipRespBuf
        $ioFailed = $true
        $pipe.Write($request, 0, $request.Length)
        $task = $pipe.ReadAsync($respBuf, 0, $respBuf.Length)
        if (-not $task.Wait(15000)) {
            throw "timings read timed out after 15s"
        }
        $read = $task.Result
        $ioFailed = $false
        $result = [StarshipFrame]::Parse($respBuf, $read)
        if ($null -eq $result) {
            $ioFailed = $true
            throw "invalid timings response from daemon"
        }
        return $result
    } catch {
        if ($ioFailed) {
            $pipe.Dispose()
            $script:DaemonPipe = $null
        }
        throw
    }
}

function Disconnect-StarshipDaemon {
    if ($null -ne $script:DaemonPipe) {
        $script:DaemonPipe.Dispose()
        $script:DaemonPipe = $null
    }
}

function Stop-StarshipDaemon {
    Disconnect-StarshipDaemon
    if ([string]::IsNullOrEmpty($script:DaemonPath)) {
        return
    }
    $procName = [System.IO.Path]::GetFileNameWithoutExtension($script:DaemonPath)
    $procPattern = [System.Management.Automation.WildcardPattern]::Escape($procName)
    Get-Process -Name $procPattern -ErrorAction SilentlyContinue |
        Stop-Process -Force -ErrorAction SilentlyContinue
    # Wait for the process to disappear so Restart-StarshipDaemon's start guard
    # does not see a terminating process and skip the relaunch.
    $stopped = $false
    for ($i = 0; $i -lt 50; $i++) {
        if (-not (Get-Process -Name $procPattern -ErrorAction Ignore)) { $stopped = $true; break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $stopped) {
        Write-Warning "starship-daemon process '$procName' did not exit within 5 seconds."
    }
    $script:DaemonDown = $false
}

function Restart-StarshipDaemon {
    Stop-StarshipDaemon
    Start-StarshipDaemon
}

function Clear-StarshipDaemonCache {
    Disconnect-StarshipDaemon
    $pipeName = $script:DaemonPipeName
    $pipe = $null
    try {
        $pipe = [System.IO.Pipes.NamedPipeClientStream]::new(
            ".",
            $pipeName,
            [System.IO.Pipes.PipeDirection]::InOut,
            [System.IO.Pipes.PipeOptions]::Asynchronous
        )
        try {
            $pipe.Connect(2000)
            $pipe.ReadMode = [System.IO.Pipes.PipeTransmissionMode]::Message
        } catch {
            $reason = if ($_.Exception.InnerException) { $_.Exception.InnerException.Message } else { $_.Exception.Message }
            $pipe.Dispose()
            $pipe = $null
            throw "starship-daemon is not reachable on pipe '$pipeName': $reason"
        }

        $request = [StarshipFrame]::Build(".", 0, "", 120, $null, [byte]0, [byte]3)
        if ($null -eq $request) {
            throw "failed to encode cache-clear request"
        }
        $pipe.Write($request, 0, $request.Length)

        $respBuf = [byte[]]::new(65536)
        $cts = [System.Threading.CancellationTokenSource]::new()
        try {
            $task = $pipe.ReadAsync($respBuf, 0, $respBuf.Length, $cts.Token)
            try {
                if (-not $task.Wait(5000)) {
                    $cts.Cancel()
                    throw "starship-daemon cache-clear read timed out"
                }
            } catch [System.AggregateException] {
                throw "starship-daemon cache-clear read failed: $($_.Exception.InnerException.Message)"
            }
            $result = [StarshipFrame]::Parse($respBuf, $task.Result)
        } finally {
            $cts.Dispose()
        }
        if ($result -ne "OK") {
            throw "unexpected cache-clear response from daemon: '$result'"
        }
        $script:DaemonDown = $false
    } finally {
        if ($null -ne $pipe) {
            $pipe.Dispose()
        }
    }
}

$MyInvocation.MyCommand.ScriptBlock.Module.OnRemove = { Disconnect-StarshipDaemon }

$env:VIRTUAL_ENV_DISABLE_PROMPT = 1
$env:STARSHIP_SHELL = if ($PSVersionTable.PSVersion.Major -gt 5) {
    "pwsh"
} else {
    "powershell"
}

if (-not $env:STARSHIP_DAEMON_NO_AUTOSTART) {
    Start-StarshipDaemon
}

try {
    Set-PSReadLineOption -ContinuationPrompt "· "
} catch {}

function global:prompt {
    $origDollarQuestion = $global:?
    $origLastExitCode = $global:LASTEXITCODE

    try {
        Invoke-Starship-PreCommand
    } catch {}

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
        $keymap = if ([Microsoft.PowerShell.PSConsoleReadLine]::InViCommandMode()) {
            "vi"
        } else {
            "emacs"
        }
        $result = Get-StarshipPrompt -ExitCode $exitCode -Keymap $keymap -Width $Host.UI.RawUI.WindowSize.Width
    } catch {}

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

Export-ModuleMember -Function global:prompt, Start-StarshipDaemon, Stop-StarshipDaemon, Restart-StarshipDaemon, Clear-StarshipDaemonCache, Get-StarshipDaemonTimings
