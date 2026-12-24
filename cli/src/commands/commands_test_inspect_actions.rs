use super::{
    bridge_health_endpoint_json, bridge_health_next_commands, build_perspective_selector_values,
    enum_action_kind, handshake_request,
};
use crate::{
    ActSubcommand, ConsoleArgs, DevHealArgs, InspectActionsArgs, KeyArgs, KeyModifierArg, Mode,
    MouseButtonArg, MouseClickArgs, MouseCoordinateSpaceArg, MouseDragArgs, MouseMoveArgs,
    MouseSubcommand, MouseWheelArgs, PerspectiveScopeArg, TestCommand, TestSubcommand,
    TransportKind, bridge_client, bridge_error_payload, console_command_json,
    context_with_transport_rpc_timeout, default_ipc_path, default_pipe_name,
    inspect_actions_environment_blocked_json, inspect_actions_json, inspect_actions_static_json,
    inspect_actions_unavailable_json, live_bridge,
};
use crate::{AppContext, AppError, RenderedCommand, bridge, test_runner};
use serde_json::{Value, json};

pub(crate) fn handle_test(
    command: TestCommand,
    context: AppContext<'_>,
) -> Result<RenderedCommand, AppError> {
    match command.command {
        TestSubcommand::Run(args) => Ok(test_runner::run(args, context)),
        TestSubcommand::Stress(args) => Ok(test_runner::stress(args, context)),
    }
}

// Parses a draw-map-stroke `--points "x,y;x,y;…"` string into content-space proto Points. Malformed
// segments are skipped; the bridge guards on (>=2 points) so a too-short/empty list still fails cleanly.
fn parse_stroke_points(raw: &str) -> Vec<bridge::proto::Point> {
    raw.split(';')
        .filter_map(|segment| {
            let mut parts = segment.split(',');
            let x = parts.next()?.trim().parse::<f64>().ok()?;
            let y = parts.next()?.trim().parse::<f64>().ok()?;
            Some(bridge::proto::Point { x, y })
        })
        .collect()
}

pub(crate) fn execute_inspect_actions_json(
    args: InspectActionsArgs,
    context: AppContext<'_>,
) -> Result<Value, AppError> {
    if args.offline {
        return Ok(inspect_actions_static_json());
    }

    let client = bridge_client(context);
    let handshake = match client.handshake(handshake_request(context)) {
        Ok(handshake) => handshake,
        Err(error) => {
            if let Some(payload) = inspect_actions_environment_payload(context, &error) {
                return Ok(inspect_actions_environment_blocked_json(payload));
            }
            return Ok(inspect_actions_unavailable_json(bridge_error_payload(
                &error,
            )));
        }
    };
    Ok(inspect_actions_json(&handshake))
}

pub(crate) fn inspect_actions_environment_payload(
    context: AppContext<'_>,
    error: &bridge::proto::BridgeError,
) -> Option<Value> {
    if context.config.transport.kind != TransportKind::Ipc {
        return None;
    }

    let bridge_code = bridge::bridge_error_code_name(
        bridge::proto::BridgeErrorCode::try_from(error.code)
            .ok()
            .unwrap_or(bridge::proto::BridgeErrorCode::RuntimeFailure),
    );
    let status = match bridge_code {
        "ipc_socket_missing" => "endpoint_missing",
        "ipc_connection_failed" | "transport_connection_failed" => "endpoint_refused_or_stale",
        "bridge_rpc_timeout" => "rpc_timeout",
        _ => return None,
    };

    let endpoint = inspect_actions_ipc_endpoint(context);
    let endpoint_probe = endpoint.classify_probe();
    let status = match (bridge_code, endpoint_probe.classification) {
        ("ipc_socket_missing", "permission-denied") => "endpoint_permission_denied",
        ("ipc_socket_missing", "ambiguous") => "endpoint_ambiguous",
        ("ipc_connection_failed" | "transport_connection_failed", "permission-denied") => {
            "endpoint_permission_denied"
        }
        ("ipc_connection_failed" | "transport_connection_failed", "ambiguous") => {
            "endpoint_ambiguous"
        }
        _ => status,
    };

    Some(json!({
        "code": "environment_blocked",
        "status": status,
        "message": error.message,
        "endpoint": bridge_health_endpoint_json(&endpoint, &endpoint_probe),
        "connection": {
            "status": "failed",
            "bridgeErrorCode": bridge_code,
            "details": error.details.iter().map(|detail| json!({
                "field": detail.field,
                "value": detail.value,
                "note": detail.note
            })).collect::<Vec<_>>()
        },
        "safeNextCommands": bridge_health_next_commands(status)
    }))
}

