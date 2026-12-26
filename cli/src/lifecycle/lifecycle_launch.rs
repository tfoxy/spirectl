pub(crate) fn execute_game_install_bridge_json(
    args: GameInstallBridgeArgs,
    context: AppContext<'_>,
) -> Result<Value, AppError> {
    if args.restart {
        guard_launch(context.config, "game install-bridge", &[], args.allow_window)?;
    }
    prepare_instance_game_mirror(context, "game install-bridge")?;
    let layout = resolve_live_bridge_layout(context.config, "game install-bridge")?;
    cache_lifecycle_paths(context, &layout, true);
    let mut result = deploy_bridge(
        "game install-bridge",
        context.config,
        &layout,
        BridgeDeployOptions {
            no_build: args.no_build,
            force: args.force,
            settings_root: args.settings_root.as_deref(),
            skip_mod_load_order: args.skip_mod_load_order,
            is_instance: context.instance.is_some(),
            settings_file: None,
        },
    )?;
    let endpoint_file = layout.mod_dir.join(crate::endpoint::ENDPOINT_FILE_NAME);
    let persisted_file = if let Some(spec) = args.endpoint.as_deref() {
        let endpoint = crate::endpoint::EndpointSpec::parse(spec)?;
        fs::write(
            &endpoint_file,
            serde_json::to_vec_pretty(&endpoint.file_json()?).expect("endpoint file serializes"),
        )
        .map_err(io_lifecycle_error("game install-bridge"))?;
        Some(endpoint_file.display().to_string())
    } else {
        match fs::remove_file(&endpoint_file) {
            Ok(()) => {}
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
            Err(error) => return Err(io_lifecycle_error("game install-bridge")(error)),
        }
        None
    };
    result["endpoint"]["source"] = json!(if args.endpoint.is_some() {
        "flag"
    } else {
        "config"
    });
    result["endpoint"]["file"] = json!(persisted_file);
    if let Some(instance) = context.instance {
        let _ = instance.write_record(
            &crate::instance::InstanceRunUpdate {
                game_path: Some(layout.game_path.clone()),
                ..Default::default()
            },
            "installed",
        );
    }

    if let Some(object) = result.as_object_mut() {
        if args.restart {
            let launch = execute_game_launch_with_policy_json(
                GameLaunchArgs {
                    timeout_ms: args.timeout_ms,
                    interval_ms: args.interval_ms,
                    rpc_timeout_ms: args.rpc_timeout_ms,
                    verify_stable_ms: 0,
                    no_detach_session: false,
                    disable_background_throttle: false,
                    verbose: false,
                    // Awaited once below, after the relaunch.
                    wait_quiescent_ms: 0,
                    quiescent_stable_samples: args.quiescent_stable_samples,
                    require_quiescent: false,
                    launch_args: Vec::new(),
                    allow_window: args.allow_window,
                },
                context,
                LaunchPolicy::ExplicitRelaunch,
                restart_settings_policy(
                    args.settings_root.is_some(),
                    object.get("modLoadOrder"),
                ),
            )?;
            object.insert(
                "restart".to_string(),
                json!({ "requested": true, "launch": launch }),
            );
        }
        if let Some(quiescence) = wait_for_quiescence(
            context,
            "game install-bridge",
            args.wait_quiescent_ms,
            args.quiescent_stable_samples,
            args.require_quiescent,
        )? {
            object.insert("quiescence".to_string(), quiescence);
        }
    }

    Ok(result)
}

/// Refuses a launch that would use the player's own profile in place of the configured one, or
/// open a named instance's window on the desktop. It only reads, so every path that launches, or
/// stops a game in order to launch it, calls it before seeding, mirroring, building, installing,
/// stopping or writing anything.
fn guard_launch(
    config: &AppConfig,
    command_name: &str,
    launch_args: &[String],
    allow_window: bool,
) -> Result<(), AppError> {
    guard_user_dir(
        crate::host_paths::current_host_platform(),
        config,
        command_name,
    )?;
    guard_desktop_window(config, command_name, launch_args, allow_window)
}

/// Refuses `game.userDir`, which a named instance also sets, on a host where the game cannot be
/// pointed at it: the game would read and write the player's real saves and settings instead.
fn guard_user_dir(
    platform: crate::host_paths::HostPlatform,
    config: &AppConfig,
    command_name: &str,
) -> Result<(), AppError> {
    let Some(user_dir) = config.game.user_dir.as_deref() else {
        return Ok(());
    };
    if crate::host_paths::data_root_env_name(platform).is_some() {
        return Ok(());
    }
    let (config_key, setting, remedy) = if config.game.active_instance {
        (
            "instances.default",
            "a named instance",
            "drop --instance, SPIRECTL_INSTANCE or instances.default",
        )
    } else {
        ("game.userDir", "game.userDir", "remove game.userDir")
    };
    Err(AppError {
        exit_code: 2,
        payload: json!({
            "error": {
                "code": "user_dir_unsupported",
                "command": command_name,
                "configKey": config_key,
                "userDir": resolve_runtime_path(user_dir).display().to_string(),
                "message": format!("refusing to launch with {setting}: on macOS the game cannot be given its own data folder, so it would use your real saves and settings. To launch with your normal profile, {remedy}.")
            }
        }),
    })
}

/// Refuses a named-instance launch that would open a window on the desktop.
fn guard_desktop_window(
    config: &AppConfig,
    command_name: &str,
    launch_args: &[String],
    allow_window: bool,
) -> Result<(), AppError> {
    let env = |name: &str| std::env::var_os(name);
    if !cfg!(target_os = "linux")
        || !launch_would_open_window(config, launch_args, allow_window, env)
    {
        return Ok(());
    }
    Err(AppError {
        exit_code: 2,
        payload: json!({
            "error": {
                "code": "launch_would_open_window",
                "command": command_name,
                "configKey": "game.launchWrapper",
                "message": "refusing to launch a named instance: it would open a window on the desktop. Set game.launchWrapper to a headless compositor (for example [\"gamescope\", \"--backend\", \"headless\", \"--\"]) or add --headless to game.launchArgs. To allow the window, set game.allowWindow: true, or pass --allow-window to game launch, game deploy or game install-bridge."
            }
        }),
    })
}

fn launch_would_open_window(
    config: &AppConfig,
    launch_args: &[String],
    allow_window: bool,
    inherited_env: impl Fn(&str) -> Option<std::ffi::OsString>,
) -> bool {
    let game = &config.game;
    game.active_instance
        && !allow_window
        && !game.allow_window
        && game.launch_wrapper.is_empty()
        && !selects_headless_display(game.launch_args.iter().chain(launch_args))
        // `launchEnv` overrides what the child inherits; an empty value names no display.
        && ["DISPLAY", "WAYLAND_DISPLAY"]
            .into_iter()
            .any(|name| match game.launch_env.get(name) {
                Some(value) => !value.is_empty(),
                None => inherited_env(name).is_some_and(|value| !value.is_empty()),
            })
}

/// Reads the display driver as the engine does: `--headless` and `--display-driver <name>` both set
/// it, the last one wins, and nothing after `--` or `++` is an engine argument.
fn selects_headless_display<'a>(args: impl IntoIterator<Item = &'a String>) -> bool {
    let mut args = args.into_iter();
    let mut headless = false;
    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--" | "++" => break,
            "--headless" => headless = true,
            "--display-driver" => {
                if let Some(driver) = args.next() {
                    headless = driver == "headless";
                }
            }
            _ => {}
        }
    }
    headless
}

/// [`guard_launch`] for a launch request: one that only reattaches to a running game starts nothing.
fn preflight_launch(
    config: &AppConfig,
    launch_args: &[String],
    allow_window: bool,
    policy: LaunchPolicy,
) -> Result<(), AppError> {
    let Err(refusal) = guard_launch(config, "game launch", launch_args, allow_window) else {
        return Ok(());
    };
    if policy == LaunchPolicy::AttachOrLaunch && launch_target_is_running(config, "game launch") {
        return Ok(());
    }
    Err(refusal)
}

/// [`guard_launch`] for a workflow that installs or deploys before it launches, so that a
/// refused launch leaves nothing installed. A restarting deploy stops the game and starts another,
/// so a running one does not excuse it.
pub(crate) fn preflight_workflow_launch(
    config: &AppConfig,
    restarting_deploy: bool,
) -> Result<(), AppError> {
    if restarting_deploy {
        return guard_launch(config, "game deploy", &[], false);
    }
    preflight_launch(config, &[], false, LaunchPolicy::AttachOrLaunch)
}

/// Read-only form of the launch's process match: resolving a whole launch command creates the user
/// dir and its data mirror. Only a matching process answers yes: a probe that cannot run is no
/// reason to let a window open.
fn launch_target_is_running(config: &AppConfig, command_name: &str) -> bool {
    // An explicit executable needs no bridge layout, so a broken one cannot hide the running game.
    let executable = match config.game.launch_executable.as_deref() {
        Some(path) => Some(resolve_runtime_path(path)),
        None => resolve_live_bridge_layout(config, command_name)
            .ok()
            .and_then(|layout| {
                derive_launch_executable(&layout.game_path, current_launch_platform()).ok()
            }),
    };
    // No executable, nothing running it.
    let Some(Ok(launch_executable)) = executable.map(fs::canonicalize) else {
        return false;
    };
    let target = LifecycleProcessTarget {
        launch_executable,
        instance_user_dir: config.game.user_dir.as_deref().map(resolve_runtime_path),
        ..LifecycleProcessTarget::default()
    };
    lifecycle_processes(&target, command_name).is_ok_and(|processes| !processes.is_empty())
}

