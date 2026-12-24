include!("cli_snapshots/support.rs");

#[path = "cli_snapshots/action_contract_snapshots.rs"]
mod action_contract_snapshots;
#[path = "cli_snapshots/command_snapshots.rs"]
mod command_snapshots;
#[cfg(target_os = "linux")]
#[path = "cli_snapshots/config_resolve_snapshots.rs"]
mod config_resolve_snapshots;
#[path = "cli_snapshots/inspect_snapshots.rs"]
mod inspect_snapshots;
#[path = "cli_snapshots/lifecycle_dev_snapshots.rs"]
mod lifecycle_dev_snapshots;
#[cfg(unix)]
#[path = "cli_snapshots/raw_input_snapshots.rs"]
mod raw_input_snapshots;
#[path = "cli_snapshots/state_snapshots.rs"]
mod state_snapshots;
