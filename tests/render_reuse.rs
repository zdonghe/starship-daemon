mod common;

use std::sync::Mutex;

use starship_daemon::cache;
use starship_daemon::render;

static CACHE_LOCK: Mutex<()> = Mutex::new(());

#[test]
fn render_cached_reuses_status_at_stable_watcher_version() {
    let _guard = CACHE_LOCK.lock().unwrap();
    let r = common::TestRepo::new();
    let repo = r.path();

    let cfg = toml::toml! {
        format = "$git_status"
        add_newline = false
    };
    let git_dir = starship_daemon::find_git_dir(repo);
    let mut lru = lru::LruCache::new(std::num::NonZeroUsize::new(8).unwrap());

    let ctx = render::RenderContext {
        cwd: repo.to_path_buf(),
        terminal_width: 120,
        status_code: 0,
        keymap: "vi".to_string(),
    };
    let key_a = cache::compute_cache_key(repo, "vi", 120, 0, 7, None, None);
    let out1 = render::render_cached(&ctx, git_dir.as_deref(), &cfg, &key_a, &mut lru);

    std::fs::write(repo.join("untracked.txt"), "new").unwrap();
    std::thread::sleep(std::time::Duration::from_millis(15));

    let key_b = cache::compute_cache_key(repo, "vi", 120, 100, 7, None, None);
    let out2 = render::render_cached(&ctx, git_dir.as_deref(), &cfg, &key_b, &mut lru);
    assert_eq!(
        out1, out2,
        "stable watcher version must reuse cached git status (no rescan)"
    );

    let key_c = cache::compute_cache_key(repo, "vi", 120, 100, 8, None, None);
    let out3 = render::render_cached(&ctx, git_dir.as_deref(), &cfg, &key_c, &mut lru);
    assert_ne!(
        out1, out3,
        "watcher version bump must force a fresh scan reflecting the change"
    );
}

#[test]
fn watcher_bump_after_config_change_busts_status() {
    let _guard = CACHE_LOCK.lock().unwrap();
    let r = common::TestRepo::new();
    let repo = r.path();

    let cfg = toml::toml! {
        format = "$git_status"
        add_newline = false
    };
    let git_dir = starship_daemon::find_git_dir(repo);
    let mut lru = lru::LruCache::new(std::num::NonZeroUsize::new(8).unwrap());

    let ctx = render::RenderContext {
        cwd: repo.to_path_buf(),
        terminal_width: 120,
        status_code: 0,
        keymap: "vi".to_string(),
    };
    let out1 = render::render_cached(
        &ctx,
        git_dir.as_deref(),
        &cfg,
        &cache::compute_cache_key(repo, "vi", 120, 100, 7, None, None),
        &mut lru,
    );

    std::fs::write(repo.join("untracked.txt"), "new").unwrap();
    std::thread::sleep(std::time::Duration::from_millis(15));

    let out2 = render::render_cached(
        &ctx,
        git_dir.as_deref(),
        &cfg,
        &cache::compute_cache_key(repo, "vi", 120, 200, 8, None, None),
        &mut lru,
    );
    assert_ne!(
        out1, out2,
        "watcher version bump must force a fresh scan"
    );
}
