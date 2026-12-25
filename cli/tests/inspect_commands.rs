use serde_json::Value;
use std::io::Read;
#[cfg(unix)]
use std::os::unix::net::UnixListener;
#[cfg(unix)]
use std::path::Path;
use std::process::{Command, Output, Stdio};
use sts2::{Cli, RenderedCommand, run_cli};

fn run(args: &[&str]) -> RenderedCommand {
    let cli = Cli::parse_from(args.iter().copied());
    run_cli(cli).expect("command should succeed")
}

#[test]
fn state_schema_documents_current_state_contract() {
    let response = run(&["sts2", "--json", "inspect", "state-schema"]);
    let payload: Value = serde_json::from_str(&response.stdout).expect("json");

    assert_eq!(payload["schemaVersion"], "spirectl.state-schema/v0");
    assert_eq!(payload["primaryCommand"], "state");
    // The current state contract dropped the legacy `availableActions` top-level field from the
    // default state in favour of the state-native `actions[]` contract (see commit e2aa8028
    // "Promote state to canonical state"). It must no longer surface as a top-level field.
    assert!(
        !payload["topLevelFields"]
            .as_array()
            .expect("topLevelFields")
            .iter()
            .any(|field| field == "availableActions")
    );
    assert_eq!(payload["actionContract"]["path"], "actions[]");
    assert_eq!(
        payload["actionContract"]["schemaVersion"],
        "spirectl.state-actions/v0"
    );
}

/// The real binary on the mock transport, kept away from this machine's config and profile.
fn sts2_binary(dir: &tempfile::TempDir, args: &[&str]) -> Command {
    let config = dir.path().join("sts2.yaml");
    std::fs::write(
        &config,
        "transport:\n  kind: mock\n  mockScenario: combat\n",
    )
    .expect("config");
    let mut command = Command::new(env!("CARGO_BIN_EXE_sts2"));
    command
        .current_dir(dir.path())
        .env("HOME", dir.path())
        .env("XDG_DATA_HOME", dir.path())
        .env_remove("SPIRECTL_INSTANCE")
        .env_remove("SPIRECTL_ENDPOINT")
        .arg("--config")
        .arg(config)
        .args(args)
        .stderr(Stdio::piped());
    command
}

/// Runs with a stdout whose reader is already gone, so the first write breaks the pipe.
fn run_into_closed_pipe(args: &[&str]) -> Output {
    let dir = tempfile::tempdir().expect("tempdir");
    let (reader, writer) = std::io::pipe().expect("pipe");
    drop(reader);
    sts2_binary(&dir, args)
        .stdout(writer)
        .output()
        .expect("run sts2")
}

fn assert_quiet_exit(output: &Output, exit_code: i32) {
    let stderr = String::from_utf8_lossy(&output.stderr);
    assert!(!stderr.contains("panicked"), "stderr: {stderr}");
    assert_eq!(output.status.code(), Some(exit_code), "stderr: {stderr}");
    assert_eq!(stderr, "");
}

#[test]
fn reader_closing_stdout_early_is_not_an_error() {
    let dir = tempfile::tempdir().expect("tempdir");

    assert_early_close_is_quiet(&dir, &["--json", "inspect", "ai-tools"]);
}

/// Reads the first bytes of an output larger than the pipe buffer, then closes the pipe.
fn assert_early_close_is_quiet(dir: &tempfile::TempDir, args: &[&str]) {
    let complete = sts2_binary(dir, args).output().expect("run sts2");
    assert!(
        complete.stdout.len() > 2 * 64 * 1024,
        "output must not fit in the pipe buffer"
    );

    let mut child = sts2_binary(dir, args)
        .stdout(Stdio::piped())
        .spawn()
        .expect("spawn sts2");
    let mut stdout = child.stdout.take().expect("stdout");
    stdout.read_exact(&mut [0; 16]).expect("first bytes");
    drop(stdout);

    assert_quiet_exit(&child.wait_with_output().expect("wait"), 0);
}

#[cfg(unix)]
#[test]
fn reader_closing_stdout_early_ends_a_long_stream_quietly() {
    let dir = tempfile::tempdir().expect("tempdir");
    let endpoint = format!("unix:{}", dir.path().join("missing.sock").display());
    let args = [
        "--json",
        "--endpoint",
        &endpoint,
        "state",
        "--watch",
        "--watch-mode",
        "poll",
        "--max-events",
        "200",
        "--poll-interval-ms",
        "0",
    ];

    assert_early_close_is_quiet(&dir, &args);
}

#[test]
fn closed_stdout_ends_a_stream_quietly() {
    let output = run_into_closed_pipe(&["--json", "state", "--watch", "--timeout-ms", "5000"]);

    assert_quiet_exit(&output, 0);
}