/// Seeding policy for the relaunch after `install-bridge --restart`.
///
/// The install step deliberately leaves the instance profile alone for an explicit settings root
/// and for a foreign-platform install; the relaunch must not undo that by copying the host
/// profile. Every other case (including `--skip-mod-load-order`, which skips only the load-order
/// rewrite) still seeds a fresh instance, or the bridge would not be enabled on first launch.
fn restart_settings_policy(
    explicit_settings_root: bool,
    mod_load_order: Option<&Value>,
) -> InstanceSettingsPolicy {
    let foreign_install = mod_load_order
        .and_then(|report| report.get("foreignInstall"))
        .and_then(Value::as_bool)
        .unwrap_or(false);
    if explicit_settings_root || foreign_install {
        InstanceSettingsPolicy::Preserve
    } else {
        InstanceSettingsPolicy::SeedFromHost
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum InstanceSettingsPolicy {
    SeedFromHost,
    Preserve,
}

/// Prepare instance user data and the isolated-build game mirror before launch/deploy.
fn prepare_instance_for_command(
    context: AppContext<'_>,
    command_name: &str,
    settings_policy: InstanceSettingsPolicy,
) -> Result<(), AppError> {
    let Some(_) = context.instance else {
        return Ok(());
    };
    // Seed the per-instance Godot user-data (the game's redirected data root) before the
    // game boots so a fresh instance has already accepted the one-time mods
    // warning and carries the bridge-enabled mod list — otherwise STS2 skips every
    // mod, including the bridge. Applies to shared and isolated instances alike.
    if settings_policy == InstanceSettingsPolicy::SeedFromHost {
        seed_instance_user_data_if_missing(context.config, command_name)?;
    }
    prepare_instance_game_mirror(context, command_name)
}

fn prepare_instance_game_mirror(
    context: AppContext<'_>,
    command_name: &str,
) -> Result<(), AppError> {
    let Some(instance) = context.instance else {
        return Ok(());
    };
    if !instance.isolated {
        return Ok(());
    }
    let layout = resolve_live_bridge_layout(context.config, command_name)?;
    let exe_basename = instance.launch_executable.file_name().ok_or_else(|| {
        lifecycle_error(
            2,
            "invalid_lifecycle_config",
            command_name,
            "instance launch executable path has no file name",
        )
    })?;
    crate::instance::ensure_game_mirror(&layout.game_path, &instance.game_root, exe_basename)
}

/// Persist/refresh the instance registry entry on a successful launch.
///
/// The pid lives at `launch.pid`, not at the payload root — reading the root
/// meant every record was written with `pid: null`, which is why an
/// instance-scoped `game close` could never fall back to the recorded process.
fn record_instance_running(context: AppContext<'_>, result: &Value) {
    let Some(instance) = context.instance else {
        return;
    };
    let launch = result.get("launch").unwrap_or(&Value::Null);
    let pid = launch
        .get("pid")
        .or_else(|| result.get("pid"))
        .and_then(Value::as_u64)
        .map(|value| value as u32);
    let game_pids = launch
        .get("matchedGamePids")
        .or_else(|| launch.get("matchedPids"))
        .and_then(Value::as_array)
        .map(|pids| {
            pids.iter()
                .filter_map(Value::as_u64)
                .map(|value| value as u32)
                .collect::<Vec<_>>()
        })
        .unwrap_or_default();
    let game_path = result
        .pointer("/attachment/gamePath")
        .or_else(|| result.get("gamePath"))
        .and_then(Value::as_str)
        .map(PathBuf::from)
        .or_else(|| {
            resolve_live_bridge_layout(context.config, "game launch")
                .ok()
                .map(|layout| layout.game_path)
        });
    let stdio = launch.get("stdio").unwrap_or(&Value::Null);
    let stdio_path = |key: &str| {
        stdio
            .get(key)
            .and_then(Value::as_str)
            .map(PathBuf::from)
    };
    let _ = instance.write_record(
        &crate::instance::InstanceRunUpdate {
            pid,
            game_pids,
            game_path,
            stdout_path: stdio_path("latestStdoutPath"),
            stderr_path: stdio_path("latestStderrPath"),
        },
        "running",
    );
}

pub(crate) fn execute_game_launch_json(
    args: LifecycleWaitArgs,
    context: AppContext<'_>,
) -> Result<Value, AppError> {
    execute_game_launch_with_args_json(
        GameLaunchArgs {
            timeout_ms: args.timeout_ms,
            interval_ms: args.interval_ms,
            rpc_timeout_ms: args.rpc_timeout_ms,
            verify_stable_ms: 0,
            no_detach_session: false,
            disable_background_throttle: false,
            verbose: false,
            wait_quiescent_ms: 0,
            quiescent_stable_samples: 3,
            require_quiescent: false,
            launch_args: Vec::new(),
            allow_window: false,
        },
        context,
    )
}

pub(crate) fn execute_game_launch_explicit_relaunch_json(
    args: GameLaunchArgs,
    context: AppContext<'_>,
) -> Result<Value, AppError> {
    execute_game_launch_with_policy_json(
        args,
        context,
        LaunchPolicy::ExplicitRelaunch,
        InstanceSettingsPolicy::SeedFromHost,
    )
}

pub(crate) fn execute_game_launch_with_args_json(
    args: GameLaunchArgs,
    context: AppContext<'_>,
) -> Result<Value, AppError> {
    execute_game_launch_with_policy_json(
        args,
        context,
        LaunchPolicy::AttachOrLaunch,
        InstanceSettingsPolicy::SeedFromHost,
    )
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum LaunchPolicy {
    AttachOrLaunch,
    ExplicitRelaunch,
}

#[derive(Debug, Clone)]
struct LaunchGameProcessObservation {
    target: LifecycleProcessTarget,
    game_executable: PathBuf,
    wrapper_command: String,
    wrapper_args: Vec<String>,
    spawn_command: String,
    spawn_args: Vec<String>,
    spawn_pid: u32,
    ever_observed: bool,
    matched_processes: Vec<DetectedGameProcess>,
}

#[derive(Debug, Clone)]
struct LaunchOutputCapture {
    dir: PathBuf,
    stdout_path: PathBuf,
    stderr_path: PathBuf,
    latest_stdout_path: PathBuf,
    latest_stderr_path: PathBuf,
    /// Only a wrapper launch reports `launch.wrapperLogs`; the same files are
    /// always reported as `launch.stdio`.
    wrapper_configured: bool,
}

impl LaunchOutputCapture {
    fn json_with_tail(&self) -> Value {
        json!({
            "stdoutPath": self.stdout_path.display().to_string(),
            "stderrPath": self.stderr_path.display().to_string(),
            "stdout": launch_output_tail_json(&self.stdout_path),
            "stderr": launch_output_tail_json(&self.stderr_path)
        })
    }

    fn json_paths(&self) -> Value {
        json!({
            "stdoutPath": self.stdout_path.display().to_string(),
            "stderrPath": self.stderr_path.display().to_string()
        })
    }

    fn stdio_json(&self) -> Value {
        json!({
            "dir": self.dir.display().to_string(),
            "stdoutPath": self.stdout_path.display().to_string(),
            "stderrPath": self.stderr_path.display().to_string(),
            "latestStdoutPath": self.latest_stdout_path.display().to_string(),
            "latestStderrPath": self.latest_stderr_path.display().to_string()
        })
    }

    fn stdio_error_json(&self) -> Value {
        let mut value = self.stdio_json();
        if let Some(object) = value.as_object_mut() {
            object.insert("stdout".to_string(), launch_output_tail_json(&self.stdout_path));
            object.insert("stderr".to_string(), launch_output_tail_json(&self.stderr_path));
        }
        value
    }
}

/// Where `game launch` writes the game's own stdout/stderr. Per-instance when an
/// instance is active so parallel instances cannot overwrite each other.
pub(crate) fn launch_output_dir(
    config: &AppConfig,
    instance: Option<&crate::instance::InstanceContext>,
) -> PathBuf {
    let dir = match instance {
        Some(instance) => instance.instance_dir.join("logs"),
        None => absolute_artifacts_dir(config).join("game-launch"),
    };
    // The configured artifacts dir is usually `./.sts2/artifacts`; keep the
    // reported path free of the `.` segment so it compares cleanly.
    normalize_lexical_path(&dir)
}

const LAUNCH_OUTPUT_LATEST_STDOUT: &str = "game.stdout.log";
const LAUNCH_OUTPUT_LATEST_STDERR: &str = "game.stderr.log";
/// Timestamped runs kept per stream before the oldest are removed.
const LAUNCH_OUTPUT_LOG_KEEP: usize = 10;

/// Paths (and existence) of the captured game stdio for `game info` /
/// `dev logs --source game-stdio`, without reading the files.
pub(crate) fn launch_stdio_json(
    config: &AppConfig,
    instance: Option<&crate::instance::InstanceContext>,
) -> Value {
    let dir = launch_output_dir(config, instance);
    let stdout_path = dir.join(LAUNCH_OUTPUT_LATEST_STDOUT);
    let stderr_path = dir.join(LAUNCH_OUTPUT_LATEST_STDERR);
    json!({
        "dir": dir.display().to_string(),
        "latestStdoutPath": stdout_path.display().to_string(),
        "latestStderrPath": stderr_path.display().to_string(),
        "stdoutExists": stdout_path.exists(),
        "stderrExists": stderr_path.exists()
    })
}

/// Same, plus the tail of each stream. Backs `dev logs --source game-stdio`,
/// which is the only way to read a crash that never reached the bridge logger.
pub(crate) fn launch_stdio_tail_json(
    config: &AppConfig,
    instance: Option<&crate::instance::InstanceContext>,
) -> Value {
    let dir = launch_output_dir(config, instance);
    let stdout_path = dir.join(LAUNCH_OUTPUT_LATEST_STDOUT);
    let stderr_path = dir.join(LAUNCH_OUTPUT_LATEST_STDERR);
    json!({
        "dir": dir.display().to_string(),
        "latestStdoutPath": stdout_path.display().to_string(),
        "latestStderrPath": stderr_path.display().to_string(),
        "stdout": launch_output_tail_json(&stdout_path),
        "stderr": launch_output_tail_json(&stderr_path)
    })
}

impl LaunchGameProcessObservation {
    fn observe(&mut self, command_name: &str) -> Result<(), AppError> {
        let matched = lifecycle_processes(&self.target, command_name)?;
        if !matched.is_empty() {
            self.ever_observed = true;
        }
        self.matched_processes = matched;
        Ok(())
    }

    fn matched_pids(&self) -> Vec<u32> {
        process_pids(&self.matched_processes)
    }

    fn matched_processes_json(&self) -> Value {
        detected_processes_json(&self.matched_processes)
    }

    fn to_launch_fields(&self) -> Value {
        json!({
            "gameProcessObserved": self.ever_observed,
            "matchedGamePids": self.matched_pids(),
            "matchedGameProcesses": self.matched_processes_json()
        })
    }
}

/// Always capture the launched game's stdio. A wrapper is not required: the
/// engine writes its startup and crash diagnostics to stderr, and discarding it
/// was the reason a mod-side failure could only be diagnosed from inside the
/// game.
fn prepare_launch_output_capture(
    config: &AppConfig,
    instance_logs_dir: Option<&Path>,
    launch: &LaunchCommand,
) -> Option<LaunchOutputCapture> {
    if agent_host_launch_enabled() {
        return None;
    }
    let dir = match instance_logs_dir {
        Some(dir) => dir.to_path_buf(),
        None => launch_output_dir(config, None),
    };
    fs::create_dir_all(&dir).ok()?;
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .ok()
        .map(|duration| duration.as_millis())
        .unwrap_or(0);
    // Never reused: a relaunch must not truncate the log of the run that just
    // failed, which is usually the one being read.
    let prefix = format!("game-launch-{stamp}-{}", std::process::id());
    let capture = LaunchOutputCapture {
        stdout_path: dir.join(format!("{prefix}.stdout.log")),
        stderr_path: dir.join(format!("{prefix}.stderr.log")),
        latest_stdout_path: dir.join(LAUNCH_OUTPUT_LATEST_STDOUT),
        latest_stderr_path: dir.join(LAUNCH_OUTPUT_LATEST_STDERR),
        wrapper_configured: launch.wrapper_command.is_some(),
        dir,
    };
    prune_launch_output_logs(&capture.dir, LAUNCH_OUTPUT_LOG_KEEP);
    Some(capture)
}

/// Keep the newest `keep` runs per stream. Best-effort: a log directory that
/// cannot be read is not a launch failure.
fn prune_launch_output_logs(dir: &Path, keep: usize) {
    for suffix in [".stdout.log", ".stderr.log"] {
        let Ok(entries) = fs::read_dir(dir) else {
            return;
        };
        let mut runs = entries
            .filter_map(Result::ok)
            .map(|entry| entry.path())
            .filter(|path| {
                path.is_file()
                    && path
                        .file_name()
                        .and_then(OsStr::to_str)
                        .is_some_and(|name| {
                            name.starts_with("game-launch-") && name.ends_with(suffix)
                        })
            })
            .collect::<Vec<_>>();
        if runs.len() <= keep {
            continue;
        }
        // Names carry a fixed-width unix-millis stamp, so lexicographic order is
        // chronological.
        runs.sort();
        for path in runs.iter().take(runs.len() - keep) {
            let _ = fs::remove_file(path);
        }
    }
}

#[cfg(unix)]
fn refresh_launch_output_symlink(link: &Path, target: &Path) {
    let _ = fs::remove_file(link);
    let _ = std::os::unix::fs::symlink(target, link);
}

#[cfg(not(unix))]
fn refresh_launch_output_symlink(_link: &Path, _target: &Path) {}

fn configure_launch_output_stdio(command: &mut Command, capture: Option<&LaunchOutputCapture>) {
    if let Some(capture) = capture {
        let stdout = fs::File::create(&capture.stdout_path).ok();
        let stderr = fs::File::create(&capture.stderr_path).ok();
        if stdout.is_some() {
            refresh_launch_output_symlink(&capture.latest_stdout_path, &capture.stdout_path);
        }
        if stderr.is_some() {
            refresh_launch_output_symlink(&capture.latest_stderr_path, &capture.stderr_path);
        }
        command.stdout(stdout.map(Stdio::from).unwrap_or_else(Stdio::null));
        command.stderr(stderr.map(Stdio::from).unwrap_or_else(Stdio::null));
    } else {
        command.stdout(Stdio::null()).stderr(Stdio::null());
    }
}

/// `launch.wrapperLogs` keeps its exact meaning: wrapper output, only when a
/// wrapper is configured.
fn wrapper_output_capture_json(capture: &LaunchOutputCapture) -> Value {
    if !capture.wrapper_configured {
        return Value::Null;
    }
    capture.json_paths()
}

fn wrapper_output_capture_error_json(capture: Option<&LaunchOutputCapture>) -> Value {
    capture
        .filter(|capture| capture.wrapper_configured)
        .map(LaunchOutputCapture::json_with_tail)
        .unwrap_or(Value::Null)
}

fn launch_stdio_capture_error_json(capture: Option<&LaunchOutputCapture>) -> Value {
    capture
        .map(LaunchOutputCapture::stdio_error_json)
        .unwrap_or(Value::Null)
}

fn launch_output_tail_json(path: &Path) -> Value {
    const MAX_LINES: usize = 80;
    const MAX_BYTES: usize = 16 * 1024;

    let bytes = match fs::read(path) {
        Ok(bytes) => bytes,
        Err(error) => {
            return json!({
                "path": path.display().to_string(),
                "entries": [],
                "maxLines": MAX_LINES,
                "maxBytes": MAX_BYTES,
                "truncated": false,
                "error": error.to_string()
            });
        }
    };
    let truncated = bytes.len() > MAX_BYTES;
    let start = bytes.len().saturating_sub(MAX_BYTES);
    let text = String::from_utf8_lossy(&bytes[start..]);
    let mut lines = text.lines().map(str::to_string).collect::<Vec<_>>();
    if lines.len() > MAX_LINES {
        lines = lines[lines.len() - MAX_LINES..].to_vec();
    }
    json!({
        "path": path.display().to_string(),
        "entries": lines,
        "maxLines": MAX_LINES,
        "maxBytes": MAX_BYTES,
        "truncated": truncated
    })
}

fn launch_game_process_observation(
    launch: &LaunchCommand,
    target: &LifecycleProcessTarget,
) -> Option<LaunchGameProcessObservation> {
    if !cfg!(target_os = "linux") || agent_host_launch_enabled() {
        return None;
    }
    let wrapper_command = launch.wrapper_command.clone()?;
    Some(LaunchGameProcessObservation {
        target: target.clone(),
        game_executable: launch.game_executable.clone(),
        wrapper_command,
        wrapper_args: launch.wrapper_args.clone(),
        spawn_command: launch.spawn_command.clone(),
        spawn_args: launch.spawn_args.clone(),
        spawn_pid: 0,
        ever_observed: false,
        matched_processes: Vec::new(),
    })
}

fn attach_game_process_observation_to_launch(
    result: &mut Value,
    observation: &LaunchGameProcessObservation,
) {
    let Some(launch) = result.get_mut("launch").and_then(Value::as_object_mut) else {
        return;
    };
    let Some(fields) = observation.to_launch_fields().as_object().cloned() else {
        return;
    };
    for (key, value) in fields {
        launch.insert(key, value);
    }
}

fn execute_game_launch_with_policy_json(
    args: GameLaunchArgs,
    context: AppContext<'_>,
    policy: LaunchPolicy,
    settings_policy: InstanceSettingsPolicy,
) -> Result<Value, AppError> {
    preflight_launch(
        context.config,
        &args.launch_args,
        args.allow_window,
        policy,
    )?;
    prepare_instance_for_command(context, "game launch", settings_policy)?;
    let mut bridge_auto_install = None;
    let result = match execute_game_launch_attempt_json(
        args.clone(),
        context,
        policy,
        &mut bridge_auto_install,
    ) {
        Ok(result) => Ok(result),
        Err(first_error) if should_retry_wrapper_launch(&first_error, context.config) => {
            retry_wrapper_launch_after_failure(
                args,
                context,
                policy,
                first_error,
                &mut bridge_auto_install,
            )
        }
        Err(error) => Err(error),
    }
    .map_err(|mut error| {
        attach_bridge_auto_install_to_error(&mut error, bridge_auto_install.as_ref());
        error
    })?;
    record_instance_running(context, &result);
    Ok(result)
}

/// A launch that installed the bridge itself and then failed (loadout rewrite, spawn, attach
/// timeout) has still seeded the profile and edited `settings.save`; keep that report on the error
/// so every persistent change stays visible in the command's JSON.
fn attach_bridge_auto_install_to_error(error: &mut AppError, report: Option<&Value>) {
    let Some(report) = report.filter(|report| !report.is_null()) else {
        return;
    };
    if let Some(object) = error.payload.as_object_mut() {
        object
            .entry("bridgeAutoInstall".to_string())
            .or_insert_with(|| report.clone());
    }
}

fn execute_game_launch_attempt_json(
    args: GameLaunchArgs,
    context: AppContext<'_>,
    policy: LaunchPolicy,
    bridge_auto_install: &mut Option<Value>,
) -> Result<Value, AppError> {
    // Read the instance before the context is re-scoped for the RPC timeout:
    // scoped contexts intentionally drop the instance identity.
    let is_instance = context.instance.is_some();
    let instance_logs_dir = context
        .instance
        .map(|instance| launch_output_dir(context.config, Some(instance)));
    // Same reason: report a socket path that had to be shortened to stay
    // bindable, so nobody goes looking under `.sts2/ipc/` for a socket that was
    // deliberately put somewhere else.
    let derived_socket_path = context
        .instance
        .filter(|instance| instance.socket_shortened)
        .and_then(|instance| instance.derived_socket.clone());
    let rpc_context = context_with_rpc_timeout(context, args.rpc_timeout_ms);
    let context = rpc_context.as_app_context(context.json_output);
    ensure_live_transport(context.config, "game launch")?;
    let layout = resolve_live_bridge_layout(context.config, "game launch")?;
    cache_lifecycle_paths(context, &layout, false);
    let mod_loadout_plan = resolve_launch_mod_loadout_plan(context.config, &args.launch_args);
    let mut effective_launch_args = args.launch_args.clone();
    if mod_loadout_plan.use_nomods_arg && !effective_launch_args.iter().any(|arg| arg == "nomods") {
        effective_launch_args.push("nomods".to_string());
    }
    let launch = resolve_launch_command(
        context.config,
        &layout,
        &effective_launch_args,
        args.disable_background_throttle,
    )?;
    let pre_launch_endpoint_cleanup = cleanup_unreachable_local_endpoint(&layout.endpoint);

    let target = resolve_launch_command_process_target(&launch, "game launch")?;
    let matching_processes = lifecycle_processes(&target, "game launch")?;
    let endpoint_reachable =
        mod_loadout_plan.should_attach_bridge && endpoint_is_reachable(&layout.endpoint);
    let pre_launch_stop = match policy {
        LaunchPolicy::AttachOrLaunch => {
            if endpoint_reachable && should_reuse_reachable_launch_endpoint(&matching_processes) {
                let attachment = wait_for_bridge(
                    &layout,
                    args.timeout_ms,
                    args.interval_ms,
                    context,
                    "game launch",
                    None,
                    None,
                    None,
                    None,
                    None,
                )?;
                let stability = verify_post_attach_stability(
                    &layout,
                    args.verify_stable_ms,
                    args.interval_ms,
                    context,
                    "game launch",
                    None,
                    None,
                )?;
                let quiescence = wait_for_quiescence(
                    context,
                    "game launch",
                    args.wait_quiescent_ms,
                    args.quiescent_stable_samples,
                    args.require_quiescent,
                )?;
                let mut result = game_launch_reused_json(
                    &layout,
                    &launch,
                    &mod_loadout_plan,
                    &matching_processes,
                    attachment,
                    stability,
                    bridge_auto_install.as_ref(),
                );
                attach_quiescence_to_launch(&mut result, quiescence);
                return Ok(if args.verbose {
                    result
                } else {
                    compact_game_launch_json(result)
                });
            }
            if !matching_processes.is_empty() {
                return Err(game_already_running_without_bridge_error(
                    &layout,
                    &launch,
                    &matching_processes,
                ));
            }
            None
        }
        LaunchPolicy::ExplicitRelaunch => {
            if should_stop_before_explicit_launch(endpoint_reachable, &matching_processes) {
                Some(stop_existing_game_before_launch(
                    &layout,
                    &target,
                    &matching_processes,
                    endpoint_reachable,
                    &args,
                    context,
                )?)
            } else {
                None
            }
        }
    };

    // Every path from here spawns. A game the preflight saw running may have exited since.
    guard_launch(
        context.config,
        "game launch",
        &args.launch_args,
        args.allow_window,
    )?;

    if mod_loadout_plan.should_attach_bridge
        && let Some(report) =
            ensure_launch_bridge_layout(context, &layout, "game launch", is_instance)?
    {
        // A retry must retain the install performed by the first attempt.
        *bridge_auto_install = Some(report);
    }
    let steam_appid = ensure_steam_appid_file(&layout.game_path, "game launch")?;
    let launch_diagnostics = launch_diagnostics(&layout);
    let mut prepared_mod_loadout = prepare_launch_mod_loadout(
        context.config,
        &layout,
        &mod_loadout_plan,
        "game launch",
        is_instance,
    )?;

    let output_capture =
        prepare_launch_output_capture(context.config, instance_logs_dir.as_deref(), &launch);
    let mut command = Command::new(&launch.spawn_command);
    command
        .args(&launch.spawn_args)
        .current_dir(&launch.working_dir)
        .stdin(Stdio::null());
    configure_launch_output_stdio(&mut command, output_capture.as_ref());
    command.env_remove("LD_LIBRARY_PATH");
    command.env_remove("DYLD_LIBRARY_PATH");
    command.env_remove("SPIRECTL_BRIDGE_SOCKET_PATH");
    command.env_remove("SPIRECTL_BRIDGE_PIPE_NAME");
    command.env_remove("SPIRECTL_BRIDGE_TCP_ADDRESS");
    for (key, value) in &launch.env {
        command.env(key, value);
    }
    let process_isolation =
        configure_launch_process_isolation(&mut command, args.no_detach_session);
    let mut game_process_observation = launch_game_process_observation(&launch, &target);

    let steam_log_cursor = bridge::capture_sts2_log_cursor();
    let recent_log_cursor = bridge::capture_relevant_log_cursor();
    let mut child = match command.spawn() {
        Ok(child) => child,
        Err(source) => {
            let mut error = lifecycle_error(
                4,
                "launch_failed",
                "game launch",
                &format!(
                    "failed to spawn launch command '{}': {source}",
                    launch.spawn_command
                ),
            );
            restore_mod_loadout_after_failed_launch(&mut error, &mut prepared_mod_loadout, None);
            return Err(error);
        }
    };
    let pid = child.id();
    if let Some(observation) = game_process_observation.as_mut() {
        observation.spawn_pid = pid;
    }
    // Everything that can fail while the game runs is in here, so one place restores the loadout.
    let waited = (|| -> Result<_, AppError> {
        let (attachment, stability) = if mod_loadout_plan.should_attach_bridge {
            let attachment = wait_for_bridge(
                &layout,
                args.timeout_ms,
                args.interval_ms,
                context,
                "game launch",
                Some(&mut child),
                Some(&steam_log_cursor),
                Some(&recent_log_cursor),
                game_process_observation.as_mut(),
                output_capture.as_ref(),
            )?;
            let stability = verify_post_attach_stability(
                &layout,
                args.verify_stable_ms,
                args.interval_ms,
                context,
                "game launch",
                Some(&mut child),
                Some(&recent_log_cursor),
            )?;
            (attachment, stability)
        } else {
            restore_after_no_bridge_delay(context.config);
            (
                json!({
                    "status": "skipped",
                    "reason": "spirectlbridge_not_enabled",
                    "message": "Bridge attachment was skipped because the configured game.modLoadout.enabled list does not include spirectlbridge."
                }),
                json!({
                    "requestedMs": args.verify_stable_ms,
                    "stable": true,
                    "skipped": true,
                    "reason": "bridge_attachment_skipped"
                }),
            )
        };
        let quiescence = if mod_loadout_plan.should_attach_bridge {
            wait_for_quiescence(
                context,
                "game launch",
                args.wait_quiescent_ms,
                args.quiescent_stable_samples,
                args.require_quiescent,
            )?
        } else {
            None
        };
        Ok((attachment, stability, quiescence))
    })();
    let (attachment, stability, quiescence) = match waited {
        Ok(waited) => waited,
        Err(mut error) => {
            find_wrapped_game(
                &mut prepared_mod_loadout,
                &launch,
                &target,
                game_process_observation.as_ref(),
            );
            restore_mod_loadout_after_failed_launch(
                &mut error,
                &mut prepared_mod_loadout,
                Some(&mut child),
            );
            return Err(error);
        }
    };
    // Matched before restoring: a game that has already exited cannot overwrite what is restored.
    find_wrapped_game(
        &mut prepared_mod_loadout,
        &launch,
        &target,
        game_process_observation.as_ref(),
    );
    let mod_loadout_restore =
        restore_prepared_mod_loadout(&mut prepared_mod_loadout, "game launch");
    let _mod_loadout_post_exit_restore =
        schedule_prepared_mod_loadout_post_exit_restore(&mut prepared_mod_loadout, pid);
    let child_status = child.try_wait().map_err(|source| {
        lifecycle_error(
            4,
            "launch_failed",
            "game launch",
            &format!("failed to inspect launch command state: {source}"),
        )
    })?;
    let mut result = json!({
        "launch": {
            "status": "spawned",
            "spawned": true,
            "executable": launch.spawn_command.clone(),
            "args": launch.spawn_args.clone(),
            "gameExecutable": launch.game_executable.display().to_string(),
            "gameArgs": launch.game_args.clone(),
            "wrapperCommand": launch.wrapper_command.clone(),
            "wrapperArgs": launch.wrapper_args.clone(),
            "spawnCommand": launch.spawn_command.clone(),
            "spawnArgs": launch.spawn_args.clone(),
            "workingDir": launch.working_dir.display().to_string(),
            "endpoint": endpoint_json(&layout.endpoint),
            "socketPath": layout.endpoint.socket_path(),
            "socketPathShortened": derived_socket_path.is_some(),
            "derivedSocketPath": derived_socket_path,
            "pipeName": layout.endpoint.pipe_name(),
            "tcpAddress": layout.endpoint.tcp_address(),
            "pid": pid,
            "exited": child_status.is_some(),
            "process": launch_process_json(pid, child_status.as_ref()),
            "recentLogs": recent_log_tail_json(&recent_log_cursor),
            "wrapperLogs": output_capture.as_ref().map(wrapper_output_capture_json).unwrap_or(Value::Null),
            "stdio": output_capture.as_ref().map(LaunchOutputCapture::stdio_json).unwrap_or(Value::Null),
            "processIsolation": process_isolation,
            "steamAppId": steam_appid,
            "diagnostics": launch_diagnostics,
            "preLaunchEndpointCleanup": pre_launch_endpoint_cleanup
        },
        "attachment": attachment,
        "stability": stability,
        "bridgeAutoInstall": bridge_auto_install,
        "modLoadout": launch_mod_loadout_json(&mod_loadout_plan, prepared_mod_loadout.as_ref(), mod_loadout_restore, bridge_auto_install.as_ref())
    });
    if let Some(pre_launch_stop) = pre_launch_stop
        && let Some(object) = result.as_object_mut()
    {
        object.insert("preLaunchStop".to_string(), pre_launch_stop);
    }
    if let Some(observation) = game_process_observation.as_ref() {
        attach_game_process_observation_to_launch(&mut result, observation);
    }
    attach_quiescence_to_launch(&mut result, quiescence);
    Ok(if args.verbose {
        result
    } else {
        compact_game_launch_json(result)
    })
}

const WRAPPER_LAUNCH_RETRY_DELAY_MS: u64 = 8_000;

fn should_retry_wrapper_launch(error: &AppError, config: &AppConfig) -> bool {
    if config.game.launch_wrapper.is_empty() {
        return false;
    }
    matches!(
        error
            .payload
            .get("error")
            .and_then(|error| error.get("code"))
            .and_then(Value::as_str),
        Some("launch_timeout" | "launch_exited_before_ipc")
    )
}

fn retry_wrapper_launch_after_failure(
    args: GameLaunchArgs,
    context: AppContext<'_>,
    policy: LaunchPolicy,
    first_error: AppError,
    bridge_auto_install: &mut Option<Value>,
) -> Result<Value, AppError> {
    let first_error_payload = first_error.payload.clone();
    let cleanup = cleanup_after_failed_wrapper_launch(&args, context);
    thread::sleep(Duration::from_millis(WRAPPER_LAUNCH_RETRY_DELAY_MS));
    match execute_game_launch_attempt_json(args, context, policy, bridge_auto_install) {
        Ok(mut result) => {
            let retry = json!({
                "attempted": true,
                "reason": "wrapper-launch-timeout",
                "delayMs": WRAPPER_LAUNCH_RETRY_DELAY_MS,
                "firstErrorCode": first_error_payload["error"]["code"].clone(),
                "cleanup": cleanup
            });
            if let Some(launch) = result.get_mut("launch").and_then(Value::as_object_mut) {
                launch.insert("retry".to_string(), retry);
            }
            retain_previous_launch_failure(&mut result, &first_error_payload["error"]);
            Ok(result)
        }
        Err(mut retry_error) => {
            if let Some(error) = retry_error
                .payload
                .get_mut("error")
                .and_then(Value::as_object_mut)
            {
                error.insert(
                    "launchRetry".to_string(),
                    json!({
                        "attempted": true,
                        "reason": "wrapper-launch-timeout",
                        "delayMs": WRAPPER_LAUNCH_RETRY_DELAY_MS,
                        "firstErrorCode": first_error_payload["error"]["code"].clone(),
                        "cleanup": cleanup
                    }),
                );
                error.insert(
                    "firstFailure".to_string(),
                    first_error_payload["error"].clone(),
                );
            }
            Err(retry_error)
        }
    }
}

fn cleanup_after_failed_wrapper_launch(args: &GameLaunchArgs, context: AppContext<'_>) -> Value {
    let wait = LifecycleWaitArgs {
        timeout_ms: args.timeout_ms,
        interval_ms: args.interval_ms,
        rpc_timeout_ms: args.rpc_timeout_ms,
    };
    let close = execute_game_close_json(wait.clone(), context);
    match close {
        Ok(close) => json!({
            "close": close,
            "kill": Value::Null
        }),
        Err(close_error) => {
            let kill = execute_game_kill_json(wait, context);
            json!({
                "closeError": close_error.payload["error"].clone(),
                "kill": match kill {
                    Ok(kill) => kill,
                    Err(kill_error) => json!({ "error": kill_error.payload["error"].clone() })
                }
            })
        }
    }
}

/// `quiescence` is omitted entirely when no budget was requested, so the
/// default launch payload keeps its exact shape.
fn attach_quiescence_to_launch(result: &mut Value, quiescence: Option<Value>) {
    if let Some(quiescence) = quiescence
        && let Some(object) = result.as_object_mut()
    {
        object.insert("quiescence".to_string(), quiescence);
    }
}

fn compact_game_launch_json(result: Value) -> Value {
    let launch = &result["launch"];
    let attachment = &result["attachment"];
    let bridge = &attachment["gameInfo"]["bridge"];
    let mut compact = json!({
        "status": launch["status"].clone(),
        "launch": {
            "status": launch["status"].clone(),
            "spawned": launch["spawned"].clone(),
            "executable": launch["executable"].clone(),
            "args": launch["args"].clone(),
            "pid": launch["pid"].clone(),
            "matchedPids": launch["matchedPids"].clone(),
            "exited": launch["exited"].clone(),
            "process": launch["process"].clone(),
            "processIsolation": launch["processIsolation"].clone(),
            "endpoint": launch["endpoint"].clone(),
            "socketPath": launch["socketPath"].clone(),
            "pipeName": launch["pipeName"].clone(),
            "tcpAddress": launch["tcpAddress"].clone(),
            "gameExecutable": launch["gameExecutable"].clone(),
            "gameArgs": launch["gameArgs"].clone(),
            "wrapperCommand": launch["wrapperCommand"].clone(),
            "wrapperArgs": launch["wrapperArgs"].clone(),
            "wrapperLogs": compact_wrapper_logs_json(&launch["wrapperLogs"]),
            "stdio": launch["stdio"].clone(),
            "spawnCommand": launch["spawnCommand"].clone(),
            "spawnArgs": launch["spawnArgs"].clone(),
            "workingDir": launch["workingDir"].clone(),
            "steamAppId": launch["steamAppId"].clone(),
            "diagnostics": launch["diagnostics"].clone(),
            "preLaunchEndpointCleanup": launch["preLaunchEndpointCleanup"].clone(),
            "notices": launch["notices"].clone()
        },
        "attachment": compact_launch_attachment_json(attachment),
        "stability": result["stability"].clone(),
        "bridgeAutoInstall": result["bridgeAutoInstall"].clone(),
        "modLoadout": result["modLoadout"].clone()
    });

    if let Some(diagnostics) = result.get("launchDiagnostics") {
        compact["launchDiagnostics"] = diagnostics.clone();
    }

    if let Some(pre_launch_stop) = result.get("preLaunchStop")
        && let Some(object) = compact.as_object_mut()
    {
        object.insert("preLaunchStop".to_string(), pre_launch_stop.clone());
    }
    if let Some(quiescence) = result.get("quiescence")
        && let Some(object) = compact.as_object_mut()
    {
        object.insert("quiescence".to_string(), quiescence.clone());
    }
    // Only when it actually happened: a socket that sits where the derivation
    // said it would needs no explaining, and two always-null keys on every
    // launch would be noise.
    if launch["socketPathShortened"] == Value::Bool(true)
        && let Some(launch_object) = compact.get_mut("launch").and_then(Value::as_object_mut)
    {
        launch_object.insert("socketPathShortened".to_string(), Value::Bool(true));
        launch_object.insert(
            "derivedSocketPath".to_string(),
            launch["derivedSocketPath"].clone(),
        );
    }
    if let Some(observed) = launch.get("gameProcessObserved")
        && let Some(launch_object) = compact.get_mut("launch").and_then(Value::as_object_mut)
    {
        launch_object.insert("gameProcessObserved".to_string(), observed.clone());
        launch_object.insert(
            "matchedGamePids".to_string(),
            launch["matchedGamePids"].clone(),
        );
        launch_object.insert(
            "matchedGameProcesses".to_string(),
            launch["matchedGameProcesses"].clone(),
        );
    }
    if let Some(retry) = launch.get("retry")
        && let Some(launch_object) = compact.get_mut("launch").and_then(Value::as_object_mut)
    {
        launch_object.insert("retry".to_string(), retry.clone());
    }

    if !bridge.is_null()
        && let Some(object) = compact.as_object_mut()
    {
        object.insert(
            "bridge".to_string(),
            json!({
                "attachmentState": bridge["attachmentState"].clone(),
                "bridgeVersion": bridge["bridgeVersion"].clone(),
                "buildIdentity": bridge["buildIdentity"].clone(),
                "schemaVersion": bridge["schemaVersion"].clone(),
                "source": bridge["source"].clone(),
                "transportKind": bridge["transportKind"].clone()
            }),
        );
    }

    compact
}

fn compact_wrapper_logs_json(logs: &Value) -> Value {
    let Some(object) = logs.as_object() else {
        return Value::Null;
    };
    json!({
        "stdoutPath": object.get("stdoutPath").cloned().unwrap_or(Value::Null),
        "stderrPath": object.get("stderrPath").cloned().unwrap_or(Value::Null)
    })
}

fn compact_launch_attachment_json(attachment: &Value) -> Value {
    if attachment["status"] == "skipped" {
        return attachment.clone();
    }

    let bridge = &attachment["gameInfo"]["bridge"];
    json!({
        "attempts": attachment["attempts"].clone(),
        "elapsedMs": attachment["elapsedMs"].clone(),
        "endpoint": attachment["endpoint"].clone(),
        "socketPath": attachment["socketPath"].clone(),
        "pipeName": attachment["pipeName"].clone(),
        "tcpAddress": attachment["tcpAddress"].clone(),
        "gamePath": attachment["gamePath"].clone(),
        "modsDir": attachment["modsDir"].clone(),
        "modDir": attachment["modDir"].clone(),
        "screen": attachment["screen"].clone(),
        "stateSummary": attachment["stateSummary"].clone(),
        "gameInfo": if bridge.is_null() {
            Value::Null
        } else {
            json!({
                "bridge": bridge.clone()
            })
        },
        "bridge": if bridge.is_null() {
            Value::Null
        } else {
            json!({
                "attachmentState": bridge["attachmentState"].clone(),
                "bridgeVersion": bridge["bridgeVersion"].clone(),
                "buildIdentity": bridge["buildIdentity"].clone(),
                "schemaVersion": bridge["schemaVersion"].clone(),
                "source": bridge["source"].clone(),
                "transportKind": bridge["transportKind"].clone()
            })
        }
    })
}

fn stop_existing_game_before_launch(
    layout: &ResolvedLiveBridgeLayout,
    target: &LifecycleProcessTarget,
    initially_matched: &[DetectedGameProcess],
    endpoint_reachable: bool,
    args: &GameLaunchArgs,
    context: AppContext<'_>,
) -> Result<Value, AppError> {
    let started_at = Instant::now();
    let wait = LifecycleWaitArgs {
        timeout_ms: args.timeout_ms,
        interval_ms: args.interval_ms,
        rpc_timeout_ms: args.rpc_timeout_ms,
    };
    let mut kill = None;
    let close = match execute_game_close_json(wait.clone(), context) {
        Ok(close) => close,
        Err(error) if error.payload["error"]["code"] == "close_timeout" => {
            kill = Some(execute_game_kill_json(wait.clone(), context)?);
            error.payload["error"].clone()
        }
        Err(error) => return Err(error),
    };

    let remaining = lifecycle_processes(target, "game launch")?;
    let endpoint_wait = if remaining.is_empty() {
        wait_for_pre_launch_endpoint_release(
            &layout.endpoint,
            Duration::from_millis(args.timeout_ms),
            Duration::from_millis(args.interval_ms),
            started_at,
        )
    } else {
        json!({
            "status": "skipped",
            "reason": "process-still-running",
            "elapsedMs": started_at.elapsed().as_millis(),
            "timeoutMs": args.timeout_ms
        })
    };
    if !remaining.is_empty() || endpoint_is_reachable(&layout.endpoint) {
        return Err(pre_launch_stop_incomplete_error(
            layout,
            initially_matched,
            &remaining,
            close,
            endpoint_wait,
        ));
    }

    let mut result = json!({
        "required": true,
        "reason": pre_launch_stop_reason(endpoint_reachable, initially_matched),
        "initialMatchedPids": process_pids(initially_matched),
        "endpointWasReachable": endpoint_reachable,
        "close": close,
        "endpointWait": endpoint_wait
    });
    if let Some(kill) = kill
        && let Some(object) = result.as_object_mut()
    {
        object.insert("kill".to_string(), kill);
    }
    Ok(result)
}

fn wait_for_pre_launch_endpoint_release(
    endpoint: &LiveBridgeEndpoint,
    timeout: Duration,
    interval: Duration,
    started_at: Instant,
) -> Value {
    let mut attempts = 0_u64;
    loop {
        attempts += 1;
        if !endpoint_is_reachable(endpoint) {
            return json!({
                "status": "released",
                "attempts": attempts,
                "elapsedMs": started_at.elapsed().as_millis(),
                "timeoutMs": timeout.as_millis() as u64,
                "cleanup": cleanup_unreachable_local_endpoint(endpoint)
            });
        }
        if started_at.elapsed() >= timeout {
            return json!({
                "status": "timeout",
                "attempts": attempts,
                "elapsedMs": started_at.elapsed().as_millis(),
                "timeoutMs": timeout.as_millis() as u64,
                "cleanup": Value::Null
            });
        }
        thread::sleep(interval);
    }
}

fn pre_launch_stop_reason(
    endpoint_reachable: bool,
    matching_processes: &[DetectedGameProcess],
) -> &'static str {
    if endpoint_reachable && !matching_processes.is_empty() {
        "reachable-bridge-and-matching-process"
    } else if endpoint_reachable {
        "reachable-bridge"
    } else {
        "matching-process"
    }
}

fn pre_launch_stop_incomplete_error(
    layout: &ResolvedLiveBridgeLayout,
    initially_matched: &[DetectedGameProcess],
    remaining: &[DetectedGameProcess],
    close: Value,
    endpoint_wait: Value,
) -> AppError {
    AppError {
        exit_code: 5,
        payload: json!({
            "error": {
                "code": "pre_launch_stop_incomplete",
                "command": "game launch",
                "message": "The existing game did not fully stop before launch, so the CLI refused to spawn a second game process.",
                "endpoint": endpoint_json(&layout.endpoint),
                "socketPath": layout.endpoint.socket_path(),
                "pipeName": layout.endpoint.pipe_name(),
                "tcpAddress": layout.endpoint.tcp_address(),
                "initialMatchedPids": process_pids(initially_matched),
                "remainingPids": process_pids(remaining),
                "remainingProcesses": detected_processes_json(remaining),
                "endpointStillReachable": endpoint_is_reachable(&layout.endpoint),
                "close": close,
                "endpointWait": endpoint_wait
            }
        }),
    }
}

fn game_launch_reused_json(
    layout: &ResolvedLiveBridgeLayout,
    launch: &LaunchCommand,
    mod_loadout_plan: &LaunchModLoadoutPlan,
    matching_processes: &[DetectedGameProcess],
    attachment: Value,
    stability: Value,
    bridge_auto_install: Option<&Value>,
) -> Value {
    let notices = reused_launch_notices(launch, mod_loadout_plan);

    json!({
        "launch": {
            "status": "reused",
            "spawned": false,
            "executable": launch.spawn_command.clone(),
            "args": launch.spawn_args.clone(),
            "gameExecutable": launch.game_executable.display().to_string(),
            "gameArgs": launch.game_args.clone(),
            "wrapperCommand": launch.wrapper_command.clone(),
            "wrapperArgs": launch.wrapper_args.clone(),
            "spawnCommand": launch.spawn_command.clone(),
            "spawnArgs": launch.spawn_args.clone(),
            "workingDir": launch.working_dir.display().to_string(),
            "endpoint": endpoint_json(&layout.endpoint),
            "socketPath": layout.endpoint.socket_path(),
            "pipeName": layout.endpoint.pipe_name(),
            "tcpAddress": layout.endpoint.tcp_address(),
            "pid": matching_processes.first().map(|process| process.pid),
            "matchedPids": process_pids(matching_processes),
            "matchedProcesses": detected_processes_json(matching_processes),
            "exited": false,
            "process": matching_processes.first().map(|process| json!({
                "pid": process.pid,
                "running": true,
                "exitCode": Value::Null,
                "exitSignal": Value::Null
            })).unwrap_or(Value::Null),
            "processIsolation": Value::Null,
            "steamAppId": Value::Null,
            "diagnostics": launch_diagnostics(layout),
            "preLaunchEndpointCleanup": Value::Null,
            "notices": notices
        },
        "attachment": attachment,
        "stability": stability,
        "bridgeAutoInstall": bridge_auto_install,
        "modLoadout": launch_mod_loadout_reused_json(mod_loadout_plan)
    })
}

fn should_reuse_reachable_launch_endpoint(matching_processes: &[DetectedGameProcess]) -> bool {
    !cfg!(target_os = "linux") || !matching_processes.is_empty()
}

fn should_stop_before_explicit_launch(
    endpoint_reachable: bool,
    matching_processes: &[DetectedGameProcess],
) -> bool {
    !matching_processes.is_empty() || (!cfg!(target_os = "linux") && endpoint_reachable)
}

fn reused_launch_notices(
    launch: &LaunchCommand,
    mod_loadout_plan: &LaunchModLoadoutPlan,
) -> Vec<Value> {
    let mut notices = Vec::new();
    if !launch.game_args.is_empty() {
        notices.push(json!({
            "code": "launch-args-not-applied",
            "message": "The existing game process was reused; requested launch arguments cannot be applied to an already running process.",
            "gameArgs": launch.game_args.clone()
        }));
    }
    if mod_loadout_plan.configured {
        notices.push(json!({
            "code": "mod-loadout-not-applied",
            "message": "The existing game process was reused; configured launch-time mod loadout changes were not applied.",
            "requestedEnabledIds": mod_loadout_plan.requested_enabled_ids.clone()
        }));
    }
    notices
}

fn launch_mod_loadout_reused_json(plan: &LaunchModLoadoutPlan) -> Value {
    if !plan.configured {
        return json!({
            "configured": false,
            "changed": false,
            "seededSettings": null,
            "attachmentPolicy": "reused"
        });
    }

    json!({
        "configured": true,
        "mode": if plan.use_nomods_arg { "nomods" } else { "allowlist" },
        "changed": false,
        "seededSettings": null,
        "attachmentPolicy": "reused",
        "requestedEnabledIds": plan.requested_enabled_ids.clone(),
        "notices": [{
            "code": "mod-loadout-not-applied",
            "message": "The existing game process was reused; configured launch-time mod loadout changes were not applied."
        }]
    })
}

fn game_already_running_without_bridge_error(
    layout: &ResolvedLiveBridgeLayout,
    launch: &LaunchCommand,
    matching_processes: &[DetectedGameProcess],
) -> AppError {
    AppError {
        exit_code: 3,
        payload: json!({
            "error": {
                "code": "game_already_running_without_bridge",
                "command": "game launch",
                "message": "A matching game process is already running, but the configured live bridge endpoint is not reachable. Refusing to launch a second game process.",
                "endpoint": endpoint_json(&layout.endpoint),
                "socketPath": layout.endpoint.socket_path(),
                "pipeName": layout.endpoint.pipe_name(),
                "tcpAddress": layout.endpoint.tcp_address(),
                "gameExecutable": launch.game_executable.display().to_string(),
                "matchedPids": process_pids(matching_processes),
                "matchedProcesses": detected_processes_json(matching_processes),
                "nextCommands": [
                    "sts2 game attach",
                    "sts2 game close",
                    "sts2 game kill"
                ],
                "guidance": "Use game attach if the bridge should become reachable, close/kill the existing process before launching, or use an explicit restart/deploy flow that stops the game first."
            }
        }),
    }
}

#[cfg(unix)]
fn configure_launch_process_isolation(command: &mut Command, no_detach_session: bool) -> Value {
    if no_detach_session {
        return json!({
            "platform": "unix",
            "detachedSession": false,
            "mode": "inherited-session"
        });
    }

    // Detach the game from short-lived automation shells so their process-group
    // cleanup does not terminate the game after `game launch` returns.
    unsafe {
        command.pre_exec(|| {
            unsafe extern "C" {
                fn setsid() -> i32;
            }

            if setsid() == -1 {
                return Err(std::io::Error::last_os_error());
            }

            Ok(())
        });
    }

    json!({
        "platform": "unix",
        "detachedSession": true,
        "mode": "setsid"
    })
}

/// Windows counterpart of the `setsid()` detach: a new process group with no
/// inherited console, so the game survives the automation shell that started it.
#[cfg(windows)]
fn configure_launch_process_isolation(command: &mut Command, no_detach_session: bool) -> Value {
    use std::os::windows::process::CommandExt;

    const DETACHED_PROCESS: u32 = 0x0000_0008;
    const CREATE_NEW_PROCESS_GROUP: u32 = 0x0000_0200;

    if no_detach_session {
        return json!({
            "platform": "windows",
            "detachedSession": false,
            "mode": "inherited-session"
        });
    }

    command.creation_flags(DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP);

    json!({
        "platform": "windows",
        "detachedSession": true,
        "mode": "detached-process-group"
    })
}

#[cfg(not(any(unix, windows)))]
fn configure_launch_process_isolation(_command: &mut Command, no_detach_session: bool) -> Value {
    json!({
        "platform": "unsupported",
        "detachedSession": false,
        "mode": if no_detach_session { "unsupported-explicit-inherited-session" } else { "unsupported" }
    })
}

#[derive(Debug, Clone)]
struct LaunchModLoadoutPlan {
    configured: bool,
    requested_enabled_ids: Vec<String>,
    use_nomods_arg: bool,
    should_attach_bridge: bool,
    client_id: Option<u64>,
}

#[derive(Debug, Clone)]
struct PreparedModLoadout {
    settings_files: Vec<PreparedModLoadoutFile>,
    seeded_settings: Option<Value>,
    client_profile: Option<Value>,
    /// The game processes behind a wrapper, or why none were found. `None` when the spawned
    /// process is the game.
    wrapped_game: Option<Result<Vec<u32>, String>>,
}

#[derive(Debug, Clone)]
struct PreparedModLoadoutFile {
    settings_path: PathBuf,
    backup_path: Option<PathBuf>,
    temporary: bool,
    changed: bool,
    /// Written for this launch where no file existed: restoring it means removing it.
    created: bool,
    requested_enabled_ids: Vec<String>,
    effective_enabled_ids: Vec<String>,
    disabled_ids: Vec<String>,
    workshop_mods_disabled: Vec<String>,
    restore: Option<Value>,
    post_exit_restore: Option<Value>,
}

#[derive(Debug, Clone)]
struct SavedModEntry {
    id: String,
    enabled: bool,
    source: String,
}

fn resolve_launch_mod_loadout_plan(
    config: &AppConfig,
    launch_args: &[String],
) -> LaunchModLoadoutPlan {
    let client_id = launch_client_id(config.game.launch_args.iter().chain(launch_args));
    let Some(enabled) = config.game.mod_loadout.enabled.as_ref() else {
        return LaunchModLoadoutPlan {
            configured: false,
            requested_enabled_ids: Vec::new(),
            use_nomods_arg: false,
            should_attach_bridge: true,
            client_id,
        };
    };

    let requested_enabled_ids = normalized_mod_ids(enabled);
    let should_attach_bridge = requested_enabled_ids
        .iter()
        .any(|id| id == DEPLOYED_MOD_DIR_NAME);

    LaunchModLoadoutPlan {
        configured: true,
        use_nomods_arg: requested_enabled_ids.is_empty(),
        requested_enabled_ids,
        should_attach_bridge,
        client_id,
    }
}

/// The game's `-clientId N` / `-clientId=N` argument; the last numeric one counts.
fn launch_client_id<'a>(args: impl IntoIterator<Item = &'a String>) -> Option<u64> {
    let mut args = args.into_iter().peekable();
    let mut client_id = None;
    while let Some(arg) = args.next() {
        let value = if arg == "-clientId" {
            args.peek().map(|value| value.as_str())
        } else {
            arg.strip_prefix("-clientId=")
        };
        if let Some(id) = value.and_then(|value| value.parse().ok()) {
            client_id = Some(id);
        }
    }
    client_id
}

fn normalized_mod_ids(ids: &[String]) -> Vec<String> {
    let mut seen = BTreeSet::new();
    let mut normalized = Vec::new();
    for id in ids {
        let trimmed = id.trim();
        if trimmed.is_empty() || !seen.insert(trimmed.to_string()) {
            continue;
        }
        normalized.push(trimmed.to_string());
    }
    normalized
}

fn prepare_launch_mod_loadout(
    config: &AppConfig,
    layout: &ResolvedLiveBridgeLayout,
    plan: &LaunchModLoadoutPlan,
    command_name: &str,
    is_instance: bool,
) -> Result<Option<PreparedModLoadout>, AppError> {
    if !plan.configured || plan.use_nomods_arg {
        return Ok(None);
    }

    let candidates = resolve_mod_settings_files(config, None, command_name, is_instance)?;
    let installed_mods = enumerate_installed_mod_entries(command_name, &layout.mods_dir)?;
    let workshop_mods = enumerate_workshop_mod_entries(command_name, &layout.game_path)?;
    let (client_path, client_profile) =
        resolve_client_profile(config, plan.client_id, &candidates.paths);
    let mut targets = Vec::new();
    for settings_path in &candidates.paths {
        let settings = read_settings_save_json(settings_path, command_name)?;
        targets.push((settings_path.clone(), settings, false, false));
    }
    if let Some(client_path) = client_path {
        // The game reads `default/1` without `-clientId`, so that is the profile to copy.
        let default_profile = sts2_settings_root(config)
            .map(|root| root.join("default/1/settings.save"));
        let template = targets
            .iter()
            .find(|target| {
                default_profile
                    .as_deref()
                    .is_some_and(|path| same_settings_file(path, &target.0))
            })
            .unwrap_or(&targets[0])
            .1
            .clone();
        let created = client_path.symlink_metadata().is_err();
        let mut settings = if created {
            template.clone()
        } else {
            read_settings_save_json(&client_path, command_name)?
        };
        // A client that started without this file saved it with no mod list.
        let initialized = !created
            && read_mod_entries_from_settings(&mut settings, command_name, &client_path).is_err()
            && settings.is_object();
        if initialized {
            settings["mod_settings"] = template["mod_settings"].clone();
        }
        targets.push((client_path, settings, created, initialized));
    }
    let client_file = client_settings_path(config, plan.client_id);
    // Validate every rewrite before changing any profile.
    let mut rewrites = Vec::new();
    for (settings_path, mut settings, created, initialized) in targets {
        let mut rewrite = rewrite_settings_mod_allowlist(
            &mut settings,
            &installed_mods,
            &workshop_mods,
            &plan.requested_enabled_ids,
            command_name,
            &settings_path,
        )?;
        rewrite.changed |= created || initialized;
        rewrites.push((settings_path, settings, rewrite, created));
    }

    let mut prepared = PreparedModLoadout {
        settings_files: Vec::new(),
        seeded_settings: candidates.seeded_settings,
        client_profile,
        wrapped_game: None,
    };
    for (settings_path, settings, rewrite, created) in rewrites {
        let result = (|| {
            // The game writes its client profile while it runs, so a temporary loadout puts that
            // file back even when the allowlist already matched.
            let is_client_file = client_file
                .as_deref()
                .is_some_and(|client| same_settings_file(client, &settings_path));
            let put_back = config.game.mod_loadout.temporary && is_client_file;
            let backup_path = if (rewrite.changed || put_back) && !created {
                Some(backup_settings_save(command_name, &settings_path)?)
            } else {
                None
            };
            prepared.settings_files.push(PreparedModLoadoutFile {
                settings_path: settings_path.clone(),
                backup_path,
                temporary: config.game.mod_loadout.temporary,
                changed: rewrite.changed,
                created,
                requested_enabled_ids: plan.requested_enabled_ids.clone(),
                effective_enabled_ids: rewrite.effective_enabled_ids,
                disabled_ids: rewrite.disabled_ids,
                workshop_mods_disabled: rewrite.workshop_mods_disabled,
                restore: None,
                post_exit_restore: None,
            });
            if created && let Some(parent) = settings_path.parent() {
                fs::create_dir_all(parent).map_err(io_lifecycle_error(command_name))?;
            }
            if rewrite.changed {
                write_settings_save_json(command_name, &settings_path, &settings)?;
            }
            Ok(())
        })();
        if let Err(mut error) = result {
            // Preparation failed, so even a persistent loadout must be rolled back.
            for file in &mut prepared.settings_files {
                file.temporary = true;
            }
            let restore = restore_prepared_mod_loadout(&mut Some(prepared), command_name);
            attach_mod_loadout_restore_to_error(&mut error, restore);
            return Err(error);
        }
    }
    Ok(Some(prepared))
}

/// The settings file the game reads for `-clientId N` when Steam is off.
fn client_settings_path(config: &AppConfig, client_id: Option<u64>) -> Option<PathBuf> {
    let client_id = client_id?;
    sts2_settings_root(config).map(|root| root.join(format!("default/{client_id}/settings.save")))
}

fn same_settings_file(left: &Path, right: &Path) -> bool {
    left == right
        || fs::canonicalize(left)
            .is_ok_and(|left| fs::canonicalize(right).is_ok_and(|right| left == right))
}

/// Where `-clientId N` sends the game for its settings when Steam is off: the file to add to the
/// rewrite set, if any, and the launch report saying whether it is covered.
fn resolve_client_profile(
    config: &AppConfig,
    client_id: Option<u64>,
    candidates: &[PathBuf],
) -> (Option<PathBuf>, Option<Value>) {
    let Some(client_id) = client_id else {
        return (None, None);
    };
    let Some(path) = client_settings_path(config, Some(client_id)) else {
        let report = json!({
            "clientId": client_id,
            "covered": false,
            "reason": "profile_root_unknown"
        });
        return (None, Some(report));
    };
    let listed = candidates
        .iter()
        .any(|candidate| same_settings_file(&path, candidate));
    let explicit = configured_settings_file(config).is_some();
    let mut report = json!({
        "clientId": client_id,
        "settingsFile": path.display().to_string(),
        "covered": listed || !explicit
    });
    if explicit && !listed {
        report["reason"] = json!("explicit_settings_file");
    }
    ((!explicit && !listed).then_some(path), Some(report))
}

fn restore_after_no_bridge_delay(config: &AppConfig) {
    let delay = config.game.mod_loadout.restore_after_no_bridge_ms;
    if delay > 0 && config.game.mod_loadout.temporary {
        thread::sleep(Duration::from_millis(delay));
    }
}

fn restore_prepared_mod_loadout(
    prepared: &mut Option<PreparedModLoadout>,
    command_name: &str,
) -> Value {
    let Some(prepared) = prepared.as_mut() else {
        return Value::Null;
    };
    let restores = prepared
        .settings_files
        .iter_mut()
        .map(|file| restore_prepared_mod_loadout_file(file, command_name))
        .collect::<Vec<_>>();
    mod_loadout_restore_report(restores)
}

fn mod_loadout_restore_report(reports: Vec<Value>) -> Value {
    let Some(mut first) = reports.first().cloned() else {
        return Value::Null;
    };
    if reports.len() > 1 {
        first["settingsFiles"] = json!(reports);
    }
    first
}

fn restore_prepared_mod_loadout_file(
    prepared: &mut PreparedModLoadoutFile,
    command_name: &str,
) -> Value {
    if prepared.restore.is_some() {
        return prepared.restore.clone().unwrap_or(Value::Null);
    }

    if !prepared.temporary {
        let restore = json!({
            "status": "not_requested",
            "settingsFile": prepared.settings_path.display().to_string()
        });
        prepared.restore = Some(restore.clone());
        return restore;
    }

    let restore = if prepared.created {
        remove_created_settings_file(&prepared.settings_path)
    } else if let Some(backup_path) = prepared.backup_path.as_ref() {
        match fs::copy(backup_path, &prepared.settings_path) {
            Ok(_) => json!({
                "status": "restored",
                "settingsFile": prepared.settings_path.display().to_string(),
                "backupPath": backup_path.display().to_string()
            }),
            Err(source) => json!({
                "status": "failed",
                "settingsFile": prepared.settings_path.display().to_string(),
                "backupPath": backup_path.display().to_string(),
                "error": source.to_string()
            }),
        }
    } else {
        json!({
            "status": "not_needed",
            "settingsFile": prepared.settings_path.display().to_string()
        })
    };

    if !command_name.is_empty() {
        prepared.restore = Some(restore.clone());
    }
    restore
}

fn remove_created_settings_file(path: &Path) -> Value {
    match fs::remove_file(path) {
        Err(source) if source.kind() != std::io::ErrorKind::NotFound => json!({
            "status": "failed",
            "settingsFile": path.display().to_string(),
            "error": source.to_string()
        }),
        _ => json!({
            "status": "removed",
            "settingsFile": path.display().to_string()
        }),
    }
}

fn attach_mod_loadout_restore_to_error(error: &mut AppError, restore: Value) {
    if restore.is_null() {
        return;
    }
    if let Some(object) = error.payload.as_object_mut() {
        object.insert("modLoadoutRestore".to_string(), restore);
    }
}

/// A wrapper can exit before its game, so the exit cleanup of a wrapper launch waits on the game:
/// the processes attachment matched, or else one match made here.
fn find_wrapped_game(
    prepared: &mut Option<PreparedModLoadout>,
    launch: &LaunchCommand,
    target: &LifecycleProcessTarget,
    observation: Option<&LaunchGameProcessObservation>,
) {
    let Some(prepared) = prepared.as_mut() else {
        return;
    };
    if launch.wrapper_command.is_none() || agent_host_launch_enabled() {
        return;
    }
    let mut pids = observation
        .map(LaunchGameProcessObservation::matched_pids)
        .unwrap_or_default();
    if pids.is_empty() {
        match lifecycle_processes(target, "game launch") {
            Ok(processes) => pids = process_pids(&processes),
            Err(error) => {
                let message = error.payload["error"]["message"].as_str();
                prepared.wrapped_game = Some(Err(message.unwrap_or_default().to_string()));
                return;
            }
        }
    }
    prepared.wrapped_game = Some(if pids.is_empty() {
        Err("no process matched the game executable behind the launch wrapper".to_string())
    } else {
        Ok(pids)
    });
}

/// Restores the loadout of a launch that failed after preparing it, and reports that in the error.
/// A game that is still running also gets the exit watchers: it saves its settings on the way out.
fn restore_mod_loadout_after_failed_launch(
    error: &mut AppError,
    prepared: &mut Option<PreparedModLoadout>,
    child: Option<&mut std::process::Child>,
) {
    // Asked before restoring: a game that has already exited cannot overwrite what is restored now.
    let spawned = child.map(|child| (child.id(), matches!(child.try_wait(), Ok(Some(_)))));
    let restore = restore_prepared_mod_loadout(prepared, "game launch");
    attach_mod_loadout_restore_to_error(error, restore);
    // Behind a wrapper the game can outlive the process that was spawned. Once that has exited, its
    // pid is free for another process, so only a matched game is left to wait on.
    let game_matched = prepared
        .as_ref()
        .is_some_and(|prepared| matches!(prepared.wrapped_game, Some(Ok(_))));
    if let Some((pid, exited)) = spawned
        && (game_matched || !exited)
    {
        let post_exit = schedule_prepared_mod_loadout_post_exit_restore(prepared, pid);
        if !post_exit.is_null() {
            error.payload["modLoadoutPostExitRestore"] = post_exit;
        }
    }
    if let Some(client_profile) = prepared
        .as_ref()
        .and_then(|prepared| prepared.client_profile.as_ref())
    {
        error.payload["modLoadout"] = json!({ "clientProfile": client_profile });
    }
}

fn schedule_prepared_mod_loadout_post_exit_restore(
    prepared: &mut Option<PreparedModLoadout>,
    pid: u32,
) -> Value {
    let Some(prepared) = prepared.as_mut() else {
        return Value::Null;
    };
    // The matched game processes behind a wrapper, else the spawned process. A wrapper with no
    // matched game is still waited on: it is the only process left to tie the cleanup to.
    let spawned = std::slice::from_ref(&pid);
    let watched = match &prepared.wrapped_game {
        None => WatchedExit::Game(spawned),
        Some(Ok(pids)) => WatchedExit::Game(pids),
        Some(Err(detail)) => WatchedExit::Wrapper(spawned, detail),
    };
    let mut reports = Vec::new();
    for file in &mut prepared.settings_files {
        let report = file.post_exit_restore.clone().unwrap_or_else(|| {
            let path = file.settings_path.as_path();
            let action = match &file.backup_path {
                _ if !file.temporary => {
                    return json!({
                        "status": "not_requested",
                        "reason": "temporary_disabled",
                        "settingsFile": path.display().to_string()
                    });
                }
                _ if file.created => ExitAction::Remove(path),
                Some(backup) => ExitAction::Restore { path, backup },
                None => {
                    return json!({
                        "status": "not_needed",
                        "reason": "no_backup",
                        "settingsFile": path.display().to_string()
                    });
                }
            };
            schedule_post_exit_event(action, watched)
        });
        file.post_exit_restore = Some(report.clone());
        reports.push(report);
    }
    mod_loadout_restore_report(reports)
}

/// The processes whose exit the cleanup of a settings file waits for.
#[derive(Clone, Copy)]
enum WatchedExit<'a> {
    Game(&'a [u32]),
    /// The launch wrapper, and why no game process was found behind it.
    Wrapper(&'a [u32], &'a str),
}

/// Cleans a settings file up again once the game has exited, since the game saves its settings
/// during shutdown. It waits on the exit itself; without such an event the cleanup already made is
/// the only one.
fn schedule_post_exit_event(action: ExitAction<'_>, watched: WatchedExit<'_>) -> Value {
    let (name, path, backup) = match action {
        ExitAction::Remove(path) => ("remove", path, None),
        ExitAction::Restore { path, backup } => ("restore", path, Some(backup)),
    };
    let (watching, pids, not_found) = match watched {
        WatchedExit::Game(pids) => ("game", pids, None),
        WatchedExit::Wrapper(pids, detail) => ("wrapper", pids, Some(detail)),
    };
    let mut report = match spawn_after_exit(action, pids) {
        Ok(watcher_pid) => json!({
            "status": "scheduled",
            "watcherPid": watcher_pid
        }),
        Err(source) => json!({
            "status": "unsupported",
            "error": source.to_string(),
            "message": "This settings file is cleaned up now only; the game may write it again when it exits."
        }),
    };
    report["action"] = json!(name);
    report["pid"] = json!(pids.first());
    report["pids"] = json!(pids);
    report["watching"] = json!(watching);
    if let Some(detail) = not_found {
        report["reason"] = json!("game_process_not_found");
        report["detail"] = json!(detail);
    }
    report["settingsFile"] = json!(path.display().to_string());
    if let Some(backup) = backup {
        report["backupPath"] = json!(backup.display().to_string());
    }
    report
}

/// What a watcher does to a settings file once the game has exited.
#[derive(Clone, Copy)]
#[cfg_attr(
    not(any(target_os = "linux", target_os = "macos", windows)),
    allow(dead_code)
)]
enum ExitAction<'a> {
    Remove(&'a Path),
    Restore { path: &'a Path, backup: &'a Path },
}

