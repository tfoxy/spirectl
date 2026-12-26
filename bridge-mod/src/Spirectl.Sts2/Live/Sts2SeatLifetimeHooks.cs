using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Runs;
using Spirectl.Sts2.Core.Logging;
using Spirectl.Sts2.Core.Protocol;

namespace Spirectl.Sts2.Live;

/// <summary>
/// Ends host-local and synthetic seat registrations with the lobby or run that holds them, so a later guest that
/// reuses a seat id is treated as a guest. Sts2HostLocalSeatRegistry decides what each cleanup means.
/// </summary>
internal static class Sts2SeatLifetimeHooks
{
    private const string LogTarget = "bridge.lobby.seat-lifetime";
    private static readonly System.Threading.Lock Sync = new();
    private static bool _installed;

    internal static MethodInfo? LobbyCleanUpTarget()
        => typeof(StartRunLobby).GetMethod(nameof(StartRunLobby.CleanUp), BindingFlags.Public | BindingFlags.Instance);

    internal static MethodInfo? LoadRunLobbyCleanUpTarget()
        => typeof(LoadRunLobby).GetMethod(nameof(LoadRunLobby.CleanUp), BindingFlags.Public | BindingFlags.Instance);

    internal static MethodInfo? RunCleanUpTarget()
        => typeof(RunManager).GetMethod(nameof(RunManager.CleanUp), BindingFlags.Public | BindingFlags.Instance);

    public static void Install(ILogStream logStream)
    {
        lock (Sync)
        {
            if (_installed)
            {
                return;
            }

            Sts2MonoModNativeDependencies.EnsureLoaded(logStream);

            var harmony = new Harmony("spirectl.seat-lifetime");
            // Independent patches: without one, seats of that kind stay registered until replaced.
            TryPatch(logStream, harmony, LobbyCleanUpTarget(), "StartRunLobby.CleanUp",
                prefix: null, postfix: nameof(LobbyCleanUpPostfix));
            TryPatch(logStream, harmony, LoadRunLobbyCleanUpTarget(), "LoadRunLobby.CleanUp",
                prefix: null, postfix: nameof(LoadRunLobbyCleanUpPostfix));
            TryPatch(logStream, harmony, RunCleanUpTarget(), "RunManager.CleanUp",
                prefix: nameof(RunCleanUpPrefix), postfix: nameof(RunCleanUpPostfix));
            _installed = true;
        }
    }

    private static void TryPatch(
        ILogStream logStream,
        Harmony harmony,
        MethodInfo? target,
        string targetName,
        string? prefix,
        string postfix)
    {
        if (target is null)
        {
            logStream.Write(BridgeLogLevel.Warn, LogTarget, $"Unable to install seat lifetime hook; {targetName} was not found.");
            return;
        }

        try
        {
            harmony.Patch(target, prefix: prefix is null ? null : Patch(prefix), postfix: Patch(postfix));
            logStream.Write(BridgeLogLevel.Info, LogTarget, $"Installed seat lifetime hook on {targetName}.");
        }
        catch (Exception ex)
        {
            logStream.Write(
                BridgeLogLevel.Warn,
                LogTarget,
                $"Skipping seat lifetime hook on {targetName} because Harmony patching failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static HarmonyMethod Patch(string name)
        => new(typeof(Sts2SeatLifetimeHooks).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static));

    private static void LobbyCleanUpPostfix(StartRunLobby __instance, bool disconnectSession)
        => Apply(() => Sts2HostLocalSeatRegistry.OnLobbyCleanedUp(__instance, disconnectSession));

    private static void LoadRunLobbyCleanUpPostfix(LoadRunLobby __instance, bool disconnectSession)
        => Apply(() => Sts2HostLocalSeatRegistry.OnLobbyCleanedUp(__instance, disconnectSession));

    private static void RunCleanUpPrefix(RunManager __instance, out bool __state)
        => __state = __instance.DebugOnlyGetState() is not null;

    private static void RunCleanUpPostfix(bool __state)
        => Apply(() => Sts2HostLocalSeatRegistry.OnRunCleanedUp(__state));

    // Seat bookkeeping must never break the game's own cleanup.
    private static void Apply(Action transition)
    {
        try
        {
            transition();
        }
        catch (Exception exception)
        {
            Sts2CompatibilityReport.Process.Record("hook_runtime_failed", nameof(Sts2SeatLifetimeHooks),
                $"Seat lifetime tracking unavailable: {exception.GetType().Name}: {exception.Message}");
        }
    }
}
