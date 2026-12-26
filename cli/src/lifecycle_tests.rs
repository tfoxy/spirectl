use super::*;
#[cfg(target_os = "linux")]
use std::io;
#[cfg(unix)]
use std::os::unix::fs::PermissionsExt;
#[cfg(unix)]
use std::os::unix::net::UnixListener;
use std::sync::Mutex;

static ENV_LOCK: Mutex<()> = Mutex::new(());

fn without_agent_host_launch<T>(body: impl FnOnce() -> T) -> T {
    let _guard = ENV_LOCK.lock().expect("env lock");
    let original = std::env::var_os("STS2_AGENT_HOST_LAUNCH");
    // SAFETY: This test helper serializes mutations to the process
    // environment and restores the original value before returning.
    unsafe {
        std::env::remove_var("STS2_AGENT_HOST_LAUNCH");
    }
    let result = body();
    // SAFETY: See the serialized environment mutation note above.
    unsafe {
        if let Some(value) = original {
            std::env::set_var("STS2_AGENT_HOST_LAUNCH", value);
        } else {
            std::env::remove_var("STS2_AGENT_HOST_LAUNCH");
        }
    }
    result
}

fn with_xdg_data_home<T>(data_home: &Path, body: impl FnOnce() -> T) -> T {
    let _guard = ENV_LOCK.lock().expect("env lock");
    let original_xdg = std::env::var_os("XDG_DATA_HOME");
    let original_home = std::env::var_os("HOME");
    // SAFETY: This test helper serializes mutations to the process
    // environment and restores the original values before returning.
    unsafe {
        std::env::set_var("XDG_DATA_HOME", data_home);
        std::env::remove_var("HOME");
    }
    let result = body();
    // SAFETY: See the serialized environment mutation note above.
    unsafe {
        if let Some(value) = original_xdg {
            std::env::set_var("XDG_DATA_HOME", value);
        } else {
            std::env::remove_var("XDG_DATA_HOME");
        }
        if let Some(value) = original_home {
            std::env::set_var("HOME", value);
        } else {
            std::env::remove_var("HOME");
        }
    }
    result
}

/// Runs `body` with the game's data root inside `home`, wherever this platform puts it.
fn with_user_data_root<T>(home: &Path, body: impl FnOnce(&Path) -> T) -> T {
    let _guard = ENV_LOCK.lock().expect("env lock");
    let replaced = [
        ("HOME", home.to_path_buf()),
        ("XDG_DATA_HOME", home.join("xdg-data")),
        ("APPDATA", home.join("app-data")),
    ];
    let original = replaced.each_ref().map(|(name, _)| std::env::var_os(name));
    // SAFETY: Serialize and restore the environment like with_xdg_data_home.
    unsafe {
        for (name, value) in &replaced {
            std::env::set_var(name, value);
        }
    }
    let result = body(&crate::host_paths::user_data_root().expect("user data root"));
    // SAFETY: See the serialized environment mutation note above.
    unsafe {
        for ((name, _), value) in replaced.iter().zip(original) {
            match value {
                Some(value) => std::env::set_var(name, value),
                None => std::env::remove_var(name),
            }
        }
    }
    result
}

fn settings_save_value(entries: &[(&str, bool, &str)]) -> Value {
    json!({
        "mod_settings": {
            "mods_enabled": true,
            "mod_list": entries.iter().map(|(id, enabled, source)| {
                json!({
                    "id": id,
                    "is_enabled": enabled,
                    "source": source
                })
            }).collect::<Vec<_>>()
        }
    })
}

fn write_settings_save(path: &Path, entries: &[(&str, bool, &str)]) {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent).expect("settings parent");
    }
    fs::write(
        path,
        serde_json::to_string_pretty(&settings_save_value(entries)).expect("settings json"),
    )
    .expect("write settings.save");
}

#[test]
fn reorder_mod_settings_preserves_unchanged_contents() {
    for entries in [
        vec![("unrelated", true, "workshop")],
        vec![
            ("spirectlbridge", false, "mods_directory"),
            ("consumer", true, "mods_directory"),
        ],
    ] {
        let contents = serde_json::to_string(&settings_save_value(&entries)).unwrap();
        let result = reorder_mod_settings(&contents, &["consumer".to_string()]).unwrap();
        assert!(result.updated_text.is_none());
        assert!(!result.mod_list_created);
        assert!(!result.mods_enabled_changed);
        assert_eq!(result.before_order, result.after_order);
        assert_eq!(
            result.before_order,
            entries.iter().map(|entry| entry.0).collect::<Vec<_>>()
        );
    }
}

#[test]
fn reorder_mod_settings_moves_bridge_and_preserves_other_fields() {
    let mut original = settings_save_value(&[
        ("unrelated", true, "workshop"),
        ("consumer", true, "mods_directory"),
        ("spirectlbridge", false, "mods_directory"),
    ]);
    original["other_setting"] = json!({"value": 42});
    let result = reorder_mod_settings(&original.to_string(), &["consumer".to_string()]).unwrap();
    assert_eq!(
        result.before_order,
        ["unrelated", "consumer", "spirectlbridge"]
    );
    assert_eq!(
        result.after_order,
        ["unrelated", "spirectlbridge", "consumer"]
    );
    assert!(!result.mod_list_created);
    assert!(!result.mods_enabled_changed);
    let updated = result.updated_text.unwrap();
    let parsed: Value = serde_json::from_str(&updated).unwrap();
    assert_eq!(parsed["other_setting"], original["other_setting"]);
    assert_eq!(
        parsed["mod_settings"]["mod_list"][1],
        original["mod_settings"]["mod_list"][2]
    );
    assert_eq!(
        updated,
        format!("{}\n", serde_json::to_string_pretty(&parsed).unwrap())
    );
}

#[test]
fn reorder_mod_settings_inserts_missing_bridge() {
    let original = settings_save_value(&[("consumer", true, "mods_directory")]);
    let result = reorder_mod_settings(&original.to_string(), &["consumer".to_string()]).unwrap();
    assert_eq!(result.before_order, ["consumer"]);
    assert_eq!(result.after_order, ["spirectlbridge", "consumer"]);
    let parsed: Value = serde_json::from_str(&result.updated_text.unwrap()).unwrap();
    assert_eq!(
        parsed["mod_settings"]["mod_list"][0],
        default_bridge_mod_list_entry()
    );
}

#[test]
fn reorder_mod_settings_creates_missing_mod_settings_or_list() {
    for contents in [
        "{}",
        r#"{"mod_settings":null}"#,
        r#"{"mod_settings":{}}"#,
        r#"{"mod_settings":{"mods_enabled":false}}"#,
        r#"{"mod_settings":{"mod_list":null}}"#,
    ] {
        let result = reorder_mod_settings(contents, &[]).unwrap();
        assert!(result.mod_list_created);
        assert!(result.mods_enabled_changed);
        assert!(result.before_order.is_empty());
        assert_eq!(result.after_order, ["spirectlbridge"]);
        let parsed: Value = serde_json::from_str(&result.updated_text.unwrap()).unwrap();
        assert_eq!(parsed["mod_settings"]["mods_enabled"], true);
        assert_eq!(
            parsed["mod_settings"]["mod_list"],
            json!([default_bridge_mod_list_entry()])
        );
    }
    assert!(matches!(
        reorder_mod_settings("invalid", &[]),
        Err(ModSettingsReorderError::Parse(_))
    ));
}

#[test]
fn reorder_mod_settings_enables_mods_and_preserves_existing_entries() {
    for entries in [
        vec![("unrelated", false, "steam_workshop")],
        vec![
            ("consumer", true, "mods_directory"),
            ("spirectlbridge", true, "mods_directory"),
        ],
    ] {
        let mut original = settings_save_value(&entries);
        original["mod_settings"]["mods_enabled"] = json!(false);
        original["mod_settings"]["other"] = json!(42);
        let result =
            reorder_mod_settings(&original.to_string(), &["consumer".to_string()]).unwrap();
        assert!(!result.mod_list_created);
        assert!(result.mods_enabled_changed);
        let parsed: Value = serde_json::from_str(&result.updated_text.unwrap()).unwrap();
        assert_eq!(parsed["mod_settings"]["mods_enabled"], true);
        assert_eq!(parsed["mod_settings"]["other"], 42);
        let list = parsed["mod_settings"]["mod_list"].as_array().unwrap();
        for entry in original["mod_settings"]["mod_list"].as_array().unwrap() {
            assert!(list.contains(entry));
        }
        assert!(list.contains(&default_bridge_mod_list_entry()));
        if entries[0].0 == "consumer" {
            assert_eq!(result.after_order, ["spirectlbridge", "consumer"]);
        }
    }
}

#[test]
fn update_settings_mod_load_order_reports_profile_initialization() {
    let dir = tempfile::tempdir().unwrap();
    let path = dir.path().join("settings.save");
    let original = r#"{"mod_settings":{"mods_enabled":false}}"#;
    fs::write(&path, original).unwrap();
    let report = update_settings_mod_load_order("test", &path, &[]).unwrap();
    assert_eq!(report["status"], "updated");
    assert_eq!(report["modListCreated"], true);
    assert_eq!(report["modsEnabledChanged"], true);
    assert_eq!(
        fs::read_to_string(report["backupPath"].as_str().unwrap()).unwrap(),
        original
    );
    let updated = fs::read_to_string(&path).unwrap();
    let report = update_settings_mod_load_order("test", &path, &[]).unwrap();
    assert_eq!(report["status"], "unchanged");
    assert_eq!(report["modListCreated"], false);
    assert_eq!(report["modsEnabledChanged"], false);
    assert!(report["backupPath"].is_null());
    assert_eq!(fs::read_to_string(&path).unwrap(), updated);
    assert_eq!(fs::read_dir(dir.path()).unwrap().count(), 2);
}

#[test]
fn update_settings_mod_load_order_skips_unreadable_file() {
    let dir = tempfile::tempdir().unwrap();
    let report = update_settings_mod_load_order("test", dir.path(), &[]).unwrap();
    assert_eq!(report["status"], "skipped");
    assert_eq!(report["reason"], "settings_save_unreadable");
    assert_eq!(report["changed"], false);
}

#[test]
fn update_settings_mod_load_order_backs_up_original_bytes_only_when_changed() {
    let dir = tempfile::tempdir().unwrap();
    let path = dir.path().join("settings.save");
    let original = settings_save_value(&[("consumer", true, "mods_directory")]).to_string();
    fs::write(&path, &original).unwrap();
    let report = update_settings_mod_load_order("test", &path, &["consumer".to_string()]).unwrap();
    assert_eq!(report["status"], "updated");
    assert_eq!(
        fs::read_to_string(report["backupPath"].as_str().unwrap()).unwrap(),
        original
    );
    let updated = fs::read_to_string(&path).unwrap();
    let report = update_settings_mod_load_order("test", &path, &["consumer".to_string()]).unwrap();
    assert_eq!(report["status"], "unchanged");
    assert!(report["backupPath"].is_null());
    assert_eq!(fs::read_to_string(path).unwrap(), updated);
    assert_eq!(fs::read_dir(dir.path()).unwrap().count(), 2);
}

fn mod_load_order_test_layout(game_path: &Path) -> ResolvedLiveBridgeLayout {
    let consumer_dir = game_path.join("mods/consumer");
    fs::create_dir_all(&consumer_dir).unwrap();
    fs::write(consumer_dir.join("Spirectl.Sts2.dll"), []).unwrap();
    ResolvedLiveBridgeLayout {
        game_path: game_path.to_path_buf(),
        assemblies_dir: game_path.join("assemblies"),
        mods_dir: game_path.join("mods"),
        mod_dir: game_path.join("mods/spirectlbridge"),
        endpoint: LiveBridgeEndpoint::Tcp("127.0.0.1:12345".to_string()),
        used_discovered_game_path: false,
        derived_assemblies_dir_from_game_path: false,
    }
}

#[test]
fn bridge_mod_load_order_detects_platforms_from_directories_only() {
    let game = tempfile::tempdir().unwrap();
    for name in [
        "data_sts2_windows_x86_64",
        "data_sts2_windows_arm64",
        "data_sts2_macos_universal",
    ] {
        fs::create_dir(game.path().join(name)).unwrap();
    }
    fs::write(game.path().join("data_sts2_linux_x86_64"), []).unwrap();
    fs::create_dir(game.path().join("unrelated")).unwrap();
    assert_eq!(bridge_install_platforms(game.path()), ["macos", "windows"]);
}

#[cfg(target_os = "linux")]
fn with_fake_profile_home<T>(home: &Path, body: impl FnOnce() -> T) -> T {
    let _guard = ENV_LOCK.lock().expect("env lock");
    let original_home = std::env::var_os("HOME");
    let original_xdg = std::env::var_os("XDG_DATA_HOME");
    // SAFETY: Serialize and restore the profile environment like with_xdg_data_home.
    unsafe {
        std::env::set_var("HOME", home);
        std::env::remove_var("XDG_DATA_HOME");
    }
    let result = body();
    // SAFETY: See the serialized environment mutation note above.
    unsafe {
        match original_home {
            Some(value) => std::env::set_var("HOME", value),
            None => std::env::remove_var("HOME"),
        }
        match original_xdg {
            Some(value) => std::env::set_var("XDG_DATA_HOME", value),
            None => std::env::remove_var("XDG_DATA_HOME"),
        }
    }
    result
}

#[cfg(target_os = "linux")]
#[test]
fn bridge_mod_load_order_linuxbsd_is_native_and_preserves_existing_profile() {
    let dir = tempfile::tempdir().unwrap();
    let host = dir.path().join("host");
    let target = dir.path().join("target");
    let layout = mod_load_order_test_layout(&dir.path().join("game"));
    fs::create_dir(layout.game_path.join("data_sts2_linuxbsd_x86_64")).unwrap();
    write_settings_save(&host.join("SlayTheSpire2/steam/123/settings.save"), &[]);
    fs::write(host.join("SlayTheSpire2/host-only.save"), "host data").unwrap();
    let settings = target.join("SlayTheSpire2/steam/456/settings.save");
    write_settings_save(&settings, &[("spirectlbridge", true, "mods_directory")]);
    let original = fs::read(&settings).unwrap();
    let mut config = AppConfig::default();
    config.game.user_dir = Some(target.display().to_string());

    let report = with_xdg_data_home(&host, || {
        update_bridge_mod_load_order(&config, "test", &layout, None, false, false, None)
    })
    .unwrap();

    assert_eq!(report["status"], "completed");
    assert_eq!(report["installPlatform"], "linuxbsd");
    assert_eq!(report["foreignInstall"], false);
    assert_eq!(report["seededSettings"]["status"], "skipped");
    assert_eq!(report["seededSettings"]["reason"], "existing_profile");
    assert_eq!(report["seededSettings"]["fileCount"], 0);
    assert_eq!(report["settingsFiles"][0]["status"], "unchanged");
    assert_eq!(fs::read(settings).unwrap(), original);
    assert!(!target.join("SlayTheSpire2/steam/123").exists());
    assert!(!target.join("SlayTheSpire2/host-only.save").exists());
    assert!(!target.join("SlayTheSpire2/.spirectl-seeded").exists());
}

#[cfg(target_os = "linux")]
#[test]
fn bridge_mod_load_order_foreign_install_does_not_read_home_profile() {
    let home = tempfile::tempdir().unwrap();
    let game = tempfile::tempdir().unwrap();
    let layout = mod_load_order_test_layout(game.path());
    fs::create_dir(game.path().join("data_sts2_windows_x86_64")).unwrap();
    let profile = home.path().join(".local/share/SlayTheSpire2/steam/123");
    fs::create_dir_all(&profile).unwrap();
    let settings_path = profile.join("settings.save");
    // Invalid JSON makes an accidental read fail instead of silently passing.
    fs::write(&settings_path, "do not read the CLI host profile").unwrap();
    let report = with_fake_profile_home(home.path(), || {
        update_bridge_mod_load_order(
            &AppConfig::default(),
            "test",
            &layout,
            None,
            false,
            false,
            None,
        )
    })
    .unwrap();
    assert_eq!(report["status"], "skipped");
    assert_eq!(report["reason"], "foreign_install");
    assert_eq!(report["installPlatform"], "windows");
    assert_eq!(report["installPlatforms"], json!(["windows"]));
    assert_eq!(report["settingsFiles"], json!([]));
    assert_eq!(
        fs::read_to_string(settings_path).unwrap(),
        "do not read the CLI host profile"
    );
    assert_eq!(fs::read_dir(profile).unwrap().count(), 1);
}

#[cfg(target_os = "linux")]
#[test]
fn bridge_mod_load_order_settings_root_searches_only_explicit_profile() {
    let home = tempfile::tempdir().unwrap();
    let game = tempfile::tempdir().unwrap();
    let profiles = tempfile::tempdir().unwrap();
    let layout = mod_load_order_test_layout(game.path());
    fs::create_dir(game.path().join("data_sts2_windows_x86_64")).unwrap();
    let host_settings = home
        .path()
        .join(".local/share/SlayTheSpire2/steam/123/settings.save");
    fs::create_dir_all(host_settings.parent().unwrap()).unwrap();
    fs::write(&host_settings, "do not read the CLI host profile").unwrap();
    let explicit_settings = profiles.path().join("steam/456/settings.save");
    write_settings_save(&explicit_settings, &[("consumer", true, "mods_directory")]);
    let unused_user_dir = profiles.path().join("unused-user-dir");
    let config = AppConfig {
        game: crate::GameConfig {
            user_dir: Some(unused_user_dir.display().to_string()),
            ..Default::default()
        },
        ..Default::default()
    };
    let report = with_fake_profile_home(home.path(), || {
        update_bridge_mod_load_order(
            &config,
            "test",
            &layout,
            Some(profiles.path()),
            false,
            false,
            None,
        )
    })
    .unwrap();
    assert_eq!(report["status"], "completed");
    assert_eq!(
        report["settingsRoot"],
        profiles.path().display().to_string()
    );
    assert_eq!(report["dependentModIds"], json!(["consumer"]));
    assert_eq!(report["seededSettings"]["reason"], "explicit_settings_root");
    assert_eq!(report["seededSettings"]["fileCount"], 0);
    let files = report["settingsFiles"].as_array().unwrap();
    assert_eq!(files.len(), 1);
    assert_eq!(files[0]["path"], explicit_settings.display().to_string());
    assert_eq!(files[0]["status"], "updated");
    assert_eq!(
        files[0]["afterOrder"],
        json!(["spirectlbridge", "consumer"])
    );
    assert_eq!(
        fs::read_to_string(host_settings).unwrap(),
        "do not read the CLI host profile"
    );
    assert!(!unused_user_dir.exists());
}

#[test]
fn bridge_mod_load_order_skip_takes_precedence_over_settings_root_and_seeding() {
    let game = tempfile::tempdir().unwrap();
    let profiles = tempfile::tempdir().unwrap();
    let layout = mod_load_order_test_layout(game.path());
    let settings_path = profiles.path().join("settings.save");
    fs::write(&settings_path, "do not read settings").unwrap();
    let user_dir = profiles.path().join("unused-user-dir");
    let config = AppConfig {
        game: crate::GameConfig {
            user_dir: Some(user_dir.display().to_string()),
            ..Default::default()
        },
        ..Default::default()
    };
    let report = update_bridge_mod_load_order(
        &config,
        "test",
        &layout,
        Some(profiles.path()),
        true,
        false,
        None,
    )
    .unwrap();
    assert_eq!(report["status"], "skipped");
    assert_eq!(report["reason"], "requested");
    assert_eq!(report["seededSettings"]["reason"], "requested");
    assert_eq!(report["seededSettings"]["fileCount"], 0);
    assert_eq!(report["settingsFiles"], json!([]));
    assert_eq!(
        fs::read_to_string(settings_path).unwrap(),
        "do not read settings"
    );
    assert!(!user_dir.exists());
    assert_eq!(fs::read_dir(profiles.path()).unwrap().count(), 1);
}

#[cfg(target_os = "linux")]
#[test]
fn bridge_mod_load_order_foreign_install_honors_explicit_user_dir() {
    let game = tempfile::tempdir().unwrap();
    let home = tempfile::tempdir().unwrap();
    let instance = tempfile::tempdir().unwrap();
    let layout = mod_load_order_test_layout(game.path());
    fs::create_dir(game.path().join("data_sts2_windows_x86_64")).unwrap();
    let settings_path = instance
        .path()
        .join("SlayTheSpire2/steam/123/settings.save");
    write_settings_save(&settings_path, &[("consumer", true, "mods_directory")]);
    let config = AppConfig {
        game: crate::GameConfig {
            user_dir: Some(instance.path().display().to_string()),
            ..Default::default()
        },
        ..Default::default()
    };
    let report = with_fake_profile_home(home.path(), || {
        update_bridge_mod_load_order(&config, "test", &layout, None, false, false, None)
    })
    .unwrap();
    assert_eq!(report["status"], "completed");
    assert_eq!(report["installPlatform"], "windows");
    assert_eq!(
        report["settingsFiles"][0]["path"],
        settings_path.display().to_string()
    );
    assert_eq!(report["settingsFiles"][0]["status"], "updated");
}

#[cfg(target_os = "linux")]
#[test]
fn bridge_mod_load_order_foreign_install_does_not_seed_explicit_user_dir() {
    let game = tempfile::tempdir().unwrap();
    let home = tempfile::tempdir().unwrap();
    let instance = tempfile::tempdir().unwrap();
    let layout = mod_load_order_test_layout(game.path());
    fs::create_dir(game.path().join("data_sts2_windows_x86_64")).unwrap();
    let host_profile = home.path().join(".local/share/SlayTheSpire2/steam/123");
    fs::create_dir_all(&host_profile).unwrap();
    let host_settings = host_profile.join("settings.save");
    let contents = "do not read or copy the CLI host profile";
    fs::write(&host_settings, contents).unwrap();
    fs::write(host_profile.join("other.save"), "host save data").unwrap();
    let config = AppConfig {
        game: crate::GameConfig {
            user_dir: Some(instance.path().display().to_string()),
            ..Default::default()
        },
        ..Default::default()
    };

    let report = with_fake_profile_home(home.path(), || {
        update_bridge_mod_load_order(&config, "test", &layout, None, false, false, None)
    })
    .unwrap();

    assert_eq!(report["status"], "completed");
    assert_eq!(report["foreignInstall"], true);
    assert_eq!(report["seededSettings"]["status"], "skipped");
    assert_eq!(report["seededSettings"]["reason"], "foreign_install");
    assert_eq!(report["seededSettings"]["fileCount"], 0);
    assert_eq!(report["settingsFiles"], json!([]));
    assert_eq!(fs::read_dir(instance.path()).unwrap().count(), 0);
    assert!(
        !instance
            .path()
            .join("SlayTheSpire2/.spirectl-seeded")
            .exists()
    );
    assert_eq!(fs::read_to_string(host_settings).unwrap(), contents);
    assert_eq!(fs::read_dir(host_profile).unwrap().count(), 2);
}

#[cfg(target_os = "linux")]
#[test]
fn bridge_mod_load_order_missing_game_path_keeps_default_profile_search() {
    let game = tempfile::tempdir().unwrap();
    let home = tempfile::tempdir().unwrap();
    let mut layout = mod_load_order_test_layout(game.path());
    // Explicit mods/assemblies paths can remain usable without the install root.
    layout.game_path = game.path().join("missing-install");
    let host_settings = home
        .path()
        .join(".local/share/SlayTheSpire2/steam/123/settings.save");
    write_settings_save(&host_settings, &[("consumer", true, "mods_directory")]);

    let report = with_fake_profile_home(home.path(), || {
        update_bridge_mod_load_order(
            &AppConfig::default(),
            "test",
            &layout,
            None,
            false,
            false,
            None,
        )
    })
    .unwrap();

    assert_eq!(report["status"], "completed");
    assert_eq!(report["installPlatforms"], json!([]));
    assert!(report["installPlatform"].is_null());
    assert_eq!(
        report["settingsFiles"][0]["path"],
        host_settings.display().to_string()
    );
    assert_eq!(report["settingsFiles"][0]["status"], "updated");
}

