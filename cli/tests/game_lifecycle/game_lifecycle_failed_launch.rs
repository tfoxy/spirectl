/// A disposable user dir with `default/1`, and a "game" that saves its client profile only when
/// the test lets it quit.
#[cfg(target_os = "linux")]
struct FailedLaunchRig {
    game_dir: tempfile::TempDir,
    default_profile: PathBuf,
    client_profile: PathBuf,
    socket_path: PathBuf,
}

#[cfg(target_os = "linux")]
impl FailedLaunchRig {
    fn new() -> Self {
        let game_dir = create_fake_game_layout();
        create_deployed_bridge_layout(&game_dir.path().join("mods"));
        let data = game_dir.path().join("user/SlayTheSpire2/default");
        let default_profile = data.join("1/settings.save");
        write_settings_save(&default_profile, &[("spirectlbridge", true, "mods_directory")]);
        Self {
            default_profile,
            client_profile: data.join("2/settings.save"),
            socket_path: game_dir.path().join("bridge.sock"),
            game_dir,
        }
    }

    fn path(&self, name: &str) -> PathBuf {
        self.game_dir.path().join(name)
    }

    fn config(&self, script: &str, settings_file: &str) -> tempfile::NamedTempFile {
        let launcher = write_executable_script(self.game_dir.path(), "fake-game.sh", script);
        write_config(&self.app_config(&launcher, settings_file))
    }

    fn app_config(&self, executable: &Path, settings_file: &str) -> AppConfig {
        let mut config = AppConfig {
            game: GameConfig {
                path: self.game_dir.path().display().to_string(),
                user_dir: Some(self.path("user").display().to_string()),
                seed_user_dir: false,
                launch_executable: Some(executable.display().to_string()),
                launch_args: vec!["-clientId".to_string(), "2".to_string()],
                ..GameConfig::default()
            },
            transport: sts2::TransportConfig {
                kind: TransportKind::Ipc,
                ipc_path: Some(self.socket_path.display().to_string()),
                ..sts2::TransportConfig::default()
            },
            ..AppConfig::default()
        };
        config.game.mod_loadout.enabled = Some(vec!["spirectlbridge".to_string()]);
        config.game.mod_loadout.settings_file = settings_file.to_string();
        config
    }

    /// Runs a `game launch` that is expected to fail, and returns its error JSON.
    fn launch_error(&self, config: &Path, args: &[&str]) -> Value {
        let (succeeded, error) = self.launch(config, args);
        assert!(!succeeded, "{error}");
        error
    }

    fn launch(&self, config: &Path, args: &[&str]) -> (bool, Value) {
        let mut command = vec![
            "--json",
            "--config",
            config.to_str().expect("utf8 path"),
            "game",
            "launch",
        ];
        command.extend_from_slice(args);
        let home = self.path("home");
        let output = run_in_dir_with_env(
            self.game_dir.path(),
            &command,
            &[
                ("HOME", home.to_str().unwrap()),
                ("XDG_DATA_HOME", home.join("data").to_str().unwrap()),
            ],
        );
        let stdout = String::from_utf8_lossy(&output.stdout);
        let report = serde_json::from_str(&stdout).expect("launch json");
        (output.status.success(), report)
    }
}

/// A fifo held open for reading and writing, so that neither side blocks on opening it and a line
/// waits there for its reader.
#[cfg(target_os = "linux")]
fn open_fifo(path: &Path) -> fs::File {
    assert!(
        Command::new("mkfifo")
            .arg(path)
            .status()
            .expect("run mkfifo")
            .success()
    );
    fs::OpenOptions::new()
        .read(true)
        .write(true)
        .open(path)
        .expect("open fifo")
}

/// Sleeps until a fifo has a line or a pidfd's process has exited, or the time is up.
#[cfg(target_os = "linux")]
fn readable_within(source: &impl std::os::fd::AsRawFd, timeout_ms: i32) -> bool {
    #[repr(C)]
    struct PollFd {
        fd: i32,
        events: i16,
        revents: i16,
    }
    unsafe extern "C" {
        fn poll(fds: *mut PollFd, count: std::ffi::c_ulong, timeout_ms: i32) -> i32;
    }
    let mut ready = PollFd {
        fd: source.as_raw_fd(),
        events: 1, // POLLIN
        revents: 0,
    };
    let count = unsafe { poll(&mut ready, 1, timeout_ms) };
    assert!(count >= 0, "poll: {}", std::io::Error::last_os_error());
    count == 1
}

