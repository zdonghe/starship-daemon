use std::path::{Path, PathBuf};

pub mod config;

pub use config::*;

pub fn get_mtime_ns(p: &Path) -> u64 {
    std::fs::metadata(p)
        .and_then(|m| m.modified())
        .ok()
        .and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok())
        .map(|d| d.as_nanos() as u64)
        .unwrap_or(0)
}

#[derive(Debug, Clone, Copy, Hash, Eq, PartialEq)]
pub struct GitStamp {
    pub created: u64,
    pub modified: u64,
    pub size: u64,
}

impl GitStamp {
    pub fn from_metadata(metadata: &std::fs::Metadata) -> Self {
        fn nanos(t: std::io::Result<std::time::SystemTime>) -> u64 {
            t.ok()
                .and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok())
                .map(|d| d.as_nanos() as u64)
                .unwrap_or(0)
        }
        let created = nanos(metadata.created());
        // A directory's mtime/size change whenever a child is added or removed.
        // For `.git` that includes normal git writes and the daemon's own stock
        // bust dirs, which would invalidate every stock render cache hit. A
        // directory marker's identity is its creation time; keep mtime/size as
        // a fallback only on filesystems that do not report creation time.
        let (modified, size) = if metadata.is_dir() && created != 0 {
            (0, 0)
        } else {
            (nanos(metadata.modified()), metadata.len())
        };
        Self {
            created,
            modified,
            size,
        }
    }
}

#[derive(Debug, Hash, Eq, PartialEq, Clone)]
pub struct CacheKey {
    pub cwd: PathBuf,
    pub keymap: String,
    pub terminal_width: usize,
    pub config_mtime: u64,
    pub watcher_version: u64,
    pub git_dir: Option<PathBuf>,
    pub git_stamp: Option<GitStamp>,
}

pub fn compute_cache_key(
    cwd: &Path,
    keymap: &str,
    terminal_width: usize,
    config_mtime: u64,
    watcher_version: u64,
    git_dir: Option<&Path>,
    git_stamp: Option<GitStamp>,
) -> CacheKey {
    CacheKey {
        cwd: cwd.to_path_buf(),
        keymap: keymap.to_string(),
        terminal_width,
        config_mtime,
        watcher_version,
        git_dir: git_dir.map(Path::to_path_buf),
        git_stamp,
    }
}

pub fn current_minute() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_secs() / 60)
        .unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;

    #[test]
    fn get_mtime_ns_missing_returns_zero() {
        assert_eq!(get_mtime_ns(Path::new("__nonexistent_path_xyz__")), 0);
    }

    #[test]
    fn get_mtime_ns_existing_returns_nonzero() {
        let dir = tempfile::TempDir::new().unwrap();
        let f = dir.path().join("t");
        fs::write(&f, "x").unwrap();
        assert!(get_mtime_ns(&f) > 0);
    }

    #[test]
    fn git_stamp_ignores_directory_child_churn() {
        let dir = tempfile::TempDir::new().unwrap();
        let marker = dir.path().join("marker");
        fs::create_dir(&marker).unwrap();
        let before = GitStamp::from_metadata(&fs::metadata(&marker).unwrap());
        if before.created != 0 {
            assert_eq!(before.modified, 0);
            assert_eq!(before.size, 0);
            let child = marker.join("child");
            fs::create_dir(&child).unwrap();
            fs::remove_dir(&child).unwrap();
            let after = GitStamp::from_metadata(&fs::metadata(&marker).unwrap());
            assert_eq!(
                before, after,
                "child churn must not change a directory stamp"
            );
        }
    }

    #[test]
    fn compute_cache_key_all_fields() {
        let stamp = GitStamp {
            created: 11,
            modified: 12,
            size: 13,
        };
        let k = compute_cache_key(
            Path::new("/home/user"),
            "emacs",
            100,
            7,
            3,
            Some(Path::new("/home/user/repo/.git")),
            Some(stamp),
        );
        let expected = CacheKey {
            cwd: PathBuf::from("/home/user"),
            keymap: "emacs".into(),
            terminal_width: 100,
            config_mtime: 7,
            watcher_version: 3,
            git_dir: Some(PathBuf::from("/home/user/repo/.git")),
            git_stamp: Some(stamp),
        };
        assert_eq!(k, expected, "struct comparison catches swapped-field bugs");
    }

    #[test]
    fn compute_cache_key_different_watcher_version_differentiates() {
        let k1 = compute_cache_key(Path::new("/a"), "vi", 120, 0, 0, None, None);
        let k2 = compute_cache_key(Path::new("/a"), "vi", 120, 0, 5, None, None);
        assert_ne!(k1, k2);
    }

    #[test]
    fn compute_cache_key_each_field_differentiates() {
        let base = || compute_cache_key(Path::new("/a"), "vi", 120, 7, 3, None, None);
        assert_ne!(
            base(),
            compute_cache_key(Path::new("/b"), "vi", 120, 7, 3, None, None),
            "cwd must be part of the key"
        );
        assert_ne!(
            base(),
            compute_cache_key(Path::new("/a"), "emacs", 120, 7, 3, None, None),
            "keymap must be part of the key"
        );
        assert_ne!(
            base(),
            compute_cache_key(Path::new("/a"), "vi", 121, 7, 3, None, None),
            "terminal_width must be part of the key"
        );
        assert_ne!(
            base(),
            compute_cache_key(Path::new("/a"), "vi", 120, 8, 3, None, None),
            "config_mtime must be part of the key"
        );
        assert_ne!(
            base(),
            compute_cache_key(
                Path::new("/a"),
                "vi",
                120,
                7,
                3,
                Some(Path::new("/a/repo/.git")),
                None
            ),
            "git_dir must be part of the key"
        );
        let stamp_a = GitStamp {
            created: 1,
            modified: 2,
            size: 3,
        };
        let stamp_b = GitStamp {
            created: 1,
            modified: 2,
            size: 4,
        };
        assert_ne!(
            compute_cache_key(
                Path::new("/a"),
                "vi",
                120,
                7,
                3,
                Some(Path::new("/a/repo/.git")),
                Some(stamp_a)
            ),
            compute_cache_key(
                Path::new("/a"),
                "vi",
                120,
                7,
                3,
                Some(Path::new("/a/repo/.git")),
                Some(stamp_b)
            ),
            "git_stamp must be part of the key"
        );
    }
}