/// What a forked watcher needs, made before the fork: after it, nothing may allocate.
#[cfg(any(target_os = "linux", target_os = "macos"))]
struct ForkedExitAction {
    path: std::ffi::CString,
    backup: Option<std::ffi::CString>,
    null: fs::File,
}

#[cfg(any(target_os = "linux", target_os = "macos"))]
impl ForkedExitAction {
    fn new(action: ExitAction<'_>) -> std::io::Result<Self> {
        use std::os::unix::ffi::OsStrExt;

        let c_path = |path: &Path| std::ffi::CString::new(path.as_os_str().as_bytes());
        let (path, backup) = match action {
            ExitAction::Remove(path) => (c_path(path)?, None),
            ExitAction::Restore { path, backup } => (c_path(path)?, Some(c_path(backup)?)),
        };
        let null = fs::OpenOptions::new()
            .read(true)
            .write(true)
            .open("/dev/null")?;
        Ok(Self { path, backup, null })
    }

    /// Detaches the forked watcher from the CLI's session and standard streams.
    ///
    /// # Safety
    /// Only for the child of a fork; makes only async-signal-safe calls.
    unsafe fn detach(&self) {
        use std::os::fd::AsRawFd;

        unsafe extern "C" {
            fn setsid() -> i32;
            fn dup2(old: i32, new: i32) -> i32;
        }
        unsafe {
            setsid();
            // Hold none of the CLI's pipes: a caller reading its output waits for them to close.
            for standard in 0..3 {
                dup2(self.null.as_raw_fd(), standard);
            }
        }
    }