#[cfg(target_os = "linux")]
fn wait_readable(source: &impl std::os::fd::AsRawFd, what: &str) {
    assert!(
        readable_within(source, 10_000),
        "timed out waiting for {what}"
    );
}

/// One line, written whole by the other side.
#[cfg(target_os = "linux")]
fn read_fifo_line(mut fifo: &fs::File, what: &str) -> String {
    wait_readable(fifo, what);
    let mut line = [0u8; 256];
    let length = std::io::Read::read(&mut fifo, &mut line).expect("read fifo");
    String::from_utf8_lossy(&line[..length]).trim().to_string()
}

#[cfg(target_os = "linux")]
fn send_line(mut fifo: &fs::File) {
    std::io::Write::write_all(&mut fifo, b"go\n").expect("write fifo");
}

/// Held from before the process is let go, so its exit is an event rather than something to look for.
#[cfg(target_os = "linux")]
fn pidfd(pid: u64) -> std::os::fd::OwnedFd {
    use std::os::fd::FromRawFd;
    unsafe extern "C" {
        fn syscall(number: std::ffi::c_long, ...) -> std::ffi::c_long;
    }
    let fd = unsafe { syscall(434, pid as std::ffi::c_long, 0 as std::ffi::c_long) };
    assert!(fd >= 0, "pidfd_open {pid}: {}", std::io::Error::last_os_error());
    unsafe { std::os::fd::OwnedFd::from_raw_fd(fd as i32) }
}

/// The exit watchers a launch reported under `report`, one entry per settings file or bare.
#[cfg(target_os = "linux")]
fn exit_reports(report: &Value) -> Vec<Value> {
    report["settingsFiles"]
        .as_array()
        .cloned()
        .unwrap_or_else(|| vec![report.clone()])
}

#[cfg(target_os = "linux")]
#[tokio::test]
async fn game_launch_that_fails_after_attaching_restores_again_when_the_game_exits() {
    for existing in [false, true] {
        let rig = FailedLaunchRig::new();
        if existing {
            write_settings_save(
                &rig.client_profile,
                &[("spirectlbridge", false, "mods_directory")],
            );
        }
        let original_client = fs::read(&rig.client_profile).ok();
        let original_default = fs::read(&rig.default_profile).unwrap();

        let release = rig.path("release");
        let release_writer = open_fifo(&release);
        let saved = rig.path("saved");
        let saved_reader = open_fifo(&saved);
        let script = format!(
            "#!/usr/bin/env bash\nread -r -t 60 _ <>\"{release}\"\nprintf 'shutdown settings' >\"{profile}\"\necho saved >\"{saved}\"\n",
            release = release.display(),
            profile = rig.client_profile.display(),
            saved = saved.display(),
        );
        let config = rig.config(&script, "auto");

        let listener = UnixListener::bind(&rig.socket_path).expect("bind unix listener");
        let server = ipc_bridge_support::spawn_unix_bridge_service(
            listener,
            StubBridgeGrpcService::new(MockScenario::MainMenu),
        );
        let (rig, error) = tokio::task::spawn_blocking(move || {
            let error = rig.launch_error(
                config.path(),
                &[
                    "--timeout-ms",
                    "5000",
                    "--interval-ms",
                    "5",
                    "--wait-quiescent-ms",
                    "1",
                    "--quiescent-stable-samples",
                    "1000",
                    "--require-quiescent",
                ],
            );
            (rig, error)
        })
        .await
        .expect("join launch task");
        server.abort();

        assert_eq!(fs::read(&rig.client_profile).ok(), original_client);

        let watchers = exit_reports(&error["modLoadoutPostExitRestore"])
            .iter()
            .filter_map(|file| file["watcherPid"].as_u64())
            .collect::<Vec<_>>();
        assert!(!watchers.is_empty(), "{error}");
        let exits = watchers.into_iter().map(pidfd).collect::<Vec<_>>();

        send_line(&release_writer);
        assert_eq!(read_fifo_line(&saved_reader, "the game to save"), "saved");
        for exit in &exits {
            wait_readable(exit, "an exit watcher");
        }
        assert_eq!(
            fs::read(&rig.client_profile).ok(),
            original_client,
            "existing: {existing}; {error}"
        );
        assert_eq!(fs::read(&rig.default_profile).unwrap(), original_default);
        assert_eq!(error["modLoadout"]["clientProfile"]["covered"], true, "{error}");
        assert!(error["modLoadoutRestore"].is_object(), "{error}");
    }
}

