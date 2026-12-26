# starship-daemon

A persistent daemon that renders your Starship prompt over a Windows named pipe. Intended as a drop-in replacement/improvement for Starship.

## How it works

Instead of calling `starship prompt ...` as a subprocess on every prompt, the daemon keeps Starship loaded in memory and sends rendered prompts over `\\.\pipe\starship-daemon`. `starship-daemon.psm1` lets the client communicate with the daemon.

## Install

Requires PowerShell 7.4 or newer on Windows 10/11 x64.

1. Grab the latest release: the zip from the [releases page](https://github.com/zdonghe/starship-daemon/releases) contains `starship-daemon-stock.exe`, `starship-daemon-fork.exe`, `starship-daemon.psm1`, and `StarshipDaemon.Client.dll`. (Or build from source - see [Build](#build).)
2. Put all four files in the same folder of your choice. Keep `StarshipDaemon.Client.dll` next to `starship-daemon.psm1`.
3. Add this to your `$PROFILE`:

```powershell
$env:STARSHIP_DAEMON_PATH = "C:\path\to\starship-daemon-fork.exe"
Import-Module "C:\path\to\starship-daemon.psm1" -DisableNameChecking
```

The module auto-starts the daemon and replaces the `prompt` function.

### Profile guidance

- Define `Invoke-Starship-PreCommand` in your profile for title and OSC sequences.

```powershell
function global:Invoke-Starship-PreCommand {
    $host.ui.Write("$([char]27)]0;PowerShell$([char]7)")
}
```

The loader installs an empty `Invoke-Starship-PreCommand` only when no function already exists.

> Use the `-fork.exe` binary for segment-level caching (fastest, uses the [fork](https://github.com/zdonghe/starship)).

## Config

The daemon reads `$env:STARSHIP_CONFIG` on every request. To switch configs on the fly:

```powershell
$env:STARSHIP_CONFIG = "C:\path\to\starship.toml"
```

Hot reloading is supported.

`STARSHIP_CONFIG` must be an absolute path. The daemon parks its working directory outside repositories, so a relative path can make startup fail because the config file is not found there.

Changing `STARSHIP_CONFIG` from a path back to unset cannot reset the daemon's config: the wire protocol encodes an omitted config and an empty config identically. Restart the daemon after removing the variable.

## Troubleshooting

Try the following command:

```powershell
Restart-StarshipDaemon
```

This is also the fix if the module keeps falling back to the plain prompt after a daemon crash - while the daemon is down the module falls back to the plain prompt, and it stays that way until you run `Start-StarshipDaemon`, `Restart-StarshipDaemon`, or a successful `Clear-StarshipDaemonCache`.

## Uninstall

Remove the `$env:STARSHIP_DAEMON_PATH` line and the `Import-Module` line from your `$PROFILE`, open a new shell, then optionally stop the daemon:

```powershell
Stop-StarshipDaemon
```

## Build

```powershell
# Fork build (default)
cargo build --release

# Stock variant (stock starship)
cargo build --release --no-default-features --features stock
```

`starship-daemon --version` prints the compiled variant (`stock` or `fork`).

Publish and test the client assembly with the .NET 8 SDK:

```powershell
dotnet publish client\StarshipDaemon.Client.csproj -c Release -r win-x64 --self-contained false -p:PublishReadyToRun=true -o client\publish
dotnet test tests\client\StarshipDaemon.Client.Tests.csproj -c Release
```


## Performance

Here are 200 samples after 15 warmup rounds, measured from the PowerShell client across three directories:
a non-git desktop folder, the [starship](https://github.com/starship/starship) repo, and the [Linux kernel](https://github.com/torvalds/linux) repo.
Reproduce with `benches/bench-all.ps1`.

| Config | Desktop (non-git) | starship repo (git) | Linux kernel (git) |
|--------|-------------------|---------------------|--------------------|
| `starship prompt` subprocess | 32.04 ms | 208.42 ms | 745.90 ms |
| IPC + stock (no cache) | 1.13 ms | 61.94 ms | 510.34 ms |
| IPC + fork-native (no cache) | 0.97 ms | 13.53 ms | 412.96 ms |
| IPC + fork-native + daemon cache | **0.20 ms** | **0.17 ms** | **0.12 ms** |

## Caching

The daemon caches prompts by (cwd, keymap, terminal width, config mtime, watcher generation, resolved git dir and marker stamp).

The watcher tracks the working tree (plus an external git dir for worktrees) for changes, which tells us when to invalidate the cache and re-render/re-compute something, such as `git status`.

Disable caching: `$env:STARSHIP_DAEMON_CACHE = 0`

Clear every daemon-side cache without restarting it:

```powershell
Clear-StarshipDaemonCache
```

This drops the render cache, the repo/render context, and all watcher state, and reloads config. `Restart-StarshipDaemon` also works, but restarts the process, losing diagnostic evidence and the warm render cache.

In a stock build, starship exposes no segment API, so the whole rendered prompt is cached instead. If the daemon is built with the fork, segment-level caching is used: every module is cached **except** `time`, `character`, `status`, and the `all` placeholder (those re-render live on every prompt). If any other module becomes invalid/outdated, that specific module can be recomputed without recomputing the entire prompt.

## Limitations

### Stock builds

When using the stock binary (built with `--features stock`), modules that need to find project files will not work because the internal working directory passed to starship is a phantom path used for cache invalidation.

Affected modules include:
- **Language modules** (`nodejs`, `python`, `rust`, `dotnet`, `golang`, etc.)
- **`package`** - reads `package.json`, `Cargo.toml`, `pyproject.toml`, etc.
- **`custom`** - commands execute in the phantom directory
- **`maven`**, **`gradle`**, **`haskell`**, **`kubernetes`**, and others that scan for project files

Git modules (`git_status`, `git_branch`, `git_commit`) work correctly because they use explicit repository paths.

Use the fork binary (`starship-daemon-fork.exe`) for full module support.

### Daemon binary inside a repository

Windows also locks the running executable image, so a daemon binary stored inside a repository still prevents deleting that repository. Install the binary outside repositories.

## Diagnostics

`Get-StarshipDaemonTimings` opens a dedicated one-shot connection and sends a profiling request to the running daemon. It returns render-path timings plus a per-module breakdown for the current directory as a string. The report also shows the resolved git directory, config mtime, watcher version/entry count, and whether the render cache was a HIT, MISS, or DISABLED:

```powershell
Get-StarshipDaemonTimings [-Cwd <dir>] [-ExitCode 0] [-Keymap emacs]
```

## Environment variables

| Variable | Used by | Meaning |
|----------|---------|---------|
| `STARSHIP_DAEMON_PATH` | psm1 | Path to the daemon binary to auto-start |
| `STARSHIP_DAEMON_PIPE` | daemon + client | Override the named pipe path (default `\\.\pipe\starship-daemon`) |
| `STARSHIP_DAEMON_CACHE` | psm1 | Set to `0` to bypass the daemon's render cache |
| `STARSHIP_CONFIG` | both | starship config file; changes are hot-reloaded |
| `STARSHIP_DAEMON_THROTTLE` | daemon | Set to `1` to keep Windows power throttling active (by default the daemon disables it) |
| `STARSHIP_DAEMON_NO_AUTOSTART` | psm1 | Set to any value to prevent the module from auto-starting the daemon on import |

## Benchmarking

Run `benches/bench-all.ps1` to reproduce results:

```powershell
# Optional: directory to test (defaults to the script's folder)
$env:STARSHIP_BENCH_DIR = "C:\path\to\repo"

# Required for IPC tests
$env:STARSHIP_DAEMON_PATH = "C:\path\to\starship-daemon-stock.exe"
$env:STARSHIP_CONFIG = "C:\path\to\starship.toml"

# Optional: fork-native daemon for comparison
$env:STARSHIP_DAEMON_PATH_FORK = "C:\path\to\starship-daemon-fork.exe"

# Publish the ReadyToRun client used by the module loader
dotnet publish client\StarshipDaemon.Client.csproj -c Release -r win-x64 --self-contained false -p:PublishReadyToRun=true -o client\publish
benches/bench-all.ps1
```

Set `STARSHIP_CLIENT_DLL` to use a client DLL other than `client\publish\StarshipDaemon.Client.dll`.

Startup benchmarks:

```powershell
dotnet publish client\StarshipDaemon.Client.csproj -c Release -r win-x64 --self-contained false -p:PublishReadyToRun=true -o client\publish
benches\startup.ps1 -DaemonExe target\debug\starship-daemon.exe
```

`-Samples`, `-WarmIterations`, `-ClientDll`, `-NoPreload`, and `-JsonPath` are optional. Daemon prompt and auto-start scenarios are skipped when no usable daemon executable is supplied. The benchmark targets PowerShell 7 (`pwsh`).
