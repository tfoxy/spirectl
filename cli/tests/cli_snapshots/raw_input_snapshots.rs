use std::os::unix::net::UnixListener;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use clap::CommandFactory;
use prost::Message;
use sts2::bridge::{StubBridgeService, ipc_protocol, proto};

use super::*;

const VERBS: [&[&str]; 4] = [
    &["mouse", "move", "--x", "908.0", "--y", "200.5"],
    &[
        "mouse",
        "drag",
        "--from",
        "100.2,200.7",
        "--to",
        "300,50",
        "--steps",
        "5",
        "--duration-ms",
        "400",
        "--button",
        "right",
        "--space",
        "window",
    ],
    &["mouse", "wheel", "--x", "10", "--y", "20", "--delta", "-3"],
    &["key", "KeyE", "--modifiers", "ctrl,shift"],
];

/// A socket bridge backed by the stub service that records every action it receives.
struct RecordingBridge {
    _dir: tempfile::TempDir,
    config: tempfile::NamedTempFile,
    requests: Arc<Mutex<Vec<proto::ActionRequest>>>,
}

impl RecordingBridge {
    /// `predates_the_action` drops the payload, as a bridge that does not know its field does.
    fn start(predates_the_action: bool, delay: Duration, rpc_timeout_ms: u64) -> Self {
        // Not under TMPDIR: a unix socket path has to fit in 108 bytes.
        let dir = tempfile::Builder::new()
            .prefix("s")
            .tempdir_in("/tmp")
            .expect("socket dir");
        let socket = dir.path().join("b");
        let listener = UnixListener::bind(&socket).expect("bind bridge socket");
        let config = write_raw_config(&format!(
            "transport:\n  kind: ipc\n  ipcPath: {}\n  rpcTimeoutMs: {rpc_timeout_ms}\n",
            socket.display()
        ));
        let requests = Arc::new(Mutex::new(Vec::new()));
        let seen = Arc::clone(&requests);
        std::thread::spawn(move || {
            let stub = StubBridgeService::new(MockScenario::MainMenu);
            for stream in listener.incoming() {
                let mut stream = stream.expect("bridge client");
                let frame = ipc_protocol::read_request_frame(&mut stream).expect("request frame");
                let mut request =
                    proto::ActionRequest::decode(frame.payload.as_slice()).expect("action request");
                seen.lock().expect("requests").push(request.clone());
                if predates_the_action {
                    request.action = None;
                }
                std::thread::sleep(delay);
                // A client that timed out has already hung up.
                let _ = ipc_protocol::write_message_response(
                    &mut stream,
                    &stub.execute_action(request),
                );
            }
        });
        Self {
            _dir: dir,
            config,
            requests,
        }
    }

    fn act(&self, mode: &str, args: &[&str]) -> RenderedCommand {
        let config = self.config.path().to_str().expect("config path");
        let argv = ["sts2", "--config", config, "--json", "--mode", mode, "act"];
        let cli = Cli::parse_from(argv.iter().chain(args));
        run_cli(cli).unwrap_or_else(|error| error.render(true))
    }

    fn sent(&self) -> Vec<proto::action_request::Action> {
        self.requests
            .lock()
            .expect("requests")
            .iter()
            .map(|request| request.action.clone().expect("action payload"))
            .collect()
    }
}

#[test]
fn raw_mouse_and_key_verbs_send_one_request_each() {
    use proto::action_request::Action;
    let bridge = RecordingBridge::start(false, Duration::ZERO, 5_000);

    let output = VERBS
        .iter()
        .map(|args| {
            let result = bridge.act("dangerous", args);
            assert_eq!(result.exit_code, 0, "{}", result.stdout);
            serde_json::from_str::<Value>(&result.stdout).expect("act JSON")
        })
        .collect::<Vec<_>>();

    assert_eq!(
        bridge.sent(),
        [
            Action::MouseMove(proto::MouseMoveAction {
                x: 908,
                y: 201,
                coordinate_space: proto::MouseCoordinateSpace::Canvas as i32,
            }),
            Action::MouseDrag(proto::MouseDragAction {
                from_x: 100,
                from_y: 201,
                to_x: 300,
                to_y: 50,
                button: proto::RawMouseButton::Right as i32,
                coordinate_space: proto::MouseCoordinateSpace::Window as i32,
                steps: Some(5),
                duration_ms: Some(400),
            }),
            Action::MouseWheel(proto::MouseWheelAction {
                x: 10,
                y: 20,
                delta: -3,
                coordinate_space: proto::MouseCoordinateSpace::Canvas as i32,
            }),
            Action::KeyPress(proto::KeyPressAction {
                key: "KeyE".to_string(),
                modifiers: vec!["ctrl".to_string(), "shift".to_string()],
            }),
        ]
    );
    assert_snapshot(
        &serde_json::to_string_pretty(&output).expect("snapshot JSON"),
        "raw-input-responses.json",
    );
}