#[cfg(target_os = "linux")]
#[test]
fn game_launch_attach_failure_reports_the_uncovered_client_profile() {
    let rig = FailedLaunchRig::new();
    let explicit = rig.default_profile.display().to_string();
    // Nothing listens on the socket, and the game exits at once.
    let config = rig.config("#!/usr/bin/env bash\nexit 0\n", &explicit);

    let error = rig.launch_error(config.path(), &["--timeout-ms", "2000", "--interval-ms", "5"]);

    let client = &error["modLoadout"]["clientProfile"];
    assert_eq!(client["clientId"], 2, "{error}");
    assert_eq!(client["covered"], false);
    assert_eq!(client["reason"], "explicit_settings_file");
    assert!(!rig.client_profile.exists());
}

/// A wrapper that has already exited is not waited on: its pid can by then name another process.
#[cfg(target_os = "linux")]
#[tokio::test]
async fn game_launch_that_fails_after_its_wrapper_left_without_a_game_waits_on_nothing() {
    let rig = FailedLaunchRig::new();
    let wrapper = write_executable_script(
        rig.game_dir.path(),
        "wrapper.sh",
        "#!/usr/bin/env bash\nexit 0\n",
    );
    let config = wrapped_config(&rig, &wrapper, "spirectlbridge");
    write_settings_save(
        &rig.default_profile,
        &[
            ("spirectlbridge", true, "mods_directory"),
            ("other", true, "mods_directory"),
        ],
    );
    let original_default = fs::read(&rig.default_profile).unwrap();

    // The bridge answers, so the launch fails on the stability check, which is not retried.
    let listener = UnixListener::bind(&rig.socket_path).expect("bind unix listener");
    let server = ipc_bridge_support::spawn_unix_bridge_service(
        listener,
        StubBridgeGrpcService::new(MockScenario::MainMenu),
    );
    let (rig, error) = tokio::task::spawn_blocking(move || {
        let error = rig.launch_error(
            config.path(),
            &[
                "--timeout-ms",
                "5000",
                "--interval-ms",
                "5",
                "--verify-stable-ms",
                "5000",
            ],
        );
        (rig, error)
    })
    .await
    .expect("join launch task");
    server.abort();

    assert!(error["modLoadoutRestore"].is_object(), "{error}");
    assert_eq!(
        fs::read(&rig.default_profile).unwrap(),
        original_default,
        "{error}"
    );
    assert!(error.get("modLoadoutPostExitRestore").is_none(), "{error}");
}

/// A wrapper that starts the game as a process of its own and leaves before the game saves its
/// profiles. The game keeps running until the test lets it quit.
#[cfg(target_os = "linux")]
struct WrappedGame {
    /// The wrapper's pid, once the game is running under the game executable's name.
    started: fs::File,
    leave: fs::File,
    quit: fs::File,
    saved: fs::File,
}