    /// Removes or restores the file, then leaves the watcher.
    ///
    /// # Safety
    /// Only for the child of a fork; makes only async-signal-safe calls.
    unsafe fn perform(&self) -> ! {
        use std::ffi::c_char;

        #[cfg(target_os = "linux")]
        type Mode = u32;
        #[cfg(target_os = "macos")]
        type Mode = u16;
        unsafe extern "C" {
            fn unlink(path: *const c_char) -> i32;
            fn open(path: *const c_char, flags: i32, ...) -> i32;
            fn creat(path: *const c_char, mode: Mode) -> i32;
            fn read(fd: i32, buffer: *mut u8, count: usize) -> isize;
            fn write(fd: i32, buffer: *const u8, count: usize) -> isize;
            fn _exit(status: i32) -> !;
        }
        const O_RDONLY: i32 = 0;

        unsafe {
            let Some(backup) = self.backup.as_ref() else {
                unlink(self.path.as_ptr());
                _exit(0)
            };
            // The backup opens first, so a missing one leaves the settings file as it is.
            let source = open(backup.as_ptr(), O_RDONLY);
            if source < 0 {
                _exit(1);
            }
            let target = creat(self.path.as_ptr(), 0o644);
            if target < 0 {
                _exit(1);
            }
            let mut buffer = [0u8; 4096];
            loop {
                let count = read(source, buffer.as_mut_ptr(), buffer.len());
                if count <= 0 {
                    _exit(i32::from(count < 0));
                }
                let mut written = 0;
                while written < count as usize {
                    let rest = &buffer[written..count as usize];
                    let step = write(target, rest.as_ptr(), rest.len());
                    if step <= 0 {
                        _exit(1);
                    }
                    written += step as usize;
                }
            }
        }
    }
}

