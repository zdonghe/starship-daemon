#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0' }

Describe 'starship-daemon' {
BeforeAll {
    $script:RepoRoot = Split-Path $PSScriptRoot -Parent
    $script:TempRoot = [System.IO.Path]::Combine(
        [System.IO.Path]::GetTempPath(),
        "starship-daemon-pester-$([guid]::NewGuid().ToString('N'))")
    $null = [System.IO.Directory]::CreateDirectory($script:TempRoot)
    $script:StageRoot = [System.IO.Path]::Combine(
        [System.IO.Path]::GetTempPath(),
        'starship-daemon-pester-stages')
    if ([System.IO.Directory]::Exists($script:StageRoot)) {
        Get-ChildItem -LiteralPath $script:StageRoot -Directory |
            Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    }
    $null = [System.IO.Directory]::CreateDirectory($script:StageRoot)
    $script:Stage = Join-Path $script:StageRoot ("run-" + [guid]::NewGuid().ToString('N'))
    $null = [System.IO.Directory]::CreateDirectory($script:Stage)

    Copy-Item -LiteralPath (Join-Path $script:RepoRoot 'starship-daemon.psm1') -Destination $script:Stage -Force
    $clientDll = if ($env:STARSHIP_DAEMON_TEST_CLIENT_DLL) {
        $env:STARSHIP_DAEMON_TEST_CLIENT_DLL
    } else {
        Join-Path $script:RepoRoot 'client\publish\StarshipDaemon.Client.dll'
    }
    if (-not [System.IO.File]::Exists($clientDll)) {
        throw "Publish the client first: $clientDll is missing."
    }
    Copy-Item -LiteralPath $clientDll -Destination $script:Stage -Force
    $script:ModulePath = Join-Path $script:Stage 'starship-daemon.psm1'
    $script:TestConfigPath = Join-Path $script:TempRoot 'starship.toml'
    [System.IO.File]::WriteAllText($script:TestConfigPath, "add_newline = false`n")

    $script:SavedEnvironment = @{
        STARSHIP_DAEMON_NO_AUTOSTART = $env:STARSHIP_DAEMON_NO_AUTOSTART
        STARSHIP_DAEMON_PIPE = $env:STARSHIP_DAEMON_PIPE
        STARSHIP_DAEMON_PATH = $env:STARSHIP_DAEMON_PATH
        STARSHIP_DAEMON_CACHE = $env:STARSHIP_DAEMON_CACHE
        STARSHIP_CONFIG = $env:STARSHIP_CONFIG
    }
    $script:SavedPreCommand = $null
    if (Test-Path function:Invoke-Starship-PreCommand) {
        $script:SavedPreCommand = (Get-Command Invoke-Starship-PreCommand).ScriptBlock
    }

    $script:ActiveServers = [System.Collections.Generic.List[object]]::new()

    function ConvertTo-SingleQuoted {
        param([string]$Value)
        return "'" + $Value.Replace("'", "''") + "'"
    }

    function Start-FakePipeServer {
        param(
            [string]$PipeName,
            [string[]]$Responses,
            [int]$Connections = 1,
            [int]$RequestsPerConnection = 1
        )

        $ready = Join-Path $script:TempRoot ("ready-" + [guid]::NewGuid().ToString('N'))
        $powerShell = [powershell]::Create()
        $null = $powerShell.AddScript({
            param($pipeName, $responses, $connections, $requestsPerConnection, $readyPath)
            $records = [System.Collections.Generic.List[string]]::new()
            for ($connection = 0; $connection -lt $connections; $connection++) {
                $server = [System.IO.Pipes.NamedPipeServerStream]::new(
                    $pipeName,
                    [System.IO.Pipes.PipeDirection]::InOut,
                    $connections,
                    [System.IO.Pipes.PipeTransmissionMode]::Message,
                    [System.IO.Pipes.PipeOptions]::Asynchronous)
                try {
                    if ($connection -eq 0) {
                        [System.IO.File]::WriteAllText($readyPath, 'ready')
                    }
                    $wait = $server.WaitForConnectionAsync()
                    if (-not $wait.Wait(10000)) {
                        throw "timed out waiting for a client on pipe '$pipeName'"
                    }
                    for ($request = 0; $request -lt $requestsPerConnection; $request++) {
                        $buffer = [byte[]]::new(65536)
                        $read = $server.Read($buffer, 0, $buffer.Length)
                        $records.Add([Convert]::ToBase64String($buffer, 0, $read))

                        $index = ($connection * $requestsPerConnection) + $request
                        $payload = [Text.Encoding]::UTF8.GetBytes([string]$responses[$index])
                        $frame = [byte[]]::new(4 + $payload.Length)
                        [BitConverter]::GetBytes([uint32]$payload.Length).CopyTo($frame, 0)
                        [Buffer]::BlockCopy($payload, 0, $frame, 4, $payload.Length)
                        $server.Write($frame, 0, $frame.Length)
                        $server.Flush()
                    }
                    $server.Disconnect()
                } finally {
                    $server.Dispose()
                }
            }
            return $records.ToArray()
        }).AddArgument($PipeName).AddArgument($Responses).AddArgument($Connections).
            AddArgument($RequestsPerConnection).AddArgument($ready)

        $async = $powerShell.BeginInvoke()
        $server = [pscustomobject]@{
            PowerShell = $powerShell
            AsyncResult = $async
            ReadyPath = $ready
        }
        $script:ActiveServers.Add($server)

        $deadline = [DateTime]::UtcNow.AddSeconds(5)
        while (-not [System.IO.File]::Exists($ready)) {
            if ($async.IsCompleted) {
                try {
                    $null = $powerShell.EndInvoke($async)
                } catch {
                    throw "pipe server failed before it was ready: $($_.Exception.Message)"
                }
                throw 'pipe server exited before it was ready'
            }
            if ([DateTime]::UtcNow -gt $deadline) {
                throw "pipe server '$PipeName' did not become ready"
            }
            [System.Threading.Thread]::Sleep(10)
        }
        return $server
    }

    function Complete-FakePipeServer {
        param($Server)
        try {
            $output = $Server.PowerShell.EndInvoke($Server.AsyncResult)
        } finally {
            $Server.PowerShell.Dispose()
            if ([System.IO.File]::Exists($Server.ReadyPath)) {
                [System.IO.File]::Delete($Server.ReadyPath)
            }
            $null = $script:ActiveServers.Remove($Server)
        }
        $frames = [System.Collections.Generic.List[string]]::new()
        foreach ($item in $output) {
            $frames.Add([string]$item)
        }
        return $frames.ToArray()
    }

    function Start-ConnectionProbe {
        param([string]$PipeName, [int]$TimeoutMilliseconds = 750)
        $ready = Join-Path $script:TempRoot ("probe-" + [guid]::NewGuid().ToString('N'))
        $powerShell = [powershell]::Create()
        $null = $powerShell.AddScript({
            param($pipeName, $timeoutMilliseconds, $readyPath)
            $server = [System.IO.Pipes.NamedPipeServerStream]::new(
                $pipeName,
                [System.IO.Pipes.PipeDirection]::InOut,
                1,
                [System.IO.Pipes.PipeTransmissionMode]::Message,
                [System.IO.Pipes.PipeOptions]::Asynchronous)
            try {
                [System.IO.File]::WriteAllText($readyPath, 'ready')
                $wait = $server.WaitForConnectionAsync()
                if ($wait.Wait($timeoutMilliseconds)) {
                    return 'connected'
                }
                return 'idle'
            } finally {
                $server.Dispose()
            }
        }).AddArgument($PipeName).AddArgument($TimeoutMilliseconds).AddArgument($ready)
        $async = $powerShell.BeginInvoke()
        $probe = [pscustomobject]@{ PowerShell = $powerShell; AsyncResult = $async; ReadyPath = $ready }
        $deadline = [DateTime]::UtcNow.AddSeconds(5)
        while (-not [System.IO.File]::Exists($ready)) {
            if ([DateTime]::UtcNow -gt $deadline) {
                throw 'connection probe did not become ready'
            }
            [System.Threading.Thread]::Sleep(10)
        }
        return $probe
    }

    function Complete-ConnectionProbe {
        param($Probe)
        try {
            $output = $Probe.PowerShell.EndInvoke($Probe.AsyncResult)
            return [string]($output | Select-Object -First 1)
        } finally {
            $Probe.PowerShell.Dispose()
            if ([System.IO.File]::Exists($Probe.ReadyPath)) {
                [System.IO.File]::Delete($Probe.ReadyPath)
            }
        }
    }

    function Get-RequestInfo {
        param([string]$Base64Frame)
        $bytes = [Convert]::FromBase64String($Base64Frame)
        $offset = 5
        $cwdLength = [BitConverter]::ToInt32($bytes, $offset)
        $offset += 4
        $cwd = [Text.Encoding]::UTF8.GetString($bytes, $offset, $cwdLength)
        $offset += $cwdLength
        $exitCode = [BitConverter]::ToInt32($bytes, $offset)
        $offset += 4
        $keymapLength = [BitConverter]::ToUInt16($bytes, $offset)
        $offset += 2
        $keymap = [Text.Encoding]::UTF8.GetString($bytes, $offset, $keymapLength)
        $offset += $keymapLength
        $width = [BitConverter]::ToInt32($bytes, $offset)
        $offset += 4
        $configLength = [BitConverter]::ToUInt16($bytes, $offset)
        $offset += 2
        $config = [Text.Encoding]::UTF8.GetString($bytes, $offset, $configLength)
        return [pscustomobject]@{
            Kind = [int]$bytes[0]
            Cwd = $cwd
            ExitCode = $exitCode
            Keymap = $keymap
            Width = $width
            Config = $config
            DisableCache = $bytes[$bytes.Length - 1] -ne 0
        }
    }

    function Get-HostExecutable {
        return [System.Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
    }

    function Invoke-ChildPowerShell {
        param([string]$ScriptText, [int]$TimeoutMilliseconds = 30000)
        $id = [guid]::NewGuid().ToString('N')
        $scriptPath = Join-Path $script:TempRoot "child-$id.ps1"
        $outputPath = Join-Path $script:TempRoot "child-$id.out"
        [System.IO.File]::WriteAllText($scriptPath, $ScriptText, [Text.UTF8Encoding]::new($false))

        $startInfo = [System.Diagnostics.ProcessStartInfo]::new()
        $startInfo.FileName = Get-HostExecutable
        $startInfo.Arguments = "-NoProfile -NonInteractive -File `"$scriptPath`""
        $startInfo.UseShellExecute = $false
        $startInfo.CreateNoWindow = $true

        $process = [System.Diagnostics.Process]::Start($startInfo)
        try {
            if (-not $process.WaitForExit($TimeoutMilliseconds)) {
                $process.Kill()
                throw "child PowerShell timed out after $TimeoutMilliseconds ms"
            }
            $content = $null
            if ([System.IO.File]::Exists($outputPath)) {
                $content = [System.IO.File]::ReadAllText($outputPath)
            }
            return [pscustomobject]@{
                ExitCode = $process.ExitCode
                Output = $content
                StdOut = ''
                StdErr = ''
            }
        } finally {
            $process.Dispose()
        }
    }

    function Get-ProcessCountByName {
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
        while ($true) {
            $count = Get-ProcessCountByName $Name
            if ($count -eq $Expected) {
                return $true
            }
            if ([DateTime]::UtcNow -gt $deadline) {
                return $false
            }
            [System.Threading.Thread]::Sleep(50)
        }
    }

    function New-DaemonCopy {
        param([string]$Label)
        if ([string]::IsNullOrEmpty($env:STARSHIP_DAEMON_TEST_EXE) -or
            -not [System.IO.File]::Exists($env:STARSHIP_DAEMON_TEST_EXE)) {
            return $null
        }
        $suffix = [guid]::NewGuid().ToString('N').Substring(0, 8)
        $processName = "sd-e2e-$Label-$suffix"
        $path = Join-Path $script:TempRoot ($processName + '.exe')
        Copy-Item -LiteralPath $env:STARSHIP_DAEMON_TEST_EXE -Destination $path -Force
        return [pscustomobject]@{
            Path = $path
            ProcessName = $processName
            PipeName = "starship-daemon-e2e-$Label-$suffix"
        }
    }

    $env:STARSHIP_DAEMON_NO_AUTOSTART = '1'
    $env:STARSHIP_DAEMON_PIPE = "starship-daemon-pester-missing-$([guid]::NewGuid().ToString('N'))"
    $env:STARSHIP_DAEMON_PATH = $null
    $env:STARSHIP_DAEMON_CACHE = $null
    $env:STARSHIP_CONFIG = $null
    Import-Module $script:ModulePath -Force
}

AfterAll {
    if ($null -ne $script:SavedPreCommand) {
        Set-Item -Path function:global:Invoke-Starship-PreCommand -Value $script:SavedPreCommand
    } else {
        Remove-Item -Path function:global:Invoke-Starship-PreCommand -ErrorAction SilentlyContinue
    }
    Remove-Module starship-daemon -Force -ErrorAction SilentlyContinue
    foreach ($key in $script:SavedEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($key, $script:SavedEnvironment[$key])
    }
    if ([System.IO.Directory]::Exists($script:TempRoot)) {
        Remove-Item -LiteralPath $script:TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

BeforeEach {
    $env:STARSHIP_DAEMON_NO_AUTOSTART = '1'
    $env:STARSHIP_DAEMON_PIPE = "starship-daemon-pester-$([guid]::NewGuid().ToString('N'))"
    $env:STARSHIP_DAEMON_CACHE = $null
    $env:STARSHIP_CONFIG = $null
    [StarshipDaemon.Client.PromptClient]::ResetSession()
}

AfterEach {
    [StarshipDaemon.Client.PromptClient]::ResetSession()
    foreach ($server in @($script:ActiveServers)) {
        try {
            $server.PowerShell.Stop()
        } catch {
        }
        try {
            $server.PowerShell.Dispose()
        } catch {
        }
        $null = $script:ActiveServers.Remove($server)
    }
}

Describe 'module contract' {
    It 'exports the prompt and management functions' {
        foreach ($name in 'prompt', 'Start-StarshipDaemon', 'Stop-StarshipDaemon',
            'Restart-StarshipDaemon', 'Clear-StarshipDaemonCache', 'Get-StarshipDaemonTimings') {
            $command = Get-Command -Name $name -ErrorAction SilentlyContinue
            $command | Should -Not -BeNullOrEmpty
        }
        (Get-Command prompt).CommandType | Should -Be 'Function'
        (Get-Module starship-daemon).OnRemove | Should -Not -BeNullOrEmpty
    }

    It 'contains no runtime protocol implementation or compilation' {
        $source = [System.IO.File]::ReadAllText($script:ModulePath)
        foreach ($forbidden in 'Add-Type', 'SHA256', 'StarshipFrame', 'Set-PSReadLineOption',
            'Get-Process', 'Start-Process', 'Get-Command', 'Join-Path', 'Test-Path') {
            $source | Should -Not -Match ([regex]::Escape($forbidden))
        }
        [System.IO.File]::Exists((Join-Path $script:Stage 'StarshipDaemon.Client.dll')) | Should -BeTrue
    }

    It 'imports with an empty daemon path and auto-start enabled' {
        $outputPath = Join-Path $script:TempRoot ("empty-path-$([guid]::NewGuid().ToString('N')).out")
        $script = @"
`$env:STARSHIP_DAEMON_NO_AUTOSTART = `$null
`$env:STARSHIP_DAEMON_PATH = `$null
`$env:STARSHIP_DAEMON_PIPE = 'starship-daemon-empty-path-missing'
Import-Module $(ConvertTo-SingleQuoted $script:ModulePath) -Force
[System.IO.File]::WriteAllText($(ConvertTo-SingleQuoted $outputPath), 'ok')
"@

        $result = Invoke-ChildPowerShell -ScriptText $script

        $result.ExitCode | Should -Be 0
        [System.IO.File]::ReadAllText($outputPath) | Should -BeExactly 'ok'
    }

    It 'does not replace an existing PreCommand hook during import' {
        $outputPath = Join-Path $script:TempRoot ("hook-$([guid]::NewGuid().ToString('N')).out")
        $markerPath = Join-Path $script:TempRoot ("hook-marker-$([guid]::NewGuid().ToString('N')).txt")
        $script = @"
`$env:STARSHIP_DAEMON_NO_AUTOSTART = '1'
`$env:STARSHIP_DAEMON_PIPE = 'starship-daemon-hook-missing'
function global:Invoke-Starship-PreCommand {
    [System.IO.File]::AppendAllText($(ConvertTo-SingleQuoted $markerPath), 'called')
}
Import-Module $(ConvertTo-SingleQuoted $script:ModulePath) -Force
`$rendered = prompt
[System.IO.File]::WriteAllText($(ConvertTo-SingleQuoted $outputPath), `$rendered)
"@

        $result = Invoke-ChildPowerShell -ScriptText $script

        $result.ExitCode | Should -Be 0
        [System.IO.File]::ReadAllText($markerPath) | Should -BeExactly 'called'
        [System.IO.File]::ReadAllText($outputPath) | Should -Match '^PS .+> $'
    }

    It 'does not initialize PSReadLine from the background prewarm thread' {
        $outputPath = Join-Path $script:TempRoot ("psreadline-$([guid]::NewGuid().ToString('N')).out")
        $script = @"
`$env:STARSHIP_DAEMON_NO_AUTOSTART = '1'
`$env:STARSHIP_DAEMON_PATH = `$null
`$env:STARSHIP_DAEMON_PIPE = 'starship-daemon-psreadline-missing'
Import-Module PSReadLine -ErrorAction Stop
Import-Module $(ConvertTo-SingleQuoted $script:ModulePath) -Force
[System.Threading.Thread]::Sleep(400)
try {
    Set-PSReadLineOption -ContinuationPrompt '| '
    Set-PSReadLineKeyHandler -Key Shift+Tab -Function MenuComplete
    `$null = prompt
    [System.IO.File]::WriteAllText($(ConvertTo-SingleQuoted $outputPath), 'ok')
} catch {
    [System.IO.File]::WriteAllText($(ConvertTo-SingleQuoted $outputPath), `$_.Exception.ToString())
    exit 1
}
"@

        $result = Invoke-ChildPowerShell -ScriptText $script
        $content = [System.IO.File]::ReadAllText($outputPath)

        $result.ExitCode | Should -Be 0 -Because $content
        $content | Should -BeExactly 'ok'
    }
}

