mod server;

#[cfg(debug_assertions)]
use std::sync::atomic::Ordering;

use server::Server;
use starship_daemon::cache;
use starship_daemon::daemon::DaemonState;
#[cfg(debug_assertions)]
use starship_daemon::watch::{STATS_ENABLED, drain_stats};

fn main() {
    if std::env::args()
        .skip(1)
        .any(|a| a == "--version" || a == "-V")
    {
        let variant = if cfg!(feature = "fork") {
            "fork"
        } else {
            "stock"
        };
        println!("starship-daemon {} ({variant})", env!("CARGO_PKG_VERSION"));
        return;
    }

    let state = match DaemonState::new(cache::default_config_path()) {
        Ok(s) => s,
        Err(_) => {
            eprintln!("Could not load config");
            std::process::exit(1);
        }
    };

    #[cfg(windows)]
    hold_running_marker();

    #[cfg(debug_assertions)]
    if starship_daemon::debug_enabled() {
        start_stats_reporter();
    }

    if std::env::var("STARSHIP_DAEMON_THROTTLE").as_deref() != Ok("1") {
        starship_daemon::ffi::disable_power_throttling();
    }

    let mut server = Server::new(state, starship_daemon::pipe_name());
    server.run();
}

#[cfg(windows)]
fn hold_running_marker() {
    // Keep this mutex open for the process lifetime. The client probes the same
    // name with OpenMutexW instead of enumerating processes on the common path.
    use std::sync::OnceLock;
    use windows_sys::Win32::System::Threading::CreateMutexW;

    static MARKER: OnceLock<usize> = OnceLock::new();

    let Ok(executable) = std::env::current_exe() else {
        return;
    };
    let image = executable.file_name().and_then(|name| name.to_str());
    let stem = image
        .and_then(|name| std::path::Path::new(name).file_stem())
        .and_then(|name| name.to_str())
        .or(image);
    let Some(stem) = stem else {
        return;
    };

    let name = format!(
        "Local\\starship-daemon-running-{}",
        stem.to_ascii_lowercase()
    );
    let wide: Vec<u16> = name.encode_utf16().chain(std::iter::once(0)).collect();
    let handle = unsafe { CreateMutexW(std::ptr::null(), 0, wide.as_ptr()) };
    if !handle.is_null() {
        let _ = MARKER.set(handle as usize);
    }
}

#[cfg(debug_assertions)]
fn start_stats_reporter() {
    STATS_ENABLED.store(true, Ordering::Relaxed);
    std::thread::spawn(|| {
        loop {
            std::thread::sleep(std::time::Duration::from_secs(5));
            eprintln!("[watcher-stats]\n{}", drain_stats());
        }
    });
}