/// Forks a detached watcher that sleeps on a pidfd of each of `pids` and performs `action` once all
/// have exited. Returns the watcher's pid.
#[cfg(target_os = "linux")]
fn spawn_after_exit(action: ExitAction<'_>, pids: &[u32]) -> std::io::Result<u32> {
    use std::ffi::{c_long, c_ulong};
    use std::os::fd::{AsRawFd, FromRawFd, OwnedFd};

    #[repr(C)]
    struct PollFd {
        fd: i32,
        events: i16,
        revents: i16,
    }
    unsafe extern "C" {
        fn syscall(number: c_long, ...) -> c_long;
        fn fork() -> i32;
        fn poll(fds: *mut PollFd, count: c_ulong, timeout_ms: i32) -> i32;
        fn _exit(status: i32) -> !;
    }
    const SYS_CLOSE_RANGE: c_long = 436;
    const SYS_PIDFD_OPEN: c_long = 434;
    const POLLIN: i16 = 1;
    const ESRCH: i32 = 3;

    // Everything that allocates happens before the fork.
    let due = ForkedExitAction::new(action)?;
    let mut exits = Vec::with_capacity(pids.len());
    for &pid in pids {
        let pidfd = unsafe { syscall(SYS_PIDFD_OPEN, pid as c_long, 0 as c_long) };
        if pidfd < 0 {
            let error = std::io::Error::last_os_error();
            // Gone since it was matched: nothing to wait for, so the action is due.
            if error.raw_os_error() == Some(ESRCH) {
                continue;
            }
            return Err(error);
        }
        exits.push(unsafe { OwnedFd::from_raw_fd(pidfd as i32) });
    }
    exits.sort_by_key(AsRawFd::as_raw_fd);

    // SAFETY: the child makes only async-signal-safe calls and leaves through `_exit`.
    match unsafe { fork() } {
        -1 => Err(std::io::Error::last_os_error()),
        0 => unsafe {
            due.detach();
            let mut next = 3;
            for exit in &exits {
                let fd = exit.as_raw_fd();
                if fd > next {
                    syscall(
                        SYS_CLOSE_RANGE,
                        next as c_long,
                        (fd - 1) as c_long,
                        0 as c_long,
                    );
                }
                next = next.max(fd + 1);
            }
            syscall(
                SYS_CLOSE_RANGE,
                next as c_long,
                u32::MAX as c_long,
                0 as c_long,
            );
            for exit in &exits {
                let mut exit = PollFd {
                    fd: exit.as_raw_fd(),
                    events: POLLIN,
                    revents: 0,
                };
                while poll(&mut exit, 1, -1) < 0 {
                    if std::io::Error::last_os_error().kind() != std::io::ErrorKind::Interrupted {
                        _exit(1);
                    }
                }
            }
            due.perform()
        },
        watcher => Ok(watcher as u32),
    }
}