#[cfg(target_os = "linux")]
#[test]
fn install_bridge_mod_load_order_restart_preparation_preserves_profile() {
    let game = tempfile::tempdir().unwrap();
    let home = tempfile::tempdir().unwrap();
    let instances = tempfile::tempdir().unwrap();
    let mut layout = mod_load_order_test_layout(game.path());
    layout.assemblies_dir = game.path().join("data_sts2_linux_x86_64");
    fs::create_dir(&layout.assemblies_dir).unwrap();
    fs::write(layout.assemblies_dir.join("sts2.dll"), []).unwrap();
    fs::write(layout.assemblies_dir.join("GodotSharp.dll"), []).unwrap();
    fs::write(game.path().join("game"), "game executable").unwrap();
    let host_settings = home
        .path()
        .join(".local/share/SlayTheSpire2/steam/123/settings.save");
    let contents = "do not read or copy the CLI host profile";
    fs::create_dir_all(host_settings.parent().unwrap()).unwrap();
    fs::write(&host_settings, contents).unwrap();
    let mut config = AppConfig::default();
    config.transport.kind = TransportKind::Ipc;
    config.game.path = game.path().display().to_string();
    config.game.assemblies_dir = Some(layout.assemblies_dir.display().to_string());
    config.game.launch_executable = Some(game.path().join("game").display().to_string());
    config.instances.dir = instances.path().display().to_string();
    let instance = crate::instance::InstanceContext::resolve(Some("fresh"), true, &config)
        .unwrap()
        .unwrap();
    instance.apply_overlay(&mut config);
    let origin = crate::ConfigOrigin {
        uses_default_stack: true,
        base_dir: game.path().to_path_buf(),
        config_dir: game.path().to_path_buf(),
        local_config_path: game.path().join("sts2.local.yaml"),
        config_dir_source: crate::ConfigDirSource::CurrentDir,
    };
    let provenance = crate::ConfigProvenance::default();
    let context = AppContext {
        config: &config,
        config_origin: &origin,
        config_provenance: &provenance,
        json_output: true,
        mode: crate::Mode::Normal,
        instance: Some(&instance),
    };

    with_fake_profile_home(home.path(), || {
        prepare_instance_for_command(context, "game launch", InstanceSettingsPolicy::Preserve)
    })
    .unwrap();

    assert!(!instance.user_dir.exists());
    assert!(instance.launch_executable.is_file());
    assert!(
        instance
            .mods_dir
            .join("consumer/Spirectl.Sts2.dll")
            .is_file()
    );
    assert!(
        !instance
            .user_dir
            .join("SlayTheSpire2/.spirectl-seeded")
            .exists()
    );
    assert_eq!(fs::read_to_string(&host_settings).unwrap(), contents);

    // Normal launch/deploy preparation still seeds and refreshes the mirror.
    fs::remove_file(&instance.launch_executable).unwrap();
    with_fake_profile_home(home.path(), || {
        prepare_instance_for_command(context, "game launch", InstanceSettingsPolicy::SeedFromHost)
    })
    .unwrap();

    assert_eq!(
        fs::read_to_string(
            instance
                .user_dir
                .join("SlayTheSpire2/steam/123/settings.save")
        )
        .unwrap(),
        contents
    );
    assert!(
        instance
            .user_dir
            .join("SlayTheSpire2/.spirectl-seeded")
            .is_file()
    );
    assert!(instance.launch_executable.is_file());
    assert_eq!(fs::read_to_string(host_settings).unwrap(), contents);
}

#[cfg(target_os = "linux")]
#[test]
fn bridge_mod_load_order_local_and_mixed_layouts_keep_default_profile_search() {
    for platforms in [vec![], vec!["linux"], vec!["linux", "windows"]] {
        let home = tempfile::tempdir().unwrap();
        let game = tempfile::tempdir().unwrap();
        let layout = mod_load_order_test_layout(game.path());
        for platform in &platforms {
            fs::create_dir(game.path().join(format!("data_sts2_{platform}_x86_64"))).unwrap();
        }
        let settings_path = home
            .path()
            .join(".local/share/SlayTheSpire2/steam/123/settings.save");
        write_settings_save(&settings_path, &[("consumer", true, "mods_directory")]);
        let report = with_fake_profile_home(home.path(), || {
            update_bridge_mod_load_order(
                &AppConfig::default(),
                "test",
                &layout,
                None,
                false,
                false,
                None,
            )
        })
        .unwrap();
        assert_eq!(report["status"], "completed");
        assert_eq!(report["installPlatforms"], json!(platforms));
        assert_eq!(report["settingsFiles"][0]["status"], "updated");
    }
}

#[test]
fn launch_process_json_reports_running_process() {
    let payload = launch_process_json(42, None);

    assert_eq!(payload["pid"], 42);
    assert_eq!(payload["alive"], true);
    assert_eq!(payload["exited"], false);
    assert!(payload["exitCode"].is_null());
    assert_eq!(payload["status"], "running");
}

#[test]
fn launch_mod_loadout_plan_distinguishes_absent_empty_and_bridge_allowlists() {
    let absent = resolve_launch_mod_loadout_plan(&AppConfig::default(), &[]);
    assert!(!absent.configured);
    assert!(!absent.use_nomods_arg);
    assert!(absent.should_attach_bridge);

    let empty = resolve_launch_mod_loadout_plan(
        &AppConfig {
            game: crate::GameConfig {
                mod_loadout: crate::GameModLoadoutConfig {
                    enabled: Some(Vec::new()),
                    ..crate::GameModLoadoutConfig::default()
                },
                ..crate::GameConfig::default()
            },
            ..AppConfig::default()
        },
        &[],
    );
    assert!(empty.configured);
    assert!(empty.use_nomods_arg);
    assert!(!empty.should_attach_bridge);

    let allowlist_without_bridge = resolve_launch_mod_loadout_plan(
        &AppConfig {
            game: crate::GameConfig {
                mod_loadout: crate::GameModLoadoutConfig {
                    enabled: Some(vec!["BaseLib".to_string(), " BaseLib ".to_string()]),
                    ..crate::GameModLoadoutConfig::default()
                },
                ..crate::GameConfig::default()
            },
            ..AppConfig::default()
        },
        &[],
    );
    assert_eq!(allowlist_without_bridge.requested_enabled_ids, ["BaseLib"]);
    assert!(!allowlist_without_bridge.should_attach_bridge);

    let allowlist_with_bridge = resolve_launch_mod_loadout_plan(
        &AppConfig {
            game: crate::GameConfig {
                mod_loadout: crate::GameModLoadoutConfig {
                    enabled: Some(vec![DEPLOYED_MOD_DIR_NAME.to_string()]),
                    ..crate::GameModLoadoutConfig::default()
                },
                ..crate::GameConfig::default()
            },
            ..AppConfig::default()
        },
        &[],
    );
    assert!(allowlist_with_bridge.should_attach_bridge);
}

#[test]
fn rewrite_settings_mod_allowlist_enables_requested_and_disables_discovered_mods() {
    let dir = tempfile::tempdir().expect("temp dir");
    let settings_path = dir.path().join("settings.save");
    let mut settings = settings_save_value(&[
        ("BaseLib", true, "workshop"),
        ("godotexplorer", true, "mods_directory"),
    ]);
    let mut installed_mods = BTreeMap::new();
    installed_mods.insert(
        "spirectlbridge".to_string(),
        SavedModEntry {
            id: "spirectlbridge".to_string(),
            enabled: true,
            source: "mods_directory".to_string(),
        },
    );

    let rewrite = rewrite_settings_mod_allowlist(
        &mut settings,
        &installed_mods,
        &BTreeMap::new(),
        &["BaseLib".to_string(), "spirectlbridge".to_string()],
        "game launch",
        &settings_path,
    )
    .expect("rewrite allowlist");

    assert!(rewrite.changed);
    assert_eq!(rewrite.effective_enabled_ids, ["BaseLib", "spirectlbridge"]);
    assert_eq!(rewrite.disabled_ids, ["godotexplorer"]);
    assert_eq!(settings["mod_settings"]["mods_enabled"], true);
    assert_eq!(
        settings["mod_settings"]["mod_list"],
        json!([
            {"id": "BaseLib", "is_enabled": true, "source": "workshop"},
            {"id": "godotexplorer", "is_enabled": false, "source": "mods_directory"},
            {"id": "spirectlbridge", "is_enabled": true, "source": "mods_directory"}
        ])
    );
}

#[test]
fn rewrite_settings_mod_allowlist_rejects_unknown_ids() {
    let dir = tempfile::tempdir().expect("temp dir");
    let settings_path = dir.path().join("settings.save");
    let mut settings = settings_save_value(&[("BaseLib", true, "workshop")]);

    let error = rewrite_settings_mod_allowlist(
        &mut settings,
        &BTreeMap::new(),
        &BTreeMap::new(),
        &["missing_mod".to_string()],
        "game launch",
        &settings_path,
    )
    .expect_err("unknown mod id should fail");

    assert_eq!(error.payload["error"]["code"], "unknown_mod_loadout_id");
}

