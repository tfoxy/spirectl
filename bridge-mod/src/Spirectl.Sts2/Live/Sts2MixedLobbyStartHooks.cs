using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using Spirectl.Sts2.Core.Logging;
using Spirectl.Sts2.Core.Protocol;

namespace Spirectl.Sts2.Live;

/// <summary>
/// Holds the mixed-lobby rule for every way to start a run: while synthetic seats share a lobby with a real guest,
/// the lobby's own start check answers no, so the game's Ready button and a guest readying last start nothing.
/// Sts2ActionCatalog.LobbyStartRefusal decides.
/// </summary>
internal static class Sts2MixedLobbyStartHooks
{
    private const string LogTarget = "bridge.lobby.mixed-start";
    private static readonly System.Threading.Lock Sync = new();
    // The players last logged for each held lobby, so the reason is written once per change.
    private static readonly ConditionalWeakTable<object, string> LoggedPlayers = [];
    private static ILogStream? _logStream;

    internal static MethodInfo? StartCheckTarget()
        => typeof(StartRunLobby).GetMethod(
            nameof(StartRunLobby.IsAboutToBeginGame), BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes);

    public static void Install(ILogStream logStream)
    {
        lock (Sync)
        {
            if (_logStream is not null)
            {
                return;
            }

            Sts2MonoModNativeDependencies.EnsureLoaded(logStream);

            var target = StartCheckTarget();
            if (target is null)
            {
                logStream.Write(BridgeLogLevel.Warn, LogTarget,
                    "Unable to install mixed lobby start hook; StartRunLobby.IsAboutToBeginGame was not found.");
                return;
            }

            _logStream = logStream;
            try
            {
                new Harmony("spirectl.mixed-lobby-start").Patch(
                    target,
                    postfix: new HarmonyMethod(typeof(Sts2MixedLobbyStartHooks).GetMethod(
                        nameof(IsAboutToBeginGamePostfix), BindingFlags.NonPublic | BindingFlags.Static)));
                logStream.Write(BridgeLogLevel.Info, LogTarget,
                    "Installed mixed lobby start hook on StartRunLobby.IsAboutToBeginGame.");
            }
            catch (Exception ex)
            {
                logStream.Write(BridgeLogLevel.Warn, LogTarget,
                    $"Skipping mixed lobby start hook because Harmony patching failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    // Takes each check of a lobby that may be held, with its players when it is. True when the reason is due: the
    // lobby was not held at its last check, or was held with other players.
    internal static bool ShouldLogHold(object lobby, string? heldPlayers)
    {
        if (heldPlayers is null)
        {
            LoggedPlayers.Remove(lobby);
            return false;
        }

        if (LoggedPlayers.TryGetValue(lobby, out var logged) && logged == heldPlayers)
        {
            return false;
        }

        LoggedPlayers.AddOrUpdate(lobby, heldPlayers);
        return true;
    }

    private static void IsAboutToBeginGamePostfix(StartRunLobby __instance, ref bool __result)
    {
        try
        {
            // Without a synthetic seat nothing is ever held, and this check is all the lobby costs.
            if (!Sts2HostLocalSeatRegistry.DescribeSyntheticSeatDemand().Active)
            {
                return;
            }

            var refusal = Sts2ActionCatalog.LobbyStartRefusal(
                __result,
                () => (__instance.Players.Select(player => player.id), __instance.NetService.NetId));
            var logDue = ShouldLogHold(
                __instance,
                refusal is null ? null : string.Join(",", __instance.Players.Select(player => player.id).Order()));
            if (refusal is null)
            {
                return;
            }

            __result = false;
            if (logDue)
            {
                _logStream?.Write(BridgeLogLevel.Warn, LogTarget, $"Holding the run start: {refusal}");
            }
        }
        catch (Exception exception)
        {
            // The game's own answer stands.
            Sts2CompatibilityReport.Process.Record("hook_runtime_failed", nameof(Sts2MixedLobbyStartHooks),
                $"Mixed lobby start rule unavailable: {exception.GetType().Name}: {exception.Message}");
        }
    }
}