#[test]
fn closed_stdout_keeps_the_exit_code_of_a_failed_stream() {
    let output = run_into_closed_pipe(&["--json", "state", "--watch", "--watch-mode", "reactive"]);

    assert_quiet_exit(&output, 2);
}

/// A poll watch of a bridge socket that cannot exist, so every poll is an error event.
#[cfg(unix)]
const UNREACHABLE_WATCH: [&str; 7] = [
    "--json",
    "--endpoint",
    "unix:/dev/null/missing.sock",
    "state",
    "--watch",
    "--watch-mode",
    "poll",
];

/// A bridge that offers both watches and answers each with one `bridge_not_attached` event.
#[cfg(unix)]
fn spawn_failing_watch_bridge(socket: &Path) {
    use sts2::bridge::{ipc_protocol, proto};

    let listener = UnixListener::bind(socket).expect("bind bridge socket");
    let error = proto::BridgeError {
        code: proto::BridgeErrorCode::BridgeNotAttached as i32,
        ..Default::default()
    };
    let handshake = proto::HandshakeResult {
        result: Some(proto::handshake_result::Result::Success(
            proto::HandshakeResponse {
                capabilities: ["state-watch", "combat-events"]
                    .map(|id| proto::Capability {
                        id: id.to_string(),
                        ..Default::default()
                    })
                    .to_vec(),
                ..Default::default()
            },
        )),
    };
    std::thread::spawn(move || {
        for mut stream in listener.incoming().map_while(Result::ok) {
            let Ok(request) = ipc_protocol::read_request_frame(&mut stream) else {
                continue;
            };
            // A client that has already gone away is not this bridge's failure.
            let _ = match request.method {
                ipc_protocol::Method::Handshake => {
                    ipc_protocol::write_message_response(&mut stream, &handshake)
                }
                ipc_protocol::Method::WatchState => ipc_protocol::write_message_response(
                    &mut stream,
                    &proto::StateWatchEvent {
                        payload: Some(proto::state_watch_event::Payload::Error(error.clone())),
                        ..Default::default()
                    },
                ),
                ipc_protocol::Method::WatchCombatEvents => ipc_protocol::write_message_response(
                    &mut stream,
                    &proto::CombatEvent {
                        payload: Some(proto::combat_event::Payload::Error(error.clone())),
                        ..Default::default()
                    },
                ),
                _ => Ok(()),
            };
        }
    });
}

#[cfg(unix)]
#[test]
fn closed_stdout_keeps_the_exit_code_of_a_fail_fast_watch() {
    let args = [&UNREACHABLE_WATCH[..], &["--fail-fast"]].concat();

    assert_quiet_exit(&run_into_closed_pipe(&args), 4);
}

#[cfg(unix)]
#[test]
fn closed_stdout_is_handled_by_the_server_push_watches() {
    let dir = tempfile::tempdir().expect("tempdir");
    let socket = dir.path().join("b.sock");
    spawn_failing_watch_bridge(&socket);
    let endpoint = format!("unix:{}", socket.display());

    let watches: [&[&str]; 2] = [
        &["state", "--watch", "--watch-mode", "reactive"],
        &["events", "--watch"],
    ];
    for watch in watches {
        // The error event is all the output, so only `--fail-fast` makes the command fail.
        for (fail_fast, exit_code) in [(&[][..], 0), (&["--fail-fast"][..], 3)] {
            let args = [&["--json", "--endpoint", &endpoint], watch, fail_fast].concat();
            let (reader, writer) = std::io::pipe().expect("pipe");
            drop(reader);
            let output = sts2_binary(&dir, &args)
                .stdout(writer)
                .output()
                .expect("run sts2");

            assert_quiet_exit(&output, exit_code);
        }
    }
}

#[cfg(target_os = "linux")]
#[test]
fn other_stdout_write_errors_are_reported_on_one_line() {
    let fail_fast = [&UNREACHABLE_WATCH[..], &["--fail-fast"]].concat();
    let cases: [(&[&str], i32); 4] = [
        (&fail_fast, 4),
        (&["--json", "inspect", "commands"], 1),
        (&["--json", "state", "--watch", "--timeout-ms", "5000"], 1),
        (
            &["--json", "state", "--watch", "--watch-mode", "reactive"],
            2,
        ),
    ];
    for (args, exit_code) in cases {
        let dir = tempfile::tempdir().expect("tempdir");
        let full = std::fs::File::options()
            .write(true)
            .open("/dev/full")
            .expect("/dev/full");
        let output = sts2_binary(&dir, args)
            .stdout(full)
            .output()
            .expect("run sts2");

        let stderr = String::from_utf8_lossy(&output.stderr);
        assert_eq!(output.status.code(), Some(exit_code), "{args:?}: {stderr}");
        assert_eq!(stderr.lines().count(), 1, "{args:?}: {stderr}");
        assert!(
            stderr.starts_with("error: failed to write command output:"),
            "{args:?}: {stderr}"
        );
    }
}
