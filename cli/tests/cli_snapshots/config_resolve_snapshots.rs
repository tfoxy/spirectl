use super::*;
use std::path::Path;
use std::process::Command;

/// A checkout of its own with a fake install, directly under `/tmp` so the instance socket path
/// never needs shortening.
fn launch_target_checkout() -> tempfile::TempDir {
    let checkout = tempfile::tempdir_in("/tmp").expect("temp dir");
    let root = checkout.path();
    let assemblies = root.join("game/data_sts2_linux_x86_64");
    for dir in [
        root.join(".git"),
        root.join("game/mods"),
        assemblies.clone(),
    ] {
        fs::create_dir_all(dir).expect("create fake checkout");
    }
    for assembly in ["sts2.dll", "GodotSharp.dll"] {
        fs::write(assemblies.join(assembly), []).expect("write fake assembly");
    }
    // `--isolated-build` names the mirror executable after the installed one.
    fs::write(root.join("game/SlayTheSpire2"), []).expect("write fake executable");
    fs::write(
        root.join("sts2.config.yaml"),
        format!(
            "game:\n  path: {}\n  userDir: ./profile\n  launchWrapper: [gamescope, --backend, headless, --]\n  launchEnv:\n    SNAPSHOT_TOKEN: launch-env-value\ntransport:\n  kind: ipc\n",
            root.join("game").display()
        ),
    )
    .expect("write checked-in config");
    fs::write(
        root.join("sts2.local.yaml"),
        "game:\n  launchArgs: [--windowed]\n  allowWindow: true\n",
    )
    .expect("write local config");
    checkout
}

fn tree(dir: &Path) -> Vec<PathBuf> {
    let mut paths = Vec::new();
    for entry in fs::read_dir(dir).expect("read dir") {
        let path = entry.expect("dir entry").path();
        if path.is_dir() {
            paths.extend(tree(&path));
        }
        paths.push(path);
    }
    paths.sort();
    paths
}

/// `config resolve` with the checkout spelled `<root>`. It must leave the checkout as it was.
fn assert_config_resolve_snapshot(args: &[&str], snapshot: &str) {
    let checkout = launch_target_checkout();
    let root = fs::canonicalize(checkout.path()).expect("canonical root");
    let before = tree(&root);

    let mut command = Command::new(env!("CARGO_BIN_EXE_sts2"));
    for name in [
        "SPIRECTL_INSTANCE",
        "SPIRECTL_ENDPOINT",
        "SPIRECTL_CONFIG_DIR",
        "SPIRECTL_BRIDGE_SOCKET_PATH",
    ] {
        command.env_remove(name);
    }
    let output = command
        .current_dir(&root)
        .env("HOME", root.join("home"))
        .env("XDG_CACHE_HOME", root.join("cache-home"))
        .args(["--json", "config", "resolve"])
        .args(args)
        .output()
        .expect("run sts2 binary");
    let stdout = String::from_utf8(output.stdout).expect("utf8 stdout");

    assert!(output.status.success(), "{stdout}");
    assert_eq!(tree(&root), before);
    assert!(!stdout.contains("launch-env-value"), "{stdout}");
    assert_snapshot(
        &stdout.replace(root.to_str().expect("utf8 root"), "<root>"),
        snapshot,
    );
}

#[test]
fn config_resolve_launch_target_snapshot_matches() {
    assert_config_resolve_snapshot(&[], "config-resolve.json");
}

#[test]
fn config_resolve_instance_launch_target_snapshot_matches() {
    assert_config_resolve_snapshot(
        &["--instance", "snap", "--isolated-build"],
        "config-resolve-instance.json",
    );
}
