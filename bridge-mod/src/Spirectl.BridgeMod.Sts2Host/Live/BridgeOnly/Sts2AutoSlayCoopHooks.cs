#if STS2_API_V113
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.AutoSlay.Handlers;
using MegaCrit.Sts2.Core.AutoSlay.Handlers.Rooms;
using MegaCrit.Sts2.Core.AutoSlay.Handlers.Screens;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.AutoSlay.Launchers;
using MegaCrit.Sts2.Core.AutoSlay.Navigation;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;

namespace Spirectl.Sts2.Live;

/// <summary>Installs AutoSlay's co-op overrides for an attached bot.</summary>
internal static class Sts2AutoSlayCoopHooks
{
    private static Targets? _targets;
    private static string? _seed;
    private static ulong _netId;
    private static Action? _onQuit;
    private static Sts2AutoSlayMapChoices? _mapChoices;
    private static InteractiveModeScope? _interactiveMode;

    internal static AutoSlayer? AttachedBot { get; private set; }
    internal static event Action<NProceedButton>? ProceedEnabled;
    internal static event Action<NTreasureRoomRelicCollection>? RelicSelectionEnabled;
    internal static event Action? EventOptionsAdded;

    internal sealed record Targets(
        MethodInfo MainMenu, MethodInfo Unlocks, MethodInfo Quit, FieldInfo Random,
        MethodInfo TestSelector, MethodInfo LocalSelector, MethodInfo NextRoom,
        FieldInfo ScreenHandlers, FieldInfo PileSelectedCards,
        MethodInfo PlayCombat, MethodInfo EventCombat, MethodInfo DrainOverlays,
        MethodInfo Shop, MethodInfo Treasure, MethodInfo RestSite, MethodInfo DrainUntil,
        MethodInfo EnableProceed, MethodInfo EnableRelicSelection,
        MethodInfo EventRoom, MethodInfo WaitForEventRoom, MethodInfo WaitForEventOptions,
        MethodInfo AddEventOptions, MethodInfo EventProceed,
        MethodInfo Until, MethodInfo ForTask, MethodInfo WithTimeout, MethodInfo WatchdogCheck,
        MethodInfo? ScreenCheck, FieldInfo ActPlayersReady, PropertyInfo EventModels,
        MethodInfo? MerchantWait, FieldInfo? MerchantPlayersLeaving);