#[cfg(target_os = "linux")]
impl WrappedGame {
    /// `wrapper_waits` keeps the wrapper until the test lets it leave.
    fn configure(
        rig: &FailedLaunchRig,
        enabled: &str,
        wrapper_waits: bool,
    ) -> (Self, tempfile::NamedTempFile) {
        let [up, started, leave, quit, saved] = ["up", "started", "leave", "quit", "saved"]
            .map(|name| open_fifo(&rig.path(name)));
        // Only the scripts use this one; dropping the handle leaves them to meet on it.
        drop(up);
        let dir = rig.game_dir.path().display().to_string();
        fs::write(
            rig.path("game-body.sh"),
            format!(
                "echo up >\"{dir}/up\"\nread -r -t 60 _ <>\"{dir}/quit\"\nprintf 'shutdown settings' >\"{profile}\"\nprintf 'shutdown settings' >\"{default}\"\necho saved >\"{dir}/saved\"\n",
                profile = rig.client_profile.display(),
                default = rig.default_profile.display(),
            ),
        )
        .expect("write game body");
        let leave_step = if wrapper_waits {
            format!("read -r -t 60 _ <>\"{dir}/leave\"\n")
        } else {
            String::new()
        };
        let wrapper = write_executable_script(
            rig.game_dir.path(),
            "wrapper.sh",
            &format!(
                "#!/usr/bin/env bash\ngame=\"$1\"; shift\n(exec -a \"$game\" bash \"{dir}/game-body.sh\" \"$@\") &\nread -r -t 60 _ <>\"{dir}/up\"\necho \"$$\" >\"{dir}/started\"\n{leave_step}"
            ),
        );
        let config = wrapped_config(rig, &wrapper, enabled);
        let wrapped = Self {
            started,
            leave,
            quit,
            saved,
        };
        (wrapped, config)
    }
}

#[cfg(target_os = "linux")]
fn wrapped_config(
    rig: &FailedLaunchRig,
    wrapper: &Path,
    enabled: &str,
) -> tempfile::NamedTempFile {
    fs::create_dir_all(rig.path("mods/other")).expect("second mod");
    let executable = write_executable_script(rig.game_dir.path(), "wrapped-game", "");
    let mut config = rig.app_config(&executable, "auto");
    config.game.launch_wrapper = vec![wrapper.display().to_string()];
    config.game.mod_loadout.enabled = Some(vec![enabled.to_string()]);
    // Without attachment, this is how long the wrapper has to leave before the launch looks for
    // the game.
    config.game.mod_loadout.restore_after_no_bridge_ms = 1_500;
    write_config(&config)
}

/// A launch that attaches and then fails leaves every file to the exit event. One without the
/// bridge succeeds after its wrapper has gone, and matches the game while scheduling.
#[cfg(target_os = "linux")]
#[tokio::test]
async fn game_launch_behind_a_wrapper_cleans_up_when_the_game_exits() {
    for (attaches, existing) in [(true, false), (true, true), (false, false), (false, true)] {
        let case = format!("attaches: {attaches}, existing: {existing}");
        let rig = FailedLaunchRig::new();
        if existing {
            // A successful launch waits on the event for a profile the allowlist leaves alone.
            let mods: &[_] = if attaches {
                &[("spirectlbridge", false, "mods_directory")]
            } else {
                &[
                    ("spirectlbridge", false, "mods_directory"),
                    ("other", true, "mods_directory"),
                ]
            };
            write_settings_save(&rig.client_profile, mods);
        }
        let original = fs::read(&rig.client_profile).ok();
        // Either allowlist disables one of these, so the discovered profile is always rewritten.
        write_settings_save(
            &rig.default_profile,
            &[
                ("spirectlbridge", true, "mods_directory"),
                ("other", true, "mods_directory"),
            ],
        );
        let original_default = fs::read(&rig.default_profile).unwrap();
        let enabled = if attaches { "spirectlbridge" } else { "other" };
        let (game, config) = WrappedGame::configure(&rig, enabled, attaches);
        let socket_path = rig.socket_path.clone();

        let cli = tokio::task::spawn_blocking(move || {
            let (succeeded, output) = rig.launch(
                config.path(),
                &[
                    "--timeout-ms",
                    "5000",
                    "--interval-ms",
                    "5",
                    "--wait-quiescent-ms",
                    "1",
                    "--quiescent-stable-samples",
                    "1000",
                    "--require-quiescent",
                ],
            );
            (rig, succeeded, output)
        });
        let (game, wrapper) = tokio::task::spawn_blocking(move || {
            let wrapper = read_fifo_line(&game.started, "the game to start");
            (game, wrapper.parse::<u64>().expect("wrapper pid"))
        })
        .await
        .expect("join start wait");
        // The bridge answers only once the game is up.
        let server = attaches.then(|| {
            ipc_bridge_support::spawn_unix_bridge_service(
                UnixListener::bind(&socket_path).expect("bind unix listener"),
                StubBridgeGrpcService::new(MockScenario::MainMenu),
            )
        });
        let (rig, succeeded, output) = cli.await.expect("join launch task");
        if let Some(server) = server {
            server.abort();
        }
        assert_eq!(succeeded, !attaches, "{case}; {output}");

        let reports = if attaches {
            exit_reports(&output["modLoadoutPostExitRestore"])
        } else {
            exit_reports(&output["modLoadout"])
                .into_iter()
                .map(|file| file["postExitRestore"].clone())
                .collect()
        };
        let exits = reports
            .iter()
            .filter(|report| report["action"].is_string())
            .map(|report| pidfd(report["watcherPid"].as_u64().expect("watcher pid")))
            .collect::<Vec<_>>();
        assert!(!exits.is_empty(), "{case}; {output}");

        if attaches {
            let wrapper = pidfd(wrapper);
            send_line(&game.leave);
            wait_readable(&wrapper, "the wrapper to leave");
        }
        for exit in &exits {
            assert!(
                !readable_within(exit, 200),
                "cleanup ran while the game was running; {case}; {output}"
            );
        }
        send_line(&game.quit);
        assert_eq!(read_fifo_line(&game.saved, "the game to save"), "saved");
        for exit in &exits {
            wait_readable(exit, "an exit watcher");
        }
        assert_eq!(
            fs::read(&rig.client_profile).ok(),
            original,
            "{case}; {output}"
        );
        assert_eq!(
            fs::read(&rig.default_profile).unwrap(),
            original_default,
            "{case}; {output}"
        );
        for report in &reports {
            assert_eq!(report["status"], "scheduled", "{case}; {output}");
            assert_eq!(report["watching"], "game", "{case}; {output}");
            assert_eq!(report["pid"], report["pids"][0], "{case}; {output}");
        }
    }
}