/// Forks a detached watcher that registers each of `pids` with a kqueue and performs `action` once
/// all have exited. Returns the watcher's pid once it has reported that registration.
///
/// macOS has no pidfd, so an id could in theory be reused between matching the process and
/// registering it here. That gap is milliseconds and is accepted.
#[cfg(target_os = "macos")]
fn spawn_after_exit(action: ExitAction<'_>, pids: &[u32]) -> std::io::Result<u32> {
    use std::io::Read;
    use std::os::fd::AsRawFd;

    #[repr(C)]
    struct KEvent {
        ident: usize,
        filter: i16,
        flags: u16,
        fflags: u32,
        data: isize,
        udata: *mut std::ffi::c_void,
    }
    unsafe extern "C" {
        fn fork() -> i32;
        fn getdtablesize() -> i32;
        fn close(fd: i32) -> i32;
        fn kqueue() -> i32;
        fn kevent(
            queue: i32,
            changes: *const KEvent,
            change_count: i32,
            events: *mut KEvent,
            event_count: i32,
            timeout: *const std::ffi::c_void,
        ) -> i32;
        fn waitpid(pid: i32, status: *mut i32, options: i32) -> i32;
        fn write(fd: i32, buffer: *const u8, count: usize) -> isize;
        fn _exit(status: i32) -> !;
    }
    const EVFILT_PROC: i16 = -5;
    const EV_ADD: u16 = 0x1;
    const EV_ONESHOT: u16 = 0x10;
    const NOTE_EXIT: u32 = 0x8000_0000;
    const ESRCH: i32 = 3;
    let event = |ident: usize| KEvent {
        ident,
        filter: EVFILT_PROC,
        flags: EV_ADD | EV_ONESHOT,
        fflags: NOTE_EXIT,
        data: 0,
        udata: std::ptr::null_mut(),
    };
    let errno = || std::io::Error::last_os_error().raw_os_error().unwrap_or(0);

    // Everything that allocates happens before the fork.
    let due = ForkedExitAction::new(action)?;
    let descriptors = unsafe { getdtablesize() };
    // Carries the watcher's registration result back: an errno, or zero.
    let (mut reader, writer) = std::io::pipe()?;

    // SAFETY: the child makes only async-signal-safe calls and leaves through `_exit`.
    match unsafe { fork() } {
        -1 => Err(std::io::Error::last_os_error()),
        0 => unsafe {
            due.detach();
            let report = writer.as_raw_fd();
            for fd in (3..descriptors).filter(|fd| *fd != report) {
                close(fd);
            }
            // A kqueue is not inherited across fork, so the watcher makes its own.
            let queue = kqueue();
            let mut failure = if queue < 0 { errno() } else { 0 };
            let mut running = 0;
            for (index, &pid) in pids.iter().enumerate() {
                // A repeated id would replace its registration and report one exit.
                if failure != 0 || pids[..index].contains(&pid) {
                    continue;
                }
                let change = event(pid as usize);
                if kevent(queue, &change, 1, std::ptr::null_mut(), 0, std::ptr::null()) == 0 {
                    running += 1;
                    continue;
                }
                // Gone since it was matched: nothing to wait for.
                let error = errno();
                if error != ESRCH {
                    failure = error;
                }
            }
            let status = failure.to_ne_bytes();
            let sent = write(report, status.as_ptr(), status.len());
            close(report);
            if failure != 0 || sent != status.len() as isize {
                _exit(1);
            }
            while running > 0 {
                let mut exit = event(0);
                let count = kevent(queue, std::ptr::null(), 0, &mut exit, 1, std::ptr::null());
                if count > 0 {
                    running -= count;
                } else if std::io::Error::last_os_error().kind()
                    != std::io::ErrorKind::Interrupted
                {
                    _exit(1);
                }
            }
            due.perform()
        },
        watcher => {
            // Without this end open here, a watcher that dies unreported ends the read.
            drop(writer);
            let mut status = [0; 4];
            let registered = reader.read_exact(&mut status).and_then(|()| {
                match i32::from_ne_bytes(status) {
                    0 => Ok(watcher as u32),
                    error => Err(std::io::Error::from_raw_os_error(error)),
                }
            });
            if registered.is_err() {
                // SAFETY: reaps the watcher forked above, which is exiting.
                unsafe { waitpid(watcher, std::ptr::null_mut(), 0) };
            }
            registered
        }
    }
}