fn workshop_loadout_test_install(root: &Path) -> (AppConfig, ResolvedLiveBridgeLayout, PathBuf) {
    let game_path = root.join("steamapps/common/Slay the Spire 2");
    let mods_dir = game_path.join("mods");
    let mod_dir = mods_dir.join(DEPLOYED_MOD_DIR_NAME);
    fs::create_dir_all(&mod_dir).unwrap();
    fs::write(mod_dir.join("bridge.json"), r#"{"id":"spirectlbridge"}"#).unwrap();
    let settings_path = root.join("profile/settings.save");
    write_settings_save(
        &settings_path,
        &[("spirectlbridge", true, "mods_directory")],
    );
    let config = AppConfig {
        game: crate::GameConfig {
            path: game_path.to_string_lossy().into_owned(),
            mod_loadout: crate::GameModLoadoutConfig {
                enabled: Some(vec![DEPLOYED_MOD_DIR_NAME.to_string()]),
                settings_file: settings_path.to_string_lossy().into_owned(),
                ..crate::GameModLoadoutConfig::default()
            },
            ..crate::GameConfig::default()
        },
        ..AppConfig::default()
    };
    let layout = ResolvedLiveBridgeLayout {
        game_path,
        assemblies_dir: root.join("assemblies"),
        mods_dir,
        mod_dir,
        endpoint: LiveBridgeEndpoint::Tcp("127.0.0.1:12345".to_string()),
        used_discovered_game_path: false,
        derived_assemblies_dir_from_game_path: false,
    };
    (config, layout, settings_path)
}

fn write_workshop_test_manifest(root: &Path, relative: &str, id: &str) {
    let path = root
        .join("steamapps/workshop/content/2868840")
        .join(relative);
    fs::create_dir_all(path.parent().unwrap()).unwrap();
    fs::write(path, serde_json::to_string(&json!({"id": id})).unwrap()).unwrap();
}

#[test]
fn workshop_allowlist_disables_excluded_mods_and_restores_original_bytes() {
    let root = tempfile::tempdir().unwrap();
    let (config, layout, settings_path) = workshop_loadout_test_install(root.path());
    write_workshop_test_manifest(root.path(), "100/Excluded/Excluded.json", "Excluded");
    write_workshop_test_manifest(root.path(), "200/mod_manifest.json", "OtherMod");
    let original = fs::read(&settings_path).unwrap();
    let plan = resolve_launch_mod_loadout_plan(&config, &[]);
    let mut prepared = prepare_launch_mod_loadout(&config, &layout, &plan, "test", false).unwrap();
    let settings = read_settings_save_json(&settings_path, "test").unwrap();
    assert_eq!(
        settings["mod_settings"]["mod_list"],
        json!([
            {"id": "spirectlbridge", "is_enabled": true, "source": "mods_directory"},
            {"id": "Excluded", "is_enabled": false, "source": "steam_workshop"},
            {"id": "OtherMod", "is_enabled": false, "source": "steam_workshop"}
        ])
    );
    let report = launch_mod_loadout_json(&plan, prepared.as_ref(), Value::Null, None);
    assert_eq!(
        report["workshopModsDisabled"],
        json!(["Excluded", "OtherMod"])
    );
    assert_eq!(
        fs::read(report["backupPath"].as_str().unwrap()).unwrap(),
        original
    );
    let restore = restore_prepared_mod_loadout(&mut prepared, "test");
    assert_eq!(restore["status"], "restored");
    assert_eq!(fs::read(&settings_path).unwrap(), original);
}

#[test]
fn launch_allowlist_after_install_updates_and_restores_all_auto_profiles() {
    for explicit in [false, true] {
        let root = tempfile::tempdir().unwrap();
        let (mut config, layout, _) = workshop_loadout_test_install(root.path());
        let user_dir = root.path().join("user");
        let steam = user_dir.join("SlayTheSpire2/steam/1/settings.save");
        let default = user_dir.join("SlayTheSpire2/default/1/settings.save");
        write_settings_save(&steam, &[("OtherMod", true, "steam_workshop")]);
        fs::create_dir_all(default.parent().unwrap()).unwrap();
        fs::write(&default, "{}\n").unwrap();
        write_workshop_test_manifest(root.path(), "100/Excluded.json", "Excluded");
        config.game.user_dir = Some(user_dir.display().to_string());
        config.game.mod_loadout.settings_file = if explicit {
            steam.display().to_string()
        } else {
            "auto".to_string()
        };
        let installed =
            update_bridge_mod_load_order(&config, "test", &layout, None, false, false, None)
                .unwrap();
        assert_eq!(installed["settingsFiles"].as_array().unwrap().len(), 2);
        let originals = [&default, &steam].map(|path| fs::read(path).unwrap());
        let plan = resolve_launch_mod_loadout_plan(&config, &[]);
        let mut prepared = prepare_launch_mod_loadout(&config, &layout, &plan, "test", false)
            .expect("auto allowlist accepts both Steam and default profiles");
        let report = launch_mod_loadout_json(&plan, prepared.as_ref(), Value::Null, None);
        let files = report["settingsFiles"].as_array().unwrap();
        assert_eq!(files.len(), if explicit { 1 } else { 2 });
        let backups = files
            .iter()
            .map(|file| {
                assert_eq!(file["changed"], true);
                assert_eq!(file["workshopModsDisabled"], json!(["Excluded"]));
                file["backupPath"].as_str().unwrap()
            })
            .collect::<BTreeSet<_>>();
        assert_eq!(backups.len(), files.len());
        for (index, path) in [&default, &steam].into_iter().enumerate() {
            if explicit && path == &default {
                assert_eq!(fs::read(path).unwrap(), originals[index]);
                continue;
            }
            let mut settings = read_settings_save_json(path, "test").unwrap();
            let entries = read_mod_entries_from_settings(&mut settings, "test", path).unwrap();
            assert_eq!(
                entries
                    .iter()
                    .filter(|entry| entry.enabled)
                    .map(|entry| entry.id.as_str())
                    .collect::<Vec<_>>(),
                ["spirectlbridge"]
            );
            assert!(entries.iter().any(|entry| entry.id == "Excluded"
                && !entry.enabled
                && entry.source == "steam_workshop"));
        }
        let restore = restore_prepared_mod_loadout(&mut prepared, "test");
        let report = launch_mod_loadout_json(&plan, prepared.as_ref(), restore, None);
        for file in report["settingsFiles"].as_array().unwrap() {
            assert_eq!(file["restore"]["status"], "restored");
        }
        for (index, path) in [&default, &steam].into_iter().enumerate() {
            assert_eq!(fs::read(path).unwrap(), originals[index]);
        }
    }
}

#[cfg(unix)]
#[test]
fn launch_allowlist_post_exit_restores_every_profile() {
    let root = tempfile::tempdir().unwrap();
    let (mut config, layout, _) = workshop_loadout_test_install(root.path());
    let user_dir = root.path().join("user");
    let paths = [
        user_dir.join("SlayTheSpire2/default/1/settings.save"),
        user_dir.join("SlayTheSpire2/steam/1/settings.save"),
    ];
    for path in &paths {
        write_settings_save(path, &[("spirectlbridge", true, "mods_directory")]);
    }
    write_workshop_test_manifest(root.path(), "100/Excluded.json", "Excluded");
    config.game.user_dir = Some(user_dir.display().to_string());
    config.game.mod_loadout.settings_file = "auto".to_string();
    let originals = paths.each_ref().map(|path| fs::read(path).unwrap());
    let plan = resolve_launch_mod_loadout_plan(&config, &[]);
    let mut prepared = prepare_launch_mod_loadout(&config, &layout, &plan, "test", false).unwrap();
    restore_prepared_mod_loadout(&mut prepared, "test");
    // Simulate the game saving its in-memory settings during shutdown.
    for path in &paths {
        fs::write(path, "shutdown settings").unwrap();
    }
    let mut child = Command::new("sleep").arg("30").spawn().unwrap();
    let scheduled = schedule_prepared_mod_loadout_post_exit_restore(&mut prepared, child.id());
    child.kill().unwrap();
    child.wait().unwrap();
    // Linux, macOS and Windows have an exit event to wait on.
    let status = if cfg!(any(target_os = "linux", target_os = "macos")) {
        "scheduled"
    } else {
        "unsupported"
    };
    assert_eq!(scheduled["status"], status);
    let report = launch_mod_loadout_json(&plan, prepared.as_ref(), Value::Null, None);
    for file in report["settingsFiles"].as_array().unwrap() {
        let post_exit = &file["postExitRestore"];
        assert_eq!(post_exit["status"], status);
        assert_eq!(post_exit["watching"], "game");
        assert_eq!(post_exit["pid"], child.id());
        assert_eq!(post_exit["pids"], json!([child.id()]));
    }
    if !cfg!(any(target_os = "linux", target_os = "macos")) {
        for path in &paths {
            assert_eq!(fs::read_to_string(path).unwrap(), "shutdown settings");
        }
        return;
    }
    let deadline = Instant::now() + Duration::from_secs(5);
    while paths
        .iter()
        .zip(&originals)
        .any(|(path, original)| fs::read(path).unwrap() != *original)
        && Instant::now() < deadline
    {
        thread::sleep(Duration::from_millis(20));
    }
    for (path, original) in paths.iter().zip(&originals) {
        assert_eq!(fs::read(path).unwrap(), *original);
    }
}

#[cfg(target_os = "linux")]
#[test]
fn launch_reads_the_settings_root_of_the_games_environment() {
    let root = tempfile::tempdir().unwrap();
    let (mut config, layout, _) = workshop_loadout_test_install(root.path());
    write_workshop_test_manifest(root.path(), "100/Excluded.json", "Excluded");
    let [cli, game] = ["cli", "game"].map(|name| root.path().join(name));
    let [cli_profile, game_profile] =
        [&cli, &game].map(|data| data.join("SlayTheSpire2/default/1/settings.save"));
    for path in [&cli_profile, &game_profile] {
        write_settings_save(path, &[("spirectlbridge", true, "mods_directory")]);
    }
    let cli_bytes = fs::read(&cli_profile).unwrap();
    config.game.mod_loadout.settings_file = "auto".to_string();
    config
        .game
        .launch_env
        .insert("XDG_DATA_HOME".to_string(), game.display().to_string());

    with_xdg_data_home(&cli, || {
        let plan = resolve_launch_mod_loadout_plan(&config, &[]);
        let prepared = prepare_launch_mod_loadout(&config, &layout, &plan, "test", false).unwrap();
        let report = launch_mod_loadout_json(&plan, prepared.as_ref(), Value::Null, None);
        assert_eq!(report["settingsFile"], game_profile.display().to_string());
        assert!(enabled_mods(&game_profile).contains(&("Excluded".to_string(), false)));
        assert_eq!(fs::read(&cli_profile).unwrap(), cli_bytes);

        // `game.userDir` is what the game gets, whatever `launchEnv` says.
        let user_dir = root.path().join("user");
        config.game.user_dir = Some(user_dir.display().to_string());
        assert_eq!(
            sts2_settings_root(&config),
            Some(user_dir.join("SlayTheSpire2"))
        );
    });
}

/// Bytes no rewrite produces, so a restore is told apart from a rewrite back to the same values.
#[cfg(unix)]
fn compact_settings_bytes(path: &Path) -> Vec<u8> {
    let settings = read_settings_save_json(path, "test").unwrap();
    let bytes = serde_json::to_vec(&settings).unwrap();
    fs::write(path, &bytes).unwrap();
    bytes
}

#[cfg(unix)]
#[test]
fn launch_symlinked_settings_file_stays_a_link_through_rewrite_and_restore() {
    let root = tempfile::tempdir().unwrap();
    let (config, layout, _) = workshop_loadout_test_install(root.path());
    write_workshop_test_manifest(root.path(), "100/Excluded.json", "Excluded");
    let link = PathBuf::from(&config.game.mod_loadout.settings_file);
    let target = root.path().join("store/kept.save");
    fs::create_dir_all(target.parent().unwrap()).unwrap();
    fs::rename(&link, &target).unwrap();
    std::os::unix::fs::symlink(&target, &link).unwrap();
    let original = compact_settings_bytes(&target);

    let plan = resolve_launch_mod_loadout_plan(&config, &[]);
    let mut prepared = prepare_launch_mod_loadout(&config, &layout, &plan, "test", false).unwrap();
    assert_eq!(fs::read_link(&link).unwrap(), target);
    assert!(enabled_mods(&target).contains(&("Excluded".to_string(), false)));

    restore_prepared_mod_loadout(&mut prepared, "test");
    assert_eq!(fs::read_link(&link).unwrap(), target);
    assert_eq!(fs::read(&target).unwrap(), original);
    let report = launch_mod_loadout_json(&plan, prepared.as_ref(), Value::Null, None);
    assert_eq!(report["settingsFile"], link.display().to_string());
}

#[cfg(unix)]
#[test]
fn launch_discovered_aliases_of_one_settings_file_are_backed_up_and_rewritten_once() {
    let root = tempfile::tempdir().unwrap();
    let (mut config, layout, _) = workshop_loadout_test_install(root.path());
    write_workshop_test_manifest(root.path(), "100/Excluded.json", "Excluded");
    let user_dir = root.path().join("user");
    let alias = user_dir.join("SlayTheSpire2/default/1/settings.save");
    let target = user_dir.join("SlayTheSpire2/steam/1/settings.save");
    write_settings_save(&target, &[("spirectlbridge", true, "mods_directory")]);
    fs::create_dir_all(alias.parent().unwrap()).unwrap();
    std::os::unix::fs::symlink(&target, &alias).unwrap();
    config.game.user_dir = Some(user_dir.display().to_string());
    config.game.mod_loadout.settings_file = "auto".to_string();
    let original = compact_settings_bytes(&target);

    let plan = resolve_launch_mod_loadout_plan(&config, &[]);
    let mut prepared = prepare_launch_mod_loadout(&config, &layout, &plan, "test", false).unwrap();
    let report = launch_mod_loadout_json(&plan, prepared.as_ref(), Value::Null, None);
    let files = report["settingsFiles"].as_array().unwrap();
    assert_eq!(files.len(), 1);
    // The path discovery found, not what it points at.
    assert_eq!(files[0]["path"], alias.display().to_string());
    let backups = [&alias, &target]
        .into_iter()
        .flat_map(|path| fs::read_dir(path.parent().unwrap()).unwrap())
        .filter(|entry| {
            let name = entry.as_ref().unwrap().file_name();
            name.to_string_lossy().contains("spirectl-backup")
        })
        .count();
    assert_eq!(backups, 1);

    restore_prepared_mod_loadout(&mut prepared, "test");
    assert_eq!(fs::read_link(&alias).unwrap(), target);
    assert_eq!(fs::read(&target).unwrap(), original);

    // The bridge install discovers the same single file.
    let installed =
        update_bridge_mod_load_order(&config, "test", &layout, None, false, false, None).unwrap();
    assert_eq!(installed["settingsFiles"].as_array().unwrap().len(), 1);
}

/// An allowlist launch in a disposable user dir holding only `default/1`.
struct ClientProfileRig {
    _root: tempfile::TempDir,
    config: AppConfig,
    layout: ResolvedLiveBridgeLayout,
    data: PathBuf,
}

impl ClientProfileRig {
    fn new() -> Self {
        let root = tempfile::tempdir().unwrap();
        let (mut config, layout, _) = workshop_loadout_test_install(root.path());
        write_workshop_test_manifest(root.path(), "100/Excluded.json", "Excluded");
        let user_dir = root.path().join("user");
        config.game.user_dir = Some(user_dir.display().to_string());
        config.game.mod_loadout.settings_file = "auto".to_string();
        let rig = Self {
            _root: root,
            config,
            layout,
            data: user_dir.join("SlayTheSpire2"),
        };
        write_settings_save(
            &rig.profile(1),
            &[("spirectlbridge", true, "mods_directory")],
        );
        rig
    }

    fn profile(&self, client: u64) -> PathBuf {
        self.data.join(format!("default/{client}/settings.save"))
    }

    fn prepare(
        &self,
        launch_args: &[&str],
    ) -> (
        LaunchModLoadoutPlan,
        Result<Option<PreparedModLoadout>, AppError>,
    ) {
        let launch_args = launch_args
            .iter()
            .map(|arg| arg.to_string())
            .collect::<Vec<_>>();
        let plan = resolve_launch_mod_loadout_plan(&self.config, &launch_args);
        let prepared = prepare_launch_mod_loadout(&self.config, &self.layout, &plan, "test", false);
        (plan, prepared)
    }
}

fn enabled_mods(path: &Path) -> Vec<(String, bool)> {
    let mut settings = read_settings_save_json(path, "test").unwrap();
    read_mod_entries_from_settings(&mut settings, "test", path)
        .unwrap()
        .into_iter()
        .map(|entry| (entry.id, entry.enabled))
        .collect()
}

#[test]
fn launch_client_id_reads_both_forms_and_ignores_non_numbers() {
    for (args, expected) in [
        (&["-clientId", "1001"][..], Some(1001)),
        (&["-clientId=2"], Some(2)),
        (&["-clientId", "2", "-clientId=3"], Some(3)),
        (&["-clientId", "2", "-clientId=abc"], Some(2)),
        (&["-clientId", "abc"], None),
        (&["-clientId"], None),
        (&["-clientIdentity=4"], None),
        (&[], None),
    ] {
        let args = args.iter().map(|arg| arg.to_string()).collect::<Vec<_>>();
        assert_eq!(launch_client_id(&args), expected, "{args:?}");
    }

    let mut config = AppConfig::default();
    config.game.launch_args = vec!["-clientId".to_string()];
    let plan = resolve_launch_mod_loadout_plan(&config, &["7".to_string()]);
    assert_eq!(plan.client_id, Some(7));
}

#[test]
fn launch_client_profile_is_created_from_the_default_profile_and_removed_again() {
    let rig = ClientProfileRig::new();
    // Sorts after `default/1` and carries a setting that must not be the one copied.
    write_settings_save(
        &rig.data.join("steam/9/settings.save"),
        &[("spirectlbridge", false, "mods_directory")],
    );
    let mut template = read_settings_save_json(&rig.profile(1), "test").unwrap();
    template["language"] = json!("from-default-1");
    fs::write(rig.profile(1), template.to_string()).unwrap();

    let (plan, prepared) = rig.prepare(&["-clientId", "1001"]);
    let mut prepared = prepared.unwrap();
    let client = rig.profile(1001);
    assert_eq!(enabled_mods(&client), enabled_mods(&rig.profile(1)));
    assert!(enabled_mods(&client).contains(&("Excluded".to_string(), false)));
    assert_eq!(
        read_settings_save_json(&client, "test").unwrap()["language"],
        "from-default-1"
    );

    let restore = restore_prepared_mod_loadout(&mut prepared, "test");
    assert!(!client.exists());
    let report = launch_mod_loadout_json(&plan, prepared.as_ref(), restore, None);
    assert_eq!(report["clientProfile"]["clientId"], 1001);
    assert_eq!(report["clientProfile"]["covered"], true);
    let file = &report["settingsFiles"][2];
    assert_eq!(file["path"], client.display().to_string());
    assert_eq!(file["created"], true);
    assert_eq!(file["backupPath"], Value::Null);
    assert_eq!(file["restore"]["status"], "removed");
}

#[test]
fn launch_persistent_loadout_keeps_a_created_client_profile() {
    let mut rig = ClientProfileRig::new();
    rig.config.game.mod_loadout.temporary = false;
    let (_, prepared) = rig.prepare(&["-clientId=2"]);
    let mut prepared = prepared.unwrap();
    restore_prepared_mod_loadout(&mut prepared, "test");
    let scheduled = schedule_prepared_mod_loadout_post_exit_restore(&mut prepared, 0);
    assert_eq!(scheduled["status"], "not_requested");
    assert!(rig.profile(2).is_file());
}

#[test]
fn launch_existing_client_profile_gets_the_loadout_and_its_bytes_back() {
    // With a mod list, and as a client that started without the file saves it.
    for contents in [
        r#"{"language":"kept","mod_settings":{"mod_list":[{"id":"Excluded","is_enabled":true,"source":"steam_workshop"}]}}"#,
        r#"{"language":"kept","mod_settings":null}"#,
    ] {
        let rig = ClientProfileRig::new();
        let client = rig.profile(2);
        fs::create_dir_all(client.parent().unwrap()).unwrap();
        fs::write(&client, contents).unwrap();

        let (plan, prepared) = rig.prepare(&["-clientId", "2"]);
        let mut prepared = prepared.unwrap();
        let mods = enabled_mods(&client);
        assert!(
            mods.contains(&("spirectlbridge".to_string(), true)),
            "{mods:?}"
        );
        assert!(mods.contains(&("Excluded".to_string(), false)), "{mods:?}");
        assert_eq!(
            read_settings_save_json(&client, "test").unwrap()["language"],
            "kept"
        );

        restore_prepared_mod_loadout(&mut prepared, "test");
        assert_eq!(fs::read_to_string(&client).unwrap(), contents);
        let report = launch_mod_loadout_json(&plan, prepared.as_ref(), Value::Null, None);
        assert_eq!(report["clientProfile"]["covered"], true);
        assert!(
            report["settingsFiles"]
                .as_array()
                .unwrap()
                .iter()
                .all(|file| file["created"] == false)
        );
    }
}

#[test]
fn launch_explicit_settings_file_leaves_the_client_profile_alone() {
    let mut rig = ClientProfileRig::new();
    rig.config.game.mod_loadout.settings_file = rig.profile(1).display().to_string();

    let (plan, prepared) = rig.prepare(&["-clientId", "2"]);
    let prepared = prepared.unwrap();
    assert!(!rig.profile(2).exists());
    let report = launch_mod_loadout_json(&plan, prepared.as_ref(), Value::Null, None);
    assert_eq!(report["settingsFiles"].as_array().unwrap().len(), 1);
    assert_eq!(report["clientProfile"]["covered"], false);
    assert_eq!(report["clientProfile"]["reason"], "explicit_settings_file");

    // Naming the client's own file covers it.
    let (plan, prepared) = rig.prepare(&["-clientId", "1"]);
    let report = launch_mod_loadout_json(&plan, prepared.unwrap().as_ref(), Value::Null, None);
    assert_eq!(report["clientProfile"]["covered"], true);
    assert_eq!(report["clientProfile"]["reason"], Value::Null);
}

#[test]
fn launch_without_client_id_adds_no_profile() {
    let rig = ClientProfileRig::new();
    let (plan, prepared) = rig.prepare(&["-clientId", "host"]);
    let prepared = prepared.unwrap();
    assert_eq!(fs::read_dir(rig.data.join("default")).unwrap().count(), 1);
    let report = launch_mod_loadout_json(&plan, prepared.as_ref(), Value::Null, None);
    assert_eq!(report["settingsFiles"].as_array().unwrap().len(), 1);
    assert_eq!(report.get("clientProfile"), None);
}

#[test]
fn launch_client_profile_preparation_failure_rolls_every_profile_back() {
    let rig = ClientProfileRig::new();
    let client = rig.profile(2);
    // A directory where the temporary file goes makes the client profile's write fail.
    fs::create_dir_all(client.with_file_name(format!("settings.save.tmp-{}", std::process::id())))
        .unwrap();
    let original = fs::read(rig.profile(1)).unwrap();

    let (_, prepared) = rig.prepare(&["-clientId", "2"]);
    let error = prepared.unwrap_err();
    assert!(!client.exists());
    assert_eq!(fs::read(rig.profile(1)).unwrap(), original);
    let restores = &error.payload["modLoadoutRestore"]["settingsFiles"];
    assert_eq!(restores[0]["status"], "restored");
    assert_eq!(restores[1]["status"], "removed");
}

/// Schedules the exit watchers for a stand-in game, writes `path` as the game would while shutting
/// down, then ends it and waits for the watchers.
#[cfg(any(target_os = "linux", target_os = "macos"))]
fn rewrite_at_shutdown(prepared: &mut Option<PreparedModLoadout>, path: &Path) -> Value {
    unsafe extern "C" {
        fn waitpid(pid: i32, status: *mut i32, options: i32) -> i32;
    }
    let mut game = Command::new("sleep").arg("30").spawn().unwrap();
    let scheduled = schedule_prepared_mod_loadout_post_exit_restore(prepared, game.id());
    fs::write(path, "shutdown settings").unwrap();
    // One file is reported bare, several under `settingsFiles`.
    let files = scheduled["settingsFiles"]
        .as_array()
        .cloned()
        .unwrap_or_else(|| vec![scheduled.clone()]);
    let watchers = files
        .iter()
        .filter(|file| file["status"] == "scheduled")
        .map(|file| file["watcherPid"].as_u64().unwrap() as i32)
        .collect::<Vec<_>>();
    assert!(!watchers.is_empty(), "{scheduled}");
    assert_eq!(fs::read_to_string(path).unwrap(), "shutdown settings");

    game.kill().unwrap();
    game.wait().unwrap();
    for watcher in watchers {
        let mut status = 0;
        assert_eq!(unsafe { waitpid(watcher, &mut status, 0) }, watcher);
        assert_eq!(status, 0);
    }
    files
        .into_iter()
        .find(|file| file["settingsFile"] == path.display().to_string())
        .expect("a report for the rewritten file")
}

/// A client profile that already matches the allowlist is still put back: the game writes it.
#[cfg(any(target_os = "linux", target_os = "macos"))]
#[test]
fn launch_matching_client_profile_is_put_back_after_attach_and_after_exit() {
    // Client 1 reads the profile the loadout copies; client 2 has its own.
    for client in [1, 2] {
        let mut rig = ClientProfileRig::new();
        let id = client.to_string();
        rig.config.game.mod_loadout.temporary = false;
        rig.prepare(&["-clientId", &id]).1.unwrap();
        rig.config.game.mod_loadout.temporary = true;
        // The same settings in bytes of their own.
        let path = rig.profile(client);
        let settings = read_settings_save_json(&path, "test").unwrap();
        let original = serde_json::to_vec(&settings).unwrap();
        fs::write(&path, &original).unwrap();

        let (plan, prepared) = rig.prepare(&["-clientId", &id]);
        let mut prepared = prepared.unwrap();
        fs::write(&path, "startup settings").unwrap();
        let restore = restore_prepared_mod_loadout(&mut prepared, "test");
        assert_eq!(fs::read(&path).unwrap(), original, "client {client}");

        let post_exit = rewrite_at_shutdown(&mut prepared, &path);
        assert_eq!(fs::read(&path).unwrap(), original, "client {client}");
        assert_eq!(post_exit["action"], "restore", "{post_exit}");

        let report = launch_mod_loadout_json(&plan, prepared.as_ref(), restore, None);
        assert_eq!(report["changed"], false);
        for file in report["settingsFiles"].as_array().unwrap() {
            assert_eq!(file["changed"], false, "{file}");
            let is_client = file["path"] == path.display().to_string();
            assert_eq!(file["backupPath"].is_string(), is_client, "{file}");
            // Nothing to put back where nothing was backed up.
            let status = if is_client { "scheduled" } else { "not_needed" };
            assert_eq!(file["postExitRestore"]["status"], status, "{file}");
        }
    }
}

/// Discovery skips a profile saved without a mod list, so only the client profile pass covers it.
#[cfg(any(target_os = "linux", target_os = "macos"))]
#[test]
fn launch_client_profile_without_a_mod_list_is_restored_on_the_exit_event() {
    let rig = ClientProfileRig::new();
    let client = rig.profile(2);
    fs::create_dir_all(client.parent().unwrap()).unwrap();
    let original = r#"{"language":"kept","mod_settings":null}"#;
    fs::write(&client, original).unwrap();
    let (_, prepared) = rig.prepare(&["-clientId", "2"]);
    let mut prepared = prepared.unwrap();
    restore_prepared_mod_loadout(&mut prepared, "test");

    let post_exit = rewrite_at_shutdown(&mut prepared, &client);
    assert_eq!(fs::read_to_string(&client).unwrap(), original);
    assert_eq!(post_exit["action"], "restore", "{post_exit}");
}

/// Both exit actions: the event-driven removal of a created file and the restore of an existing one.
#[cfg(any(target_os = "linux", target_os = "macos"))]
#[test]
fn launch_client_profile_rewritten_at_shutdown_is_cleaned_up_after_exit() {
    for existing in [false, true] {
        let rig = ClientProfileRig::new();
        let client = rig.profile(2);
        if existing {
            write_settings_save(&client, &[("spirectlbridge", true, "mods_directory")]);
        }
        let original = fs::read(&client).ok();
        let (_, prepared) = rig.prepare(&["-clientId", "2"]);
        let mut prepared = prepared.unwrap();
        restore_prepared_mod_loadout(&mut prepared, "test");

        rewrite_at_shutdown(&mut prepared, &client);
        assert_eq!(fs::read(&client).ok(), original, "existing: {existing}");
    }
}

/// The watcher acts only once every watched process has exited, one already gone among them.
#[cfg(any(target_os = "linux", target_os = "macos"))]
#[test]
fn launch_exit_watcher_waits_for_every_watched_process() {
    unsafe extern "C" {
        fn waitpid(pid: i32, status: *mut i32, options: i32) -> i32;
    }
    const WNOHANG: i32 = 1;

    let rig = ClientProfileRig::new();
    let client = rig.profile(2);
    let (_, prepared) = rig.prepare(&["-clientId", "2"]);
    let mut prepared = prepared.unwrap();
    restore_prepared_mod_loadout(&mut prepared, "test");

    let mut gone = Command::new("true").spawn().unwrap();
    gone.wait().unwrap();
    let mut first = Command::new("sleep").arg("30").spawn().unwrap();
    let mut second = Command::new("sleep").arg("30").spawn().unwrap();
    prepared.as_mut().unwrap().wrapped_game = Some(Ok(vec![gone.id(), first.id(), second.id()]));
    fs::write(&client, "shutdown settings").unwrap();
    let scheduled = schedule_prepared_mod_loadout_post_exit_restore(&mut prepared, gone.id());
    // The client profile and the one it was copied from each have a watcher.
    let watchers = scheduled["settingsFiles"]
        .as_array()
        .unwrap()
        .iter()
        .map(|file| file["watcherPid"].as_u64().expect("watcher pid") as i32)
        .collect::<Vec<_>>();
    assert_eq!(watchers.len(), 2, "{scheduled}");

    first.kill().unwrap();
    first.wait().unwrap();
    // Time for a watcher that wrongly stops at one exit to do so.
    thread::sleep(Duration::from_millis(200));
    let mut status = 0;
    for &watcher in &watchers {
        assert_eq!(unsafe { waitpid(watcher, &mut status, WNOHANG) }, 0);
    }
    assert_eq!(fs::read_to_string(&client).unwrap(), "shutdown settings");

    second.kill().unwrap();
    second.wait().unwrap();
    for watcher in watchers {
        assert_eq!(unsafe { waitpid(watcher, &mut status, 0) }, watcher);
        assert_eq!(status, 0);
    }
    // The launch created this profile, so the exit removes it.
    assert!(!client.exists());
}

#[test]
fn launch_allowlist_validates_all_profiles_before_writing() {
    let root = tempfile::tempdir().unwrap();
    let (mut config, layout, _) = workshop_loadout_test_install(root.path());
    let user_dir = root.path().join("user");
    let first = user_dir.join("SlayTheSpire2/default/1/settings.save");
    let second = user_dir.join("SlayTheSpire2/steam/1/settings.save");
    write_settings_save(&first, &[("OnlyInDefault", false, "steam_workshop")]);
    write_settings_save(&second, &[("spirectlbridge", true, "mods_directory")]);
    config.game.user_dir = Some(user_dir.display().to_string());
    config.game.mod_loadout.settings_file = "auto".to_string();
    config.game.mod_loadout.enabled = Some(vec!["OnlyInDefault".to_string()]);
    let original = fs::read(&first).unwrap();
    let plan = resolve_launch_mod_loadout_plan(&config, &[]);
    let error = prepare_launch_mod_loadout(&config, &layout, &plan, "test", false).unwrap_err();
    assert_eq!(error.payload["error"]["code"], "unknown_mod_loadout_id");
    assert_eq!(fs::read(&first).unwrap(), original);
    assert_eq!(fs::read_dir(first.parent().unwrap()).unwrap().count(), 1);
}

#[cfg(target_os = "linux")]
#[test]
fn launch_allowlist_reports_user_dir_seed_copy_and_existing_profile_skip() {
    for existing in [false, true] {
        let root = tempfile::tempdir().unwrap();
        let (mut config, layout, _) = workshop_loadout_test_install(root.path());
        let host = root.path().join("host");
        let user_dir = root.path().join("user");
        write_settings_save(
            &host.join("SlayTheSpire2/steam/1/settings.save"),
            &[("spirectlbridge", true, "mods_directory")],
        );
        if existing {
            write_settings_save(
                &user_dir.join("SlayTheSpire2/steam/2/settings.save"),
                &[("spirectlbridge", true, "mods_directory")],
            );
        }
        config.game.user_dir = Some(user_dir.display().to_string());
        config.game.mod_loadout.settings_file = "auto".to_string();
        let plan = resolve_launch_mod_loadout_plan(&config, &[]);
        let prepared = with_xdg_data_home(&host, || {
            prepare_launch_mod_loadout(&config, &layout, &plan, "test", false)
        })
        .unwrap();
        let report = launch_mod_loadout_json(&plan, prepared.as_ref(), Value::Null, None);
        if existing {
            assert_eq!(report["seededSettings"]["reason"], "existing_profile");
            assert_eq!(report["seededSettings"]["fileCount"], 0);
            assert!(!user_dir.join("SlayTheSpire2/steam/1").exists());
        } else {
            assert_eq!(report["seededSettings"]["fileCount"], 1);
            assert!(user_dir.join("SlayTheSpire2/.spirectl-seeded").is_file());
        }
    }
}

#[cfg(target_os = "linux")]
#[test]
fn launch_auto_install_preserves_seed_copy_before_allowlist_discovery() {
    for (auto_install, existing) in [(true, false), (true, true), (false, false), (false, true)] {
        let root = tempfile::tempdir().unwrap();
        let (mut config, layout, _) = workshop_loadout_test_install(root.path());
        let host = root.path().join("host");
        let user_dir = root.path().join("user");
        let host_settings = host.join("SlayTheSpire2/steam/1/settings.save");
        if auto_install {
            fs::create_dir_all(host_settings.parent().unwrap()).unwrap();
            fs::write(&host_settings, "{}\n").unwrap();
        } else {
            write_settings_save(
                &host_settings,
                &[("spirectlbridge", true, "mods_directory")],
            );
        }
        if existing {
            write_settings_save(
                &user_dir.join("SlayTheSpire2/steam/2/settings.save"),
                &[("spirectlbridge", true, "mods_directory")],
            );
        }
        config.game.user_dir = Some(user_dir.display().to_string());
        config.game.mod_loadout.settings_file = "auto".to_string();
        let plan = resolve_launch_mod_loadout_plan(&config, &[]);
        let origin = crate::ConfigOrigin {
            uses_default_stack: true,
            base_dir: root.path().to_path_buf(),
            config_dir: root.path().to_path_buf(),
            local_config_path: root.path().join("sts2.local.yaml"),
            config_dir_source: crate::ConfigDirSource::CurrentDir,
        };
        let provenance = crate::ConfigProvenance::default();
        let context = AppContext {
            config: &config,
            config_origin: &origin,
            config_provenance: &provenance,
            json_output: true,
            mode: crate::Mode::Normal,
            instance: None,
        };
        let (bridge_auto_install, prepared) = with_xdg_data_home(&host, || {
            let bridge_auto_install = if auto_install {
                // Exercise the settings pass used by deploy_bridge without building a bridge.
                Some(json!({
                    "installed": true,
                    "reason": "not_installed",
                    "version": expected_bridge_semver("test").unwrap(),
                    "modLoadOrder": update_bridge_mod_load_order(
                        &config, "test", &layout, None, false, false,
                        None,
                    ).unwrap(),
                }))
            } else {
                fs::remove_file(layout.mod_dir.join("bridge.json")).unwrap();
                for name in [
                    "spirectlbridge.dll",
                    "Spirectl.BridgeMod.Sts2Host.dll",
                    "Spirectl.BridgeMod.dll",
                ] {
                    fs::write(layout.mod_dir.join(name), []).unwrap();
                }
                fs::write(
                    layout.mod_dir.join(BRIDGE_MANIFEST_NAME),
                    json!({
                        "id": DEPLOYED_MOD_DIR_NAME,
                        "version": expected_bridge_semver("test").unwrap(),
                    })
                    .to_string(),
                )
                .unwrap();
                ensure_launch_bridge_layout(context, &layout, "test", false).unwrap()
            };
            let prepared =
                prepare_launch_mod_loadout(&config, &layout, &plan, "test", false).unwrap();
            (bridge_auto_install, prepared)
        });
        let mod_loadout = launch_mod_loadout_json(
            &plan,
            prepared.as_ref(),
            Value::Null,
            bridge_auto_install.as_ref(),
        );
        let result = compact_game_launch_json(json!({
            "bridgeAutoInstall": bridge_auto_install,
            "modLoadout": mod_loadout,
        }));
        if auto_install {
            assert_eq!(result["bridgeAutoInstall"]["installed"], true);
            let install_settings = &result["bridgeAutoInstall"]["modLoadOrder"];
            assert_eq!(
                result["modLoadout"]["seededSettings"],
                install_settings["seededSettings"]
            );
            if !existing {
                assert!(
                    install_settings["seededSettings"]["fileCount"]
                        .as_u64()
                        .unwrap()
                        > 0
                );
                assert_eq!(install_settings["settingsFiles"][0]["modListCreated"], true);
                assert_eq!(
                    install_settings["settingsFiles"][0]["modsEnabledChanged"],
                    true
                );
                assert_eq!(
                    prepared.as_ref().unwrap().seeded_settings.as_ref().unwrap()["reason"],
                    "existing_profile"
                );
            }
        } else {
            assert!(result["bridgeAutoInstall"].is_null());
        }
        let seeded = &result["modLoadout"]["seededSettings"];
        if existing {
            assert_eq!(seeded["reason"], "existing_profile");
            assert_eq!(seeded["fileCount"], 0);
        } else {
            assert!(seeded["fileCount"].as_u64().unwrap() > 0);
            assert!(seeded.get("reason").is_none());
        }
    }
}

#[test]
fn launch_reused_and_compact_reports_preserve_auto_install() {
    let root = tempfile::tempdir().unwrap();
    let (config, layout, _) = workshop_loadout_test_install(root.path());
    let plan = resolve_launch_mod_loadout_plan(&config, &[]);
    let launch = LaunchCommand {
        game_executable: layout.game_path.join("game"),
        game_args: Vec::new(),
        wrapper_command: None,
        wrapper_args: Vec::new(),
        spawn_command: "game".to_string(),
        spawn_args: Vec::new(),
        working_dir: layout.game_path.clone(),
        env: Vec::new(),
    };
    // A retry may reuse the bridge installed by its first attempt.
    for bridge_auto_install in [None, Some(json!({"installed": true, "modLoadOrder": {}}))] {
        let result = game_launch_reused_json(
            &layout,
            &launch,
            &plan,
            &[],
            Value::Null,
            Value::Null,
            bridge_auto_install.as_ref(),
        );
        let expected = bridge_auto_install.unwrap_or(Value::Null);
        assert_eq!(result["bridgeAutoInstall"], expected);
        assert_eq!(
            compact_game_launch_json(result)["bridgeAutoInstall"],
            expected
        );
    }
}

#[test]
fn failed_launch_keeps_the_bridge_auto_install_report() {
    let report = json!({"installed": true, "modLoadOrder": {"seededSettings": {"fileCount": 3}}});
    let mut error = AppError {
        exit_code: 3,
        payload: json!({"error": {"code": "unknown_mod_loadout_id"}}),
    };
    attach_bridge_auto_install_to_error(&mut error, Some(&report));
    assert_eq!(error.payload["bridgeAutoInstall"], report);
    assert_eq!(error.payload["error"]["code"], "unknown_mod_loadout_id");

    let mut untouched = AppError {
        exit_code: 3,
        payload: json!({"error": {"code": "launch_timeout"}}),
    };
    attach_bridge_auto_install_to_error(&mut untouched, None);
    attach_bridge_auto_install_to_error(&mut untouched, Some(&Value::Null));
    assert!(untouched.payload.get("bridgeAutoInstall").is_none());
}

#[cfg(target_os = "linux")]
#[test]
fn mods_settings_reports_user_dir_seed_copy_and_existing_profile_skip() {
    for existing in [false, true] {
        let root = tempfile::tempdir().unwrap();
        let host = root.path().join("host");
        let user_dir = root.path().join("user");
        write_settings_save(
            &host.join("SlayTheSpire2/steam/1/settings.save"),
            &[("spirectlbridge", true, "mods_directory")],
        );
        if existing {
            write_settings_save(
                &user_dir.join("SlayTheSpire2/steam/2/settings.save"),
                &[("spirectlbridge", true, "mods_directory")],
            );
        }
        let mut config = AppConfig::default();
        config.game.user_dir = Some(user_dir.display().to_string());
        let origin = crate::ConfigOrigin {
            uses_default_stack: true,
            base_dir: root.path().to_path_buf(),
            config_dir: root.path().to_path_buf(),
            local_config_path: root.path().join("sts2.local.yaml"),
            config_dir_source: crate::ConfigDirSource::CurrentDir,
        };
        let provenance = crate::ConfigProvenance::default();
        let context = AppContext {
            config: &config,
            config_origin: &origin,
            config_provenance: &provenance,
            json_output: true,
            mode: crate::Mode::Normal,
            instance: None,
        };
        let report = with_xdg_data_home(&host, || {
            execute_game_mods_settings_json(
                GameModsSettingsArgs {
                    settings_file: None,
                },
                context,
            )
        })
        .unwrap();
        if existing {
            assert_eq!(report["seededSettings"]["reason"], "existing_profile");
            assert_eq!(report["seededSettings"]["fileCount"], 0);
        } else {
            assert_eq!(report["seededSettings"]["fileCount"], 1);
        }
        // Explicit --settings-file bypasses discovery and seeding.
        let explicit = execute_game_mods_settings_json(
            GameModsSettingsArgs {
                settings_file: Some(PathBuf::from(report["settingsFile"].as_str().unwrap())),
            },
            context,
        )
        .unwrap();
        assert!(explicit["seededSettings"].is_null());
    }
}

#[test]
fn workshop_allowlist_keeps_requested_workshop_mod_enabled() {
    let root = tempfile::tempdir().unwrap();
    let (mut config, layout, settings_path) = workshop_loadout_test_install(root.path());
    write_workshop_test_manifest(root.path(), "100/Allowed.json", "Allowed");
    config
        .game
        .mod_loadout
        .enabled
        .as_mut()
        .unwrap()
        .push("Allowed".to_string());
    let plan = resolve_launch_mod_loadout_plan(&config, &[]);
    let prepared = prepare_launch_mod_loadout(&config, &layout, &plan, "test", false).unwrap();
    let settings = read_settings_save_json(&settings_path, "test").unwrap();
    assert_eq!(
        settings["mod_settings"]["mod_list"][1],
        json!({
            "id": "Allowed", "is_enabled": true, "source": "steam_workshop"
        })
    );
    let report = launch_mod_loadout_json(&plan, prepared.as_ref(), Value::Null, None);
    assert_eq!(report["workshopModsDisabled"], json!([]));
    assert_eq!(
        report["effectiveEnabledIds"],
        json!(["spirectlbridge", "Allowed"])
    );
}

#[test]
fn workshop_allowlist_does_not_duplicate_or_replace_listed_mods() {
    let root = tempfile::tempdir().unwrap();
    let (config, layout, settings_path) = workshop_loadout_test_install(root.path());
    write_workshop_test_manifest(root.path(), "100/Listed.json", "Listed");
    write_settings_save(
        &settings_path,
        &[
            ("spirectlbridge", true, "mods_directory"),
            ("Listed", false, "steam_workshop"),
        ],
    );
    let original = fs::read(&settings_path).unwrap();
    let plan = resolve_launch_mod_loadout_plan(&config, &[]);
    let prepared = prepare_launch_mod_loadout(&config, &layout, &plan, "test", false).unwrap();
    let report = launch_mod_loadout_json(&plan, prepared.as_ref(), Value::Null, None);
    assert_eq!(report["workshopModsDisabled"], json!([]));
    assert_eq!(report["changed"], false);
    assert!(report["backupPath"].is_null());
    assert_eq!(fs::read(&settings_path).unwrap(), original);
}

#[test]
fn workshop_allowlist_missing_workshop_directory_is_a_noop() {
    let root = tempfile::tempdir().unwrap();
    let (config, layout, settings_path) = workshop_loadout_test_install(root.path());
    let original = fs::read(&settings_path).unwrap();
    let plan = resolve_launch_mod_loadout_plan(&config, &[]);
    let prepared = prepare_launch_mod_loadout(&config, &layout, &plan, "test", false).unwrap();
    let report = launch_mod_loadout_json(&plan, prepared.as_ref(), Value::Null, None);
    assert_eq!(report["workshopModsDisabled"], json!([]));
    assert_eq!(report["changed"], false);
    assert_eq!(fs::read(&settings_path).unwrap(), original);
}

#[test]
fn resolve_mod_settings_file_auto_finds_single_mod_capable_profile_without_hardcoded_id() {
    let home = tempfile::tempdir().expect("home");

    let (resolved, settings_path) = with_user_data_root(home.path(), |data_root| {
        let profiles = data_root.join("SlayTheSpire2/steam");
        let settings_path = profiles.join("123456789/settings.save");
        write_settings_save(&settings_path, &[("BaseLib", true, "workshop")]);
        fs::create_dir_all(profiles.join("987654321")).expect("non-mod profile dir");
        fs::write(profiles.join("987654321/settings.save"), "{}").expect("write non-mod settings");

        let resolved =
            resolve_mod_settings_file(&AppConfig::default(), None, "game mods settings", false);
        (resolved, settings_path)
    });

    assert_eq!(resolved.expect("resolve settings file").path, settings_path);
}

#[test]
fn resolve_mod_settings_file_auto_reports_ambiguity_for_multiple_mod_capable_profiles() {
    let home = tempfile::tempdir().expect("home");

    let (resolved, first, second) = with_user_data_root(home.path(), |data_root| {
        let profiles = data_root.join("SlayTheSpire2").join("steam");
        let first = profiles.join("111").join("settings.save");
        let second = profiles.join("222").join("settings.save");
        write_settings_save(&first, &[("BaseLib", true, "workshop")]);
        write_settings_save(&second, &[("godotexplorer", false, "mods_directory")]);

        let resolved =
            resolve_mod_settings_file(&AppConfig::default(), None, "game mods settings", false);
        (resolved, first, second)
    });

    let error = resolved.expect_err("multiple mod-capable settings files should fail");
    assert_eq!(error.payload["error"]["code"], "settings_save_ambiguous");
    assert_eq!(
        error.payload["error"]["candidates"],
        json!([first.display().to_string(), second.display().to_string()])
    );
}

#[cfg(unix)]
#[test]
fn launch_process_json_reports_exit_code() {
    let status = Command::new("sh")
        .arg("-c")
        .arg("exit 7")
        .status()
        .expect("exit status");

    let payload = launch_process_json(99, Some(&status));

    assert_eq!(payload["pid"], 99);
    assert_eq!(payload["alive"], false);
    assert_eq!(payload["exited"], true);
    assert_eq!(payload["exitCode"], 7);
}

#[cfg(unix)]
fn write_test_script(dir: &Path, name: &str, contents: &str) -> PathBuf {
    let path = dir.join(name);
    fs::write(&path, contents).expect("write script");
    let mut permissions = fs::metadata(&path).expect("metadata").permissions();
    permissions.set_mode(0o755);
    fs::set_permissions(&path, permissions).expect("chmod");
    path
}

#[cfg(target_os = "linux")]
fn spawn_test_launcher(path: &Path) -> std::process::Child {
    for _ in 0..20 {
        match Command::new(path).arg("30").spawn() {
            Ok(child) => return child,
            Err(error) if error.raw_os_error() == Some(26) => {
                thread::sleep(Duration::from_millis(10));
            }
            Err(error) => panic!("spawn launcher: {error}"),
        }
    }
    Command::new(path)
        .arg("30")
        .spawn()
        .expect("spawn launcher")
}

#[test]
fn resolve_launch_command_keeps_wrapper_separate_from_game_executable() {
    without_agent_host_launch(|| {
        let dir = tempfile::tempdir().expect("temp dir");
        let game_executable = dir.path().join("fake-sts2");
        fs::write(&game_executable, []).expect("write executable");
        let layout = ResolvedLiveBridgeLayout {
            game_path: dir.path().to_path_buf(),
            assemblies_dir: dir.path().join("assemblies"),
            mods_dir: dir.path().join("mods"),
            mod_dir: dir.path().join("mods/spirectlbridge"),
            endpoint: LiveBridgeEndpoint::UnixSocket(
                dir.path()
                    .join("bridge.sock")
                    .to_string_lossy()
                    .into_owned(),
            ),
            used_discovered_game_path: false,
            derived_assemblies_dir_from_game_path: false,
        };
        let config = AppConfig {
            game: crate::GameConfig {
                path: dir.path().to_string_lossy().into_owned(),
                launch_wrapper: vec!["xvfb-run".to_string(), "-a".to_string()],
                launch_executable: Some(game_executable.to_string_lossy().into_owned()),
                launch_args: vec!["--configured".to_string()],
                ..crate::GameConfig::default()
            },
            transport: crate::TransportConfig {
                kind: TransportKind::Ipc,
                ..crate::TransportConfig::default()
            },
            ..AppConfig::default()
        };

        let launch = resolve_launch_command(&config, &layout, &["--extra".to_string()], false)
            .expect("launch command");
        let target = resolve_lifecycle_process_target(&config, &layout, "game kill", None)
            .expect("process target");

        assert_eq!(launch.game_executable, game_executable);
        assert_eq!(
            launch.game_args,
            vec!["--configured".to_string(), "--extra".to_string()]
        );
        assert_eq!(launch.wrapper_command.as_deref(), Some("xvfb-run"));
        assert_eq!(launch.wrapper_args, vec!["-a".to_string()]);
        assert_eq!(launch.spawn_command, "xvfb-run");
        assert_eq!(
            launch.spawn_args,
            [
                "-a".to_string(),
                game_executable.display().to_string(),
                "--configured".to_string(),
                "--extra".to_string()
            ]
        );
        assert_eq!(
            target.launch_executable,
            fs::canonicalize(&game_executable).expect("canonical game executable")
        );
    });
}

#[test]
fn resolve_launch_command_sets_asset_load_guard_env_only_when_enabled() {
    fn launch_env_has_guard(asset_load_guard: bool) -> bool {
        without_agent_host_launch(|| {
            let dir = tempfile::tempdir().expect("temp dir");
            let game_executable = dir.path().join("fake-sts2");
            fs::write(&game_executable, []).expect("write executable");
            let layout = ResolvedLiveBridgeLayout {
                game_path: dir.path().to_path_buf(),
                assemblies_dir: dir.path().join("assemblies"),
                mods_dir: dir.path().join("mods"),
                mod_dir: dir.path().join("mods/spirectlbridge"),
                endpoint: LiveBridgeEndpoint::UnixSocket(
                    dir.path()
                        .join("bridge.sock")
                        .to_string_lossy()
                        .into_owned(),
                ),
                used_discovered_game_path: false,
                derived_assemblies_dir_from_game_path: false,
            };
            let config = AppConfig {
                game: crate::GameConfig {
                    path: dir.path().to_string_lossy().into_owned(),
                    launch_executable: Some(game_executable.to_string_lossy().into_owned()),
                    asset_load_guard,
                    ..crate::GameConfig::default()
                },
                transport: crate::TransportConfig {
                    kind: TransportKind::Ipc,
                    ..crate::TransportConfig::default()
                },
                ..AppConfig::default()
            };

            let launch =
                resolve_launch_command(&config, &layout, &[], false).expect("launch command");
            launch
                .env
                .iter()
                .any(|(key, value)| key == "SPIRECTL_BRIDGE_ASSET_LOAD_GUARD" && value == "1")
        })
    }

    assert!(
        !launch_env_has_guard(false),
        "asset-load guard env var must be absent by default"
    );
    assert!(
        launch_env_has_guard(true),
        "assetLoadGuard: true must set SPIRECTL_BRIDGE_ASSET_LOAD_GUARD=1"
    );
}

#[test]
fn resolve_launch_command_sets_background_throttle_env_from_config_or_flag() {
    fn launch_env_disables_background_throttle(config_key: bool, per_launch_flag: bool) -> bool {
        without_agent_host_launch(|| {
            let dir = tempfile::tempdir().expect("temp dir");
            let game_executable = dir.path().join("fake-sts2");
            fs::write(&game_executable, []).expect("write executable");
            let layout = ResolvedLiveBridgeLayout {
                game_path: dir.path().to_path_buf(),
                assemblies_dir: dir.path().join("assemblies"),
                mods_dir: dir.path().join("mods"),
                mod_dir: dir.path().join("mods/spirectlbridge"),
                endpoint: LiveBridgeEndpoint::UnixSocket(
                    dir.path()
                        .join("bridge.sock")
                        .to_string_lossy()
                        .into_owned(),
                ),
                used_discovered_game_path: false,
                derived_assemblies_dir_from_game_path: false,
            };
            let config = AppConfig {
                game: crate::GameConfig {
                    path: dir.path().to_string_lossy().into_owned(),
                    launch_executable: Some(game_executable.to_string_lossy().into_owned()),
                    disable_background_throttle: config_key,
                    ..crate::GameConfig::default()
                },
                transport: crate::TransportConfig {
                    kind: TransportKind::Ipc,
                    ..crate::TransportConfig::default()
                },
                ..AppConfig::default()
            };

            let launch = resolve_launch_command(&config, &layout, &[], per_launch_flag)
                .expect("launch command");
            launch.env.iter().any(|(key, value)| {
                key == "SPIRECTL_BRIDGE_DISABLE_BACKGROUND_THROTTLE" && value == "1"
            })
        })
    }

    assert!(
        !launch_env_disables_background_throttle(false, false),
        "background-throttle override must stay off by default"
    );
    assert!(
        launch_env_disables_background_throttle(true, false),
        "disableBackgroundThrottle: true must set SPIRECTL_BRIDGE_DISABLE_BACKGROUND_THROTTLE=1"
    );
    assert!(
        launch_env_disables_background_throttle(false, true),
        "--disable-background-throttle must set SPIRECTL_BRIDGE_DISABLE_BACKGROUND_THROTTLE=1"
    );
}

#[test]
fn steam_requirement_basis_detects_steamapps_and_steamworks_files() {
    let dir = tempfile::tempdir().expect("temp dir");
    let game_dir = dir
        .path()
        .join("SteamLibrary/steamapps/common/Slay the Spire 2");
    fs::create_dir_all(&game_dir).expect("game dir");
    fs::write(game_dir.join("libsteam_api.so"), []).expect("steam api marker");

    let basis = steam_requirement_basis(&game_dir);

    assert!(basis.contains(&"steamapps-path".to_string()));
    assert!(basis.contains(&"libsteam_api.so".to_string()));
}

#[test]
fn steam_launch_diagnostic_marks_non_steam_paths_not_applicable() {
    without_agent_host_launch(|| {
        let dir = tempfile::tempdir().expect("temp dir");

        let diagnostic = steam_launch_diagnostic(dir.path());

        assert_eq!(diagnostic["status"], "not_applicable");
        assert_eq!(diagnostic["likelyRequiresSteamClient"], false);
    });
}

#[cfg(target_os = "linux")]
#[test]
fn linux_steam_client_status_detects_steam_process() {
    let dir = tempfile::tempdir().expect("temp dir");
    let process_dir = dir.path().join("1234");
    fs::create_dir_all(&process_dir).expect("process dir");
    fs::write(process_dir.join("comm"), "steam\n").expect("comm");

    let status = detect_steam_client_status_with_proc_root(dir.path());

    assert_eq!(
        status,
        SteamClientStatus {
            running: Some(true),
            detection: "linux_proc_process_match".to_string()
        }
    );
}

#[cfg(target_os = "linux")]
#[test]
fn linux_steam_client_status_reports_missing_process() {
    let dir = tempfile::tempdir().expect("temp dir");
    let process_dir = dir.path().join("1234");
    fs::create_dir_all(&process_dir).expect("process dir");
    fs::write(process_dir.join("comm"), "bash\n").expect("comm");

    let status = detect_steam_client_status_with_proc_root(dir.path());

    assert_eq!(
        status,
        SteamClientStatus {
            running: Some(false),
            detection: "linux_proc_no_process_match".to_string()
        }
    );
}

#[cfg(target_os = "linux")]
#[test]
fn restart_stop_force_kills_process_that_ignores_term() {
    let dir = tempfile::tempdir().expect("temp dir");
    let launcher = dir.path().join("fake-sts2");
    let bash = [Path::new("/usr/bin/bash"), Path::new("/bin/bash")]
        .into_iter()
        .find(|path| path.is_file())
        .expect("bash is required for this test");
    fs::copy(bash, &launcher).expect("copy bash");
    let mut permissions = fs::metadata(&launcher).expect("metadata").permissions();
    permissions.set_mode(0o755);
    fs::set_permissions(&launcher, permissions).expect("chmod");
    wait_until_executable_ready(&launcher).expect("launcher ready");
    let mut child = Command::new(&launcher)
        .arg("-c")
        .arg("trap '' TERM; sleep 30 & wait")
        .spawn()
        .expect("spawn launcher");
    let target = LifecycleProcessTarget {
        launch_executable: fs::canonicalize(&launcher).expect("canonical launcher"),
        instance_user_dir: None,
        ..LifecycleProcessTarget::default()
    };
    (0..20)
        .find(|_| {
            let matches =
                matching_linux_processes(&target, "dev checkpoint resume").expect("processes");
            if matches.iter().any(|process| process.pid == child.id()) {
                true
            } else {
                thread::sleep(Duration::from_millis(25));
                false
            }
        })
        .expect("process match");
    let endpoint = LiveBridgeEndpoint::UnixSocket(
        dir.path()
            .join("missing-bridge.sock")
            .to_string_lossy()
            .into_owned(),
    );

    let payload = execute_restart_stop_for_target(
        &target,
        &endpoint,
        LifecycleWaitArgs {
            timeout_ms: 2_000,
            interval_ms: 25,
            rpc_timeout_ms: 5_000,
        },
        "dev checkpoint resume",
    )
    .expect("restart stop should force-kill term-ignoring process");

    assert_eq!(payload["command"], "dev checkpoint resume");
    assert_eq!(payload["strategy"], "platform-restart");
    assert_eq!(payload["matchedPids"], json!([child.id()]));
    assert_eq!(payload["forcedPids"], json!([child.id()]));
    assert_eq!(payload["remainingPids"], json!([]));
    assert!(payload["success"].as_bool().unwrap());

    let _ = child.wait();
}

#[cfg(target_os = "linux")]
fn wait_until_executable_ready(path: &Path) -> io::Result<()> {
    for _ in 0..20 {
        match Command::new(path).arg("-c").arg(":").status() {
            Ok(_) => return Ok(()),
            Err(error) if error.raw_os_error() == Some(26) => {
                thread::sleep(Duration::from_millis(25));
            }
            Err(error) => return Err(error),
        }
    }

    Command::new(path).arg("-c").arg(":").status().map(|_| ())
}

#[cfg(target_os = "linux")]
#[test]
fn exact_linux_process_detection_matches_launched_executable() {
    let dir = tempfile::tempdir().expect("temp dir");
    let launcher = dir.path().join("fake-sts2");
    fs::copy("/bin/sleep", &launcher).expect("copy sleep");
    let mut permissions = fs::metadata(&launcher).expect("metadata").permissions();
    permissions.set_mode(0o755);
    fs::set_permissions(&launcher, permissions).expect("chmod");
    let mut child = spawn_test_launcher(&launcher);
    let target = LifecycleProcessTarget {
        launch_executable: fs::canonicalize(&launcher).expect("canonical launcher"),
        instance_user_dir: None,
        ..LifecycleProcessTarget::default()
    };

    let matches = (0..20)
        .find_map(|_| {
            let matches = matching_linux_processes(&target, "game close").expect("processes");
            if matches.iter().any(|process| process.pid == child.id()) {
                Some(matches)
            } else {
                thread::sleep(Duration::from_millis(25));
                None
            }
        })
        .expect("script process match");

    assert!(
        matches
            .iter()
            .any(|process| process.pid == child.id() && process.match_kind == "exe")
    );
    let _ = child.kill();
    let _ = child.wait();
}

#[cfg(target_os = "linux")]
#[test]
fn exact_linux_process_detection_ignores_unrelated_processes() {
    let dir = tempfile::tempdir().expect("temp dir");
    let launcher = write_test_script(
        dir.path(),
        "fake-sts2.sh",
        "#!/usr/bin/env bash\nsleep 30\n",
    );
    let mut child = Command::new("sleep")
        .arg("30")
        .spawn()
        .expect("spawn sleep");
    let target = LifecycleProcessTarget {
        launch_executable: fs::canonicalize(&launcher).expect("canonical launcher"),
        instance_user_dir: None,
        ..LifecycleProcessTarget::default()
    };

    let matches = matching_linux_processes(&target, "game close").expect("processes");

    assert!(!matches.iter().any(|process| process.pid == child.id()));
    let _ = child.kill();
    let _ = child.wait();
}

#[test]
fn bridge_close_not_implemented_maps_to_unsupported_notice() {
    let notice = bridge_close_fallback_notice(
        &bridge::proto::BridgeError {
            code: bridge::proto::BridgeErrorCode::NotImplemented as i32,
            message: "close is not implemented".to_string(),
            details: Vec::new(),
            action_failure: None,
        },
        250,
    );

    assert_eq!(notice["code"], "bridge-close-unsupported");
    assert_eq!(
        notice["message"],
        "The live bridge does not support graceful close; falling back."
    );
    assert_eq!(notice["bridgeErrorCode"], "not_implemented");
    assert_eq!(notice["rpcTimeoutMs"], 250);
}

#[test]
fn bridge_close_rpc_timeout_is_bounded_by_lifecycle_timeout() {
    let started_at = Instant::now();

    let bounded =
        bounded_bridge_close_rpc_timeout_ms(started_at, Duration::from_millis(100), 5_000);

    assert!(bounded <= 100, "bounded timeout was {bounded}");
    assert!(bounded > 0);
}

#[cfg(unix)]
#[test]
fn bridge_wait_without_process_target_observes_endpoint_reachability() {
    let dir = tempfile::tempdir().expect("temp dir");
    let socket_path = dir.path().join("bridge.sock");
    let listener = match UnixListener::bind(&socket_path) {
        Ok(listener) => listener,
        Err(error) if error.kind() == std::io::ErrorKind::PermissionDenied => {
            eprintln!(
                "skipping socket reachability assertion because this environment blocks Unix socket binding: {error}"
            );
            return;
        }
        Err(error) => panic!("bind socket: {error}"),
    };
    let endpoint = LiveBridgeEndpoint::UnixSocket(socket_path.to_string_lossy().into_owned());

    let error = wait_for_lifecycle_stop(
        None,
        None,
        "game close",
        "bridge",
        &[],
        &[],
        &endpoint,
        Duration::from_millis(20),
        Duration::from_millis(5),
        Instant::now(),
        Vec::new(),
    )
    .expect_err("reachable endpoint should keep bridge close waiting");

    assert_eq!(error.payload["error"]["code"], "close_timeout");
    assert_eq!(
        error.payload["error"]["nextCommand"],
        json!("sts2 game kill")
    );
    assert_eq!(
        error.payload["error"]["nextAction"]["command"],
        json!("game kill")
    );

    drop(listener);
    let wait = wait_for_lifecycle_stop(
        None,
        None,
        "game close",
        "bridge",
        &[],
        &[],
        &endpoint,
        Duration::from_millis(20),
        Duration::from_millis(5),
        Instant::now(),
        Vec::new(),
    )
    .expect("closed endpoint should satisfy bridge close wait");

    assert!(wait.endpoint_disappeared);
}

#[cfg(target_os = "linux")]
#[test]
fn lifecycle_wait_with_process_target_does_not_treat_missing_endpoint_as_stopped() {
    let dir = tempfile::tempdir().expect("temp dir");
    let launcher = dir.path().join("fake-sts2");
    fs::copy("/bin/sleep", &launcher).expect("copy sleep");
    let mut permissions = fs::metadata(&launcher).expect("metadata").permissions();
    permissions.set_mode(0o755);
    fs::set_permissions(&launcher, permissions).expect("chmod");
    let mut child = spawn_test_launcher(&launcher);
    let target = LifecycleProcessTarget {
        launch_executable: fs::canonicalize(&launcher).expect("canonical launcher"),
        instance_user_dir: None,
        ..LifecycleProcessTarget::default()
    };
    let matched = (0..20)
        .find_map(|_| {
            let matches = matching_linux_processes(&target, "game kill").expect("processes");
            if matches.iter().any(|process| process.pid == child.id()) {
                Some(matches)
            } else {
                thread::sleep(Duration::from_millis(25));
                None
            }
        })
        .expect("process match");
    let endpoint = LiveBridgeEndpoint::UnixSocket(
        dir.path()
            .join("missing-bridge.sock")
            .to_string_lossy()
            .into_owned(),
    );

    let result = wait_for_lifecycle_stop(
        Some(&target),
        None,
        "game kill",
        "platform-force",
        &matched,
        &matched,
        &endpoint,
        Duration::from_millis(20),
        Duration::from_millis(5),
        Instant::now(),
        Vec::new(),
    );
    let _ = child.kill();
    let _ = child.wait();
    let error = result.expect_err("live process should keep lifecycle wait pending");

    assert_eq!(error.payload["error"]["code"], "close_timeout");
    assert_eq!(error.payload["error"]["remainingPids"], json!([child.id()]));
    assert!(error.payload["error"]["nextCommand"].is_null());
}

#[cfg(target_os = "linux")]
#[test]
fn platform_graceful_signal_failure_uses_documented_close_error_code() {
    let error =
        send_signal("game close", 999_999_999, "TERM").expect_err("impossible pid should fail");

    assert_eq!(
        error.payload["error"]["code"],
        "configured_stop_command_failed"
    );
}

#[test]
fn derive_linux_launch_executable_accepts_native_slay_the_spire_name() {
    let game_dir = tempfile::tempdir().expect("temp dir");
    let executable = game_dir.path().join("SlayTheSpire2");
    fs::write(&executable, []).expect("write executable");

    let resolved = derive_launch_executable(game_dir.path(), LaunchPlatform::Linux)
        .expect("expected native launcher");
    assert_eq!(resolved, executable);
}

#[test]
fn derive_linux_launch_executable_reports_ambiguous_linux_candidates() {
    let game_dir = tempfile::tempdir().expect("temp dir");
    fs::write(game_dir.path().join("alpha.x86_64"), []).expect("alpha");
    fs::write(game_dir.path().join("beta.x86_64"), []).expect("beta");

    let error = derive_launch_executable(game_dir.path(), LaunchPlatform::Linux)
        .expect_err("expected error");

    assert_eq!(
        error.payload["error"]["code"],
        "launch_executable_ambiguous"
    );
    assert_eq!(error.payload["error"]["configKey"], "game.launchExecutable");
    assert_eq!(
        error.payload["error"]["gamePath"],
        game_dir.path().display().to_string()
    );
    assert_eq!(
        error.payload["error"]["detectedExecutables"],
        serde_json::json!(["alpha.x86_64", "beta.x86_64"])
    );
    assert_eq!(
        error.payload["error"]["searchedCandidates"],
        serde_json::json!([
            "SlayTheSpire2",
            "SlayTheSpire2.x86_64",
            "Slay the Spire 2.x86_64",
            "slaythespire2.x86_64"
        ])
    );
}

#[test]
fn derive_linux_launch_executable_reports_not_found_when_no_linux_candidates_exist() {
    let game_dir = tempfile::tempdir().expect("temp dir");

    let error = derive_launch_executable(game_dir.path(), LaunchPlatform::Linux)
        .expect_err("expected error");

    assert_eq!(
        error.payload["error"]["code"],
        "launch_executable_not_found"
    );
    assert_eq!(error.payload["error"]["configKey"], "game.launchExecutable");
    assert_eq!(
        error.payload["error"]["gamePath"],
        game_dir.path().display().to_string()
    );
    assert_eq!(
        error.payload["error"]["detectedExecutables"],
        serde_json::json!([])
    );
    assert_eq!(
        error.payload["error"]["searchedCandidates"],
        serde_json::json!([
            "SlayTheSpire2",
            "SlayTheSpire2.x86_64",
            "Slay the Spire 2.x86_64",
            "slaythespire2.x86_64"
        ])
    );
}

#[test]
fn derive_windows_launch_executable_accepts_unique_exe_fallback() {
    let game_dir = tempfile::tempdir().expect("temp dir");
    let executable = game_dir.path().join("custom-sts2.exe");
    fs::write(&executable, []).expect("write executable");

    let resolved = derive_launch_executable(game_dir.path(), LaunchPlatform::Windows)
        .expect("expected windows executable");

    assert_eq!(resolved, executable);
}

#[test]
fn derive_macos_launch_executable_accepts_standard_app_bundle() {
    let game_dir = tempfile::tempdir().expect("temp dir");
    let executable = game_dir
        .path()
        .join("Slay the Spire 2.app/Contents/MacOS/Slay the Spire 2");
    fs::create_dir_all(executable.parent().expect("bundle dir")).expect("bundle dirs");
    fs::write(&executable, []).expect("write executable");

    let resolved = derive_launch_executable(game_dir.path(), LaunchPlatform::MacOs)
        .expect("expected macOS executable");

    assert_eq!(resolved, executable);
}

#[test]
fn resolve_mod_source_uses_configured_output_subdir() {
    let dir = tempfile::tempdir().expect("temp dir");
    let output = dir.path().join("dist/MyMod");
    fs::create_dir_all(&output).expect("output dir");

    let config = AppConfig {
        game: crate::GameConfig {
            deploy_output_subdir: Some("dist/MyMod".to_string()),
            ..crate::GameConfig::default()
        },
        ..AppConfig::default()
    };

    let source = resolve_mod_deploy_source(&config, dir.path()).expect("source");
    assert_eq!(source, output);
}

#[test]
fn deployable_mod_name_uses_leaf_directory_name() {
    let name = deployable_mod_name(Path::new("/tmp/build/MyMod")).expect("mod name");
    assert_eq!(name, "MyMod");
}

#[test]
fn extract_user_dir_arg_reads_both_forms() {
    let spaced = vec![
        "--display-driver".to_string(),
        "wayland".to_string(),
        "--user-dir".to_string(),
        "/tmp/inst/user".to_string(),
    ];
    assert_eq!(
        extract_user_dir_arg(&spaced),
        Some(PathBuf::from("/tmp/inst/user"))
    );

    let eq = vec!["--user-dir=/tmp/inst2/user".to_string()];
    assert_eq!(
        extract_user_dir_arg(&eq),
        Some(PathBuf::from("/tmp/inst2/user"))
    );

    assert_eq!(extract_user_dir_arg(&["--headless".to_string()]), None);
}

#[cfg(target_os = "linux")]
#[test]
fn instance_settings_seed_prefers_profile_with_mod_list() {
    let _guard = ENV_LOCK.lock().expect("env lock");
    let original_xdg = std::env::var_os("XDG_DATA_HOME");

    let tmp = std::env::temp_dir().join(format!("spirectl-seed-{}", std::process::id()));
    let _ = fs::remove_dir_all(&tmp);
    let xdg = tmp.join("xdg");
    let shared = xdg.join("SlayTheSpire2");
    fs::create_dir_all(shared.join("default/1")).expect("mkdir default");
    fs::create_dir_all(shared.join("steam/123")).expect("mkdir steam");
    // First-sorted profile has no mod_settings.mod_list; the steam profile does.
    fs::write(shared.join("default/1/settings.save"), "{}").expect("write default");
    fs::write(
        shared.join("steam/123/settings.save"),
        r#"{"mod_settings":{"mod_list":[{"id":"spirectlbridge","is_enabled":true,"source":"mods_directory"}]}}"#,
    )
    .expect("write steam");

    // SAFETY: env mutation is serialized by ENV_LOCK.
    unsafe {
        std::env::set_var("XDG_DATA_HOME", &xdg);
    }

    let instance_user = tmp.join("instance/user");
    let mut config = AppConfig::default();
    config.game.user_dir = Some(instance_user.display().to_string());

    let resolved =
        resolve_mod_settings_file(&config, None, "test", true).expect("resolves seeded settings");
    assert!(
        resolved.path.ends_with("steam/123/settings.save"),
        "expected the mod_list-bearing profile, got {resolved:?}"
    );
    // Both shared profiles are seeded into the instance's SlayTheSpire2 subdir
    // (the path the XDG-redirected game actually reads), not the xdg root itself.
    let game_data = instance_user.join("SlayTheSpire2");
    assert!(game_data.join("default/1/settings.save").is_file());
    assert!(game_data.join("steam/123/settings.save").is_file());

    // SAFETY: env mutation is serialized by ENV_LOCK.
    unsafe {
        match original_xdg {
            Some(value) => std::env::set_var("XDG_DATA_HOME", value),
            None => std::env::remove_var("XDG_DATA_HOME"),
        }
    }
    let _ = fs::remove_dir_all(&tmp);
}

#[cfg(target_os = "linux")]
#[test]
fn user_dir_seed_skips_existing_steam_or_default_profile() {
    for profile in ["steam/456", "default/1"] {
        let dir = tempfile::tempdir().unwrap();
        let host = dir.path().join("host");
        let target = dir.path().join("target");
        write_settings_save(&host.join("SlayTheSpire2/steam/123/settings.save"), &[]);
        fs::write(host.join("SlayTheSpire2/host-only.save"), "host data").unwrap();
        let settings = target
            .join("SlayTheSpire2")
            .join(profile)
            .join("settings.save");
        write_settings_save(&settings, &[("local", false, "mods_directory")]);
        let original = fs::read_to_string(&settings).unwrap();
        let mut config = AppConfig::default();
        config.game.user_dir = Some(target.display().to_string());
        config.instances.symlink_user_data_dirs = vec!["shared-cache".to_string()];
        let layout = mod_load_order_test_layout(&dir.path().join("game"));
        let report = with_xdg_data_home(&host, || {
            update_bridge_mod_load_order(&config, "test", &layout, None, false, false, None)
        })
        .unwrap();
        assert_eq!(report["seededSettings"]["status"], "skipped");
        assert_eq!(report["seededSettings"]["reason"], "existing_profile");
        assert_eq!(report["seededSettings"]["fileCount"], 0);
        assert!(!target.join("SlayTheSpire2/steam/123").exists());
        assert!(!target.join("SlayTheSpire2/host-only.save").exists());
        assert!(!target.join("SlayTheSpire2/shared-cache").exists());
        assert!(!target.join("SlayTheSpire2/.spirectl-seeded").exists());
        assert_eq!(fs::read_to_string(settings).unwrap(), original);
    }
}

#[cfg(target_os = "linux")]
#[test]
fn user_dir_seed_opt_out_skips_empty_directory_and_settings_discovery() {
    let dir = tempfile::tempdir().unwrap();
    let host = dir.path().join("host");
    let target = dir.path().join("target");
    fs::create_dir(&target).unwrap();
    write_settings_save(&host.join("SlayTheSpire2/steam/123/settings.save"), &[]);
    let mut config = AppConfig::default();
    config.game.user_dir = Some(target.display().to_string());
    config.game.seed_user_dir = false;
    let layout = mod_load_order_test_layout(&dir.path().join("game"));
    let report = with_xdg_data_home(&host, || {
        let report =
            update_bridge_mod_load_order(&config, "test", &layout, None, false, false, None)
                .unwrap();
        assert!(
            sts2_mod_settings_save_candidates(&config, "test", false)
                .unwrap()
                .paths
                .is_empty()
        );
        report
    });
    assert_eq!(report["seededSettings"]["status"], "skipped");
    assert_eq!(report["seededSettings"]["reason"], "seeding_disabled");
    assert_eq!(report["settingsFiles"], json!([]));
    assert_eq!(fs::read_dir(target).unwrap().count(), 0);
}

#[cfg(target_os = "linux")]
#[test]
fn user_dir_seed_copies_fresh_directory_once() {
    let dir = tempfile::tempdir().unwrap();
    let host = dir.path().join("host");
    let target = dir.path().join("target");
    fs::create_dir(&target).unwrap();
    write_settings_save(&host.join("SlayTheSpire2/steam/123/settings.save"), &[]);
    let mut config = AppConfig::default();
    config.game.user_dir = Some(target.display().to_string());
    with_xdg_data_home(&host, || {
        let report = seed_user_data_if_missing(&config, "test", false)
            .unwrap()
            .unwrap();
        assert_eq!(report["fileCount"], 1);
        assert_eq!(
            report["seededFrom"],
            host.join("SlayTheSpire2").display().to_string()
        );
        let root = target.join("SlayTheSpire2");
        assert!(root.join("steam/123/settings.save").is_file());
        assert!(root.join(".spirectl-seeded").is_file());
        fs::remove_dir_all(root.join("steam")).unwrap();
        let report = seed_user_data_if_missing(&config, "test", false)
            .unwrap()
            .unwrap();
        assert_eq!(report["status"], "skipped");
        assert_eq!(report["reason"], "already_seeded");
        assert_eq!(report["fileCount"], 0);
        assert!(!root.join("steam").exists());
    });
}

#[cfg(target_os = "linux")]
#[test]
fn user_dir_seed_reports_missing_or_empty_source_profile() {
    for source_exists in [false, true] {
        let dir = tempfile::tempdir().unwrap();
        let host = dir.path().join("host");
        let target = dir.path().join("target");
        if source_exists {
            fs::create_dir_all(host.join("SlayTheSpire2")).unwrap();
        }
        let mut config = AppConfig::default();
        config.game.user_dir = Some(target.display().to_string());
        let layout = mod_load_order_test_layout(&dir.path().join("game"));
        let report = with_xdg_data_home(&host, || {
            update_bridge_mod_load_order(&config, "test", &layout, None, false, false, None)
        })
        .unwrap();
        assert_eq!(report["seededSettings"]["status"], "skipped");
        assert_eq!(
            report["seededSettings"]["reason"],
            if source_exists {
                "no_files_to_seed"
            } else {
                "source_profile_missing"
            }
        );
        assert_eq!(report["seededSettings"]["fileCount"], 0);
    }
}

#[cfg(target_os = "linux")]
#[test]
fn user_dir_seed_settings_discovery_preserves_existing_profile() {
    let dir = tempfile::tempdir().unwrap();
    let host = dir.path().join("host");
    let target = dir.path().join("target");
    write_settings_save(&host.join("SlayTheSpire2/steam/123/settings.save"), &[]);
    let settings = target.join("SlayTheSpire2/default/1/settings.save");
    write_settings_save(&settings, &[]);
    let mut config = AppConfig::default();
    config.game.user_dir = Some(target.display().to_string());
    let resolved = with_xdg_data_home(&host, || {
        resolve_mod_settings_file(&config, None, "test", false)
    })
    .unwrap();
    assert_eq!(resolved.path, settings);
    assert!(!target.join("SlayTheSpire2/steam").exists());
}

#[cfg(target_os = "linux")]
#[test]
fn instance_seed_ignores_plain_user_dir_guards_for_existing_profile() {
    let dir = tempfile::tempdir().unwrap();
    let host = dir.path().join("host");
    let target = dir.path().join("target");
    write_settings_save(&host.join("SlayTheSpire2/steam/123/settings.save"), &[]);
    fs::write(host.join("SlayTheSpire2/host-only.save"), "host data").unwrap();
    let settings = target.join("SlayTheSpire2/default/1/settings.save");
    write_settings_save(&settings, &[("local", false, "mods_directory")]);
    let original = fs::read_to_string(&settings).unwrap();
    let mut config = AppConfig::default();
    config.game.user_dir = Some(target.display().to_string());
    config.game.seed_user_dir = false;
    let layout = mod_load_order_test_layout(&dir.path().join("game"));
    let report = with_xdg_data_home(&host, || {
        update_bridge_mod_load_order(&config, "test", &layout, None, false, true, None)
    })
    .unwrap();
    assert_eq!(report["seededSettings"]["fileCount"], 2);
    assert!(
        target
            .join("SlayTheSpire2/steam/123/settings.save")
            .is_file()
    );
    assert!(target.join("SlayTheSpire2/host-only.save").is_file());
    assert!(target.join("SlayTheSpire2/.spirectl-seeded").is_file());
    assert_eq!(fs::read_to_string(settings).unwrap(), original);
}

// An instance is a small profile: past runs, CouchCoop's caches and its copies of the profile stay
// behind, and the texture cache is one store for all instances, never the user's own.
#[cfg(target_os = "linux")]
#[test]
fn instance_seed_leaves_history_and_mod_caches_behind() {
    let dir = tempfile::tempdir().unwrap();
    let host = dir.path().join("host");
    let shared = host.join("SlayTheSpire2");
    let write = |rel: &str| {
        let path = shared.join(rel);
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(path, rel).unwrap();
    };
    let copied = [
        "steam/123/settings.save",
        "steam/123/modded/profile1/saves/progress.save",
        "steam/123/mod_data/a-mod/history/notes.json",
        "couch-coop/seat-mods.json",
        "another-mod/cache/own.bin",
    ];
    let skipped = [
        "steam/123/profile1/saves/history/1.run",
        "steam/123/modded/profile1/saves/history/2.run",
        "couch-coop/cache/textures/sha256/a.ktx2",
        "couch-coop/cache/v1/assets/a.bin",
        "couch-coop/headless-slots/slot-2/SlayTheSpire2/steam/123/settings.save",
        "couch-coop/save-backups/20260101T000000Z/steam/123/settings.save",
        "couch-coop/render-stream/slot-0/perf.jsonl",
    ];
    copied.iter().chain(&skipped).for_each(|rel| write(rel));

    let cache = dir.path().join("cache");
    let store = cache.join("spirectl/instance-cache/couch-coop/cache/textures");
    with_xdg_data_home(&host, || {
        let original_cache = std::env::var_os("XDG_CACHE_HOME");
        // SAFETY: with_xdg_data_home holds the lock that serializes the profile environment.
        unsafe { std::env::set_var("XDG_CACHE_HOME", &cache) };
        for name in ["a", "b"] {
            let mut config = AppConfig::default();
            config.game.user_dir = Some(dir.path().join(name).display().to_string());
            let report = seed_user_data_if_missing(&config, "test", true)
                .unwrap()
                .unwrap();
            let root = dir.path().join(name).join("SlayTheSpire2");
            assert_eq!(report["fileCount"], copied.len());
            assert_eq!(
                report["sharedCacheDirs"],
                json!(["couch-coop/cache/textures"])
            );
            for rel in copied {
                assert!(root.join(rel).is_file(), "{rel} is copied");
            }
            for rel in skipped {
                assert!(!root.join(rel).exists(), "{rel} is left behind");
            }
            assert_eq!(
                fs::read_link(root.join("couch-coop/cache/textures")).unwrap(),
                store
            );
        }

        // The user's cache dir linked whole: no link may be created through it.
        let mut config = AppConfig::default();
        config.game.user_dir = Some(dir.path().join("c").display().to_string());
        config.instances.symlink_user_data_dirs = vec!["couch-coop/cache".to_string()];
        let report = seed_user_data_if_missing(&config, "test", true)
            .unwrap()
            .unwrap();
        assert!(report.get("sharedCacheDirs").is_none());

        // Opted out: the instance has its own cache.
        let mut config = AppConfig::default();
        config.game.user_dir = Some(dir.path().join("d").display().to_string());
        config.instances.shared_cache_dirs.clear();
        seed_user_data_if_missing(&config, "test", true).unwrap();
        assert!(!dir.path().join("d/SlayTheSpire2/couch-coop/cache").exists());
        // SAFETY: as above.
        unsafe {
            match original_cache {
                Some(value) => std::env::set_var("XDG_CACHE_HOME", value),
                None => std::env::remove_var("XDG_CACHE_HOME"),
            }
        }
    });
    let own = shared.join("couch-coop/cache/textures");
    assert!(!fs::symlink_metadata(&own).unwrap().file_type().is_symlink());
    assert!(own.join("sha256/a.ktx2").is_file());
}

// `instances.symlinkUserDataDirs` exists so a big shared mod cache is linked,
// not cloned, into every instance's user-data dir.
#[cfg(target_os = "linux")]
#[test]
fn instance_seed_symlinks_configured_user_data_dirs() {
    let _guard = ENV_LOCK.lock().expect("env lock");
    let original_xdg = std::env::var_os("XDG_DATA_HOME");

    let tmp = std::env::temp_dir().join(format!("spirectl-seedlink-{}", std::process::id()));
    let _ = fs::remove_dir_all(&tmp);
    let xdg = tmp.join("xdg");
    let shared = xdg.join("SlayTheSpire2");
    fs::create_dir_all(shared.join("steam/123")).expect("mkdir steam");
    fs::create_dir_all(shared.join("big-mod/assets")).expect("mkdir big-mod");
    fs::create_dir_all(shared.join("mod_configs")).expect("mkdir mod_configs");
    fs::write(shared.join("steam/123/settings.save"), "{}").expect("write settings");
    fs::write(shared.join("big-mod/assets/blob.bin"), b"cache").expect("write cache");
    fs::write(shared.join("mod_configs/keep.json"), "{}").expect("write mod config");

    // SAFETY: env mutation is serialized by ENV_LOCK.
    unsafe {
        std::env::set_var("XDG_DATA_HOME", &xdg);
    }

    let instance_user = tmp.join("instance/user");
    let mut config = AppConfig::default();
    config.game.user_dir = Some(instance_user.display().to_string());
    config.instances.symlink_user_data_dirs = vec![
        "big-mod".to_string(),
        // Duplicate after trimming; must not be reported twice.
        "  big-mod  ".to_string(),
        // Not present in the shared root yet.
        "fresh-cache".to_string(),
        // Must never address anything outside the user-data root.
        "../escape".to_string(),
    ];

    let report = seed_instance_user_data_if_missing(&config, "test")
        .expect("seeds")
        .expect("seed report");

    let game_data = instance_game_data_dir(&instance_user);
    let linked_path = game_data.join("big-mod");
    assert!(
        fs::symlink_metadata(&linked_path)
            .expect("linked path exists")
            .file_type()
            .is_symlink(),
        "configured dir must be a symlink, not a copy"
    );
    assert_eq!(
        fs::read_link(&linked_path).expect("read link"),
        shared.join("big-mod")
    );
    // A configured dir missing from the shared root is created so the instance
    // links to it instead of growing its own copy.
    assert!(shared.join("fresh-cache").is_dir());
    assert!(
        fs::symlink_metadata(game_data.join("fresh-cache"))
            .expect("fresh link exists")
            .file_type()
            .is_symlink()
    );
    // Everything else is still copied as before.
    assert!(game_data.join("mod_configs/keep.json").is_file());
    assert!(game_data.join("steam/123/settings.save").is_file());

    let links = &report["symlinkedUserDataDirs"];
    assert_eq!(links["linked"], json!(["big-mod", "fresh-cache"]));
    assert_eq!(links["invalid"], json!(["../escape"]));
    assert_eq!(links["notLinkedExistingCopy"], json!([]));

    // The copy pass must not descend through the link and write into the user's
    // real shared dir.
    assert_eq!(
        fs::read_dir(shared.join("big-mod/assets"))
            .expect("read shared cache")
            .count(),
        1
    );

    // Idempotent: a second pass leaves the link in place.
    seed_instance_user_data_if_missing(&config, "test").expect("second pass");
    assert!(
        fs::symlink_metadata(&linked_path)
            .expect("linked path still exists")
            .file_type()
            .is_symlink()
    );

    // `game instances prune` removes the instance dir; that must not follow the
    // link into the shared cache.
    fs::remove_dir_all(tmp.join("instance")).expect("prune instance dir");
    assert!(shared.join("big-mod/assets/blob.bin").is_file());

    // SAFETY: env mutation is serialized by ENV_LOCK.
    unsafe {
        match original_xdg {
            Some(value) => std::env::set_var("XDG_DATA_HOME", value),
            None => std::env::remove_var("XDG_DATA_HOME"),
        }
    }
    let _ = fs::remove_dir_all(&tmp);
}

// Adding a config entry later must still link on an already-seeded instance,
// but an existing real copy is instance data: report it, never delete it.
#[cfg(target_os = "linux")]
#[test]
fn instance_seed_leaves_existing_user_data_copy_and_reports_it() {
    let _guard = ENV_LOCK.lock().expect("env lock");
    let original_xdg = std::env::var_os("XDG_DATA_HOME");

    let tmp = std::env::temp_dir().join(format!("spirectl-seedkeep-{}", std::process::id()));
    let _ = fs::remove_dir_all(&tmp);
    let xdg = tmp.join("xdg");
    let shared = xdg.join("SlayTheSpire2");
    fs::create_dir_all(shared.join("big-mod")).expect("mkdir shared big-mod");
    fs::write(shared.join("big-mod/shared.bin"), b"shared").expect("write shared");

    // SAFETY: env mutation is serialized by ENV_LOCK.
    unsafe {
        std::env::set_var("XDG_DATA_HOME", &xdg);
    }

    let instance_user = tmp.join("instance/user");
    let game_data = instance_game_data_dir(&instance_user);
    // An instance that was already seeded (sentinel present) and already holds a
    // real copy of the configured dir.
    fs::create_dir_all(game_data.join("big-mod")).expect("mkdir instance copy");
    fs::write(game_data.join("big-mod/mine.bin"), b"mine").expect("write instance copy");
    fs::write(game_data.join(".spirectl-seeded"), b"").expect("write sentinel");

    let mut config = AppConfig::default();
    config.game.user_dir = Some(instance_user.display().to_string());
    config.instances.symlink_user_data_dirs = vec!["big-mod".to_string()];

    let report = seed_instance_user_data_if_missing(&config, "test")
        .expect("link pass runs past the sentinel")
        .expect("link report");

    let dest = game_data.join("big-mod");
    assert!(
        !fs::symlink_metadata(&dest)
            .expect("copy still exists")
            .file_type()
            .is_symlink(),
        "an existing real copy must be left alone"
    );
    assert!(
        dest.join("mine.bin").is_file(),
        "instance data is not deleted"
    );
    let links = &report["symlinkedUserDataDirs"];
    assert_eq!(
        links["notLinkedExistingCopy"],
        json!([dest.display().to_string()])
    );
    assert_eq!(links["linked"], json!([]));
    // Past the sentinel this is a link-only report; nothing was copied.
    assert!(report.get("fileCount").is_none());

    // SAFETY: env mutation is serialized by ENV_LOCK.
    unsafe {
        match original_xdg {
            Some(value) => std::env::set_var("XDG_DATA_HOME", value),
            None => std::env::remove_var("XDG_DATA_HOME"),
        }
    }
    let _ = fs::remove_dir_all(&tmp);
}

#[cfg(target_os = "linux")]
#[test]
fn command_line_mentions_path_matches_injected_user_dir() {
    let cmdline = vec![
        "/games/SlayTheSpire2".to_string(),
        "--user-dir".to_string(),
        "/tmp/inst-a/user".to_string(),
    ];
    assert!(command_line_mentions_path(
        &cmdline,
        Path::new("/tmp/inst-a/user")
    ));
    assert!(!command_line_mentions_path(
        &cmdline,
        Path::new("/tmp/inst-b/user")
    ));
}

// The isolation guard keys off `--user-dir` presence: a process carrying one
// (this instance or another) is isolated; one without it runs on the shared
// default user-dir.
#[test]
fn extract_user_dir_arg_detects_presence_and_form() {
    assert_eq!(
        extract_user_dir_arg(&[
            "/games/SlayTheSpire2".to_string(),
            "--user-dir".to_string(),
            "/tmp/inst-a/user".to_string(),
        ]),
        Some(PathBuf::from("/tmp/inst-a/user"))
    );
    assert_eq!(
        extract_user_dir_arg(&[
            "/games/SlayTheSpire2".to_string(),
            "--user-dir=/tmp/inst-b/user".to_string(),
        ]),
        Some(PathBuf::from("/tmp/inst-b/user"))
    );
    // A default-user-dir game carries no --user-dir at all.
    assert_eq!(
        extract_user_dir_arg(&[
            "/games/SlayTheSpire2".to_string(),
            "--display-driver".to_string(),
            "wayland".to_string(),
        ]),
        None
    );
}

#[test]
fn instance_game_data_dir_appends_custom_user_dir_name() {
    assert_eq!(
        instance_game_data_dir(Path::new("/tmp/inst-a/user")),
        PathBuf::from("/tmp/inst-a/user").join("SlayTheSpire2")
    );
}

// STS2 ignores --user-dir, so isolation rides on XDG_DATA_HOME. The mirror must
// expose the user's other ~/.local/share data via symlinks while keeping the
// game's own SlayTheSpire2 dir real/per-instance.
#[cfg(target_os = "linux")]
#[test]
fn ensure_xdg_data_mirror_symlinks_siblings_but_not_the_game_dir() {
    let _guard = ENV_LOCK.lock().expect("env lock");
    let tmp = std::env::temp_dir().join(format!("sts2-xdg-test-{}", std::process::id()));
    let fake_home = tmp.join("home");
    let real_share = fake_home.join(".local/share");
    fs::create_dir_all(real_share.join("vulkan")).unwrap();
    fs::create_dir_all(real_share.join("fonts")).unwrap();
    fs::create_dir_all(real_share.join("SlayTheSpire2/steam")).unwrap();
    let xdg_root = tmp.join("xdg");

    let original_home = std::env::var_os("HOME");
    // SAFETY: serialized by ENV_LOCK; restored before returning.
    unsafe { std::env::set_var("HOME", &fake_home) };
    ensure_xdg_data_mirror(&xdg_root);
    // SAFETY: see above.
    unsafe {
        match original_home {
            Some(value) => std::env::set_var("HOME", value),
            None => std::env::remove_var("HOME"),
        }
    }

    assert!(
        fs::symlink_metadata(xdg_root.join("vulkan"))
            .unwrap()
            .file_type()
            .is_symlink(),
        "sibling vulkan should be symlinked into the instance xdg root"
    );
    assert!(fs::symlink_metadata(xdg_root.join("fonts")).is_ok());
    assert!(
        fs::symlink_metadata(xdg_root.join("SlayTheSpire2")).is_err(),
        "the game's own data dir must stay real/per-instance, never symlinked"
    );
    let _ = fs::remove_dir_all(&tmp);
}

#[test]
fn launch_output_dir_is_per_instance_when_an_instance_is_active() {
    let tmp = std::env::temp_dir().join(format!("spirectl-stdio-dir-{}", std::process::id()));
    let mut config = AppConfig::default();
    config.artifacts.dir = tmp.join("artifacts").display().to_string();

    assert_eq!(
        launch_output_dir(&config, None),
        tmp.join("artifacts/game-launch")
    );

    let instance = crate::instance::InstanceContext {
        name: "alpha".to_string(),
        isolated: false,
        socket: "/tmp/alpha.sock".to_string(),
        socket_shortened: false,
        derived_socket: None,
        user_dir: tmp.join("instances/alpha/user"),
        instance_dir: tmp.join("instances/alpha"),
        registry_path: tmp.join("instances/alpha/instance.json"),
        game_root: tmp.join("instances/alpha/game"),
        mods_dir: tmp.join("instances/alpha/game/mods"),
        launch_executable: tmp.join("instances/alpha/game/exe"),
    };
    assert_eq!(
        launch_output_dir(&config, Some(&instance)),
        tmp.join("instances/alpha/logs"),
        "parallel instances must not overwrite each other's game logs"
    );
}

#[test]
fn prune_launch_output_logs_keeps_the_newest_runs_per_stream() {
    let dir = std::env::temp_dir().join(format!("spirectl-stdio-prune-{}", std::process::id()));
    let _ = fs::remove_dir_all(&dir);
    fs::create_dir_all(&dir).expect("log dir");

    for index in 0..12 {
        for suffix in ["stdout", "stderr"] {
            fs::write(
                dir.join(format!(
                    "game-launch-{:013}-1.{suffix}.log",
                    1_700_000_000_000u64 + index
                )),
                "line\n",
            )
            .expect("write log");
        }
    }
    fs::write(dir.join("game.stdout.log"), "latest\n").expect("write latest");
    fs::write(dir.join("unrelated.log"), "keep\n").expect("write unrelated");

    prune_launch_output_logs(&dir, 10);

    let mut remaining = fs::read_dir(&dir)
        .expect("read log dir")
        .filter_map(Result::ok)
        .map(|entry| entry.file_name().to_string_lossy().into_owned())
        .collect::<Vec<_>>();
    remaining.sort();

    let runs = remaining
        .iter()
        .filter(|name| name.starts_with("game-launch-") && name.ends_with(".stdout.log"))
        .count();
    assert_eq!(runs, 10, "only the newest ten runs per stream are kept");
    assert!(remaining.contains(&"game-launch-1700000000011-1.stdout.log".to_string()));
    assert!(!remaining.contains(&"game-launch-1700000000000-1.stdout.log".to_string()));
    assert!(remaining.contains(&"game.stdout.log".to_string()));
    assert!(remaining.contains(&"unrelated.log".to_string()));

    let _ = fs::remove_dir_all(&dir);
}

fn release_bridge_zip(version: &str, extra: Option<(&str, &[u8])>) -> Vec<u8> {
    release_bridge_zip_for_lane(version, "v111", extra)
}

fn release_bridge_zip_for_lane(version: &str, lane: &str, extra: Option<(&str, &[u8])>) -> Vec<u8> {
    release_bridge_zip_for_compiled_lane(version, lane, lane, extra)
}

fn release_bridge_zip_for_compiled_lane(
    version: &str,
    lane: &str,
    compiled_lane: &str,
    extra: Option<(&str, &[u8])>,
) -> Vec<u8> {
    let mut writer = zip::ZipWriter::new(Cursor::new(Vec::new()));
    let options = zip::write::SimpleFileOptions::default();
    let host = bridge_metadata_dll(&[("SpirectlSts2ApiLane", compiled_lane)]);
    let bridge_manifest = serde_json::to_vec(&json!({
        "id": DEPLOYED_MOD_DIR_NAME,
        "version": version,
        "has_pck": false,
        "has_dll": true,
        "buildIdentity": { "sts2ApiLane": lane }
    }))
    .expect("bridge manifest");
    for (name, bytes) in [
        (
            "spirectlbridge/spirectlbridge.json",
            bridge_manifest.as_slice(),
        ),
        ("spirectlbridge/spirectlbridge.dll", b"loader".as_slice()),
        (
            "spirectlbridge/Spirectl.BridgeMod.Sts2Host.dll",
            host.as_slice(),
        ),
        (
            "spirectlbridge/Spirectl.BridgeMod.dll",
            b"library".as_slice(),
        ),
        ("spirectlbridge/Spirectl.Sts2.dll", b"runtime".as_slice()),
    ] {
        writer.start_file(name, options).expect("zip entry");
        writer.write_all(bytes).expect("zip bytes");
    }
    if let Some((name, bytes)) = extra {
        writer.start_file(name, options).expect("extra zip entry");
        writer.write_all(bytes).expect("extra zip bytes");
    }
    writer.finish().expect("finish zip").into_inner()
}

#[test]
fn release_bridge_archive_requires_matching_digest_and_extracts_only_the_rooted_payload() {
    let temp = tempfile::tempdir().expect("temp dir");
    let version = "9.8.7";
    let archive = release_bridge_zip(version, None);
    let archive_path = temp.path().join("spirectlbridge-v9.8.7.zip");
    fs::write(&archive_path, &archive).expect("archive");
    let manifest = BridgeReleaseManifest {
        schema_version: RELEASE_MANIFEST_SCHEMA.to_string(),
        version: version.to_string(),
        archive: BridgeReleaseArchive {
            name: "spirectlbridge-v9.8.7.zip".to_string(),
            sha256: sha256_hex(&archive),
        },
    };
    let verified =
        verify_release_archive("test", &archive_path, &manifest).expect("verified archive");
    let stage_dir = temp.path().join("stage");
    fs::create_dir_all(&stage_dir).expect("stage");
    extract_release_bridge("test", &verified, &stage_dir, version).expect("extract release bridge");

    assert!(stage_dir.join("spirectlbridge.dll").is_file());
    assert!(stage_dir.join("Spirectl.BridgeMod.Sts2Host.dll").is_file());
    assert!(!stage_dir.join(DEPLOYED_MOD_DIR_NAME).exists());
}

/// Seed `<artifacts>/release-cache/<semver>/<lane>/` with a payload for one
/// lane, the way a download or a `package-bridge-release.sh --lane` run would.
fn seed_release_cache_lane(artifacts_root: &Path, version: &str, lane: &str) {
    let cache_dir = artifacts_root
        .join("release-cache")
        .join(version)
        .join(lane);
    fs::create_dir_all(&cache_dir).expect("cache dir");
    let archive_name = format!("spirectlbridge-v{version}-{lane}.zip");
    let archive = release_bridge_zip_for_lane(version, lane, None);
    fs::write(cache_dir.join(&archive_name), &archive).expect("cache archive");
    fs::write(
        cache_dir.join(format!("spirectlbridge-v{version}-{lane}.manifest.json")),
        serde_json::to_vec(&json!({
            "schemaVersion": RELEASE_MANIFEST_SCHEMA,
            "version": version,
            "archive": { "name": archive_name, "sha256": sha256_hex(&archive) }
        }))
        .expect("release manifest"),
    )
    .expect("cache manifest");
}

fn release_info_for(version: &str, hash: i64) -> crate::game_build::GameReleaseInfo {
    crate::game_build::GameReleaseInfo {
        version: version.to_string(),
        commit: "deadbeef".to_string(),
        main_assembly_hash: Some(hash),
    }
}

#[test]
fn release_bridge_stages_a_verified_cached_archive_without_downloading() {
    let temp = tempfile::tempdir().expect("temp dir");
    let version = "9.8.7";
    seed_release_cache_lane(temp.path(), version, "v111");

    let stage_dir = temp.path().join("stage");
    fs::create_dir_all(&stage_dir).expect("stage dir");
    let release_info = release_info_for("v0.111.0", 1_692_500_715);
    let acquisition = stage_release_bridge(
        "test",
        temp.path(),
        &stage_dir,
        version,
        Some("v111"),
        Some(&release_info),
        &temp.path().join("release_info.json"),
        false,
    )
    .expect("cached release stages");

    assert_eq!(acquisition["kind"], "release-cache");
    assert_eq!(acquisition["sts2ApiLane"], "v111");
    let staged = serde_json::from_str::<Value>(
        &fs::read_to_string(stage_dir.join(BRIDGE_MANIFEST_NAME)).expect("staged manifest"),
    )
    .expect("staged manifest JSON");
    assert_eq!(staged["version"], version);
    assert_eq!(staged["buildIdentity"]["sts2ApiLane"], "v111");
    // A released payload compiles against the declaration-only reference SDK,
    // so it must claim a lane and NOTHING about the game build itself.
    assert_eq!(
        staged["buildIdentity"]["builtAgainstGame"]["identitySource"],
        "reference-sdk"
    );
    assert_eq!(
        staged["buildIdentity"]["builtAgainstGame"]["version"],
        Value::Null
    );
    assert_eq!(
        staged["buildIdentity"]["builtAgainstGame"]["mainAssemblyHash"],
        Value::Null
    );
    assert_eq!(
        staged["buildIdentity"]["builtAgainstGame"]["referencePackageVersion"],
        version
    );
}

/// The cache is keyed on `<semver>/<lane>`, so a payload cached for one game
/// build is invisible to an install that needs another. Installing it anyway
/// would produce a bridge that loads and then throws on the first lobby walk.
#[test]
fn release_bridge_refuses_a_payload_cached_for_another_game_build() {
    let temp = tempfile::tempdir().expect("temp dir");
    let version = "9.8.7";
    let wanted_lane = crate::game_build::releasable_api_lanes()[0];
    // A payload for a lane this install does not need is cached; the lane this
    // install DOES need is not.
    seed_release_cache_lane(temp.path(), version, "v_cached_only");

    let stage_dir = temp.path().join("stage");
    fs::create_dir_all(&stage_dir).expect("stage dir");
    let release_info = release_info_for("v0.111.0", 1_692_500_715);
    let error = stage_release_bridge(
        "test",
        temp.path(),
        &stage_dir,
        version,
        Some(wanted_lane),
        Some(&release_info),
        &temp.path().join("release_info.json"),
        false,
    )
    .expect_err("another lane's cached payload must not satisfy this install");

    assert_eq!(error.exit_code, 2);
    assert_eq!(
        error.payload["error"]["code"],
        "bridge_release_cache_missing"
    );
    let message = error.payload["error"]["message"]
        .as_str()
        .expect("message")
        .to_string();
    assert!(message.contains(&format!("'{wanted_lane}'")), "{message}");
    assert!(
        message.contains(&format!("spirectlbridge-v{version}-{wanted_lane}.zip")),
        "{message}"
    );

    // Seed the wanted lane too and the same call stages, from the same cache.
    seed_release_cache_lane(temp.path(), version, wanted_lane);
    let control_stage = temp.path().join("control-stage");
    fs::create_dir_all(&control_stage).expect("control stage dir");
    let acquisition = stage_release_bridge(
        "test",
        temp.path(),
        &control_stage,
        version,
        Some(wanted_lane),
        Some(&release_info),
        &temp.path().join("release_info.json"),
        false,
    )
    .expect("the matching lane stages");
    assert_eq!(acquisition["sts2ApiLane"], wanted_lane);
}

/// A supported lane is not automatically a released one. Released payloads are
/// built against the locked, declaration-only reference SDK, which pins one game
/// build's declarations — so `--no-build` must say that rather than go looking for
/// an asset that was never published.
#[test]
fn release_bridge_refuses_a_lane_no_release_covers() {
    let temp = tempfile::tempdir().expect("temp dir");
    let version = "9.8.7";
    let Some(unreleasable) = crate::game_build::api_lanes()
        .into_iter()
        .find(|lane| !crate::game_build::is_releasable_api_lane(lane))
    else {
        // Every supported lane is releasable; nothing to assert.
        return;
    };
    // Even WITH a payload cached under its name, the lane is refused: no released
    // artifact for it exists, so whatever is there is not one.
    seed_release_cache_lane(temp.path(), version, unreleasable);
    let stage_dir = temp.path().join("stage");
    fs::create_dir_all(&stage_dir).expect("stage dir");
    let release_info = release_info_for("v0.113.0", 1_579_942_752);

    let error = stage_release_bridge(
        "test",
        temp.path(),
        &stage_dir,
        version,
        Some(unreleasable),
        Some(&release_info),
        &temp.path().join("release_info.json"),
        true,
    )
    .expect_err("a lane no release covers must refuse");

    assert_eq!(
        error.payload["error"]["code"],
        "bridge_release_lane_unreleasable"
    );
    let message = error.payload["error"]["message"]
        .as_str()
        .expect("message")
        .to_string();
    assert!(message.contains(&format!("'{unreleasable}'")), "{message}");
    assert!(message.contains("install-bridge"), "{message}");
}

/// Without a resolvable lane there is nothing to match, and a best-effort
/// install is exactly what this work item exists to prevent.
#[test]
fn release_bridge_refuses_when_the_install_build_cannot_be_identified() {
    let temp = tempfile::tempdir().expect("temp dir");
    let version = "9.8.7";
    seed_release_cache_lane(temp.path(), version, "v111");
    let stage_dir = temp.path().join("stage");
    fs::create_dir_all(&stage_dir).expect("stage dir");
    let release_info_path = temp.path().join("release_info.json");

    let unreadable = stage_release_bridge(
        "test",
        temp.path(),
        &stage_dir,
        version,
        None,
        None,
        &release_info_path,
        false,
    )
    .expect_err("an unidentifiable install must refuse");
    assert_eq!(
        unreadable.payload["error"]["code"],
        "bridge_release_lane_unresolved"
    );
    let message = unreadable.payload["error"]["message"]
        .as_str()
        .expect("message")
        .to_string();
    assert!(
        message.contains(&release_info_path.display().to_string()),
        "{message}"
    );
    assert!(message.contains("v111"), "{message}");

    let unmapped_info = release_info_for("v0.100.0", 1);
    let unmapped = stage_release_bridge(
        "test",
        temp.path(),
        &stage_dir,
        version,
        None,
        Some(&unmapped_info),
        &release_info_path,
        false,
    )
    .expect_err("an unmapped game build must refuse");
    assert_eq!(
        unmapped.payload["error"]["gameVersion"], "v0.100.0",
        "{}",
        unmapped.payload
    );
    assert_eq!(
        unmapped.payload["error"]["code"],
        "bridge_release_lane_unresolved"
    );
    assert!(
        unmapped.payload["error"]["message"]
            .as_str()
            .expect("message")
            .contains("v0.100.0")
    );
}

#[test]
fn source_bridge_refuses_an_unmapped_build_before_staging_or_msbuild() {
    let temp = tempfile::tempdir().unwrap();
    let layout = mod_load_order_test_layout(temp.path());
    let stage_dir = temp.path().join("stage");
    fs::create_dir_all(&stage_dir).unwrap();
    fs::write(stage_dir.join("existing"), "preserve").unwrap();
    let error = stage_source_bridge(
        "game install-bridge",
        &layout,
        temp.path(),
        &temp.path().join("publish"),
        &stage_dir,
        "9.8.7",
        Some(&release_info_for("v0.100.0", 1)),
        true,
    )
    .expect_err("unmapped builds fail before invoking dotnet");
    assert_eq!(error.exit_code, 2);
    assert_eq!(
        error.payload["error"]["code"],
        "bridge_release_lane_unresolved"
    );
    assert_eq!(error.payload["error"]["gameVersion"], "v0.100.0");
    assert_eq!(
        fs::read_to_string(stage_dir.join("existing")).unwrap(),
        "preserve"
    );

    let launch_error = auto_install_error(
        "game launch",
        &layout,
        &BridgeLayoutIssue::MissingFile("spirectlbridge.json".to_string()),
        error,
    );
    assert_eq!(
        launch_error.payload["error"]["cause"]["gameVersion"],
        "v0.100.0"
    );
    assert!(
        launch_error.payload["error"]["cause"]["message"]
            .as_str()
            .unwrap()
            .contains("has no API lane in this sts2 build")
    );
}

/// The archive name is not a claim; the manifest inside it is. A payload whose
/// own manifest names another lane is rejected rather than installed.
#[test]
fn release_bridge_rejects_an_archive_whose_manifest_claims_another_lane() {
    let temp = tempfile::tempdir().expect("temp dir");
    let version = "9.8.7";
    let lane = crate::game_build::releasable_api_lanes()[0];
    let cache_dir = temp.path().join("release-cache").join(version).join(lane);
    fs::create_dir_all(&cache_dir).expect("cache dir");
    let archive_name = format!("spirectlbridge-v{version}-{lane}.zip");
    // Named for the lane this install needs, built for another one.
    let archive = release_bridge_zip_for_lane(version, "v_some_other_lane", None);
    fs::write(cache_dir.join(&archive_name), &archive).expect("cache archive");
    fs::write(
        cache_dir.join(format!("spirectlbridge-v{version}-{lane}.manifest.json")),
        serde_json::to_vec(&json!({
            "schemaVersion": RELEASE_MANIFEST_SCHEMA,
            "version": version,
            "archive": { "name": archive_name, "sha256": sha256_hex(&archive) }
        }))
        .expect("release manifest"),
    )
    .expect("cache manifest");

    let stage_dir = temp.path().join("stage");
    fs::create_dir_all(&stage_dir).expect("stage dir");
    let release_info = release_info_for("v0.111.0", 1_692_500_715);
    let error = stage_release_bridge(
        "test",
        temp.path(),
        &stage_dir,
        version,
        Some(lane),
        Some(&release_info),
        &temp.path().join("release_info.json"),
        false,
    )
    .expect_err("a mis-named archive must be rejected");

    assert_eq!(
        error.payload["error"]["code"],
        "bridge_release_lane_mismatch"
    );
    assert!(
        error.payload["error"]["message"]
            .as_str()
            .expect("message")
            .contains("'v_some_other_lane'")
    );
}

#[test]
fn release_bridge_archive_rejects_checksum_mismatch_and_unsafe_or_forbidden_entries() {
    let temp = tempfile::tempdir().expect("temp dir");
    let archive = release_bridge_zip("1.0.0", None);
    let archive_path = temp.path().join("bridge.zip");
    fs::write(&archive_path, &archive).expect("archive");
    let manifest = BridgeReleaseManifest {
        schema_version: RELEASE_MANIFEST_SCHEMA.to_string(),
        version: "1.0.0".to_string(),
        archive: BridgeReleaseArchive {
            name: "bridge.zip".to_string(),
            sha256: "0".repeat(64),
        },
    };
    let checksum_error =
        verify_release_archive("test", &archive_path, &manifest).expect_err("bad digest");
    assert_eq!(
        checksum_error.payload["error"]["code"],
        "bridge_release_checksum_invalid"
    );

    let unsafe_archive =
        release_bridge_zip("1.0.0", Some(("spirectlbridge/../../outside", b"nope")));
    let unsafe_error = extract_release_bridge(
        "test",
        &unsafe_archive,
        &temp.path().join("unsafe-stage"),
        "1.0.0",
    )
    .expect_err("unsafe archive rejected");
    assert_eq!(
        unsafe_error.payload["error"]["code"],
        "bridge_release_archive_invalid"
    );

    let forbidden_archive = release_bridge_zip(
        "1.0.0",
        Some(("spirectlbridge/GodotSharp.dll", b"reference")),
    );
    let forbidden_error = extract_release_bridge(
        "test",
        &forbidden_archive,
        &temp.path().join("forbidden-stage"),
        "1.0.0",
    )
    .expect_err("forbidden assembly rejected");
    assert_eq!(
        forbidden_error.payload["error"]["code"],
        "bridge_release_archive_invalid"
    );

    let stale_archive = release_bridge_zip("0.9.0", None);
    let version_error = extract_release_bridge(
        "test",
        &stale_archive,
        &temp.path().join("stale-stage"),
        "1.0.0",
    )
    .expect_err("stale archive rejected");
    assert_eq!(
        version_error.payload["error"]["code"],
        "bridge_release_version_mismatch"
    );
}

#[test]
fn install_bridge_restart_preserves_profile_only_when_install_declined_seeding() {
    let foreign = json!({"foreignInstall": true, "status": "completed"});
    let skipped = json!({"foreignInstall": false, "status": "skipped", "reason": "requested"});
    let local = json!({"foreignInstall": false, "status": "completed"});

    assert_eq!(
        restart_settings_policy(false, Some(&foreign)),
        InstanceSettingsPolicy::Preserve
    );
    assert_eq!(
        restart_settings_policy(true, Some(&local)),
        InstanceSettingsPolicy::Preserve
    );
    // Skipping the load-order rewrite must still seed a fresh instance on relaunch.
    assert_eq!(
        restart_settings_policy(false, Some(&skipped)),
        InstanceSettingsPolicy::SeedFromHost
    );
    assert_eq!(
        restart_settings_policy(false, Some(&local)),
        InstanceSettingsPolicy::SeedFromHost
    );
    assert_eq!(
        restart_settings_policy(false, None),
        InstanceSettingsPolicy::SeedFromHost
    );
}

const STARTUP_HEADER: &str = "MegaDot v4.5.1.m.14.mono.custom_build - https://godotengine.org";
const STARTUP_XDG_WARNING: &str = "WARNING: Can't obtain the XDG decoration manager. Libdecor will be used for drawing CSDs, if available.";
const STARTUP_RENDERER: &str = "Vulkan 1.4.329 - Forward+ - Using Device #0: NVIDIA";
const STARTUP_STEAM_FAILURE: &str =
    "[ERROR] Steamworks initialization failed! Result: k_ESteamAPIInitResult_NoSteamClient";
const STARTUP_MOD: &str = "[INFO] Loading assembly DLL example.dll";
const STARTUP_BRIDGE: &str =
    "[INFO] [spirectl] Live unix-socket bridge host started at <endpoint> (source: env).";

#[test]
fn startup_stages_follow_observed_log_markers() {
    let cases = [
        (vec![], "no_log"),
        (vec!["  "], "no_log"),
        (vec!["wrapper starting"], "unknown"),
        (vec![STARTUP_HEADER], "engine_started"),
        (vec![STARTUP_HEADER, STARTUP_XDG_WARNING], "display_init"),
        (
            vec![STARTUP_HEADER, STARTUP_XDG_WARNING, STARTUP_RENDERER],
            "renderer_started",
        ),
        (
            vec![STARTUP_RENDERER, STARTUP_STEAM_FAILURE],
            "steam_init_failed",
        ),
        (vec![STARTUP_RENDERER, STARTUP_MOD], "mods_loading"),
        (vec![STARTUP_MOD, STARTUP_BRIDGE], "bridge_started"),
    ];
    for (lines, expected) in cases {
        let mut evidence = StartupLogEvidence::default();
        for line in lines {
            evidence.observe(line);
        }
        let (stage, hint) = evidence.stage_and_hint();
        assert_eq!(stage, expected);
        assert!(!hint.is_empty());
        assert!(!hint.contains('\n'));
        if stage == "display_init" {
            assert!(hint.contains("game.launchArgs: [\"--display-driver\",\"x11\"]"));
        }
    }
}

#[test]
fn startup_later_stages_override_display_warnings_in_either_stream_order() {
    for lines in [
        vec![
            STARTUP_BRIDGE,
            STARTUP_RENDERER,
            STARTUP_XDG_WARNING,
            STARTUP_HEADER,
        ],
        vec![
            STARTUP_HEADER,
            STARTUP_XDG_WARNING,
            STARTUP_RENDERER,
            STARTUP_BRIDGE,
        ],
    ] {
        let mut evidence = StartupLogEvidence::default();
        for line in lines {
            evidence.observe(line);
        }
        assert_eq!(evidence.stage_and_hint().0, "bridge_started");
    }
}

fn startup_test_capture(dir: &Path, stdout: &str, stderr: &str) -> LaunchOutputCapture {
    let capture = LaunchOutputCapture {
        dir: dir.to_path_buf(),
        stdout_path: dir.join("stdout.log"),
        stderr_path: dir.join("stderr.log"),
        latest_stdout_path: dir.join("latest-stdout.log"),
        latest_stderr_path: dir.join("latest-stderr.log"),
        wrapper_configured: true,
    };
    fs::write(&capture.stdout_path, stdout).unwrap();
    fs::write(&capture.stderr_path, stderr).unwrap();
    capture
}

#[test]
fn startup_timeout_and_early_exit_expose_stage_hint_and_process_state() {
    let dir = tempfile::tempdir().unwrap();
    with_xdg_data_home(dir.path(), || {
        let layout = mod_load_order_test_layout(dir.path());
        let capture = startup_test_capture(dir.path(), STARTUP_HEADER, STARTUP_XDG_WARNING);
        let timeout = wait_timeout_error(
            "game launch",
            &layout,
            90000,
            250,
            2,
            90000,
            json!({}),
            None,
            None,
            Some(&capture),
            &[],
        );
        assert_eq!(timeout.payload["error"]["startupStage"], "display_init");
        assert!(
            timeout.payload["error"]["startupHint"]
                .as_str()
                .unwrap()
                .contains("x11")
        );
        assert!(
            timeout.payload["error"]["launchDiagnostics"]["processState"]["processes"].is_array()
        );

        #[cfg(unix)]
        let status = ExitStatus::from_raw(256);
        #[cfg(windows)]
        let status = {
            use std::os::windows::process::ExitStatusExt;
            ExitStatus::from_raw(1)
        };
        let exited = launch_wait_error(
            "game launch",
            &layout,
            1,
            10,
            u32::MAX,
            &status,
            None,
            None,
            Some(&capture),
            &[],
        );
        assert_eq!(exited.payload["error"]["startupStage"], "display_init");
        assert_eq!(exited.payload["error"]["code"], "launch_exited_before_ipc");

        let attach = wait_timeout_error(
            "game attach",
            &layout,
            100,
            10,
            1,
            100,
            json!({}),
            None,
            None,
            None,
            &[],
        );
        assert!(attach.payload["error"].get("startupStage").is_none());
    });
}

#[test]
fn startup_uses_early_markers_beyond_the_displayed_log_tail() {
    let dir = tempfile::tempdir().unwrap();
    let capture = startup_test_capture(
        dir.path(),
        &format!(
            "{STARTUP_RENDERER}\n{STARTUP_BRIDGE}\n{}",
            "later message\n".repeat(100)
        ),
        STARTUP_XDG_WARNING,
    );
    let mut error = json!({"launchDiagnostics": {}});
    add_startup_diagnostics(&mut error, None, Some(&capture), &[], None);
    assert_eq!(error["startupStage"], "bridge_started");
}

#[test]
fn startup_no_log_and_steam_failure_errors_have_actionable_stages() {
    let dir = tempfile::tempdir().unwrap();
    let layout = mod_load_order_test_layout(dir.path());
    let error = wait_timeout_error(
        "game launch",
        &layout,
        100,
        10,
        1,
        100,
        json!({}),
        None,
        None,
        None,
        &[],
    );
    assert_eq!(error.payload["error"]["startupStage"], "no_log");
    let error = steam_initialization_error(
        "game launch",
        &layout,
        1,
        100,
        Path::new("log"),
        STARTUP_STEAM_FAILURE,
        json!({}),
        None,
        None,
    );
    assert_eq!(error.payload["error"]["startupStage"], "steam_init_failed");
}

#[cfg(target_os = "linux")]
#[test]
fn startup_proc_state_counts_wait_channels_and_missing_samples() {
    let dir = tempfile::tempdir().unwrap();
    let process = dir.path().join("42");
    fs::create_dir_all(process.join("task/42")).unwrap();
    fs::create_dir_all(process.join("task/43")).unwrap();
    fs::create_dir_all(process.join("task/44")).unwrap();
    fs::create_dir_all(process.join("task/45")).unwrap();
    fs::write(
        process.join("status"),
        "State:\tS (sleeping)\nThreads:\t4\n",
    )
    .unwrap();
    fs::write(process.join("task/42/wchan"), "futex_wait_queue\n").unwrap();
    fs::write(process.join("task/43/wchan"), "futex_wait_queue\n").unwrap();
    fs::write(process.join("task/44/wchan"), "do_poll.constprop.0\n").unwrap();
    let state = startup_proc_state(dir.path(), 42);
    assert_eq!(state["state"], "S (sleeping)");
    assert_eq!(state["threadCount"], 4);
    assert_eq!(state["sampledThreadCount"], 4);
    assert_eq!(
        state["wchanSummary"],
        json!({"futex_wait_queue": 2, "do_poll.constprop.0": 1})
    );
    assert_eq!(state["unavailableWchanThreads"], 1);
    let missing = startup_proc_state(dir.path(), 99);
    assert_eq!(missing["available"], false);
    assert!(missing["threadCount"].is_null());
    assert!(missing["wchanSummary"].is_null());
}

#[test]
fn startup_retry_retains_full_previous_failure_in_compact_success() {
    let failure = json!({
        "code": "launch_timeout", "elapsedMs": 90000,
        "startupStage": "display_init", "startupHint": "Use x11 under headless gamescope.",
        "recentLogs": {"entries": [STARTUP_HEADER]},
        "launchDiagnostics": {"processState": {"processes": [{"pid": 42, "threadCount": 15}]}}
    });
    let mut result = json!({"launch": {"status": "attached", "retry": {"attempted": true}}});
    retain_previous_launch_failure(&mut result, &failure);
    assert_eq!(result["launchDiagnostics"]["previousAttempts"][0], failure);
    let compact = compact_game_launch_json(result);
    assert_eq!(compact["launchDiagnostics"]["previousAttempts"][0], failure);
    assert_eq!(compact["launch"]["retry"]["attempted"], true);
    let direct = compact_game_launch_json(json!({"launch": {"status": "attached"}}));
    assert!(direct.get("launchDiagnostics").is_none());
}

#[cfg(target_os = "linux")]
#[test]
fn startup_godot_cursor_ignores_old_markers_and_reads_replacement_log() {
    let dir = tempfile::tempdir().unwrap();
    with_xdg_data_home(dir.path(), || {
        let logs = dir.path().join("SlayTheSpire2/logs");
        fs::create_dir_all(&logs).unwrap();
        let log = logs.join("godot.log");
        fs::write(&log, format!("{STARTUP_BRIDGE}\n{STARTUP_STEAM_FAILURE}\n")).unwrap();
        let cursor = bridge::capture_relevant_log_cursor();
        fs::copy(&log, logs.join("godot-previous.log")).unwrap();
        fs::write(&log, format!("{STARTUP_HEADER}\n{STARTUP_XDG_WARNING}\n")).unwrap();
        let mut error = json!({"launchDiagnostics": {}});
        add_startup_diagnostics(&mut error, Some(&cursor), None, &[], None);
        assert_eq!(error["startupStage"], "display_init");
    });
}

#[cfg(target_os = "linux")]
fn assert_startup_cursor_reads_repeated_stall(archived_stall: bool) {
    let dir = tempfile::tempdir().unwrap();
    with_xdg_data_home(dir.path(), || {
        let logs = dir.path().join("SlayTheSpire2/logs");
        fs::create_dir_all(&logs).unwrap();
        let log = logs.join("godot.log");
        let stall = format!("{STARTUP_HEADER}\n{STARTUP_XDG_WARNING}\n");
        if archived_stall {
            fs::write(logs.join("godot-old.log"), &stall).unwrap();
            fs::write(
                &log,
                format!("{STARTUP_BRIDGE}\n{}", "successful launch\n".repeat(30)),
            )
            .unwrap();
        } else {
            fs::write(&log, &stall).unwrap();
            fs::OpenOptions::new()
                .write(true)
                .open(&log)
                .unwrap()
                .set_modified(SystemTime::UNIX_EPOCH)
                .unwrap();
        }
        let cursor = bridge::capture_relevant_log_cursor();
        fs::copy(&log, logs.join("godot-previous.log")).unwrap();
        fs::write(&log, &stall).unwrap();

        let mut visited = Vec::new();
        bridge::visit_relevant_log_lines_since(&cursor, |path, line| {
            visited.push((path.to_path_buf(), line.to_string()));
        });
        assert_eq!(
            visited,
            vec![
                (log.clone(), STARTUP_HEADER.to_string()),
                (log.clone(), STARTUP_XDG_WARNING.to_string()),
            ]
        );
        let tail = bridge::recent_relevant_log_tail_since(&cursor, 40, 8192);
        assert_eq!(tail.entries.len(), 2);
        assert!(tail.entries.iter().all(|entry| entry.log_path == log));
        let mut error = json!({"launchDiagnostics": {}});
        add_startup_diagnostics(&mut error, Some(&cursor), None, &[], None);
        assert_eq!(error["startupStage"], "display_init");
    });
}

#[cfg(target_os = "linux")]
#[test]
fn startup_cursor_reads_stall_repeated_from_an_existing_archive() {
    assert_startup_cursor_reads_repeated_stall(true);
}

#[cfg(target_os = "linux")]
#[test]
fn startup_cursor_reads_identical_stall_after_rotation() {
    assert_startup_cursor_reads_repeated_stall(false);
}

#[cfg(target_os = "linux")]
#[test]
fn startup_cursor_ignores_unchanged_archive_matching_rotated_log() {
    let dir = tempfile::tempdir().unwrap();
    with_xdg_data_home(dir.path(), || {
        let logs = dir.path().join("SlayTheSpire2/logs");
        fs::create_dir_all(&logs).unwrap();
        let log = logs.join("godot.log");
        let stall = format!("{STARTUP_HEADER}\n{STARTUP_XDG_WARNING}\n");
        fs::write(logs.join("godot-old.log"), &stall).unwrap();
        fs::write(&log, &stall).unwrap();
        let cursor = bridge::capture_relevant_log_cursor();

        fs::copy(&log, logs.join("godot-previous.log")).unwrap();
        fs::write(&log, format!("{STARTUP_HEADER}\n")).unwrap();

        let mut visited = Vec::new();
        bridge::visit_relevant_log_lines_since(&cursor, |path, line| {
            visited.push((path.to_path_buf(), line.to_string()));
        });
        assert_eq!(visited, vec![(log.clone(), STARTUP_HEADER.to_string())]);
        let tail = bridge::recent_relevant_log_tail_since(&cursor, 40, 8192);
        assert_eq!(tail.entries.len(), 1);
        assert_eq!(tail.entries[0].log_path, log);
        assert_eq!(tail.entries[0].line, STARTUP_HEADER);
        let mut error = json!({"launchDiagnostics": {}});
        add_startup_diagnostics(&mut error, Some(&cursor), None, &[], None);
        assert_eq!(error["startupStage"], "engine_started");
    });
}

include!("lifecycle/assembly_metadata_fixture.rs");

fn bridge_lane_fixture(game_root: &Path, version: &str) -> ResolvedLiveBridgeLayout {
    fs::create_dir_all(game_root.join("assemblies")).unwrap();
    fs::write(
        game_root.join("release_info.json"),
        json!({"version": version, "main_assembly_hash": 123}).to_string(),
    )
    .unwrap();
    ResolvedLiveBridgeLayout {
        game_path: game_root.to_path_buf(),
        assemblies_dir: game_root.join("assemblies"),
        mods_dir: game_root.join("mods"),
        mod_dir: game_root.join("mods/spirectlbridge"),
        endpoint: LiveBridgeEndpoint::Tcp("127.0.0.1:12345".to_string()),
        used_discovered_game_path: false,
        derived_assemblies_dir_from_game_path: false,
    }
}

fn seed_source_bridge(publish: &Path, lane: &str, version: &str) {
    fs::create_dir_all(publish).unwrap();
    let loader = publish.parent().unwrap().join("loader");
    fs::create_dir_all(&loader).unwrap();
    fs::write(loader.join("spirectlbridge.dll"), b"loader").unwrap();
    fs::write(
        publish.join("Spirectl.BridgeMod.Sts2Host.dll"),
        bridge_metadata_dll(&[
            ("SpirectlSts2ApiLane", lane),
            ("SpirectlBuiltAgainstGameVersion", version),
            ("SpirectlBuiltAgainstMainAssemblyHash", "123"),
        ]),
    )
    .unwrap();
    fs::write(publish.join("Spirectl.BridgeMod.dll"), b"library").unwrap();
}

/// The folder `bridge_lane_fixture`'s install (hash 123) builds into.
fn fixture_build_dir(artifacts_root: &Path, lane: &str, version: &str) -> PathBuf {
    artifacts_root.join(lane).join(format!("{version}-123"))
}

#[test]
fn bridge_lane_each_game_build_gets_its_own_folder() {
    let root = Path::new("artifacts/live-bridge");
    let folder = |lane: &str, version: &str, hash: Option<i64>| {
        bridge_build_artifacts_dir(
            root,
            lane,
            &game_build::GameReleaseInfo {
                version: version.to_string(),
                commit: String::new(),
                main_assembly_hash: hash,
            },
        )
    };
    assert_eq!(
        folder("v113", "v0.113.0", Some(123)),
        root.join("v113/v0.113.0-123")
    );
    assert_ne!(
        folder("v113", "v0.114.1", Some(123)),
        folder("v113", "v0.114.1", Some(123 + (1 << 32))),
        "hashes that differ only above 32 bits"
    );
    assert_ne!(
        folder("v113", "v0.113.0", Some(123)),
        folder("v113", "v0.115.0", Some(123)),
        "two game versions of one lane"
    );
    assert_ne!(
        folder("v113", "v0.115.0", Some(123)),
        folder("v113", "v0.115.0", Some(124)),
        "one version string, two builds"
    );
    assert_eq!(
        folder("v111", "v0.111.0", None),
        root.join("v111/v0.111.0-nohash")
    );
}

#[test]
fn bridge_lane_source_build_keeps_msbuild_output_in_the_build_folder() {
    let build_root = Path::new("/artifacts/live-bridge/v113/v0.115.0-0000007b");
    let commands = source_bridge_dotnet_args(
        Path::new("/repo"),
        Path::new("/game/assemblies"),
        build_root,
    );
    for (args, verb, output) in [
        (&commands[0], "build", "loader"),
        (&commands[1], "publish", "host-publish"),
    ] {
        assert_eq!(args[0], verb);
        assert_eq!(
            args[2..4],
            [
                "--output".to_string(),
                build_root.join(output).display().to_string()
            ]
        );
        for property in [
            "-p:Sts2AssembliesDir=/game/assemblies".to_string(),
            format!(
                "-p:SpirectlConsumerBuildDir={}",
                build_root.join("build").display()
            ),
        ] {
            assert!(args.contains(&property), "{property} missing from {args:?}");
        }
    }
}

#[test]
fn bridge_lane_staged_library_from_another_lane_is_refused() {
    let temp = tempfile::tempdir().unwrap();
    let layout = bridge_lane_fixture(&temp.path().join("target"), "v0.113.0");
    let target = game_build::read_release_info(&layout.game_path).unwrap();
    let publish = temp.path().join("build/host-publish");
    let stage = temp.path().join("stage");
    let other_lane = bridge_metadata_dll(&[("SpirectlSts2ApiLane", "v111")]);
    for (folder, name) in [
        ("host-publish", "Spirectl.Sts2.dll"),
        ("loader", "spirectlbridge.dll"),
    ] {
        seed_source_bridge(&publish, "v113", "v0.113.0");
        let path = temp.path().join("build").join(folder).join(name);
        fs::write(&path, &other_lane).unwrap();
        let error = stage_source_bridge(
            "test",
            &layout,
            temp.path(),
            &publish,
            &stage,
            "1.0.0",
            Some(&target),
            false,
        )
        .unwrap_err();
        assert_eq!(error.payload["error"]["code"], "bridge_lane_mismatch");
        assert_eq!(error.payload["error"]["compiledLane"], "v111");
        assert_eq!(
            error.payload["error"]["assembly"],
            stage.join(name).display().to_string()
        );
        assert!(error.payload["error"]["hostDll"].is_null());
        let message = error.payload["error"]["message"].as_str().unwrap();
        assert!(message.contains(name), "{message}");
        assert!(!stage.join(BRIDGE_MANIFEST_NAME).exists());
        fs::remove_file(&path).unwrap();
    }
}

#[test]
fn bridge_lane_source_no_build_refuses_stale_and_missing_metadata() {
    let temp = tempfile::tempdir().unwrap();
    let layout = bridge_lane_fixture(&temp.path().join("target"), "v0.114.0");
    let target = game_build::read_release_info(&layout.game_path).unwrap();
    let publish = temp.path().join("v113/host-publish");
    let stage = temp.path().join("stage");
    for (lane, version, missing) in [
        ("v111", "v0.111.0", false),
        ("v113", "v0.113.0", false),
        ("v113", "v0.113.1", true),
    ] {
        seed_source_bridge(&publish, lane, version);
        if missing {
            fs::write(
                publish.join("Spirectl.BridgeMod.Sts2Host.dll"),
                b"no metadata",
            )
            .unwrap();
        }
        let error = stage_source_bridge(
            "test",
            &layout,
            temp.path(),
            &publish,
            &stage,
            "1.0.0",
            Some(&target),
            false,
        )
        .unwrap_err();
        assert_eq!(error.exit_code, 2);
        assert_eq!(error.payload["error"]["code"], "bridge_lane_mismatch");
        assert!(
            error.payload["error"]["message"]
                .as_str()
                .unwrap()
                .contains("without --no-build")
        );
        assert!(!stage.join(BRIDGE_MANIFEST_NAME).exists());
        assert!(!layout.mods_dir.exists());
    }
}

#[test]
fn bridge_lane_source_refuses_different_assemblies_before_build() {
    let temp = tempfile::tempdir().unwrap();
    let mut layout = bridge_lane_fixture(&temp.path().join("target"), "v0.113.0");
    let other = bridge_lane_fixture(&temp.path().join("other"), "v0.111.0");
    layout.assemblies_dir = other.assemblies_dir;
    let target = game_build::read_release_info(&layout.game_path).unwrap();
    let stage = temp.path().join("stage");
    let error = stage_source_bridge(
        "test",
        &layout,
        temp.path(),
        &temp.path().join("v113/host-publish"),
        &stage,
        "1.0.0",
        Some(&target),
        true,
    )
    .unwrap_err();
    assert_eq!(error.payload["error"]["code"], "bridge_lane_mismatch");
    let message = error.payload["error"]["message"].as_str().unwrap();
    for value in [
        layout.game_path.to_str().unwrap(),
        layout.assemblies_dir.to_str().unwrap(),
        "v0.113.0",
        "v0.111.0",
    ] {
        assert!(message.contains(value), "{message}");
    }
    assert!(!stage.exists(), "refuse before building or staging");
    assert!(!layout.mods_dir.exists());
}

#[test]
fn bridge_lane_source_refuses_assemblies_of_another_build_of_the_same_version() {
    let temp = tempfile::tempdir().unwrap();
    let mut layout = bridge_lane_fixture(&temp.path().join("target"), "v0.114.1");
    let other = bridge_lane_fixture(&temp.path().join("other"), "v0.114.1");
    layout.assemblies_dir = other.assemblies_dir;
    let target = game_build::read_release_info(&layout.game_path).unwrap();
    let stage = temp.path().join("stage");
    for release_info in [
        json!({"version": "v0.114.1", "main_assembly_hash": 456}),
        json!({"version": "v0.114.1"}),
    ] {
        fs::write(
            temp.path().join("other/release_info.json"),
            release_info.to_string(),
        )
        .unwrap();
        let error = stage_source_bridge(
            "test",
            &layout,
            temp.path(),
            &temp.path().join("build/host-publish"),
            &stage,
            "1.0.0",
            Some(&target),
            true,
        )
        .unwrap_err();
        assert_eq!(error.payload["error"]["code"], "bridge_lane_mismatch");
        let message = error.payload["error"]["message"].as_str().unwrap();
        assert!(message.contains("main_assembly_hash 123"), "{message}");
        assert!(!stage.exists(), "refuse before building or staging");
    }
}

#[test]
fn bridge_lane_reuse_refuses_a_publish_compiled_for_another_hash() {
    let temp = tempfile::tempdir().unwrap();
    let layout = bridge_lane_fixture(&temp.path().join("target"), "v0.114.1");
    fs::create_dir_all(&layout.mod_dir).unwrap();
    let marker = layout.mod_dir.join("keep.txt");
    fs::write(&marker, "installed bridge").unwrap();
    let mut config = AppConfig::default();
    config.artifacts.dir = temp.path().join("artifacts").display().to_string();
    let publish = fixture_build_dir(
        &Path::new(&config.artifacts.dir).join("live-bridge"),
        "v113",
        "v0.114.1",
    )
    .join("host-publish");
    for compiled_hash in [Some("456"), None] {
        seed_source_bridge(&publish, "v113", "v0.114.1");
        let mut metadata = vec![
            ("SpirectlSts2ApiLane", "v113"),
            ("SpirectlBuiltAgainstGameVersion", "v0.114.1"),
        ];
        metadata.extend(compiled_hash.map(|hash| ("SpirectlBuiltAgainstMainAssemblyHash", hash)));
        fs::write(
            publish.join("Spirectl.BridgeMod.Sts2Host.dll"),
            bridge_metadata_dll(&metadata),
        )
        .unwrap();
        let error = deploy_bridge(
            "game install-bridge",
            &config,
            &layout,
            BridgeDeployOptions {
                no_build: true,
                force: true,
                skip_mod_load_order: true,
                ..Default::default()
            },
        )
        .unwrap_err();
        assert_eq!(error.payload["error"]["code"], "bridge_lane_mismatch");
        let message = error.payload["error"]["message"].as_str().unwrap();
        assert!(message.contains("main_assembly_hash"), "{message}");
        assert!(message.contains("without --no-build"), "{message}");
        assert_eq!(fs::read_to_string(&marker).unwrap(), "installed bridge");
        assert_eq!(fs::read_dir(&layout.mod_dir).unwrap().count(), 1);
    }
}

#[test]
fn bridge_lane_release_refuses_a_nested_library_from_another_lane() {
    let temp = tempfile::tempdir().unwrap();
    let version = "9.8.7";
    seed_release_cache_lane(temp.path(), version, "v111");
    let other_lane = bridge_metadata_dll(&[("SpirectlSts2ApiLane", "v113")]);
    let archive = release_bridge_zip(
        version,
        Some(("spirectlbridge/lib/Spirectl.Example.dll", &other_lane)),
    );
    let cache = temp.path().join("release-cache").join(version).join("v111");
    let archive_name = format!("spirectlbridge-v{version}-v111.zip");
    fs::write(cache.join(&archive_name), &archive).unwrap();
    fs::write(
        cache.join(format!("spirectlbridge-v{version}-v111.manifest.json")),
        json!({
            "schemaVersion": RELEASE_MANIFEST_SCHEMA,
            "version": version,
            "archive": {"name": archive_name, "sha256": sha256_hex(&archive)}
        })
        .to_string(),
    )
    .unwrap();
    let stage = temp.path().join("stage");
    fs::create_dir_all(&stage).unwrap();
    let error = stage_release_bridge(
        "test",
        temp.path(),
        &stage,
        version,
        Some("v111"),
        None,
        &temp.path().join("release_info.json"),
        false,
    )
    .unwrap_err();
    assert_eq!(error.payload["error"]["code"], "bridge_lane_mismatch");
    assert_eq!(error.payload["error"]["compiledLane"], "v113");
    let message = error.payload["error"]["message"].as_str().unwrap();
    assert!(message.contains("Spirectl.Example.dll"), "{message}");
}

#[test]
fn bridge_lane_matching_source_publish_stamps_compiled_identity_and_stable_hash() {
    let temp = tempfile::tempdir().unwrap();
    for (lane, version) in [
        ("v111", "v0.111.0"),
        ("v113", "v0.113.0"),
        ("v113", "v0.113.1"),
        ("v113", "v0.114.0"),
        ("v113", "v0.120.0"),
    ] {
        let layout = bridge_lane_fixture(&temp.path().join(lane), version);
        let target = game_build::read_release_info(&layout.game_path).unwrap();
        let publish = temp
            .path()
            .join("artifacts")
            .join(lane)
            .join("host-publish");
        let stage = temp.path().join(lane).join("stage");
        seed_source_bridge(&publish, lane, version);
        let mut hashes = Vec::new();
        for _ in 0..2 {
            let result = stage_source_bridge(
                "test",
                &layout,
                temp.path(),
                &publish,
                &stage,
                "1.0.0",
                Some(&target),
                false,
            )
            .unwrap();
            assert_eq!(result["sts2ApiLane"], lane);
            let warnings = result["warnings"].as_array().unwrap();
            if version == "v0.120.0" {
                assert_eq!(warnings.len(), 1);
                assert_eq!(warnings[0]["code"], "untested_game_build");
                assert_eq!(warnings[0]["apiLane"], lane);
            } else {
                assert!(warnings.is_empty());
            }
            let manifest: Value =
                serde_json::from_slice(&fs::read(stage.join(BRIDGE_MANIFEST_NAME)).unwrap())
                    .unwrap();
            assert_eq!(
                manifest["buildIdentity"]["builtAgainstGame"]["version"],
                version
            );
            assert_eq!(
                manifest["buildIdentity"]["builtAgainstGame"]["mainAssemblyHash"],
                123
            );
            hashes.push(stage_content_hash("test", &stage).unwrap());
        }
        assert_eq!(hashes[0], hashes[1]);
    }
}

#[test]
fn bridge_lane_metadata_reader_fails_closed_on_truncation_duplicates_and_nonassembly_values() {
    let key = "SpirectlSts2ApiLane";
    let dll = bridge_metadata_dll(&[(key, "v113")]);
    assert_eq!(assembly_metadata::read(&dll, key).as_deref(), Some("v113"));
    for length in 0..dll.len() {
        assert_eq!(assembly_metadata::read(&dll[..length], key), None);
    }
    assert_eq!(
        assembly_metadata::read(&bridge_metadata_dll(&[(key, "v111"), (key, "v113")]), key),
        None
    );
    let mut nonassembly = dll;
    // CustomAttribute follows the tables header, TypeRef, and MemberRef.
    nonassembly[0x280 + 72 + 40 + 12] = 32; // Module owner instead of Assembly.
    assert_eq!(assembly_metadata::read(&nonassembly, key), None);
}

#[test]
fn bridge_lane_deploy_refusal_preserves_existing_mod_and_ignores_shared_publish() {
    let temp = tempfile::tempdir().unwrap();
    let layout = bridge_lane_fixture(&temp.path().join("target"), "v0.113.0");
    fs::create_dir_all(&layout.mod_dir).unwrap();
    let marker = layout.mod_dir.join("keep.txt");
    fs::write(&marker, "installed bridge").unwrap();
    let mut config = AppConfig::default();
    config.artifacts.dir = temp.path().join("artifacts").display().to_string();
    let root = Path::new(&config.artifacts.dir).join("live-bridge");
    // Neither a lane-wide publish nor another version of this lane is reused,
    // however well its metadata matches.
    seed_source_bridge(&root.join("host-publish"), "v113", "v0.113.0");
    seed_source_bridge(&root.join("v113/host-publish"), "v113", "v0.113.0");
    seed_source_bridge(
        &fixture_build_dir(&root, "v113", "v0.115.0").join("host-publish"),
        "v113",
        "v0.113.0",
    );
    for stale_lane in [false, true] {
        if stale_lane {
            seed_source_bridge(
                &fixture_build_dir(&root, "v113", "v0.113.0").join("host-publish"),
                "v111",
                "v0.111.0",
            );
        }
        let error = deploy_bridge(
            "game install-bridge",
            &config,
            &layout,
            BridgeDeployOptions {
                no_build: true,
                force: true,
                ..Default::default()
            },
        )
        .unwrap_err();
        assert_eq!(error.payload["error"]["code"], "bridge_lane_mismatch");
        assert_eq!(fs::read_to_string(&marker).unwrap(), "installed bridge");
        assert_eq!(fs::read_dir(&layout.mod_dir).unwrap().count(), 1);
    }
}

#[test]
fn bridge_lane_matching_deploy_skips_identical_content_and_force_recopies() {
    let temp = tempfile::tempdir().unwrap();
    let layout = bridge_lane_fixture(&temp.path().join("target"), "v0.114.1");
    let mut config = AppConfig::default();
    config.artifacts.dir = temp.path().join("artifacts").display().to_string();
    let publish = fixture_build_dir(
        &Path::new(&config.artifacts.dir).join("live-bridge"),
        "v113",
        "v0.114.1",
    )
    .join("host-publish");
    seed_source_bridge(&publish, "v113", "v0.114.1");
    for (force, expected, reason) in [
        (false, true, "not_installed"),
        (false, false, "content_unchanged"),
        (true, true, "forced"),
    ] {
        let result = deploy_bridge(
            "game install-bridge",
            &config,
            &layout,
            BridgeDeployOptions {
                no_build: true,
                force,
                skip_mod_load_order: true,
                ..Default::default()
            },
        )
        .unwrap();
        assert_eq!(result["installed"], expected);
        assert_eq!(result["reason"], reason);
        assert_eq!(result["gameBuild"]["apiLane"], "v113");
        assert_eq!(result["warnings"][0]["code"], "untested_game_build");
        assert_eq!(result["warnings"][0]["gameVersion"], "v0.114.1");
        assert_eq!(result["build"]["publishDir"], publish.display().to_string());
    }
}

#[test]
fn bridge_lane_release_refuses_compiled_metadata_that_disagrees_with_manifest() {
    let temp = tempfile::tempdir().unwrap();
    let version = "9.8.7";
    let lane = game_build::releasable_api_lanes()[0];
    seed_release_cache_lane(temp.path(), version, lane);
    let archive = release_bridge_zip_for_compiled_lane(version, lane, "wrong-lane", None);
    let archive_name = format!("spirectlbridge-v{version}-{lane}.zip");
    let cache = temp.path().join("release-cache").join(version).join(lane);
    fs::write(cache.join(&archive_name), &archive).unwrap();
    fs::write(
        cache.join(format!("spirectlbridge-v{version}-{lane}.manifest.json")),
        json!({
            "schemaVersion": RELEASE_MANIFEST_SCHEMA,
            "version": version,
            "archive": {"name": archive_name, "sha256": sha256_hex(&archive)}
        })
        .to_string(),
    )
    .unwrap();
    let stage = temp.path().join("stage");
    fs::create_dir_all(&stage).unwrap();
    let error = stage_release_bridge(
        "test",
        temp.path(),
        &stage,
        version,
        Some(lane),
        None,
        &temp.path().join("release_info.json"),
        false,
    )
    .unwrap_err();
    assert_eq!(error.payload["error"]["code"], "bridge_lane_mismatch");
    assert_eq!(error.payload["error"]["compiledLane"], "wrong-lane");
    assert_eq!(error.payload["error"]["expectedLane"], lane);
    let message = error.payload["error"]["message"].as_str().unwrap();
    assert!(!message.contains("--no-build"), "{message}");
    assert!(message.contains("released payload"), "{message}");
}

fn named_instance_config() -> AppConfig {
    let mut config = AppConfig::default();
    config.game.active_instance = true;
    config
}

fn desktop_env(name: &str) -> Option<std::ffi::OsString> {
    (name == "DISPLAY").then(|| ":0".into())
}

fn no_display_env(_: &str) -> Option<std::ffi::OsString> {
    None
}

fn strings(values: &[&str]) -> Vec<String> {
    values.iter().map(|value| value.to_string()).collect()
}

#[test]
fn window_guard_refuses_only_a_named_instance_that_would_reach_a_display() {
    let config = named_instance_config();
    assert!(launch_would_open_window(&config, &[], false, desktop_env));
    assert!(launch_would_open_window(&config, &[], false, |name| {
        (name == "WAYLAND_DISPLAY").then(|| "wayland-0".into())
    }));
    assert!(!launch_would_open_window(
        &config,
        &[],
        false,
        no_display_env
    ));
    assert!(!launch_would_open_window(&config, &[], false, |_| Some(
        "".into()
    )));

    let no_instance = AppConfig::default();
    assert!(!launch_would_open_window(
        &no_instance,
        &[],
        false,
        desktop_env
    ));

    let mut wrapped = named_instance_config();
    wrapped.game.launch_wrapper = strings(&["gamescope", "--backend", "headless", "--"]);
    assert!(!launch_would_open_window(&wrapped, &[], false, desktop_env));
}

#[test]
fn window_guard_is_overridden_by_the_flag_or_the_config() {
    let mut config = named_instance_config();
    assert!(!launch_would_open_window(&config, &[], true, desktop_env));
    config.game.allow_window = true;
    assert!(!launch_would_open_window(&config, &[], false, desktop_env));
}

#[test]
fn window_guard_reads_the_display_the_child_gets_after_launch_env() {
    let mut config = named_instance_config();
    config.game.launch_env.insert("DISPLAY".into(), "".into());
    assert!(!launch_would_open_window(&config, &[], false, desktop_env));
    config.game.launch_env.insert("DISPLAY".into(), ":1".into());
    assert!(launch_would_open_window(
        &config,
        &[],
        false,
        no_display_env
    ));
}

#[test]
fn window_guard_resolves_the_display_driver_as_the_engine_does() {
    let headless = |args: &[&str]| selects_headless_display(&strings(args));
    assert!(headless(&["--headless"]));
    assert!(headless(&["--display-driver", "headless"]));
    assert!(!headless(&[]));
    assert!(!headless(&["--display-driver", "x11"]));
    // The last display driver argument wins.
    assert!(!headless(&["--headless", "--display-driver", "x11"]));
    assert!(headless(&["--display-driver", "x11", "--headless"]));
    // Everything after `--` or `++` is not an engine argument.
    assert!(!headless(&["--", "--headless"]));
    assert!(!headless(&["++", "--display-driver", "headless"]));
    assert!(headless(&["--headless", "--", "--display-driver", "x11"]));

    // Configured and command-line arguments are one list.
    let mut config = named_instance_config();
    config.game.launch_args = strings(&["--headless"]);
    assert!(!launch_would_open_window(&config, &[], false, desktop_env));
    assert!(launch_would_open_window(
        &config,
        &strings(&["--display-driver", "wayland"]),
        false,
        desktop_env
    ));
}

#[test]
fn window_guard_survives_a_test_profile_config_overlay() {
    let config = named_instance_config();
    let overlaid = config
        .with_yaml_overlay(serde_yaml::from_str("game: { launchArgs: [--verbose] }").unwrap())
        .unwrap();
    assert!(overlaid.game.active_instance);
}

#[test]
fn user_dir_guard_refuses_only_where_the_game_cannot_be_redirected() {
    use crate::host_paths::HostPlatform;
    let refusal = |platform, config: &AppConfig| {
        guard_user_dir(platform, config, "game launch")
            .err()
            .map(|error| (error.exit_code, error.payload["error"].clone()))
    };
    let mut config = AppConfig::default();
    assert!(refusal(HostPlatform::MacOs, &config).is_none());

    config.game.user_dir = Some("profile".into());
    assert!(refusal(HostPlatform::Linux, &config).is_none());
    assert!(refusal(HostPlatform::Windows, &config).is_none());
    let (exit_code, error) = refusal(HostPlatform::MacOs, &config).unwrap();
    assert_eq!(exit_code, 2);
    assert_eq!(error["code"], "user_dir_unsupported");
    assert_eq!(error["configKey"], "game.userDir");

    config.game.active_instance = true;
    let (_, error) = refusal(HostPlatform::MacOs, &config).unwrap();
    assert!(error["message"].as_str().unwrap().contains("--instance"));
}

/// Runs on every host: the launch either lands in the user dir or is refused before it is created.
#[test]
fn launch_never_runs_a_user_dir_against_the_players_profile() {
    let dir = tempfile::tempdir().unwrap();
    let user_dir = dir.path().join("user");
    let mut config = AppConfig::default();
    config.game.path = dir.path().display().to_string();
    config.game.launch_executable = Some(dir.path().join("game").display().to_string());
    config.game.user_dir = Some(user_dir.display().to_string());
    // A data root configured by hand loses to the user dir, in any case on Windows.
    let configured = dir.path().join("configured").display().to_string();
    for name in ["XDG_DATA_HOME", "AppData"] {
        config
            .game
            .launch_env
            .insert(name.into(), configured.clone());
    }

    let preflight = preflight_launch(&config, &[], false, LaunchPolicy::ExplicitRelaunch);
    if cfg!(target_os = "macos") {
        let error = preflight.unwrap_err();
        assert_eq!(error.payload["error"]["code"], "user_dir_unsupported");
        assert!(!user_dir.exists());
        return;
    }
    preflight.unwrap();
    let layout = ResolvedLiveBridgeLayout {
        game_path: dir.path().to_path_buf(),
        assemblies_dir: dir.path().join("assemblies"),
        mods_dir: dir.path().join("mods"),
        mod_dir: dir.path().join("mods/spirectlbridge"),
        endpoint: LiveBridgeEndpoint::UnixSocket(
            dir.path().join("bridge.sock").display().to_string(),
        ),
        used_discovered_game_path: false,
        derived_assemblies_dir_from_game_path: false,
    };
    let launch = resolve_launch_command(&config, &layout, &[], false).unwrap();
    let game_env = launch.env.into_iter().collect();
    assert_eq!(
        crate::host_paths::sts2_game_user_data_root(&game_env),
        Some(user_dir.join("SlayTheSpire2"))
    );
}

#[cfg(target_os = "linux")]
#[test]
fn window_guard_lets_an_attach_or_launch_reattach_to_a_running_game() {
    let game = tempfile::tempdir().unwrap();
    let assemblies = game.path().join("data_sts2_linux_x86_64");
    fs::create_dir_all(&assemblies).unwrap();
    fs::write(assemblies.join("sts2.dll"), []).unwrap();
    fs::write(assemblies.join("GodotSharp.dll"), []).unwrap();
    // Never created: the process match tells runs apart by this argument alone.
    let user_dir = game.path().join("user");
    let mut config = named_instance_config();
    config.game.path = game.path().display().to_string();
    config.game.assemblies_dir = Some(assemblies.display().to_string());
    config.game.launch_executable = Some("/bin/sh".into());
    config.game.user_dir = Some(user_dir.display().to_string());
    config.game.launch_env.insert("DISPLAY".into(), ":1".into());
    let args = GameLaunchArgs {
        timeout_ms: 1,
        interval_ms: 1,
        rpc_timeout_ms: 1,
        verify_stable_ms: 0,
        no_detach_session: false,
        disable_background_throttle: false,
        verbose: false,
        wait_quiescent_ms: 0,
        quiescent_stable_samples: 1,
        require_quiescent: false,
        launch_args: Vec::new(),
        allow_window: false,
    };
    let refusal = |policy| {
        preflight_launch(&config, &args.launch_args, args.allow_window, policy)
            .err()
            .map(|error| error.payload["error"]["code"].clone())
    };
    let refused = Some(json!("launch_would_open_window"));

    assert_eq!(refusal(LaunchPolicy::AttachOrLaunch), refused);

    // A builtin keeps the shell itself waiting on its stdin, under its own command line.
    let mut running = Command::new("/bin/sh")
        .args(["-c", "read line", "game", "--user-dir"])
        .arg(&user_dir)
        .stdin(Stdio::piped())
        .spawn()
        .unwrap();
    let reattach = refusal(LaunchPolicy::AttachOrLaunch);
    let relaunch = refusal(LaunchPolicy::ExplicitRelaunch);
    // A bridge layout that no longer resolves does not hide the running game.
    let mut unresolved = config.clone();
    unresolved.game.assemblies_dir = Some(game.path().join("missing").display().to_string());
    let unresolved_reattach = preflight_launch(
        &unresolved,
        &args.launch_args,
        args.allow_window,
        LaunchPolicy::AttachOrLaunch,
    );
    running.kill().unwrap();
    running.wait().unwrap();

    assert_eq!(reattach, None);
    assert_eq!(relaunch, refused);
    assert!(unresolved_reattach.is_ok(), "{unresolved_reattach:?}");
    assert!(
        !user_dir.exists(),
        "the preflight must not create the user dir"
    );
}
