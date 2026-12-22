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

Describe 'multibyte cwd encoding' {
    It 'encodes cwd length in UTF-8 bytes, not chars' {
        $req = [StarshipFrame]::Build("/repo/$([char]0x65E5)$([char]0x672C)$([char]0x8A9E)", 0, '', 80, $null, [byte]0)
        [BitConverter]::ToUInt32($req, 5) | Should -Be 15
    }
}
