#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0' }
BeforeAll {
    $env:STARSHIP_DAEMON_NO_AUTOSTART = '1'
    Import-Module (Join-Path $PSScriptRoot "..\starship-daemon.psm1") -Force

    function New-Resp([string]$Text) {
        $p = [Text.Encoding]::UTF8.GetBytes($Text)
        $f = [byte[]]::new(4 + $p.Length)
        [BitConverter]::GetBytes([uint32]$p.Length).CopyTo($f, 0)
        [Buffer]::BlockCopy($p, 0, $f, 4, $p.Length)
        ,$f
    }

    function Start-FakeDaemonServer {
        param([string]$PipeName, [string]$Response)
        $ready = Join-Path ([System.IO.Path]::GetTempPath()) "starship-daemon-ready-$([guid]::NewGuid().ToString('N'))"
        $job = Start-Job -ArgumentList $PipeName, $Response, $ready -ScriptBlock {
            param($name, $text, $readyPath)
            $server = [System.IO.Pipes.NamedPipeServerStream]::new(
                $name,
                [System.IO.Pipes.PipeDirection]::InOut,
                1,
                [System.IO.Pipes.PipeTransmissionMode]::Message,
                [System.IO.Pipes.PipeOptions]::Asynchronous
            )
            try {
                [System.IO.File]::WriteAllText($readyPath, 'ready')
                $server.WaitForConnection()
                $buf = [byte[]]::new(65536)
                $read = $server.Read($buf, 0, $buf.Length)
                $payload = [Text.Encoding]::UTF8.GetBytes($text)
                $frame = [byte[]]::new(4 + $payload.Length)
                [BitConverter]::GetBytes([uint32]$payload.Length).CopyTo($frame, 0)
                [Buffer]::BlockCopy($payload, 0, $frame, 4, $payload.Length)
                $server.Write($frame, 0, $frame.Length)
                $server.Flush()
                [pscustomobject]@{ Kind = [int]$buf[0]; Read = $read }
            } finally {
                $server.Dispose()
            }
        }
        for ($i = 0; $i -lt 100; $i++) {
            if (Test-Path -LiteralPath $ready) { break }
            Start-Sleep -Milliseconds 50
        }
        Remove-Item -LiteralPath $ready -Force -ErrorAction SilentlyContinue
        return $job
    }
}

Describe 'StarshipFrame wire format' {
    It 'Build emits golden bytes matching Rust encode_request' {
        $want = [byte[]](
            0x02,
            0x15, 0x00, 0x00, 0x00,
            0x02, 0x00, 0x00, 0x00, 0x2F, 0x72,
            0xFD, 0xFF, 0xFF, 0xFF,
            0x02, 0x00, 0x76, 0x69,
            0x78, 0x00, 0x00, 0x00,
            0x00, 0x00,
            0x00
        )
        $actual = [StarshipFrame]::Build('/r', -3, 'vi', 120, $null, [byte]0, [byte]2)
        $actual | Should -Be $want
    }

    It 'Build defaults kind to REQ_PROMPT (1)' {
        $req = [StarshipFrame]::Build('/repo', 7, 'vi', 100, $null, [byte]0)
        $req[0] | Should -Be 1
    }

    It 'Build emits REQ_CLEAR (3) for cache invalidation' {
        $req = [StarshipFrame]::Build('/repo', 0, '', 120, $null, [byte]0, [byte]3)
        $req[0] | Should -Be 3
    }

    It 'Parse roundtrips a Build-sized response' {
        $resp = New-Resp 'prompt>'
        [StarshipFrame]::Parse($resp, $resp.Length) | Should -Be 'prompt>'
    }

    It 'Parse rejects garbage frames' {
        [StarshipFrame]::Parse([byte[]](1, 2), 2) | Should -BeNullOrEmpty
        [StarshipFrame]::Parse([byte[]](0, 0, 0, 0, 65), 5) | Should -BeNullOrEmpty
        $truncated = (New-Resp 'hi')[0..3]
        [StarshipFrame]::Parse($truncated, $truncated.Length) | Should -BeNullOrEmpty
    }
}