Describe 'prompt and request cache' {
    It 'renders daemon responses and preserves LASTEXITCODE' {
        $env:STARSHIP_DAEMON_PIPE = "starship-daemon-pester-$([guid]::NewGuid().ToString('N'))"
        $server = Start-FakePipeServer -PipeName $env:STARSHIP_DAEMON_PIPE -Responses @('bench> ', 'next> ') -RequestsPerConnection 2
        $global:LASTEXITCODE = 42

        $first = prompt
        $second = prompt

        $first | Should -BeExactly 'bench> '
        $second | Should -BeExactly 'next> '
        $global:LASTEXITCODE | Should -Be 42
        $frames = @(Complete-FakePipeServer $server)
        $frames.Count | Should -Be 2
        $firstRequest = Get-RequestInfo $frames[0]
        $firstRequest.Kind | Should -Be 1
        $firstRequest.Cwd | Should -Be $PWD.ProviderPath
        $firstRequest.ExitCode | Should -Be 0
        $firstRequest.Width | Should -BeGreaterThan 0
        $firstRequest.Keymap | Should -BeIn @('vi', 'emacs')
    }

    It 'sends config only when it changes and reflects the disable-cache switch' {
        $env:STARSHIP_DAEMON_PIPE = "starship-daemon-pester-$([guid]::NewGuid().ToString('N'))"
        $server = Start-FakePipeServer -PipeName $env:STARSHIP_DAEMON_PIPE -Responses @('one', 'two', 'three') -RequestsPerConnection 3

        prompt | Should -BeExactly 'one'
        $env:STARSHIP_CONFIG = 'C:\starship-test.toml'
        $env:STARSHIP_DAEMON_CACHE = '0'
        prompt | Should -BeExactly 'two'
        $env:STARSHIP_DAEMON_CACHE = $null
        prompt | Should -BeExactly 'three'

        $frames = @(Complete-FakePipeServer $server)
        $requests = @($frames | ForEach-Object { Get-RequestInfo $_ })
        $requests[0].Config | Should -BeNullOrEmpty
        $requests[0].DisableCache | Should -BeFalse
        $requests[1].Config | Should -Be 'C:\starship-test.toml'
        $requests[1].DisableCache | Should -BeTrue
        $requests[2].Config | Should -BeNullOrEmpty
        $requests[2].DisableCache | Should -BeFalse
    }

    It 'calls a profile PreCommand hook before rendering' {
        function global:Invoke-Starship-PreCommand {
            $global:PreCommandCalls = 1 + $global:PreCommandCalls
        }
        $global:PreCommandCalls = 0
        $env:STARSHIP_DAEMON_PIPE = "starship-daemon-pester-$([guid]::NewGuid().ToString('N'))"
        $server = Start-FakePipeServer -PipeName $env:STARSHIP_DAEMON_PIPE -Responses @('hooked> ')

        try {
            prompt | Should -BeExactly 'hooked> '
            $global:PreCommandCalls | Should -Be 1
        } finally {
            $null = Complete-FakePipeServer $server
        }
    }

    It 'falls back and latches down when the daemon is unreachable' {
        $missingPipe = "starship-daemon-pester-missing-$([guid]::NewGuid().ToString('N'))"
        $env:STARSHIP_DAEMON_PIPE = $missingPipe
        [StarshipDaemon.Client.PromptClient]::Reset()
        $expected = "PS $($PWD.ProviderPath)> "

        prompt | Should -BeExactly $expected
        prompt | Should -BeExactly $expected

        [StarshipDaemon.Client.PromptClient]::Reset()
    }
}