#[cfg(windows)]
fn spawn_after_exit(action: ExitAction<'_>, pids: &[u32]) -> std::io::Result<u32> {
    use std::os::windows::process::CommandExt;

    const DETACHED_PROCESS: u32 = 0x0000_0008;
    const CREATE_NEW_PROCESS_GROUP: u32 = 0x0000_0200;

    let quoted = |path: &Path| powershell_single_quote(&path.display().to_string());
    let then = match action {
        ExitAction::Remove(path) => format!(
            "Remove-Item -LiteralPath '{}' -Force -ErrorAction SilentlyContinue",
            quoted(path)
        ),
        ExitAction::Restore { path, backup } => format!(
            "Copy-Item -LiteralPath '{}' -Destination '{}' -Force",
            quoted(backup),
            quoted(path)
        ),
    };
    // `Wait-Process` returns once every listed process has exited.
    let ids = pids.iter().map(u32::to_string).collect::<Vec<_>>().join(",");
    let script = format!("Wait-Process -Id {ids} -ErrorAction SilentlyContinue; {then}");
    Command::new("powershell")
        .args(["-NoProfile", "-NonInteractive", "-Command", &script])
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .creation_flags(DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP)
        .spawn()
        .map(|watcher| watcher.id())
}

#[cfg(not(any(target_os = "linux", target_os = "macos", windows)))]
fn spawn_after_exit(_action: ExitAction<'_>, _pids: &[u32]) -> std::io::Result<u32> {
    Err(std::io::ErrorKind::Unsupported.into())
}