    internal static Targets ResolveTargets()
    {
        var mainMenu = AccessTools.Method(typeof(AutoSlayer), "PlayMainMenuAsync", [typeof(IRunLauncher), typeof(CancellationToken)]);
        var unlocks = AccessTools.Method(typeof(AutoSlayUnlocks), "Apply");
        var quit = AccessTools.Method(typeof(AutoSlayer), "QuitGame", [typeof(int)]);
        var random = AccessTools.Field(typeof(AutoSlayer), "_random");
        var testSelector = AccessTools.Method(typeof(CardSelectorStack), nameof(CardSelectorStack.SetTestSelector), [typeof(ICardSelector)]);
        var localSelector = AccessTools.Method(typeof(CardSelectorStack), nameof(CardSelectorStack.UseLocalSelector), [typeof(ICardSelector)]);
        var nextRoom = AccessTools.Method(typeof(MapScreenHandler), "SelectNextRoom", [typeof(NMapScreen)]);
        var screenHandlers = AccessTools.Field(typeof(AutoSlayer), "_screenHandlers");
        var pileSelectedCards = AccessTools.Field(typeof(NCombatPileCardSelectScreen), "_selectedCards");
        var playCombat = AccessTools.Method(typeof(CombatRoomHandler), "PlayCombatAsync", [typeof(Rng), typeof(CancellationToken)]);
        var eventCombat = AccessTools.Method(typeof(EventRoomHandler), "HandleEventCombat", [typeof(CancellationToken)]);
        var drainOverlays = AccessTools.Method(typeof(AutoSlayer), "DrainOverlayScreensAsync", [typeof(CancellationToken), typeof(bool)]);
        Type[] roomArgs = [typeof(Rng), typeof(CancellationToken)];
        var shop = AccessTools.Method(typeof(ShopRoomHandler), nameof(ShopRoomHandler.HandleAsync), roomArgs);
        var treasure = AccessTools.Method(typeof(TreasureRoomHandler), nameof(TreasureRoomHandler.HandleAsync), roomArgs);
        var restSite = AccessTools.Method(typeof(RestSiteRoomHandler), nameof(RestSiteRoomHandler.HandleAsync), roomArgs);
        var drainUntil = AccessTools.Method(typeof(AutoSlayer), "DrainOverlayScreensUntilAsync", [typeof(Task), typeof(CancellationToken)]);
        var enableProceed = AccessTools.Method(typeof(NProceedButton), "OnEnable", Type.EmptyTypes);
        var enableRelicSelection = AccessTools.Method(typeof(NTreasureRoomRelicCollection), nameof(NTreasureRoomRelicCollection.SetSelectionEnabled), [typeof(bool)]);
        var eventRoom = AccessTools.Method(typeof(EventRoomHandler), nameof(EventRoomHandler.HandleAsync), roomArgs);
        var waitForEventRoom = AccessTools.Method(typeof(EventRoomHandler), "WaitForEventRoom", [typeof(CancellationToken)]);
        var waitForEventOptions = AccessTools.Method(typeof(EventRoomHandler), "WaitForEventOptions", [typeof(Node), typeof(CancellationToken)]);
        var addEventOptions = AccessTools.Method(typeof(NEventLayout), nameof(NEventLayout.AddOptions), [typeof(IEnumerable<EventOption>)]);
        var eventProceed = AccessTools.Method(typeof(AutoSlayer), "ClickEventProceedIfNeeded", [typeof(RunState), typeof(RunPosition), typeof(CancellationToken)]);
        var until = AccessTools.Method(typeof(WaitHelper), nameof(WaitHelper.Until),
            [typeof(Func<bool>), typeof(CancellationToken), typeof(TimeSpan?), typeof(Func<string>)]);
        var forTask = AccessTools.Method(typeof(WaitHelper), nameof(WaitHelper.ForTask),
            [typeof(Task), typeof(CancellationToken), typeof(TimeSpan?), typeof(string)]);
        var withTimeout = AccessTools.Method(typeof(WaitHelper), nameof(WaitHelper.WithTimeout),
            [typeof(Func<CancellationToken, Task>), typeof(TimeSpan), typeof(CancellationToken)]);
        var watchdogCheck = AccessTools.Method(typeof(Watchdog), nameof(Watchdog.Check), Type.EmptyTypes);
        var screenMonitor = typeof(Watchdog).Assembly.GetType("MegaCrit.Sts2.Core.AutoSlay.Helpers.ScreenInvariantMonitor");
        var screenCheck = screenMonitor is null ? null : AccessTools.Method(screenMonitor, "CheckNow", [typeof(string)]);
        var actPlayersReady = AccessTools.Field(typeof(ActChangeSynchronizer), "_readyPlayers");
        // The event collection's return type differs between builds in this API lane.
        var eventModels = AccessTools.Property(typeof(EventSynchronizer), nameof(EventSynchronizer.Events));
        var merchantWait = AccessTools.Method(typeof(MerchantSynchronizer), "WaitForAllPlayersLeaving", Type.EmptyTypes);
        var merchantPlayersLeaving = merchantWait is null ? null : AccessTools.Field(typeof(MerchantSynchronizer), "_playersLeaving");
        if (mainMenu?.ReturnType != typeof(Task) || unlocks?.GetParameters().Length is not (2 or 3)
            || quit?.ReturnType != typeof(void) || random?.FieldType != typeof(Rng)
            || testSelector?.ReturnType != typeof(IDisposable) || localSelector?.ReturnType != typeof(IDisposable)
            || nextRoom?.ReturnType != typeof(NMapPoint)
            || screenHandlers?.FieldType != typeof(Dictionary<Type, IScreenHandler>)
            || pileSelectedCards?.FieldType != typeof(HashSet<CardModel>)
            || playCombat?.ReturnType != typeof(Task) || eventCombat?.ReturnType != typeof(Task)
            || drainOverlays?.ReturnType != typeof(Task) || shop?.ReturnType != typeof(Task)
            || treasure?.ReturnType != typeof(Task) || restSite?.ReturnType != typeof(Task)
            || drainUntil?.ReturnType != typeof(Task) || enableProceed?.ReturnType != typeof(void)
            || enableRelicSelection?.ReturnType != typeof(void) || eventRoom?.ReturnType != typeof(Task)
            || waitForEventRoom?.ReturnType != typeof(Task<Node>) || waitForEventOptions?.ReturnType != typeof(Task<bool>)
            || addEventOptions?.ReturnType != typeof(void) || eventProceed?.ReturnType != typeof(Task)
            || until?.ReturnType != typeof(Task) || forTask?.ReturnType != typeof(Task)
            || withTimeout?.ReturnType != typeof(Task) || watchdogCheck?.ReturnType != typeof(void)
            || (screenMonitor is not null && screenCheck?.ReturnType != typeof(void))
            || actPlayersReady?.FieldType != typeof(List<bool>)
            || eventModels?.GetMethod is not { IsStatic: false }
            || !typeof(IEnumerable<EventModel>).IsAssignableFrom(eventModels.PropertyType)
            || (merchantWait is not null && (merchantWait.ReturnType != typeof(Task)
                || merchantPlayersLeaving?.FieldType != typeof(List<TaskCompletionSource>))))
            throw new NotSupportedException("Unsupported AutoSlay attach targets in this game build.");
        return new Targets(mainMenu, unlocks, quit, random, testSelector, localSelector, nextRoom, screenHandlers,
            pileSelectedCards, playCombat, eventCombat, drainOverlays, shop, treasure, restSite, drainUntil,
            enableProceed, enableRelicSelection, eventRoom, waitForEventRoom, waitForEventOptions,
            addEventOptions, eventProceed, until, forTask, withTimeout, watchdogCheck, screenCheck,
            actPlayersReady, eventModels, merchantWait, merchantPlayersLeaving);
    }