Describe 'Get-StarshipRespBuf' {
    It 'returns a 64KB byte[], not an unrolled Object[]' {
        $buf = & (Get-Module starship-daemon) { Get-StarshipRespBuf }
        ($buf -is [byte[]]) | Should -BeTrue
        $buf.Length | Should -Be 65536
    }
}

Describe 'Module exports' {
    It 'exports Clear-StarshipDaemonCache' {
        Get-Command -Name Clear-StarshipDaemonCache -ErrorAction Stop |
            Should -Not -BeNullOrEmpty
    }
}

Describe 'Clear-StarshipDaemonCache' {
    BeforeAll {
        $script:OriginalPipeName = & (Get-Module starship-daemon) { $script:DaemonPipeName }
    }

    AfterAll {
        & (Get-Module starship-daemon) { param($n) $script:DaemonPipeName = $n } $script:OriginalPipeName
    }

    BeforeEach {
        $script:PipeName = "starship-daemon-test-$([guid]::NewGuid().ToString('N'))"
        & (Get-Module starship-daemon) { param($n) $script:DaemonPipeName = $n } $script:PipeName
    }

    It 'sends REQ_CLEAR and accepts an OK response' {
        $job = Start-FakeDaemonServer -PipeName $script:PipeName -Response 'OK'
        try {
            & (Get-Module starship-daemon) { $script:DaemonDown = $true }
            { Clear-StarshipDaemonCache } | Should -Not -Throw
            & (Get-Module starship-daemon) { $script:DaemonDown } | Should -BeFalse
            $null = Wait-Job -Job $job -Timeout 5
            $reply = Receive-Job -Job $job
            $reply.Kind | Should -Be 3
        } finally {
            Remove-Job -Job $job -Force -ErrorAction SilentlyContinue
        }
    }

    It 'throws on an unexpected response' {
        $job = Start-FakeDaemonServer -PipeName $script:PipeName -Response 'NO'
        try {
            { Clear-StarshipDaemonCache } | Should -Throw "*unexpected cache-clear response*"
        } finally {
            Remove-Job -Job $job -Force -ErrorAction SilentlyContinue
        }
    }

    It 'throws when the daemon is unreachable' {
        { Clear-StarshipDaemonCache } | Should -Throw "*not reachable on pipe*"
    }
}