#[cfg(target_os = "linux")]
#[test]
fn game_launch_behind_a_wrapper_waits_on_it_when_it_finds_no_game() {
    let rig = FailedLaunchRig::new();
    let [leave, saved] = ["leave", "saved"].map(|name| open_fifo(&rig.path(name)));
    // No process here runs under the game executable's name.
    let wrapper = write_executable_script(
        rig.game_dir.path(),
        "wrapper.sh",
        &format!(
            "#!/usr/bin/env bash\nread -r -t 60 _ <>\"{dir}/leave\"\nprintf 'shutdown settings' >\"{client}\"\nprintf 'shutdown settings' >\"{default}\"\necho saved >\"{dir}/saved\"\n",
            dir = rig.game_dir.path().display(),
            client = rig.client_profile.display(),
            default = rig.default_profile.display(),
        ),
    );
    let config = wrapped_config(&rig, &wrapper, "other");
    let original_default = fs::read(&rig.default_profile).unwrap();

    let (succeeded, output) = rig.launch(config.path(), &[]);

    assert!(succeeded, "{output}");
    let files = exit_reports(&output["modLoadout"]);
    assert_eq!(files.len(), 2, "{output}");
    let mut exits = Vec::new();
    for file in &files {
        let post_exit = &file["postExitRestore"];
        assert_eq!(post_exit["status"], "scheduled", "{output}");
        assert_eq!(post_exit["watching"], "wrapper", "{output}");
        assert_eq!(post_exit["reason"], "game_process_not_found", "{output}");
        assert_eq!(post_exit["pid"], output["launch"]["pid"], "{output}");
        exits.push(pidfd(post_exit["watcherPid"].as_u64().expect("watcher pid")));
    }
    assert!(!rig.client_profile.exists());
    for exit in &exits {
        assert!(
            !readable_within(exit, 200),
            "cleanup ran while the wrapper was running; {output}"
        );
    }

    send_line(&leave);
    assert_eq!(read_fifo_line(&saved, "the wrapper to save"), "saved");
    for exit in &exits {
        wait_readable(exit, "an exit watcher");
    }
    assert!(!rig.client_profile.exists(), "{output}");
    assert_eq!(
        fs::read(&rig.default_profile).unwrap(),
        original_default,
        "{output}"
    );
}
