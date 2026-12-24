/// A named instance on a desktop, with no wrapper and no headless display driver. The fake game
/// executable is not runnable, so nothing here can start a game.
#[cfg(target_os = "linux")]
struct WindowGuardRig {
    root: tempfile::TempDir,
}

#[cfg(target_os = "linux")]
impl WindowGuardRig {
    const INSTANCE: &'static str = "window-guard-test";

    fn new() -> Self {
        let root = tempfile::tempdir().expect("rig root");
        let path = root.path();
        let write = |relative: &str, contents: &str| {
            let file = path.join(relative);
            fs::create_dir_all(file.parent().unwrap()).unwrap();
            fs::write(file, contents).unwrap();
        };
        write("game/data_sts2_linux_x86_64/sts2.dll", "");
        write("game/data_sts2_linux_x86_64/GodotSharp.dll", "");
        write("game/game", "not a program");
        write("game/mods/other/other.dll", "");
        let profile = r#"{"mod_settings":null}"#;
        write("home/data/SlayTheSpire2/default/1/settings.save", profile);
        write(
            &format!(
                "instances/{}/user/SlayTheSpire2/default/1/settings.save",
                Self::INSTANCE
            ),
            profile,
        );
        write(
            ".sts2/fixtures/last-loaded.json",
            r#"{"schemaVersion":"spirectl.latest-fixture/v0","requestedPath":"fixture.yaml"}"#,
        );
        write(
            "sts2.profiles.yaml",
            r#"
profiles:
  installing:
    steps: [{ kind: install-bridge }, { kind: launch }]
  redeploying:
    steps: [{ kind: install-bridge }, { kind: deploy, path: ., restart: true }]
"#,
        );
        let root_text = path.display().to_string();
        write(
            "sts2.yaml",
            &format!(
                r#"
transport:
  kind: ipc
game:
  path: {root_text}/game
  assembliesDir: {root_text}/game/data_sts2_linux_x86_64
  launchExecutable: {root_text}/game/game
  stopCommand: [sh, -c, "touch {root_text}/game/stopped"]
instances:
  dir: {root_text}/instances
test:
  profiles:
    launching:
      config: {{ game: {{ launchArgs: [--verbose] }} }}
      preflight: {{ launch: true }}
    installing:
      preflight: {{ deployBridge: true, launch: true }}
    redeploying:
      preflight: {{ deployBridge: true, deploy: {{ path: ., restart: true }} }}
"#
            ),
        );
        Self { root }
    }

    /// Every file under the game, instance and host-profile trees.
    fn state(&self) -> std::collections::BTreeMap<PathBuf, Option<Vec<u8>>> {
        let mut pending = ["game", "instances", "home"]
            .map(|name| self.root.path().join(name))
            .to_vec();
        let mut state = std::collections::BTreeMap::new();
        while let Some(path) = pending.pop() {
            if path.is_dir() && !path.is_symlink() {
                state.insert(path.clone(), None);
                pending.extend(fs::read_dir(&path).unwrap().map(|entry| entry.unwrap().path()));
            } else {
                let contents = fs::read(&path).unwrap_or_default();
                state.insert(path, Some(contents));
            }
        }
        state
    }

    fn assert_refused_without_side_effects(&self, args: &[&str]) {
        let before = self.state();
        let home = self.root.path().join("home");
        let data = home.join("data");
        let mut command = vec![
            "--json",
            "--config",
            "sts2.yaml",
            "--instance",
            Self::INSTANCE,
            "--isolated-build",
        ];
        command.extend_from_slice(args);
        let output = run_in_dir_with_env(
            self.root.path(),
            &command,
            &[
                ("DISPLAY", ":99"),
                ("WAYLAND_DISPLAY", ""),
                ("HOME", home.to_str().unwrap()),
                ("XDG_DATA_HOME", data.to_str().unwrap()),
            ],
        );
        let report = format!(
            "{}{}",
            String::from_utf8_lossy(&output.stdout),
            String::from_utf8_lossy(&output.stderr)
        );
        assert!(!output.status.success(), "{args:?}: {report}");
        assert!(
            report.contains("launch_would_open_window"),
            "{args:?}: {report}"
        );
        assert_eq!(self.state(), before, "{args:?} changed state");
    }
}

#[cfg(target_os = "linux")]
#[test]
fn window_guard_refuses_game_launch_before_any_side_effect() {
    WindowGuardRig::new().assert_refused_without_side_effects(&["game", "launch"]);
}

#[cfg(target_os = "linux")]
#[test]
fn window_guard_refuses_game_deploy_restart_before_any_side_effect() {
    WindowGuardRig::new().assert_refused_without_side_effects(&[
        "game",
        "deploy",
        "--restart",
        "--build",
        ".",
    ]);
}

#[cfg(target_os = "linux")]
#[test]
fn window_guard_refuses_game_install_bridge_restart_before_any_side_effect() {
    WindowGuardRig::new().assert_refused_without_side_effects(&[
        "game",
        "install-bridge",
        "--restart",
    ]);
}

#[cfg(target_os = "linux")]
#[test]
fn window_guard_refuses_a_fixture_reload_before_stopping_the_game() {
    WindowGuardRig::new().assert_refused_without_side_effects(&[
        "dev",
        "fixture",
        "load-latest",
        "--restart",
    ]);
}

#[cfg(target_os = "linux")]
#[test]
fn window_guard_refuses_a_profiled_test_run_launch() {
    WindowGuardRig::new().assert_refused_without_side_effects(&[
        "test",
        "run",
        "--profile",
        "launching",
    ]);
}

#[cfg(target_os = "linux")]
#[test]
fn window_guard_refuses_a_test_profile_before_it_installs_the_bridge() {
    for profile in ["installing", "redeploying"] {
        WindowGuardRig::new().assert_refused_without_side_effects(&[
            "test",
            "run",
            "--profile",
            profile,
        ]);
    }
}

#[cfg(target_os = "linux")]
#[test]
fn window_guard_refuses_a_project_profile_before_it_installs_the_bridge() {
    for profile in ["installing", "redeploying"] {
        WindowGuardRig::new()
            .assert_refused_without_side_effects(&["project", "profile", "run", profile]);
    }
}

#[cfg(target_os = "linux")]
#[test]
fn window_guard_refusal_survives_a_bridge_layout_that_does_not_resolve() {
    let rig = WindowGuardRig::new();
    let config = rig.root.path().join("sts2.yaml");
    let text = fs::read_to_string(&config).unwrap();
    let broken = text.replace("/game/data_sts2_linux_x86_64", "/game/missing-assemblies");
    assert_ne!(broken, text);
    fs::write(&config, broken).unwrap();

    // A profile launch may reattach, so it probes for a running game before refusing.
    rig.assert_refused_without_side_effects(&["test", "run", "--profile", "launching"]);
}