Describe 'Start-StarshipDaemon working directory' {
    BeforeAll {
        $script:OriginalDaemonPath = & (Get-Module starship-daemon) { $script:DaemonPath }
        $script:OriginalLocation = (Get-Location).Path
        $script:OriginalPath = $env:PATH
    }

    AfterAll {
        & (Get-Module starship-daemon) { param($p) $script:DaemonPath = $p } $script:OriginalDaemonPath
    }

    BeforeEach {
        # No real daemon uses this name, so the Get-Process guard cannot skip the
        # launch for an unrelated reason.
        & (Get-Module starship-daemon) { $script:DaemonPath = 'starship-daemon-notarealdaemon.exe' }
        Mock -ModuleName starship-daemon Start-Process { }
    }

    AfterEach {
        Set-Location -LiteralPath $script:OriginalLocation
        $env:PATH = $script:OriginalPath
    }

    It 'parks an absolute daemon path' {
        & (Get-Module starship-daemon) { $script:DaemonPath = 'C:\fake\starship-daemon-notarealdaemon.exe' }
        Mock -ModuleName starship-daemon Get-StarshipDaemonWorkingDir { 'C:\fake-park' }
        & (Get-Module starship-daemon) { Start-StarshipDaemon }
        Should -Invoke -ModuleName starship-daemon Start-Process -Times 1 -Exactly -ParameterFilter {
            $FilePath -eq 'C:\fake\starship-daemon-notarealdaemon.exe' -and
            $WorkingDirectory -eq 'C:\fake-park'
        }
    }

    It 'resolves a bare relative daemon path before parking' {
        $name = "starship-daemon-test-$([guid]::NewGuid().ToString('N')).exe"
        $exe = Join-Path $TestDrive $name
        Set-Content -LiteralPath $exe -Value ''
        Set-Location -LiteralPath $TestDrive
        & (Get-Module starship-daemon) { param($p) $script:DaemonPath = $p } $name
        Mock -ModuleName starship-daemon Get-StarshipDaemonWorkingDir { 'C:\fake-park' }
        & (Get-Module starship-daemon) { Start-StarshipDaemon }
        Should -Invoke -ModuleName starship-daemon Start-Process -Times 1 -Exactly -ParameterFilter {
            $FilePath -eq $exe -and $WorkingDirectory -eq 'C:\fake-park'
        }
    }

    It 'resolves a PATH daemon name before parking' {
        $pathDir = Join-Path $TestDrive 'path-resolve'
        New-Item -ItemType Directory -Path $pathDir -Force | Out-Null
        $exe = Join-Path $pathDir 'sd-path-daemon.exe'
        Copy-Item -LiteralPath (Get-Command where.exe).Source $exe
        $env:PATH = "$pathDir;$env:PATH"
        & (Get-Module starship-daemon) { $script:DaemonPath = 'sd-path-daemon.exe' }
        Mock -ModuleName starship-daemon Get-StarshipDaemonWorkingDir { 'C:\fake-park' }
        & (Get-Module starship-daemon) { Start-StarshipDaemon }
        Should -Invoke -ModuleName starship-daemon Start-Process -Times 1 -Exactly -ParameterFilter {
            $FilePath -eq $exe -and $WorkingDirectory -eq 'C:\fake-park'
        }
    }

    It 'prefers PATH over cwd for a bare daemon name' {
        $cwdDir = Join-Path $TestDrive 'cwd'
        $pathDir = Join-Path $TestDrive 'path'
        New-Item -ItemType Directory -Path $cwdDir, $pathDir -Force | Out-Null
        $source = (Get-Command where.exe).Source
        Copy-Item -LiteralPath $source (Join-Path $cwdDir 'sd-shadow-check.exe')
        Copy-Item -LiteralPath $source (Join-Path $pathDir 'sd-shadow-check.exe')
        $env:PATH = "$pathDir;$env:PATH"
        Set-Location -LiteralPath $cwdDir
        & (Get-Module starship-daemon) { $script:DaemonPath = 'sd-shadow-check.exe' }
        Mock -ModuleName starship-daemon Get-StarshipDaemonWorkingDir { 'C:\fake-park' }
        & (Get-Module starship-daemon) { Start-StarshipDaemon }
        $expected = Join-Path $pathDir 'sd-shadow-check.exe'
        Should -Invoke -ModuleName starship-daemon Start-Process -Times 1 -Exactly -ParameterFilter {
            $FilePath -eq $expected -and $WorkingDirectory -eq 'C:\fake-park'
        }
    }

    It 'ignores an invalid cwd file when PATH has the daemon' {
        $cwdDir = Join-Path $TestDrive 'cwd-invalid'
        $pathDir = Join-Path $TestDrive 'path-valid'
        New-Item -ItemType Directory -Path $cwdDir, $pathDir -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $cwdDir 'sd-shadow-check.exe') -Value 'not an exe'
        Copy-Item -LiteralPath (Get-Command where.exe).Source (Join-Path $pathDir 'sd-shadow-check.exe')
        $env:PATH = "$pathDir;$env:PATH"
        Set-Location -LiteralPath $cwdDir
        & (Get-Module starship-daemon) { $script:DaemonPath = 'sd-shadow-check.exe' }
        Mock -ModuleName starship-daemon Get-StarshipDaemonWorkingDir { 'C:\fake-park' }
        & (Get-Module starship-daemon) { Start-StarshipDaemon }
        $expected = Join-Path $pathDir 'sd-shadow-check.exe'
        Should -Invoke -ModuleName starship-daemon Start-Process -Times 1 -Exactly -ParameterFilter {
            $FilePath -eq $expected -and $WorkingDirectory -eq 'C:\fake-park'
        }
    }

    It 'resolves a root-relative daemon path before parking' {
        $exe = Join-Path $TestDrive 'root-relative-daemon.exe'
        Set-Content -LiteralPath $exe -Value ''
        $full = (Get-Item -LiteralPath $exe).FullName
        $driveRoot = [System.IO.Path]::GetPathRoot($full)
        $callerRoot = [System.IO.Path]::GetPathRoot((Get-Location).Path)
        if ($driveRoot -notmatch '^[A-Za-z]:[\\/]$' -or $driveRoot -ne $callerRoot) {
            Set-ItResult -Skipped -Because 'TestDrive is not on the same local drive as the caller'
            return
        }
        $rootRelative = $full.Substring($driveRoot.Length - 1)
        & (Get-Module starship-daemon) { param($p) $script:DaemonPath = $p } $rootRelative
        Mock -ModuleName starship-daemon Get-StarshipDaemonWorkingDir { 'C:\fake-park' }
        & (Get-Module starship-daemon) { Start-StarshipDaemon }
        Should -Invoke -ModuleName starship-daemon Start-Process -Times 1 -Exactly -ParameterFilter {
            $FilePath -eq $full -and $WorkingDirectory -eq 'C:\fake-park'
        }
    }

    It 'does not treat wildcard characters as a PATH search' {
        $pathDir = Join-Path $TestDrive 'wildcard-path'
        New-Item -ItemType Directory -Path $pathDir -Force | Out-Null
        Copy-Item -LiteralPath (Get-Command where.exe).Source (Join-Path $pathDir 'sd-wildcard-a.exe')
        $env:PATH = "$pathDir;$env:PATH"
        & (Get-Module starship-daemon) { $script:DaemonPath = 'sd-wildcard-*' }
        Mock -ModuleName starship-daemon Get-StarshipDaemonWorkingDir { 'C:\fake-park' }
        & (Get-Module starship-daemon) { Start-StarshipDaemon }
        Should -Invoke -ModuleName starship-daemon Start-Process -Times 1 -Exactly -ParameterFilter {
            $FilePath -eq 'sd-wildcard-*' -and -not $WorkingDirectory
        }
    }

    It 'escapes wildcard characters in the process name guard' {
        & (Get-Module starship-daemon) { $script:DaemonPath = 'C:\fake\sd[1].exe' }
        Mock -ModuleName starship-daemon Get-Process { }
        & (Get-Module starship-daemon) { Start-StarshipDaemon }
        Should -Invoke -ModuleName starship-daemon Get-Process -Times 1 -Exactly -ParameterFilter {
            $Name -eq 'sd`[1`]'
        }
    }

    It 'keeps old launch behavior for an unresolvable relative daemon path' {
        Set-Location -LiteralPath $TestDrive
        & (Get-Module starship-daemon) { $script:DaemonPath = 'no-such-daemon' }
        Mock -ModuleName starship-daemon Get-StarshipDaemonWorkingDir { 'C:\fake-park' }
        & (Get-Module starship-daemon) { Start-StarshipDaemon }
        Should -Invoke -ModuleName starship-daemon Start-Process -Times 1 -Exactly -ParameterFilter {
            $FilePath -eq 'no-such-daemon' -and -not $WorkingDirectory
        }
    }

    It 'omits WorkingDirectory when no safe directory exists' {
        & (Get-Module starship-daemon) { $script:DaemonPath = 'C:\fake\starship-daemon-notarealdaemon.exe' }
        Mock -ModuleName starship-daemon Get-StarshipDaemonWorkingDir { }
        & (Get-Module starship-daemon) { Start-StarshipDaemon }
        Should -Invoke -ModuleName starship-daemon Start-Process -Times 1 -Exactly -ParameterFilter {
            $FilePath -eq 'C:\fake\starship-daemon-notarealdaemon.exe' -and -not $WorkingDirectory
        }
    }

    It 'does not launch when a daemon is already running' {
        & (Get-Module starship-daemon) { $script:DaemonPath = 'C:\fake\starship-daemon-notarealdaemon.exe' }
        Mock -ModuleName starship-daemon Get-Process { [pscustomobject]@{ Id = 1 } }
        & (Get-Module starship-daemon) { Start-StarshipDaemon }
        Should -Invoke -ModuleName starship-daemon Start-Process -Times 0 -Exactly
    }
}