    internal static void Attach(AutoSlayer bot, string seed, ulong netId, Action onQuit)
    {
        Install();
        var handlers = (Dictionary<Type, IScreenHandler>)_targets!.ScreenHandlers.GetValue(bot)!;
        handlers.TryAdd(typeof(NCombatPileCardSelectScreen), new Sts2AutoSlayCombatPileScreenHandler(_targets.PileSelectedCards));
        _mapChoices = new Sts2AutoSlayMapChoices();
        _seed = seed;
        _netId = netId;
        _onQuit = onQuit;
        _interactiveMode = new InteractiveModeScope(!RunManager.Instance.IsSingleplayerOrFakeMultiplayer);
        AttachedBot = bot;
    }

    internal static void Detach()
    {
        AttachedBot = null;
        _onQuit = null;
        _seed = null;
        _mapChoices = null;
        _interactiveMode?.Dispose();
        _interactiveMode = null;
    }

    internal sealed class InteractiveModeScope : IDisposable
    {
        private readonly Func<bool>? _previousCheck;

        public InteractiveModeScope(bool coop)
        {
            if (!coop) return;
            // Preserve normal action execution and checksum verification even when
            // only one peer has attached its bot.
            _previousCheck = NonInteractiveMode.AutoSlayerCheck;
            NonInteractiveMode.AutoSlayerCheck = static () => false;
        }

        public void Dispose()
        {
            if (_previousCheck is not null)
                NonInteractiveMode.AutoSlayerCheck = _previousCheck;
        }
    }

    private static void Install()
    {
        if (_targets is not null) return;
        var targets = ResolveTargets();
        Sts2MonoModNativeDependencies.EnsureLoaded();
        var harmony = new Harmony("spirectl.autoslay.coop");
        try
        {
            harmony.Patch(targets.MainMenu, prefix: Hook(nameof(MainMenuPrefix)));
            harmony.Patch(targets.Unlocks, prefix: Hook(nameof(UnlocksPrefix)));
            harmony.Patch(targets.Quit, prefix: Hook(nameof(QuitPrefix)));
            harmony.Patch(targets.TestSelector, prefix: Hook(nameof(SelectorPrefix)));
            harmony.Patch(targets.LocalSelector, prefix: Hook(nameof(SelectorPrefix)));
            harmony.Patch(targets.NextRoom, postfix: Hook(nameof(NextRoomPostfix)));
            harmony.Patch(targets.PlayCombat, prefix: Hook(nameof(PlayCombatPrefix)));
            harmony.Patch(targets.EventCombat, prefix: Hook(nameof(EventCombatPrefix)));
            harmony.Patch(targets.Shop, prefix: Hook(nameof(ShopPrefix)));
            harmony.Patch(targets.Treasure, prefix: Hook(nameof(TreasurePrefix)));
            harmony.Patch(targets.RestSite, prefix: Hook(nameof(RestSitePrefix)));
            harmony.Patch(targets.EnableProceed, postfix: Hook(nameof(ProceedEnabledPostfix)));
            harmony.Patch(targets.EnableRelicSelection, postfix: Hook(nameof(RelicSelectionEnabledPostfix)));
            harmony.Patch(targets.EventRoom, prefix: Hook(nameof(EventRoomPrefix)));
            harmony.Patch(targets.AddEventOptions, postfix: Hook(nameof(EventOptionsAddedPostfix)));
            harmony.Patch(targets.EventProceed, prefix: Hook(nameof(EventProceedPrefix)));
            harmony.Patch(targets.Until, prefix: Hook(nameof(WaitTimeoutPrefix)));
            harmony.Patch(targets.ForTask, prefix: Hook(nameof(WaitTimeoutPrefix)));
            harmony.Patch(targets.WithTimeout, prefix: Hook(nameof(WithTimeoutPrefix)));
            harmony.Patch(targets.WatchdogCheck, prefix: Hook(nameof(WatchdogCheckPrefix)));
            if (targets.ScreenCheck is not null)
                harmony.Patch(targets.ScreenCheck, prefix: Hook(nameof(ScreenCheckPrefix)));
            _targets = targets;
        }
        catch
        {
            harmony.UnpatchAll(harmony.Id);
            throw;
        }
    }