/// Escape a value for a PowerShell single-quoted string literal.
#[cfg(windows)]
fn powershell_single_quote(value: &str) -> String {
    value.replace('\'', "''")
}

fn launch_mod_loadout_json(
    plan: &LaunchModLoadoutPlan,
    prepared: Option<&PreparedModLoadout>,
    restore: Value,
    bridge_auto_install: Option<&Value>,
) -> Value {
    if !plan.configured {
        return json!({
            "configured": false,
            "changed": false,
            "seededSettings": null,
            "attachmentPolicy": "default"
        });
    }

    if plan.use_nomods_arg {
        return json!({
            "configured": true,
            "mode": "nomods",
            "changed": false,
            "seededSettings": null,
            "launchArg": "nomods",
            "attachmentPolicy": "skipped",
            "requestedEnabledIds": []
        });
    }

    let Some(prepared) = prepared else {
        return json!({
            "configured": true,
            "mode": "allowlist",
            "changed": false,
            "seededSettings": null,
            "attachmentPolicy": if plan.should_attach_bridge { "attach" } else { "skipped" },
            "requestedEnabledIds": plan.requested_enabled_ids
        });
    };

    let seeded_settings = bridge_auto_install
        .and_then(|report| report.pointer("/modLoadOrder/seededSettings"))
        .filter(|seeded| !seeded.is_null() && seeded["status"] != "skipped")
        .or(prepared.seeded_settings.as_ref());
    let first = &prepared.settings_files[0];
    let mut report = json!({
        "configured": true,
        "mode": "allowlist",
        "settingsFile": first.settings_path.display().to_string(),
        "backupPath": first.backup_path.as_ref().map(|path| path.display().to_string()),
        "temporary": first.temporary,
        "changed": prepared.settings_files.iter().any(|file| file.changed),
        "seededSettings": seeded_settings,
        "attachmentPolicy": if plan.should_attach_bridge { "attach" } else { "skipped" },
        "requestedEnabledIds": first.requested_enabled_ids,
        "effectiveEnabledIds": first.effective_enabled_ids,
        "disabledIds": first.disabled_ids,
        "workshopModsDisabled": first.workshop_mods_disabled,
        "restore": restore,
        "postExitRestore": first.post_exit_restore,
        "settingsFiles": prepared.settings_files.iter().map(|file| json!({
            "path": file.settings_path.display().to_string(),
            "changed": file.changed,
            "created": file.created,
            "backupPath": file.backup_path.as_ref().map(|path| path.display().to_string()),
            "effectiveEnabledIds": file.effective_enabled_ids,
            "disabledIds": file.disabled_ids,
            "workshopModsDisabled": file.workshop_mods_disabled,
            "restore": file.restore,
            "postExitRestore": file.post_exit_restore,
        })).collect::<Vec<_>>()
    });
    if let Some(client_profile) = prepared.client_profile.as_ref() {
        report["clientProfile"] = client_profile.clone();
    }
    report
}

#[derive(Debug)]
struct ModSettingsRewrite {
    changed: bool,
    effective_enabled_ids: Vec<String>,
    disabled_ids: Vec<String>,
    workshop_mods_disabled: Vec<String>,
}

fn rewrite_settings_mod_allowlist(
    settings: &mut Value,
    installed_mods: &BTreeMap<String, SavedModEntry>,
    workshop_mods: &BTreeMap<String, SavedModEntry>,
    requested_enabled_ids: &[String],
    command_name: &str,
    settings_path: &Path,
) -> Result<ModSettingsRewrite, AppError> {
    let requested = requested_enabled_ids
        .iter()
        .cloned()
        .collect::<BTreeSet<_>>();
    let existing_entries = read_mod_entries_from_settings(settings, command_name, settings_path)?;
    let existing_by_id = existing_entries
        .iter()
        .map(|entry| (entry.id.clone(), entry.clone()))
        .collect::<BTreeMap<_, _>>();
    let known_ids = existing_by_id
        .keys()
        .chain(installed_mods.keys())
        .chain(workshop_mods.keys())
        .cloned()
        .collect::<BTreeSet<_>>();
    let unknown = requested
        .iter()
        .filter(|id| !known_ids.contains(*id))
        .cloned()
        .collect::<Vec<_>>();
    if !unknown.is_empty() {
        return Err(lifecycle_error(
            2,
            "unknown_mod_loadout_id",
            command_name,
            &format!(
                "game.modLoadout.enabled contains unknown mod id(s): {}",
                unknown.join(", ")
            ),
        ));
    }

    let mut ordered_ids = existing_entries
        .iter()
        .map(|entry| entry.id.clone())
        .collect::<Vec<_>>();
    for id in installed_mods.keys().chain(workshop_mods.keys()) {
        if !ordered_ids.iter().any(|existing| existing == id) {
            ordered_ids.push(id.clone());
        }
    }

    let before = settings.clone();
    let mut effective_enabled_ids = Vec::new();
    let mut disabled_ids = Vec::new();
    let mut workshop_mods_disabled = Vec::new();
    let mut new_mod_list = Vec::new();
    for id in ordered_ids {
        let template = existing_by_id
            .get(&id)
            .or_else(|| installed_mods.get(&id))
            .or_else(|| workshop_mods.get(&id))
            .cloned()
            .unwrap_or_else(|| SavedModEntry {
                id: id.clone(),
                enabled: true,
                source: "mods_directory".to_string(),
            });
        let enabled = requested.contains(&id);
        if enabled {
            effective_enabled_ids.push(id.clone());
        } else {
            disabled_ids.push(id.clone());
            if !existing_by_id.contains_key(&id)
                && !installed_mods.contains_key(&id)
                && workshop_mods.contains_key(&id)
            {
                workshop_mods_disabled.push(id.clone());
            }
        }
        new_mod_list.push(json!({
            "id": id,
            "is_enabled": enabled,
            "source": template.source
        }));
    }

    let mod_settings = settings
        .get_mut("mod_settings")
        .and_then(Value::as_object_mut)
        .ok_or_else(|| {
            settings_save_shape_error(command_name, settings_path, "mod_settings_missing")
        })?;
    mod_settings.insert("mods_enabled".to_string(), Value::Bool(true));
    mod_settings.insert("mod_list".to_string(), Value::Array(new_mod_list));

    Ok(ModSettingsRewrite {
        changed: *settings != before,
        effective_enabled_ids,
        disabled_ids,
        workshop_mods_disabled,
    })
}

fn settings_save_shape_error(command_name: &str, settings_path: &Path, reason: &str) -> AppError {
    lifecycle_error(
        4,
        "settings_save_mod_settings_missing",
        command_name,
        &format!(
            "STS2 settings file '{}' does not contain a usable mod_settings.mod_list ({reason}).",
            settings_path.display()
        ),
    )
}