Describe 'Stop-StarshipDaemon' {
    BeforeAll {
        $script:OriginalDaemonPath = & (Get-Module starship-daemon) { $script:DaemonPath }
    }

    AfterAll {
        & (Get-Module starship-daemon) { param($p) $script:DaemonPath = $p } $script:OriginalDaemonPath
    }

    BeforeEach {
        & (Get-Module starship-daemon) { $script:DaemonPath = 'C:\fake\starship-daemon-notarealdaemon.exe' }
        $global:SdStopPollCount = 0
    }

    AfterEach {
        Remove-Variable -Name SdStopPollCount -Scope Global -ErrorAction SilentlyContinue
    }

    It 'waits for the process to exit before restarting' {
        Mock -ModuleName starship-daemon Stop-Process { }
        Mock -ModuleName starship-daemon Start-Sleep { }
        Mock -ModuleName starship-daemon Start-Process { }
        Mock -ModuleName starship-daemon Get-Process {
            $global:SdStopPollCount++
            if ($global:SdStopPollCount -le 3) { [pscustomobject]@{ Id = 1 } }
        }
        & (Get-Module starship-daemon) { Restart-StarshipDaemon }
        $global:SdStopPollCount | Should -Be 5
        Should -Invoke -ModuleName starship-daemon Start-Sleep -Times 2 -Exactly
        Should -Invoke -ModuleName starship-daemon Start-Process -Times 1 -Exactly
    }

    It 'warns when the process does not exit' {
        Mock -ModuleName starship-daemon Write-Warning { }
        Mock -ModuleName starship-daemon Stop-Process { }
        Mock -ModuleName starship-daemon Start-Sleep { }
        Mock -ModuleName starship-daemon Get-Process { [pscustomobject]@{ Id = 1 } }
        & (Get-Module starship-daemon) { Stop-StarshipDaemon }
        Should -Invoke -ModuleName starship-daemon Start-Sleep -Times 50 -Exactly
        Should -Invoke -ModuleName starship-daemon Write-Warning -Times 1 -Exactly
    }
}

