use std::path::{Path, PathBuf};

mod common;
use common::{git, settle};

fn init_temp_repo() -> (tempfile::TempDir, PathBuf) {
    let dir = tempfile::tempdir().unwrap();
    let repo = dir.path().join("repo");
    std::fs::create_dir(&repo).unwrap();
    git(&repo, &["init"]);
    settle();
    (dir, repo)
}

#[test]
fn find_git_dir_at_root() {
    let (_d, repo) = init_temp_repo();
    let result = starship_daemon::find_git_dir(&repo);
    assert!(result.is_some());
    assert_eq!(result.unwrap(), repo.join(".git"));
}

#[test]
fn find_git_dir_one_level_deep() {
    let (_d, repo) = init_temp_repo();
    let subdir = repo.join("sub");
    std::fs::create_dir(&subdir).unwrap();
    let result = starship_daemon::find_git_dir(&subdir);
    assert!(result.is_some());
    assert!(result.unwrap().ends_with(".git"));
}

#[test]
fn find_git_dir_two_levels_deep() {
    let (_d, repo) = init_temp_repo();
    let subdir = repo.join("a").join("b");
    std::fs::create_dir_all(&subdir).unwrap();
    let result = starship_daemon::find_git_dir(&subdir);
    assert!(result.is_some());
}

#[test]
fn find_git_dir_no_repo() {
    let dir = tempfile::tempdir().unwrap();
    let p = dir.path();
    if has_dot_git_ancestor(p) {
        return;
    }
    let result = starship_daemon::find_git_dir(p);
    assert!(result.is_none());
}

fn has_dot_git_ancestor(mut p: &Path) -> bool {
    for _ in 0..32 {
        if p.join(".git").exists() {
            return true;
        }
        p = match p.parent() {
            Some(parent) => parent,
            None => return false,
        };
    }
    false
}

#[test]
fn resolve_git_dir_parses_gitfile() {
    let dir = tempfile::tempdir().unwrap();
    let repo = dir.path().join("worktree");
    let target = dir.path().join("admin");
    std::fs::create_dir_all(&repo).unwrap();
    std::fs::write(repo.join(".git"), format!("gitdir: {}\n", target.display())).unwrap();

    let res = starship_daemon::resolve_git_dir(&repo);
    assert_eq!(res.git_dir, Some(target.clone()));
    assert_eq!(res.worktree_root, Some(repo.clone()));
    assert!(res.stamp.is_some());
    assert_eq!(res.watch_roots(), vec![repo, target]);
}

#[test]
fn resolve_git_dir_nested_returns_nearest() {
    let dir = tempfile::tempdir().unwrap();
    let outer = dir.path().join("outer");
    let inner = outer.join("inner");
    std::fs::create_dir_all(outer.join(".git")).unwrap();
    std::fs::create_dir_all(inner.join(".git")).unwrap();

    let res = starship_daemon::resolve_git_dir(&inner);
    assert_eq!(res.git_dir, Some(inner.join(".git")));
    assert_eq!(res.worktree_root, Some(inner));
}

#[test]
fn resolve_git_dir_malformed_gitfile_is_none() {
    let dir = tempfile::tempdir().unwrap();
    let p = dir.path().join("bad");
    std::fs::create_dir_all(&p).unwrap();
    std::fs::write(p.join(".git"), "not a gitdir\n").unwrap();

    let res = starship_daemon::resolve_git_dir(&p);
    assert!(res.git_dir.is_none());
    assert!(res.stamp.is_none());
}

#[test]
fn resolve_git_dir_stamp_changes_on_reinit() {
    let dir = tempfile::tempdir().unwrap();
    let repo = dir.path().join("repo");
    std::fs::create_dir_all(repo.join(".git")).unwrap();
    let first = starship_daemon::resolve_git_dir(&repo);
    assert!(first.stamp.is_some());

    std::fs::remove_dir_all(repo.join(".git")).unwrap();
    std::thread::sleep(std::time::Duration::from_millis(20));
    std::fs::create_dir_all(repo.join(".git")).unwrap();
    let second = starship_daemon::resolve_git_dir(&repo);
    assert!(second.stamp.is_some());
    assert_ne!(
        first.stamp, second.stamp,
        "reinit at the same path must change the stamp"
    );
}