#[test]
fn raw_input_verbs_send_nothing_outside_dangerous_mode() {
    let bridge = RecordingBridge::start(false, Duration::ZERO, 5_000);

    for args in VERBS {
        let result = bridge.act("normal", args);
        let payload: Value = serde_json::from_str(&result.stdout).expect("error JSON");
        assert_eq!(result.exit_code, 2, "{}", result.stdout);
        assert_eq!(payload["error"]["code"], "invalid_mode");
        assert_eq!(payload["error"]["requiredMode"], "dangerous");
    }

    assert!(bridge.sent().is_empty());
}

#[test]
fn negative_coordinates_are_refused_before_anything_is_sent() {
    let bridge = RecordingBridge::start(false, Duration::ZERO, 5_000);
    let config = bridge.config.path().to_str().expect("config path");
    let mut accepted = Vec::new();

    // Each entry holds a `{}` for the negative value: both axes, and both ends of a drag.
    for args in [
        "mouse click --x={} --y=200",
        "mouse click --x=200 --y={}",
        "mouse move --x={} --y=200",
        "mouse move --x=200 --y={}",
        "mouse wheel --x={} --y=200 --delta=-3",
        "mouse wheel --x=200 --y={} --delta=-3",
        "mouse drag --from={},200 --to=300,50",
        "mouse drag --from=200,{} --to=300,50",
        "mouse drag --from=300,50 --to={},200",
        "mouse drag --from=300,50 --to=200,{}",
    ] {
        // A fraction that would round to pixel zero, and a whole pixel.
        for value in ["-0.4", "-5"] {
            let args = args.replace("{}", value);
            let argv = [
                "sts2",
                "--config",
                config,
                "--json",
                "--mode",
                "dangerous",
                "act",
            ];
            match Cli::try_parse_from(argv.into_iter().chain(args.split(' '))) {
                Err(error) => assert_eq!(
                    error.kind(),
                    clap::error::ErrorKind::ValueValidation,
                    "{args}: {error}"
                ),
                Ok(cli) => {
                    let _ = run_cli(cli);
                    accepted.push(args);
                }
            }
        }
    }

    assert_eq!(accepted, Vec::<String>::new());
    assert!(bridge.sent().is_empty());
}

#[test]
fn mock_bridge_refuses_negative_coordinates_sent_to_it_directly() {
    use proto::action_request::Action;
    let stub = StubBridgeService::new(MockScenario::MainMenu);
    let mut cases = Vec::new();
    for (x, y) in [(-1, 0), (0, -1)] {
        cases.push(Action::MouseClick(proto::MouseClickAction {
            x,
            y,
            ..Default::default()
        }));
        cases.push(Action::MouseMove(proto::MouseMoveAction {
            x,
            y,
            ..Default::default()
        }));
        cases.push(Action::MouseWheel(proto::MouseWheelAction {
            x,
            y,
            delta: -3,
            ..Default::default()
        }));
        cases.push(Action::MouseDrag(proto::MouseDragAction {
            from_x: x,
            from_y: y,
            ..Default::default()
        }));
        cases.push(Action::MouseDrag(proto::MouseDragAction {
            to_x: x,
            to_y: y,
            ..Default::default()
        }));
    }

    for action in cases {
        let result = stub.execute_action(proto::ActionRequest {
            action: Some(action.clone()),
            ..Default::default()
        });
        let Some(proto::action_result::Result::Error(error)) = result.result else {
            panic!("accepted {action:?}");
        };
        assert_eq!(error.code, proto::BridgeErrorCode::InvalidAction as i32);
    }
}

#[test]
fn an_older_bridge_is_reported_by_action_name_with_the_reinstall_step() {
    let bridge = RecordingBridge::start(true, Duration::ZERO, 5_000);

    let errors = VERBS
        .iter()
        .map(|args| {
            let result = bridge.act("dangerous", args);
            assert_eq!(result.exit_code, 3, "{}", result.stdout);
            serde_json::from_str::<Value>(&result.stdout).expect("error JSON")
        })
        .collect::<Vec<_>>();

    assert_snapshot(
        &serde_json::to_string_pretty(&errors).expect("snapshot JSON"),
        "raw-input-old-bridge.json",
    );
}

#[test]
fn drag_rpc_timeout_covers_the_drag() {
    let bridge = RecordingBridge::start(false, Duration::from_millis(600), 100);

    let drag = bridge.act("dangerous", VERBS[1]);
    assert_eq!(drag.exit_code, 0, "{}", drag.stdout);

    // The configured timeout is unchanged for everything else.
    let moved = bridge.act("dangerous", VERBS[0]);
    let payload: Value = serde_json::from_str(&moved.stdout).expect("error JSON");
    assert_eq!(payload["error"]["code"], "bridge_rpc_timeout", "{payload}");
}