pub(crate) fn inspect_actions_ipc_endpoint(
    context: AppContext<'_>,
) -> live_bridge::LiveBridgeEndpoint {
    if cfg!(windows) {
        live_bridge::LiveBridgeEndpoint::NamedPipe(
            context
                .config
                .transport
                .pipe_name
                .clone()
                .unwrap_or_else(default_pipe_name),
        )
    } else {
        live_bridge::LiveBridgeEndpoint::UnixSocket(
            context
                .config
                .transport
                .ipc_path
                .clone()
                .unwrap_or_else(default_ipc_path),
        )
    }
}

pub(crate) fn execute_action_json(
    command: ActSubcommand,
    context: AppContext<'_>,
) -> Result<Value, AppError> {
    let perspective = action_perspective_selector(&command);
    let request = match command {
        ActSubcommand::PlayCard(args) => bridge::proto::ActionRequest {
            request_id: "cli-play-card".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::PlayCard(
                bridge::proto::PlayCardAction {
                    card_id: args.card,
                    target_id: args.target.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::Choose(args) => bridge::proto::ActionRequest {
            request_id: "cli-choose".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::Choose(
                bridge::proto::ChooseAction {
                    choice_id: args.choice,
                },
            )),
            ..Default::default()
        },
        ActSubcommand::ConfirmSelection(args) => bridge::proto::ActionRequest {
            request_id: "cli-confirm-selection".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::ConfirmSelection(
                bridge::proto::ConfirmSelectionAction {
                    player_id: args.player_id.unwrap_or_default(),
                    card_ids: args.cards,
                    reward_id: args.reward.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::CancelSelection(_) => bridge::proto::ActionRequest {
            request_id: "cli-cancel-selection".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::CancelSelection(
                bridge::proto::CancelSelectionAction {},
            )),
            ..Default::default()
        },
        ActSubcommand::UsePotion(args) => bridge::proto::ActionRequest {
            request_id: "cli-use-potion".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::UsePotion(
                bridge::proto::UsePotionAction {
                    potion_id: args.potion,
                    target_id: args.target.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::OpenPotionPopup(args) => bridge::proto::ActionRequest {
            request_id: "cli-open-potion-popup".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::OpenPotionPopup(
                bridge::proto::OpenPotionPopupAction {
                    potion_id: args.potion,
                },
            )),
            ..Default::default()
        },
        ActSubcommand::StartPotionTargeting(args) => bridge::proto::ActionRequest {
            request_id: "cli-start-potion-targeting".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::StartPotionTargeting(
                bridge::proto::StartPotionTargetingAction {
                    potion_id: args.potion,
                },
            )),
            ..Default::default()
        },
        ActSubcommand::SelectTarget(args) => bridge::proto::ActionRequest {
            request_id: "cli-select-target".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::SelectTarget(
                bridge::proto::SelectTargetAction {
                    target_id: args.target,
                },
            )),
            ..Default::default()
        },
        ActSubcommand::DiscardPotion(args) => bridge::proto::ActionRequest {
            request_id: "cli-discard-potion".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::DiscardPotion(
                bridge::proto::DiscardPotionAction {
                    potion_id: args.potion,
                },
            )),
            ..Default::default()
        },
        ActSubcommand::Mouse(mouse) => mouse_request(mouse.command, context.mode)?,
        ActSubcommand::Key(args) => raw_input_request(
            context.mode,
            "act key",
            "cli-key-press",
            bridge::proto::action_request::Action::KeyPress(key_press_action(args)),
        )?,
        ActSubcommand::SelectMapNode(args) => bridge::proto::ActionRequest {
            request_id: "cli-select-map-node".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::SelectMapNode(
                bridge::proto::SelectMapNodeAction { node_id: args.node },
            )),
            ..Default::default()
        },
        ActSubcommand::DrawMapStroke(args) => {
            let points = parse_stroke_points(&args.points);
            bridge::proto::ActionRequest {
                request_id: "cli-draw-map-stroke".to_string(),
                perspective,
                action: Some(bridge::proto::action_request::Action::DrawMapStroke(
                    bridge::proto::DrawMapStrokeAction {
                        player_id: args.player_id.unwrap_or_default(),
                        is_eraser: args.eraser,
                        points,
                    },
                )),
                ..Default::default()
            }
        }
        ActSubcommand::ClearMapDrawings(args) => bridge::proto::ActionRequest {
            request_id: "cli-clear-map-drawings".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::ClearMapDrawings(
                bridge::proto::ClearMapDrawingsAction {
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::EndTurn(_) => bridge::proto::ActionRequest {
            request_id: "cli-end-turn".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::EndTurn(
                bridge::proto::EndTurnAction {},
            )),
            ..Default::default()
        },
        ActSubcommand::CancelEndTurn(_) => bridge::proto::ActionRequest {
            request_id: "cli-cancel-end-turn".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::CancelEndTurn(
                bridge::proto::CancelEndTurnAction {},
            )),
            ..Default::default()
        },
        ActSubcommand::Ready(_) => bridge::proto::ActionRequest {
            request_id: "cli-ready".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::Ready(
                bridge::proto::ReadyAction {},
            )),
            ..Default::default()
        },
        ActSubcommand::Unready(_) => bridge::proto::ActionRequest {
            request_id: "cli-unready".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::Unready(
                bridge::proto::UnreadyAction {},
            )),
            ..Default::default()
        },
        ActSubcommand::SelectCharacter(args) => bridge::proto::ActionRequest {
            request_id: "cli-select-character".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::SelectCharacter(
                bridge::proto::SelectCharacterAction {
                    character_id: args.character,
                },
            )),
            ..Default::default()
        },
        ActSubcommand::JoinLobbyPlayer(args) => bridge::proto::ActionRequest {
            request_id: "cli-join-lobby-player".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::JoinLobbyPlayer(
                bridge::proto::JoinLobbyPlayerAction {
                    display_name: args.display_name,
                },
            )),
            ..Default::default()
        },
        ActSubcommand::LeaveLobbyPlayer(args) => bridge::proto::ActionRequest {
            request_id: "cli-leave-lobby-player".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::LeaveLobbyPlayer(
                bridge::proto::LeaveLobbyPlayerAction {
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::ClaimReward(args) => bridge::proto::ActionRequest {
            request_id: "cli-claim-reward".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::ClaimReward(
                bridge::proto::ClaimRewardAction {
                    reward_id: args.reward,
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::SkipRewards(args) => bridge::proto::ActionRequest {
            request_id: "cli-skip-rewards".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::SkipRewards(
                bridge::proto::SkipRewardsAction {
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::SelectCard(args) => bridge::proto::ActionRequest {
            request_id: "cli-select-card".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::SelectCard(
                bridge::proto::SelectCardAction {
                    card_id: args.card,
                    player_id: args.player_id.unwrap_or_default(),
                    reward_id: args.reward.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::SkipCardSelection(args) => bridge::proto::ActionRequest {
            request_id: "cli-skip-card-selection".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::SkipCardSelection(
                bridge::proto::SkipCardSelectionAction {
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::SelectBundle(args) => bridge::proto::ActionRequest {
            request_id: "cli-select-bundle".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::SelectBundle(
                bridge::proto::SelectBundleAction {
                    bundle_id: args.bundle,
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::BuyCard(args) => bridge::proto::ActionRequest {
            request_id: "cli-buy-card".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::BuyCard(
                bridge::proto::BuyCardAction {
                    shop_item_id: args.shop_item,
                    player_id: args.player_id.unwrap_or_default(),
                    ..Default::default()
                },
            )),
            ..Default::default()
        },
        ActSubcommand::BuyRelic(args) => bridge::proto::ActionRequest {
            request_id: "cli-buy-relic".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::BuyRelic(
                bridge::proto::BuyRelicAction {
                    shop_item_id: args.shop_item,
                    player_id: args.player_id.unwrap_or_default(),
                    ..Default::default()
                },
            )),
            ..Default::default()
        },
        ActSubcommand::BuyPotion(args) => bridge::proto::ActionRequest {
            request_id: "cli-buy-potion".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::BuyPotion(
                bridge::proto::BuyPotionAction {
                    shop_item_id: args.shop_item,
                    player_id: args.player_id.unwrap_or_default(),
                    ..Default::default()
                },
            )),
            ..Default::default()
        },
        ActSubcommand::RemoveCard(args) => bridge::proto::ActionRequest {
            request_id: "cli-remove-card".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::RemoveCard(
                bridge::proto::RemoveCardAction {
                    shop_item_id: args.shop_item,
                    player_id: args.player_id.unwrap_or_default(),
                    ..Default::default()
                },
            )),
            ..Default::default()
        },
        ActSubcommand::LeaveShop(args) => bridge::proto::ActionRequest {
            request_id: "cli-leave-shop".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::LeaveShop(
                bridge::proto::LeaveShopAction {
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::CloseShopInventory(args) => bridge::proto::ActionRequest {
            request_id: "cli-close-shop-inventory".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::CloseShopInventory(
                bridge::proto::CloseShopInventoryAction {
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::Rest(args) => bridge::proto::ActionRequest {
            request_id: "cli-rest".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::Rest(
                bridge::proto::RestAction {
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::Smith(args) => bridge::proto::ActionRequest {
            request_id: "cli-smith".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::Smith(
                bridge::proto::SmithAction {
                    card_id: args.card.unwrap_or_default(),
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::UseRestSiteOption(args) => bridge::proto::ActionRequest {
            request_id: "cli-use-rest-site-option".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::UseRestSiteOption(
                bridge::proto::UseRestSiteOptionAction {
                    rest_option_id: args.option,
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::ProceedRestSite(args) => bridge::proto::ActionRequest {
            request_id: "cli-proceed-rest-site".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::ProceedRestSite(
                bridge::proto::ProceedRestSiteAction {
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::OpenChest(args) => bridge::proto::ActionRequest {
            request_id: "cli-open-chest".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::OpenChest(
                bridge::proto::OpenChestAction {
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::TakeRelic(args) => bridge::proto::ActionRequest {
            request_id: "cli-take-relic".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::TakeRelic(
                bridge::proto::TakeRelicAction {
                    relic_id: args.relic,
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::ProceedTreasureRoom(args) => bridge::proto::ActionRequest {
            request_id: "cli-proceed-treasure-room".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::ProceedTreasureRoom(
                bridge::proto::ProceedTreasureRoomAction {
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::BackFromMap(args) => bridge::proto::ActionRequest {
            request_id: "cli-back-from-map".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::BackFromMap(
                bridge::proto::BackFromMapAction {
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::SelectEventOption(args) => bridge::proto::ActionRequest {
            request_id: "cli-select-event-option".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::SelectEventOption(
                bridge::proto::SelectEventOptionAction {
                    event_option_id: args.event_option,
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::OpenEventShop(args) => bridge::proto::ActionRequest {
            request_id: "cli-open-event-shop".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::OpenEventShop(
                bridge::proto::OpenEventShopAction {
                    event_option_id: args.event_option,
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::UseCrystalSphereControl(args) => bridge::proto::ActionRequest {
            request_id: "cli-use-crystal-sphere-control".to_string(),
            perspective,
            action: Some(
                bridge::proto::action_request::Action::UseCrystalSphereControl(
                    bridge::proto::UseCrystalSphereControlAction {
                        control_id: args.control,
                        player_id: args.player_id.unwrap_or_default(),
                        selected_tool: args.selected_tool.unwrap_or_default(),
                    },
                ),
            ),
            ..Default::default()
        },
        ActSubcommand::ProceedEvent(args) => bridge::proto::ActionRequest {
            request_id: "cli-proceed-event".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::ProceedEvent(
                bridge::proto::ProceedEventAction {
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::ToggleMap(args) => bridge::proto::ActionRequest {
            request_id: "cli-toggle-map".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::ToggleMap(
                bridge::proto::ToggleMapAction {
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::ToggleDeck(args) => bridge::proto::ActionRequest {
            request_id: "cli-toggle-deck".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::ToggleDeck(
                bridge::proto::ToggleDeckAction {
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::ToggleSettings(args) => bridge::proto::ActionRequest {
            request_id: "cli-toggle-settings".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::ToggleSettings(
                bridge::proto::ToggleSettingsAction {
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::SortDeckView(args) => bridge::proto::ActionRequest {
            request_id: "cli-sort-deck-view".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::SortDeckView(
                bridge::proto::SortDeckViewAction {
                    by: args.by,
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::ToggleDeckViewUpgrades(args) => bridge::proto::ActionRequest {
            request_id: "cli-toggle-deck-view-upgrades".to_string(),
            perspective,
            action: Some(
                bridge::proto::action_request::Action::ToggleDeckViewUpgrades(
                    bridge::proto::ToggleDeckViewUpgradesAction {
                        player_id: args.player_id.unwrap_or_default(),
                    },
                ),
            ),
            ..Default::default()
        },
        ActSubcommand::ViewDrawPile(args) => bridge::proto::ActionRequest {
            request_id: "cli-view-draw-pile".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::ViewDrawPile(
                bridge::proto::ViewDrawPileAction {
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::ViewDiscardPile(args) => bridge::proto::ActionRequest {
            request_id: "cli-view-discard-pile".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::ViewDiscardPile(
                bridge::proto::ViewDiscardPileAction {
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::ViewExhaustPile(args) => bridge::proto::ActionRequest {
            request_id: "cli-view-exhaust-pile".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::ViewExhaustPile(
                bridge::proto::ViewExhaustPileAction {
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::InspectRelic(args) => bridge::proto::ActionRequest {
            request_id: "cli-inspect-relic".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::InspectRelic(
                bridge::proto::InspectRelicAction {
                    relic_id: args.relic,
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::DismissModal(args) => bridge::proto::ActionRequest {
            request_id: "cli-dismiss-modal".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::DismissModal(
                dismiss_modal_action(args),
            )),
            ..Default::default()
        },
        ActSubcommand::CloseInspectRelic(args) => bridge::proto::ActionRequest {
            request_id: "cli-close-inspect-relic".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::CloseInspectRelic(
                bridge::proto::CloseInspectRelicAction {
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::SelectHandCard(args) => bridge::proto::ActionRequest {
            request_id: "cli-select-hand-card".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::SelectHandCard(
                bridge::proto::SelectHandCardAction {
                    card_id: args.card,
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::DeselectHandCard(args) => bridge::proto::ActionRequest {
            request_id: "cli-deselect-hand-card".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::DeselectHandCard(
                bridge::proto::DeselectHandCardAction {
                    card_id: args.card,
                    player_id: args.player_id.unwrap_or_default(),
                },
            )),
            ..Default::default()
        },
        ActSubcommand::ConfirmHandSelection(args) => bridge::proto::ActionRequest {
            request_id: "cli-confirm-hand-selection".to_string(),
            perspective,
            action: Some(bridge::proto::action_request::Action::ConfirmHandSelection(
                bridge::proto::ConfirmHandSelectionAction {
                    player_id: args.player_id.unwrap_or_default(),
                    card_ids: args.cards,
                },
            )),
            ..Default::default()
        },
    };

    let added_input = added_input_action(request.action.as_ref());
    let response = action_client(context, request.action.as_ref())
        .execute_action(request)
        .map_err(|error| match added_input {
            Some((command, action)) if is_unknown_action(&error) => {
                AppError::bridge_action_unsupported(command, action)
            }
            _ => AppError::bridge(error),
        })?;
    Ok(action_response_json(response))
}

fn mouse_request(
    command: MouseSubcommand,
    mode: Mode,
) -> Result<bridge::proto::ActionRequest, AppError> {
    use bridge::proto::action_request::Action;
    let (command, request_id, action) = match command {
        MouseSubcommand::Click(args) => (
            "act mouse click",
            "cli-mouse-click",
            Action::MouseClick(mouse_click_action(args)),
        ),
        MouseSubcommand::Move(args) => (
            "act mouse move",
            "cli-mouse-move",
            Action::MouseMove(mouse_move_action(args)),
        ),
        MouseSubcommand::Drag(args) => (
            "act mouse drag",
            "cli-mouse-drag",
            Action::MouseDrag(mouse_drag_action(args)),
        ),
        MouseSubcommand::Wheel(args) => (
            "act mouse wheel",
            "cli-mouse-wheel",
            Action::MouseWheel(mouse_wheel_action(args)),
        ),
    };
    raw_input_request(mode, command, request_id, action)
}

/// The one gate for raw input: nothing is sent unless the CLI is in dangerous mode.
fn raw_input_request(
    mode: Mode,
    command: &str,
    request_id: &str,
    action: bridge::proto::action_request::Action,
) -> Result<bridge::proto::ActionRequest, AppError> {
    ensure_mode(
        mode,
        Mode::Dangerous,
        command,
        &format!("{command} dispatches dangerous raw input and requires --mode dangerous."),
    )?;
    Ok(bridge::proto::ActionRequest {
        request_id: request_id.to_string(),
        perspective: None,
        action: Some(action),
        ..Default::default()
    })
}

// Allowance for the bridge's frames around a drag, which are on top of its duration.
const DRAG_OVERRUN_MS: u64 = 5_000;

// The bridge answers a drag only after releasing it, so a configured RPC timeout is added on top.
fn action_client(
    context: AppContext<'_>,
    action: Option<&bridge::proto::action_request::Action>,
) -> bridge::RuntimeBridgeClient {
    if let Some(bridge::proto::action_request::Action::MouseDrag(drag)) = action
        && let Some(timeout_ms) = context.config.transport.rpc_timeout_ms
    {
        let covering = timeout_ms
            .saturating_add(u64::from(drag.duration_ms.unwrap_or_default()))
            .saturating_add(DRAG_OVERRUN_MS);
        let scoped = context_with_transport_rpc_timeout(context, covering);
        return bridge_client(scoped.as_app_context(context.json_output));
    }
    bridge_client(context)
}

fn added_input_action(
    action: Option<&bridge::proto::action_request::Action>,
) -> Option<(&'static str, &'static str)> {
    use bridge::proto::action_request::Action;
    match action? {
        Action::MouseMove(_) => Some(("act mouse move", "mouse-move")),
        Action::MouseDrag(_) => Some(("act mouse drag", "mouse-drag")),
        Action::MouseWheel(_) => Some(("act mouse wheel", "mouse-wheel")),
        Action::KeyPress(_) => Some(("act key", "key-press")),
        _ => None,
    }
}

// A bridge built before an action sees an empty payload and rejects the request as a whole.
fn is_unknown_action(error: &bridge::proto::BridgeError) -> bool {
    error.code == bridge::proto::BridgeErrorCode::InvalidAction as i32
        && error
            .details
            .iter()
            .any(|detail| detail.field == "action" && detail.value.is_empty())
}

fn action_response_json(response: bridge::proto::ActionResponse) -> Value {
    let mut payload = json!({
        "requestId": response.request_id,
        "actionInstanceId": response.action_instance_id,
        "kind": bridge::action_kind_name(enum_action_kind(response.kind)),
        "accepted": response.accepted,
        "provisional": response.provisional,
        "message": response.message
    });
    if let Some(modal) = response.dismiss_modal {
        payload["closed"] = json!(modal.closed);
        payload["waitedMs"] = json!(modal.waited_ms);
    }
    if let Some(click) = response.mouse_click {
        payload["coordinateSpace"] = json!(match bridge::proto::MouseCoordinateSpace::try_from(
            click.coordinate_space
        ) {
            Ok(bridge::proto::MouseCoordinateSpace::Window) => "window",
            _ => "canvas",
        });
        payload["windowPoint"] = json!({ "x": click.window_x, "y": click.window_y });
    }
    payload
}

pub(crate) fn mouse_click_action(args: MouseClickArgs) -> bridge::proto::MouseClickAction {
    bridge::proto::MouseClickAction {
        x: args.x,
        y: args.y,
        button: proto_mouse_button(args.button) as i32,
        coordinate_space: proto_coordinate_space(args.space),
    }
}

pub(crate) fn mouse_move_action(args: MouseMoveArgs) -> bridge::proto::MouseMoveAction {
    bridge::proto::MouseMoveAction {
        x: args.x,
        y: args.y,
        coordinate_space: proto_coordinate_space(args.space),
    }
}

pub(crate) fn mouse_drag_action(args: MouseDragArgs) -> bridge::proto::MouseDragAction {
    bridge::proto::MouseDragAction {
        from_x: args.from.x,
        from_y: args.from.y,
        to_x: args.to.x,
        to_y: args.to.y,
        button: proto_mouse_button(args.button) as i32,
        coordinate_space: proto_coordinate_space(args.space),
        steps: Some(args.steps),
        duration_ms: Some(args.duration_ms),
    }
}

pub(crate) fn mouse_wheel_action(args: MouseWheelArgs) -> bridge::proto::MouseWheelAction {
    bridge::proto::MouseWheelAction {
        x: args.x,
        y: args.y,
        delta: args.delta,
        coordinate_space: proto_coordinate_space(args.space),
    }
}

pub(crate) fn key_press_action(args: KeyArgs) -> bridge::proto::KeyPressAction {
    bridge::proto::KeyPressAction {
        key: args.key,
        modifiers: args
            .modifiers
            .into_iter()
            .map(|modifier| {
                match modifier {
                    KeyModifierArg::Ctrl => "ctrl",
                    KeyModifierArg::Shift => "shift",
                    KeyModifierArg::Alt => "alt",
                    KeyModifierArg::Meta => "meta",
                }
                .to_string()
            })
            .collect(),
    }
}

fn proto_coordinate_space(space: MouseCoordinateSpaceArg) -> i32 {
    match space {
        MouseCoordinateSpaceArg::Canvas => bridge::proto::MouseCoordinateSpace::Canvas as i32,
        MouseCoordinateSpaceArg::Window => bridge::proto::MouseCoordinateSpace::Window as i32,
    }
}

pub(crate) fn action_perspective_selector(
    command: &ActSubcommand,
) -> Option<bridge::proto::PerspectiveSelector> {
    action_player_id(command).and_then(|player_id| {
        if player_id.trim().is_empty() {
            None
        } else {
            build_perspective_selector_values(Some(PerspectiveScopeArg::Local), Some(player_id))
        }
    })
}

pub(crate) fn action_player_id(command: &ActSubcommand) -> Option<&str> {
    match command {
        ActSubcommand::PlayCard(args) => args.player_id.as_deref(),
        ActSubcommand::Choose(args) => args.player_id.as_deref(),
        ActSubcommand::ConfirmSelection(args) => args.player_id.as_deref(),
        ActSubcommand::CancelSelection(args) => args.player_id.as_deref(),
        ActSubcommand::Mouse(_) | ActSubcommand::Key(_) => None,
        ActSubcommand::UsePotion(args) => args.player_id.as_deref(),
        ActSubcommand::OpenPotionPopup(args) => args.player_id.as_deref(),
        ActSubcommand::StartPotionTargeting(args) => args.player_id.as_deref(),
        ActSubcommand::SelectTarget(args) => args.player_id.as_deref(),
        ActSubcommand::DiscardPotion(args) => args.player_id.as_deref(),
        ActSubcommand::SelectMapNode(args) => args.player_id.as_deref(),
        ActSubcommand::DrawMapStroke(args) => args.player_id.as_deref(),
        ActSubcommand::ClearMapDrawings(args) => args.player_id.as_deref(),
        ActSubcommand::EndTurn(args) => args.player_id.as_deref(),
        ActSubcommand::CancelEndTurn(args) => args.player_id.as_deref(),
        ActSubcommand::Ready(args) => args.player_id.as_deref(),
        ActSubcommand::Unready(args) => args.player_id.as_deref(),
        ActSubcommand::SelectCharacter(args) => args.player_id.as_deref(),
        ActSubcommand::JoinLobbyPlayer(_) => None,
        ActSubcommand::LeaveLobbyPlayer(args) => args.player_id.as_deref(),
        ActSubcommand::ClaimReward(args) => args.player_id.as_deref(),
        ActSubcommand::SkipRewards(args) => args.player_id.as_deref(),
        ActSubcommand::SelectCard(args) => args.player_id.as_deref(),
        ActSubcommand::SkipCardSelection(args) => args.player_id.as_deref(),
        ActSubcommand::SelectBundle(args) => args.player_id.as_deref(),
        ActSubcommand::BuyCard(args) => args.player_id.as_deref(),
        ActSubcommand::BuyRelic(args) => args.player_id.as_deref(),
        ActSubcommand::BuyPotion(args) => args.player_id.as_deref(),
        ActSubcommand::RemoveCard(args) => args.player_id.as_deref(),
        ActSubcommand::LeaveShop(args) => args.player_id.as_deref(),
        ActSubcommand::CloseShopInventory(args) => args.player_id.as_deref(),
        ActSubcommand::Rest(args) => args.player_id.as_deref(),
        ActSubcommand::Smith(args) => args.player_id.as_deref(),
        ActSubcommand::UseRestSiteOption(args) => args.player_id.as_deref(),
        ActSubcommand::ProceedRestSite(args) => args.player_id.as_deref(),
        ActSubcommand::OpenChest(args) => args.player_id.as_deref(),
        ActSubcommand::TakeRelic(args) => args.player_id.as_deref(),
        ActSubcommand::ProceedTreasureRoom(args) => args.player_id.as_deref(),
        ActSubcommand::BackFromMap(args) => args.player_id.as_deref(),
        ActSubcommand::SelectEventOption(args) => args.player_id.as_deref(),
        ActSubcommand::OpenEventShop(args) => args.player_id.as_deref(),
        ActSubcommand::UseCrystalSphereControl(args) => args.player_id.as_deref(),
        ActSubcommand::ProceedEvent(args) => args.player_id.as_deref(),
        ActSubcommand::ToggleMap(args) => args.player_id.as_deref(),
        ActSubcommand::ToggleDeck(args) => args.player_id.as_deref(),
        ActSubcommand::ToggleSettings(args) => args.player_id.as_deref(),
        ActSubcommand::SortDeckView(args) => args.player_id.as_deref(),
        ActSubcommand::ToggleDeckViewUpgrades(args) => args.player_id.as_deref(),
        ActSubcommand::ViewDrawPile(args) => args.player_id.as_deref(),
        ActSubcommand::ViewDiscardPile(args) => args.player_id.as_deref(),
        ActSubcommand::ViewExhaustPile(args) => args.player_id.as_deref(),
        ActSubcommand::InspectRelic(args) => args.player_id.as_deref(),
        ActSubcommand::CloseInspectRelic(args) => args.player_id.as_deref(),
        ActSubcommand::DismissModal(_) => None,
        ActSubcommand::SelectHandCard(args) => args.player_id.as_deref(),
        ActSubcommand::DeselectHandCard(args) => args.player_id.as_deref(),
        ActSubcommand::ConfirmHandSelection(args) => args.player_id.as_deref(),
    }
}

const DANGEROUS_CONSOLE_COMMANDS: &[&str] = &["achievement", "cloud", "unlock"];

pub(crate) fn canonical_console_line(command: &str, args: &[String]) -> String {
    if args.is_empty() {
        command.to_string()
    } else {
        format!("{command} {}", args.join(" "))
    }
}

pub(crate) fn normalized_console_command(command: &str) -> String {
    command.trim().to_ascii_lowercase()
}

pub(crate) fn console_command_requires_dangerous(command: &str) -> bool {
    DANGEROUS_CONSOLE_COMMANDS.contains(&normalized_console_command(command).as_str())
}

pub(crate) fn ensure_console_mode(
    args: &ConsoleArgs,
    context: AppContext<'_>,
) -> Result<(), AppError> {
    let command = normalized_console_command(&args.command);
    if command.is_empty() {
        return Err(AppError::invalid_console_command());
    }

    if console_command_requires_dangerous(&args.command) {
        return ensure_mode(
            context.mode,
            Mode::Dangerous,
            &format!("dev console {command}"),
            &format!(
                "Console command '{command}' can mutate persisted files and requires --mode dangerous."
            ),
        );
    }

    Ok(())
}

pub(crate) fn execute_console_json(
    args: ConsoleArgs,
    context: AppContext<'_>,
) -> Result<Value, AppError> {
    ensure_console_mode(&args, context)?;

    let command = args.command.trim().to_string();
    if command.is_empty() {
        return Err(AppError::invalid_console_command());
    }

    let line = canonical_console_line(&command, &args.args);
    let client = bridge_client(context);
    let response = client
        .execute_console_command(bridge::proto::ConsoleCommandRequest {
            request_id: "cli-dev-console".to_string(),
            command,
            args: args.args,
            line,
        })
        .map_err(AppError::bridge)?;

    if !response.success {
        return Err(AppError::console_command_rejected(&response));
    }

    Ok(console_command_json(&response))
}

// Devtool, not a legal player action: heals (or revives) any creature host-side through the
// game's CreatureCmd. Host-direct mutation can desync real remote
// network clients — acceptable under couch co-op's one-real-player norm.
pub(crate) fn execute_dev_heal_json(
    args: DevHealArgs,
    context: AppContext<'_>,
) -> Result<Value, AppError> {
    if !args.full && args.amount.is_none() {
        return Err(AppError {
            exit_code: 2,
            payload: json!({
                "error": {
                    "code": "invalid_heal_request",
                    "message": "dev heal requires --amount <hp> or --full.",
                }
            }),
        });
    }
    if let Some(amount) = args.amount {
        if amount <= 0 {
            return Err(AppError {
                exit_code: 2,
                payload: json!({
                    "error": {
                        "code": "invalid_heal_request",
                        "message": "dev heal --amount must be a positive HP amount.",
                    }
                }),
            });
        }
    }

    let client = bridge_client(context);
    let request = bridge::proto::ActionRequest {
        request_id: "cli-dev-heal".to_string(),
        perspective: None,
        action: Some(bridge::proto::action_request::Action::Heal(
            bridge::proto::HealAction {
                target_id: args.target.unwrap_or_default(),
                amount: args.amount.unwrap_or_default(),
                full: args.full,
            },
        )),
        ..Default::default()
    };

    let response = client.execute_action(request).map_err(AppError::bridge)?;
    Ok(json!({
        "requestId": response.request_id,
        "actionInstanceId": response.action_instance_id,
        "kind": bridge::action_kind_name(enum_action_kind(response.kind)),
        "accepted": response.accepted,
        "provisional": response.provisional,
        "message": response.message
    }))
}

pub(crate) fn ensure_mode(
    current_mode: Mode,
    required_mode: Mode,
    command: &str,
    message: &str,
) -> Result<(), AppError> {
    if current_mode == required_mode {
        Ok(())
    } else {
        Err(AppError::invalid_mode(
            command,
            current_mode,
            required_mode,
            message,
        ))
    }
}

pub(crate) fn proto_mouse_button(button: MouseButtonArg) -> bridge::proto::RawMouseButton {
    match button {
        MouseButtonArg::Left => bridge::proto::RawMouseButton::Left,
        MouseButtonArg::Right => bridge::proto::RawMouseButton::Right,
        MouseButtonArg::Middle => bridge::proto::RawMouseButton::Middle,
    }
}

pub(crate) fn dismiss_modal_action(
    args: crate::DismissModalActionArgs,
) -> bridge::proto::DismissModalAction {
    bridge::proto::DismissModalAction {
        modal_id: args.modal.unwrap_or_default(),
        button_id: args.button.unwrap_or_default(),
    }
}

#[cfg(test)]
mod modal_tests {
    use super::*;

    #[test]
    fn dismiss_modal_response_preserves_closure_and_wait_duration() {
        for closed in [true, false] {
            let payload = action_response_json(bridge::proto::ActionResponse {
                dismiss_modal: Some(bridge::proto::DismissModalResult {
                    closed,
                    waited_ms: 3000,
                }),
                ..Default::default()
            });
            assert_eq!(payload["closed"], closed);
            assert_eq!(payload["waitedMs"], 3000);
        }
    }

    #[test]
    fn dismiss_modal_request_mapping_preserves_ids_and_defaults() {
        let request = dismiss_modal_action(crate::DismissModalActionArgs {
            modal: Some("modal:TestFtue".into()),
            button: Some("modal-button:1".into()),
        });
        assert_eq!(request.modal_id, "modal:TestFtue");
        assert_eq!(request.button_id, "modal-button:1");
        let defaults = dismiss_modal_action(crate::DismissModalActionArgs {
            modal: None,
            button: None,
        });
        assert!(defaults.modal_id.is_empty() && defaults.button_id.is_empty());
    }
}