    private static HarmonyMethod Hook(string name) =>
        new(typeof(Sts2AutoSlayCoopHooks).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!);

    internal static ulong AttachSeed(string seed, ulong netId) =>
        unchecked(StringHelper.GetDeterministicHashCode(seed) + netId);

    private static bool MainMenuPrefix(AutoSlayer __instance, ref Task __result)
    {
        if (AttachedBot != __instance) return true;
        NGame.Instance.DebugSeedOverride = null;
        var random = (Rng)_targets!.Random.GetValue(__instance)!;
        random.LoadFromSerializable(new Rng(AttachSeed(_seed!, _netId)).ToSerializable());
        __result = Task.CompletedTask;
        return false;
    }

    private static bool UnlocksPrefix() => AttachedBot is null;

    internal static bool SuppressSelector(bool attached, bool coop, ICardSelector selector) =>
        attached && coop && selector is AutoSlayCardSelector;

    private static bool SelectorPrefix(ICardSelector __0, ref IDisposable __result)
    {
        var attached = AttachedBot is not null;
        var coop = attached && !RunManager.Instance.IsSingleplayerOrFakeMultiplayer;
        if (!SuppressSelector(attached, coop, __0)) return true;
        // Open the normal choice UI so the local player's selections are synchronized.
        __result = new EmptySelectorScope();
        return false;
    }

    private sealed class EmptySelectorScope : IDisposable
    {
        public void Dispose() { }
    }

    private static void NextRoomPostfix(NMapScreen __0, ref NMapPoint? __result)
    {
        if (AttachedBot is not { } bot || RunManager.Instance.DebugOnlyGetState() is not { } run) return;
        // Match the current act's map so a transient node from the preceding act cannot be cached.
        var nodes = UiHelper.FindAll<NMapPoint>(__0)
            .Where(node => node.State == MapPointState.Travelable && node.Point is { } point
                && ReferenceEquals(point, run.Map.GetPoint(point.coord)))
            .OrderBy(node => node.Point.coord)
            .ToArray();
        var random = (Rng)_targets!.Random.GetValue(bot)!;
        var choice = _mapChoices!.Pick(run.CurrentActIndex, run.CurrentMapCoord, nodes.Select(node => node.Point.coord).ToArray(), random);
        __result = choice is { } coord ? nodes.FirstOrDefault(node => node.Point.coord.Equals(coord)) : null;
    }

    private static bool PlayCombatPrefix(Rng __0, CancellationToken __1, ref Task __result)
    {
        if (AttachedBot is not { } bot || RunManager.Instance.IsSingleplayerOrFakeMultiplayer) return true;
        var drain = _targets!.DrainOverlays.CreateDelegate<Func<CancellationToken, bool, Task>>(bot);
        __result = Sts2AutoSlayCombatLoop.PlayAsync(__0, drain, __1);
        return false;
    }

    private static bool EventCombatPrefix(CancellationToken __0, ref Task __result)
    {
        if (AttachedBot is not { } bot || RunManager.Instance.IsSingleplayerOrFakeMultiplayer) return true;
        return PlayCombatPrefix((Rng)_targets!.Random.GetValue(bot)!, __0, ref __result);
    }