#[test]
fn raw_input_help_names_the_danger() {
    let help = [
        &["act", "mouse"][..],
        &["act", "mouse", "click"],
        &["act", "mouse", "move"],
        &["act", "mouse", "drag"],
        &["act", "mouse", "wheel"],
        &["act", "key"],
    ]
    .map(|path| {
        // An unbuilt subcommand renders only its own arguments, not the global flags.
        let mut command = Cli::command();
        let mut current = &mut command;
        for name in path {
            current = current.find_subcommand_mut(name).expect("subcommand");
        }
        format!("## {}\n{}", path.join(" "), current.render_help())
    })
    .join("\n");

    assert_snapshot(&help, "raw-input-help.txt");
}

const RAW_KINDS: [&str; 5] = [
    "mouse-click",
    "mouse-move",
    "mouse-drag",
    "mouse-wheel",
    "key-press",
];

fn kinds(actions: &Value) -> Vec<&str> {
    actions
        .as_array()
        .expect("action array")
        .iter()
        .map(|action| action["kind"].as_str().expect("action kind"))
        .collect()
}

#[test]
fn mock_bridge_advertises_raw_input_in_dangerous_mode_only() {
    let inspect = |mode: &str| {
        let response = run(&["sts2", "--json", "--mode", mode, "inspect", "actions"]);
        serde_json::from_str::<Value>(&response.stdout).expect("json")
    };

    let dangerous = inspect("dangerous");
    for kind in RAW_KINDS {
        let descriptor = dangerous["supportedActions"]
            .as_array()
            .expect("supportedActions")
            .iter()
            .find(|action| action["id"] == kind)
            .unwrap_or_else(|| panic!("{kind} descriptor"));
        assert_eq!(descriptor["kind"], kind);
        assert_eq!(descriptor["provisional"], true);
    }
    for payload in [dangerous, inspect("normal")] {
        let available = kinds(&payload["availableActions"]);
        assert!(available.iter().all(|kind| !RAW_KINDS.contains(kind)));
    }
    let normal = inspect("normal");
    assert!(
        kinds(&normal["supportedActions"])
            .iter()
            .all(|kind| !RAW_KINDS.contains(kind))
    );
}

#[test]
fn state_actions_never_offers_raw_input() {
    const SCENARIOS: [&str; 20] = [
        "main-menu",
        "combat",
        "map",
        "event-room",
        "treasure-room",
        "relic-selection",
        "rest-site",
        "shop",
        "fake-merchant-pre-open",
        "crystal-sphere",
        "crystal-sphere-finished",
        "rewards",
        "card-selection",
        "simple-card-selection",
        "deck-card-selection",
        "bundle-selection",
        "card-overlay",
        "passive-card-overlay",
        "lobby",
        "lobby-ready",
    ];
    let mut offered = 0;
    for scenario in SCENARIOS {
        let config = write_raw_config(&format!(
            "transport:\n  kind: mock\n  mockScenario: {scenario}\n"
        ));
        let response = run(&[
            "sts2",
            "--config",
            config.path().to_str().expect("config path"),
            "--json",
            "--mode",
            "dangerous",
            "state",
            "actions",
        ]);
        let payload: Value = serde_json::from_str(&response.stdout).expect("json");
        for kind in kinds(&payload["actions"]) {
            offered += 1;
            assert!(!RAW_KINDS.contains(&kind), "{kind} on {scenario}");
        }
    }
    assert!(offered > 0);
}

#[test]
fn inspect_catalogs_keep_raw_input_operator_only() {
    let inspect = |catalog: &str| {
        let response = run(&["sts2", "--json", "inspect", catalog]);
        serde_json::from_str::<Value>(&response.stdout).expect("json")
    };

    let commands = inspect("commands");
    for name in [
        "act mouse click",
        "act mouse move",
        "act mouse drag",
        "act mouse wheel",
        "act key",
    ] {
        let command = commands["commands"]
            .as_array()
            .expect("commands")
            .iter()
            .find(|command| command["name"] == name)
            .unwrap_or_else(|| panic!("{name} entry"));
        let summary = command["summary"].as_str().expect("summary");
        assert!(summary.starts_with("Operator-only"), "{name}: {summary}");
    }

    let tools = inspect("ai-tools");
    for tool in tools["tools"].as_array().expect("tools") {
        let surface = json!([tool["name"], tool["mapsTo"]]).to_string();
        for raw in ["act mouse", "act key", "mouse-", "key-press"] {
            assert!(!surface.contains(raw), "{surface}");
        }
    }
}