Describe 'management commands against fake pipes' {
    It 'clears the cache with a dedicated clear frame and resets the down latch' {
        $env:STARSHIP_DAEMON_PIPE = "starship-daemon-pester-$([guid]::NewGuid().ToString('N'))"
        $fallback = "PS $($PWD.ProviderPath)> "
        prompt | Should -BeExactly $fallback

        $clearServer = Start-FakePipeServer -PipeName $env:STARSHIP_DAEMON_PIPE -Responses @('OK')
        { Clear-StarshipDaemonCache } | Should -Not -Throw
        $clearFrames = @(Complete-FakePipeServer $clearServer)
        $clearRequest = Get-RequestInfo $clearFrames[0]
        $clearRequest.Kind | Should -Be 3
        $clearRequest.Cwd | Should -Be '.'
        $clearRequest.ExitCode | Should -Be 0
        $clearRequest.Keymap | Should -BeNullOrEmpty
        $clearRequest.Width | Should -Be 120
        $clearRequest.Config | Should -BeNullOrEmpty
        $clearRequest.DisableCache | Should -BeFalse

        $promptServer = Start-FakePipeServer -PipeName $env:STARSHIP_DAEMON_PIPE -Responses @('after-clear> ')
        prompt | Should -BeExactly 'after-clear> '
        $null = Complete-FakePipeServer $promptServer
    }

    It 'reports unexpected clear responses as terminating errors' {
        $env:STARSHIP_DAEMON_PIPE = "starship-daemon-pester-$([guid]::NewGuid().ToString('N'))"
        $server = Start-FakePipeServer -PipeName $env:STARSHIP_DAEMON_PIPE -Responses @('NOPE')

        { Clear-StarshipDaemonCache } | Should -Throw -ExpectedMessage '*unexpected cache-clear response*'
        $null = Complete-FakePipeServer $server
    }

    It 'reports an unreachable daemon for clear and timings' {
        $env:STARSHIP_DAEMON_PIPE = "starship-daemon-pester-missing-$([guid]::NewGuid().ToString('N'))"

        { Clear-StarshipDaemonCache } | Should -Throw -ExpectedMessage '*not reachable*'
        { Get-StarshipDaemonTimings -Cwd '/repo' } | Should -Throw -ExpectedMessage '*not reachable*'
    }

    It 'requests and returns daemon timings' {
        $env:STARSHIP_DAEMON_PIPE = "starship-daemon-pester-$([guid]::NewGuid().ToString('N'))"
        $env:STARSHIP_CONFIG = 'C:\timing-config.toml'
        $server = Start-FakePipeServer -PipeName $env:STARSHIP_DAEMON_PIPE -Responses @('timing report')

        $report = Get-StarshipDaemonTimings -Cwd 'C:\repo' -ExitCode 7 -Keymap vi

        $report | Should -BeExactly 'timing report'
        $frames = @(Complete-FakePipeServer $server)
        $request = Get-RequestInfo $frames[0]
        $request.Kind | Should -Be 2
        $request.Cwd | Should -Be 'C:\repo'
        $request.ExitCode | Should -Be 7
        $request.Keymap | Should -Be 'vi'
        $request.Config | Should -Be 'C:\timing-config.toml'
        $request.Width | Should -BeGreaterThan 0
    }
}