Describe 'Test-FullyQualifiedPath' {
    It 'accepts drive-qualified, UNC, and device paths' {
        foreach ($p in @('C:\x', 'c:/x', '\\server\share\x', '\\?\C:\x', '//server/share/x')) {
            & (Get-Module starship-daemon) { param($q) Test-FullyQualifiedPath $q } $p |
                Should -BeTrue -Because "'$p' is fully qualified"
        }
    }

    It 'rejects root-relative, drive-relative, and plain names' {
        foreach ($p in @('\foo.exe', 'C:foo.exe', 'foo.exe', '.\foo.exe', '..\foo.exe', '', 'sub\foo.exe')) {
            & (Get-Module starship-daemon) { param($q) Test-FullyQualifiedPath $q } $p |
                Should -BeFalse -Because "'$p' needs resolution"
        }
    }
}

Describe 'Get-StarshipDaemonWorkingDir' {
    BeforeAll {
        $script:OriginalLocation = (Get-Location).Path
    }

    AfterEach {
        Set-Location -LiteralPath $script:OriginalLocation
    }

    BeforeEach {
        $base = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $base -Force | Out-Null
    }

    It 'returns the first valid candidate as an absolute path' {
        $first = Join-Path $base 'first'
        $second = Join-Path $base 'second'
        New-Item -ItemType Directory -Path $first, $second -Force | Out-Null
        $got = & (Get-Module starship-daemon) { param($c) Get-StarshipDaemonWorkingDir -Candidates $c } @($first, $second)
        $got | Should -Be $first
        [System.IO.Path]::IsPathRooted($got) | Should -BeTrue
    }

    It 'skips blank, missing, and file candidates' {
        $file = Join-Path $base 'file.txt'
        Set-Content -LiteralPath $file -Value 'x'
        $safe = Join-Path $base 'safe'
        New-Item -ItemType Directory -Path $safe -Force | Out-Null
        $got = & (Get-Module starship-daemon) { param($c) Get-StarshipDaemonWorkingDir -Candidates $c } @(
            '', '   ', (Join-Path $base 'missing'), $file, $safe
        )
        $got | Should -Be $safe
    }

    It 'skips a candidate inside a repo' {
        $repo = Join-Path $base 'repo'
        $safe = Join-Path $base 'safe'
        New-Item -ItemType Directory -Path $repo, (Join-Path $repo '.git'), $safe -Force | Out-Null
        $got = & (Get-Module starship-daemon) { param($c) Get-StarshipDaemonWorkingDir -Candidates $c } @($repo, $safe)
        $got | Should -Be $safe
    }

    It 'skips a candidate whose ancestor is a repo' {
        $repo = Join-Path $base 'repo'
        $nested = Join-Path $repo 'work'
        $safe = Join-Path $base 'safe'
        New-Item -ItemType Directory -Path (Join-Path $repo '.git'), $nested, $safe -Force | Out-Null
        $got = & (Get-Module starship-daemon) { param($c) Get-StarshipDaemonWorkingDir -Candidates $c } @($nested, $safe)
        $got | Should -Be $safe
    }

    It 'treats a .git file as a repo, the way worktrees do' {
        $worktree = Join-Path $base 'worktree'
        $safe = Join-Path $base 'safe'
        New-Item -ItemType Directory -Path $worktree, $safe -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $worktree '.git') -Value 'gitdir: C:/elsewhere'
        $got = & (Get-Module starship-daemon) { param($c) Get-StarshipDaemonWorkingDir -Candidates $c } @($worktree, $safe)
        $got | Should -Be $safe
    }

    It 'returns an absolute path for a relative candidate' {
        $rel = Join-Path $base 'rel'
        New-Item -ItemType Directory -Path $rel -Force | Out-Null
        Set-Location -LiteralPath $base
        $got = & (Get-Module starship-daemon) { param($c) Get-StarshipDaemonWorkingDir -Candidates $c } @('rel')
        $got | Should -Be $rel
        [System.IO.Path]::IsPathRooted($got) | Should -BeTrue
    }

    It 'returns nothing when every candidate is unusable' {
        $repo = Join-Path $base 'repo'
        $file = Join-Path $base 'file.txt'
        New-Item -ItemType Directory -Path (Join-Path $repo '.git') -Force | Out-Null
        Set-Content -LiteralPath $file -Value 'x'
        $got = & (Get-Module starship-daemon) { param($c) Get-StarshipDaemonWorkingDir -Candidates $c } @(
            '', '   ', (Join-Path $base 'missing'), $repo, $file
        )
        $got | Should -BeNullOrEmpty
    }

    It 'ignores non-filesystem provider paths' {
        $safe = Join-Path $base 'safe'
        New-Item -ItemType Directory -Path $safe -Force | Out-Null
        $got = & (Get-Module starship-daemon) { param($c) Get-StarshipDaemonWorkingDir -Candidates $c } @('HKLM:\SOFTWARE', $safe)
        $got | Should -Be $safe
    }

    It 'defaults to SystemRoot when it is safe' {
        & (Get-Module starship-daemon) { Get-StarshipDaemonWorkingDir } | Should -Be $env:SystemRoot
    }

    It 'accepts an extended-length path candidate' {
        $safe = Join-Path $base 'safe'
        New-Item -ItemType Directory -Path $safe -Force | Out-Null
        $extended = '\\?\' + $safe
        $got = & (Get-Module starship-daemon) { param($c) Get-StarshipDaemonWorkingDir -Candidates $c } @($extended)
        $got | Should -Be $extended
    }
}

Describe 'multibyte cwd encoding' {
    It 'encodes cwd length in UTF-8 bytes, not chars' {
        $req = [StarshipFrame]::Build("/repo/$([char]0x65E5)$([char]0x672C)$([char]0x8A9E)", 0, '', 80, $null, [byte]0)
        [BitConverter]::ToUInt32($req, 5) | Should -Be 15
    }
}