    private static Sts2AutoSlayRoomHandlers? CoopRoomHandlers()
    {
        if (AttachedBot is not { } bot || RunManager.Instance.IsSingleplayerOrFakeMultiplayer) return null;
        var drainUntil = _targets!.DrainUntil.CreateDelegate<Func<Task, CancellationToken, Task>>(bot);
        return new Sts2AutoSlayRoomHandlers(
            _targets.DrainOverlays.CreateDelegate<Func<CancellationToken, bool, Task>>(bot),
            (pending, ct) => WaitHelper.ForTask(drainUntil(pending, ct), ct));
    }

    private static bool ShopPrefix(Rng __0, CancellationToken __1, ref Task __result)
    {
        if (CoopRoomHandlers() is not { } rooms) return true;
        __result = rooms.ShopAsync(__0, __1);
        return false;
    }

    private static bool TreasurePrefix(Rng __0, CancellationToken __1, ref Task __result)
    {
        if (CoopRoomHandlers() is not { } rooms) return true;
        __result = rooms.TreasureAsync(__0, __1);
        return false;
    }

    private static bool RestSitePrefix(Rng __0, CancellationToken __1, ref Task __result)
    {
        if (CoopRoomHandlers() is not { } rooms) return true;
        __result = rooms.RestSiteAsync(__0, __1);
        return false;
    }

    private static void ProceedEnabledPostfix(NProceedButton __instance)
    {
        if (AttachedBot is not null && !RunManager.Instance.IsSingleplayerOrFakeMultiplayer)
            ProceedEnabled?.Invoke(__instance);
    }

    private static void RelicSelectionEnabledPostfix(NTreasureRoomRelicCollection __instance, bool __0)
    {
        if (__0 && AttachedBot is not null && !RunManager.Instance.IsSingleplayerOrFakeMultiplayer)
            RelicSelectionEnabled?.Invoke(__instance);
    }

    private static bool EventRoomPrefix(EventRoomHandler __instance, Rng __0, CancellationToken __1, ref Task __result)
    {
        if (AttachedBot is not { } bot || RunManager.Instance.IsSingleplayerOrFakeMultiplayer) return true;
        var handler = new Sts2AutoSlayEventHandler(
            _targets!.WaitForEventRoom.CreateDelegate<Func<CancellationToken, Task<Node>>>(__instance),
            _targets.WaitForEventOptions.CreateDelegate<Func<Node, CancellationToken, Task<bool>>>(__instance),
            _targets.DrainOverlays.CreateDelegate<Func<CancellationToken, bool, Task>>(bot));
        __result = handler.HandleAsync(__0, __1);
        return false;
    }

    private static void EventOptionsAddedPostfix()
    {
        if (AttachedBot is not null && !RunManager.Instance.IsSingleplayerOrFakeMultiplayer)
            EventOptionsAdded?.Invoke();
    }

    private static bool EventProceedPrefix(ref Task __result)
    {
        if (AttachedBot is null || RunManager.Instance.IsSingleplayerOrFakeMultiplayer) return true;
        // The co-op event handler owns the local Proceed click.
        __result = Task.CompletedTask;
        return false;
    }

    private static bool CoopAttached =>
        AttachedBot is not null && !RunManager.Instance.IsSingleplayerOrFakeMultiplayer;

    private static void WaitTimeoutPrefix(ref TimeSpan? __2) =>
        __2 = Sts2AutoSlayPeerWaits.ExtendTimeout(__2, CoopAttached);

    private static void WithTimeoutPrefix(ref TimeSpan __1) =>
        __1 = Sts2AutoSlayPeerWaits.ExtendTimeout(__1, CoopAttached, __1 == AutoSlayConfig.runTimeout)!.Value;

    private static void WatchdogCheckPrefix(Watchdog __instance)
    {
        if (CoopAttached && Sts2AutoSlayPeerWaits.IsWaitingForPeer(_targets!))
            __instance.Reset("Waiting for another player");
    }

    private static bool ScreenCheckPrefix() =>
        !CoopAttached || !Sts2AutoSlayPeerWaits.IsWaitingForPeer(_targets!);

    private static bool QuitPrefix()
    {
        if (AttachedBot is null) return true;
        var onQuit = _onQuit;
        Detach();
        if (NGame.Instance is { } game) game.DebugSeedOverride = null;
        onQuit?.Invoke();
        return false;
    }
}
#endif