Describe 'startup hygiene' {
    It 'does not load Utility, Management, or PSReadLine during import and prompt allocation' {
        $missingPipe = "starship-daemon-hygiene-$([guid]::NewGuid().ToString('N'))"
        $outputPath = Join-Path $script:TempRoot ("hygiene-$([guid]::NewGuid().ToString('N')).out")
        $script = @"
`$env:STARSHIP_DAEMON_NO_AUTOSTART = '1'
`$env:STARSHIP_DAEMON_PIPE = $(ConvertTo-SingleQuoted $missingPipe)
Import-Module $(ConvertTo-SingleQuoted $script:ModulePath) -Force
`$rendered = prompt
`$names = [string[]]@((Get-Module).Name)
[System.IO.File]::WriteAllLines($(ConvertTo-SingleQuoted $outputPath), [string[]]@(`$rendered) + `$names)
"@

        $result = Invoke-ChildPowerShell -ScriptText $script

        $result.ExitCode | Should -Be 0 -Because $result.StdErr
        $lines = [System.IO.File]::ReadAllLines($outputPath)
        $lines[0] | Should -Match '^PS .+> $'
        $loaded = @($lines | Select-Object -Skip 1)
        $loaded | Should -Not -Contain 'Microsoft.PowerShell.Utility'
        $loaded | Should -Not -Contain 'Microsoft.PowerShell.Management'
        $loaded | Should -Not -Contain 'PSReadLine'
    }
}

Describe 'daemon process integration' {
    BeforeAll {
        $script:RealDaemon = $null
        if (-not [string]::IsNullOrEmpty($env:STARSHIP_DAEMON_TEST_EXE) -and
            [System.IO.File]::Exists($env:STARSHIP_DAEMON_TEST_EXE)) {
            $script:RealDaemon = $env:STARSHIP_DAEMON_TEST_EXE
        }
    }

    It 'imports with no autostart without launching a process or connecting to the pipe' {
        $daemon = New-DaemonCopy -Label 'noauto'
        if ($null -eq $daemon) {
            Set-ItResult -Skipped -Because 'STARSHIP_DAEMON_TEST_EXE is not set'
            return
        }
        $readyOutput = Join-Path $script:TempRoot ("noauto-$([guid]::NewGuid().ToString('N')).out")
        $probe = Start-ConnectionProbe -PipeName $daemon.PipeName -TimeoutMilliseconds 750
        $script = @"
`$env:STARSHIP_DAEMON_NO_AUTOSTART = '1'
`$env:STARSHIP_DAEMON_PATH = $(ConvertTo-SingleQuoted $daemon.Path)
`$env:STARSHIP_DAEMON_PIPE = $(ConvertTo-SingleQuoted $daemon.PipeName)
Import-Module $(ConvertTo-SingleQuoted $script:ModulePath) -Force
[System.IO.File]::WriteAllText($(ConvertTo-SingleQuoted $readyOutput), 'imported')
"@

        try {
            $result = Invoke-ChildPowerShell -ScriptText $script
            $result.ExitCode | Should -Be 0 -Because $result.StdErr
            [System.IO.File]::Exists($readyOutput) | Should -BeTrue
            (Get-ProcessCountByName $daemon.ProcessName) | Should -Be 0
            (Complete-ConnectionProbe $probe) | Should -Be 'idle'
        } finally {
            $null = [StarshipDaemon.Client.DaemonClient]::Stop($daemon.Path)
        }
    }

    It 'auto-starts one daemon, then skips launching when an import follows' {
        $daemon = New-DaemonCopy -Label 'auto'
        if ($null -eq $daemon) {
            Set-ItResult -Skipped -Because 'STARSHIP_DAEMON_TEST_EXE is not set'
            return
        }
        $firstOutput = Join-Path $script:TempRoot ("auto-$([guid]::NewGuid().ToString('N')).out")
        $startScript = @"
`$env:STARSHIP_DAEMON_NO_AUTOSTART = `$null
`$env:STARSHIP_DAEMON_PATH = $(ConvertTo-SingleQuoted $daemon.Path)
`$env:STARSHIP_DAEMON_PIPE = $(ConvertTo-SingleQuoted $daemon.PipeName)
`$env:STARSHIP_CONFIG = $(ConvertTo-SingleQuoted $script:TestConfigPath)
Import-Module $(ConvertTo-SingleQuoted $script:ModulePath) -Force
[System.IO.File]::WriteAllText($(ConvertTo-SingleQuoted $firstOutput), 'imported')
"@

        try {
            $first = Invoke-ChildPowerShell -ScriptText $startScript
            $first.ExitCode | Should -Be 0 -Because $first.StdErr
            (Wait-ProcessCount -Name $daemon.ProcessName -Expected 1) | Should -BeTrue
            (Get-ProcessCountByName $daemon.ProcessName) | Should -Be 1

            $markerType = [StarshipDaemon.Client.PromptClient].Assembly.GetType('StarshipDaemon.Client.RunningDaemonMarker')
            $markerProbe = $markerType.GetMethod('IsPresent', [System.Reflection.BindingFlags]'Public,Static')
            $markerPresent = $false
            $markerDeadline = [DateTime]::UtcNow.AddSeconds(3)
            while ([DateTime]::UtcNow -lt $markerDeadline) {
                if ($markerProbe.Invoke($null, @($daemon.ProcessName))) {
                    $markerPresent = $true
                    break
                }
                [System.Threading.Thread]::Sleep(25)
            }
            $markerPresent | Should -BeTrue

            $secondOutput = Join-Path $script:TempRoot ("auto-$([guid]::NewGuid().ToString('N')).out")
            $promptScript = @"
`$env:STARSHIP_DAEMON_NO_AUTOSTART = `$null
`$env:STARSHIP_DAEMON_PATH = $(ConvertTo-SingleQuoted $daemon.Path)
`$env:STARSHIP_DAEMON_PIPE = $(ConvertTo-SingleQuoted $daemon.PipeName)
`$env:STARSHIP_CONFIG = $(ConvertTo-SingleQuoted $script:TestConfigPath)
Import-Module $(ConvertTo-SingleQuoted $script:ModulePath) -Force
`$rendered = ''
for (`$i = 0; `$i -lt 100; `$i++) {
    `$candidate = prompt
    `$fallback = "PS `$(`$PWD.ProviderPath)> "
    if (`$candidate -ne `$fallback) { `$rendered = `$candidate; break }
    [StarshipDaemon.Client.PromptClient]::Disconnect()
    [StarshipDaemon.Client.PromptClient]::Reset()
    [System.Threading.Thread]::Sleep(25)
}
[System.IO.File]::WriteAllText($(ConvertTo-SingleQuoted $secondOutput), `$rendered)
"@
            $second = Invoke-ChildPowerShell -ScriptText $promptScript
            $second.ExitCode | Should -Be 0 -Because $second.StdErr
            (Get-ProcessCountByName $daemon.ProcessName) | Should -Be 1
            $rendered = [System.IO.File]::ReadAllText($secondOutput)
            $rendered | Should -Not -BeNullOrEmpty
        } finally {
            $null = [StarshipDaemon.Client.DaemonClient]::Stop($daemon.Path)
            $null = Wait-ProcessCount -Name $daemon.ProcessName -Expected 0
        }
    }

    It 'manages a real daemon for start, clear, timings, stop, and restart' {
        $daemon = New-DaemonCopy -Label 'manage'
        if ($null -eq $daemon) {
            Set-ItResult -Skipped -Because 'STARSHIP_DAEMON_TEST_EXE is not set'
            return
        }
        $outputPath = Join-Path $script:TempRoot ("manage-$([guid]::NewGuid().ToString('N')).out")
        $script = @"
`$env:STARSHIP_DAEMON_NO_AUTOSTART = '1'
`$env:STARSHIP_DAEMON_PATH = $(ConvertTo-SingleQuoted $daemon.Path)
`$env:STARSHIP_DAEMON_PIPE = $(ConvertTo-SingleQuoted $daemon.PipeName)
`$env:STARSHIP_CONFIG = $(ConvertTo-SingleQuoted $script:TestConfigPath)
function Get-DaemonCount {
    `$items = [System.Diagnostics.Process]::GetProcessesByName($(ConvertTo-SingleQuoted $daemon.ProcessName))
    `$count = `$items.Count
    foreach (`$item in `$items) { `$item.Dispose() }
    return `$count
}
Import-Module $(ConvertTo-SingleQuoted $script:ModulePath) -Force

Start-StarshipDaemon
`$started = `$false
for (`$i = 0; `$i -lt 100; `$i++) {
    if ((Get-DaemonCount) -eq 1) { `$started = `$true; break }
    [System.Threading.Thread]::Sleep(25)
}

`$cleared = `$false
for (`$i = 0; `$i -lt 20; `$i++) {
    try {
        Clear-StarshipDaemonCache
        `$cleared = `$true
        break
    } catch {
        [System.Threading.Thread]::Sleep(50)
    }
}
`$timingsOk = `$false
try {
    `$report = Get-StarshipDaemonTimings -Cwd `$PWD.ProviderPath
    `$timingsOk = `$report.Length -gt 0
} catch {
}

Stop-StarshipDaemon
`$afterStop = Get-DaemonCount

Start-StarshipDaemon
`$restarted = `$false
for (`$i = 0; `$i -lt 100; `$i++) {
    if ((Get-DaemonCount) -eq 1) { `$restarted = `$true; break }
    [System.Threading.Thread]::Sleep(25)
}

Restart-StarshipDaemon
`$afterRestart = 0
for (`$i = 0; `$i -lt 100; `$i++) {
    `$afterRestart = Get-DaemonCount
    if (`$afterRestart -eq 1) { break }
    [System.Threading.Thread]::Sleep(25)
}

[System.IO.File]::WriteAllLines($(ConvertTo-SingleQuoted $outputPath), [string[]]@(
    "started=`$started",
    "cleared=`$cleared",
    "timings=`$timingsOk",
    "afterStop=`$afterStop",
    "afterRestart=`$afterRestart"
))
"@

        try {
            $result = Invoke-ChildPowerShell -ScriptText $script
            $result.ExitCode | Should -Be 0
            $lines = [System.IO.File]::ReadAllLines($outputPath)
            $lines | Should -Contain 'started=True'
            $lines | Should -Contain 'cleared=True'
            $lines | Should -Contain 'timings=True'
            $lines | Should -Contain 'afterStop=0'
            $lines | Should -Contain 'afterRestart=1'
        } finally {
            $null = [StarshipDaemon.Client.DaemonClient]::Stop($daemon.Path)
            $null = Wait-ProcessCount -Name $daemon.ProcessName -Expected 0
        }
    }
}
}
