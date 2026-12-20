using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.AutoSlay.Handlers;
using MegaCrit.Sts2.Core.AutoSlay.Handlers.Rooms;
using MegaCrit.Sts2.Core.AutoSlay.Handlers.Screens;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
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
#if STS2_API_V111
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Rooms;
#endif
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.TestSupport;
using ICardSelector = MegaCrit.Sts2.Core.TestSupport.ICardSelector;
#if STS2_API_V111
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Saves.Managers;
#else
using MegaCrit.Sts2.Core.AutoSlay.Launchers;
using MegaCrit.Sts2.Core.AutoSlay.Navigation;
using MegaCrit.Sts2.Core.CardSelection;
#endif

namespace Spirectl.Sts2.Live;

/// <summary>Installs AutoSlay's co-op overrides for an attached bot.</summary>
internal static class Sts2AutoSlayCoopHooks
{
    internal const string MapSelectTutorial = "map_select_ftue";

    private static Targets? _targets;
    private static string? _seed;
    private static ulong _netId;
    private static Action? _onQuit;
    private static RunState? _announcementRun;
    private static Sts2AutoSlayMapChoices? _mapChoices;

    internal static AutoSlayer? AttachedBot { get; private set; }
    internal static event Action? EventOptionsAdded;
    internal static event Action<NProceedButton>? ProceedEnabled;
    internal static event Action<NTreasureRoomRelicCollection>? RelicSelectionEnabled;
#if STS2_API_V111
    private static readonly V111MapTraversalGuard SoloMapGuard = new(
        static () => RunManager.Instance.DebugOnlyGetState(), static run => run.TotalFloor, AutoSlayLog.Warn);

    [ThreadStatic]
    private static AutoSlayer? _setupBot;

    internal sealed record Targets(
        MethodInfo MainMenu, MethodInfo Quit, FieldInfo Random, MethodInfo Selector, MethodInfo EventProceed,
        MethodInfo SetFtuesEnabled, MethodInfo MarkFtueAsComplete, MethodInfo ObtainEpochOverride,
        MethodInfo NextRoom, MethodInfo TraverseMap, FieldInfo ScreenHandlers, FieldInfo PileSelectedCards,
        MethodInfo PlayCombat, MethodInfo EventCombat, MethodInfo DrainOverlays,
        MethodInfo Shop, MethodInfo Treasure, MethodInfo RestSite, MethodInfo DrainUntil,
        MethodInfo EnableProceed, MethodInfo EnableRelicSelection,
        MethodInfo EventRoom, MethodInfo WaitForEventOptions, MethodInfo AddEventOptions,
        MethodInfo Until, MethodInfo ForTask, MethodInfo WithTimeout, MethodInfo WatchdogCheck, FieldInfo ActPlayersReady,
        MethodInfo InitializeTransformPreview, MethodInfo CleanUpRun);

    internal static Targets ResolveTargets()
    {
        var mainMenu = AccessTools.Method(typeof(AutoSlayer), "PlayMainMenuAsync", [typeof(CancellationToken)]);
        var quit = AccessTools.Method(typeof(AutoSlayer), "QuitGame", [typeof(int)]);
        var random = AccessTools.Field(typeof(AutoSlayer), "_random");
        var selector = AccessTools.Method(typeof(CardSelectCmd), nameof(CardSelectCmd.UseSelector),
            [typeof(ICardSelector), typeof(bool)]);
        var eventProceed = AccessTools.Method(typeof(AutoSlayer), "ClickEventProceedIfNeeded", [typeof(CancellationToken)]);
        var setFtues = AccessTools.Method(typeof(ProgressSaveManager), nameof(ProgressSaveManager.SetFtuesEnabled), [typeof(bool)]);
        var markFtue = AccessTools.Method(typeof(ProgressSaveManager), nameof(ProgressSaveManager.MarkFtueAsComplete), [typeof(string)]);
        var obtainEpoch = AccessTools.Method(typeof(ProgressState), nameof(ProgressState.ObtainEpochOverride),
            [typeof(string), typeof(EpochState)]);
        var nextRoom = AccessTools.Method(typeof(MapScreenHandler), "SelectNextRoom", [typeof(NMapScreen)]);
        var traverseMap = typeof(MapScreenHandler).GetMethod(nameof(MapScreenHandler.HandleAsync),
            [typeof(Rng), typeof(CancellationToken)]);
        var screenHandlers = AccessTools.Field(typeof(AutoSlayer), "_screenHandlers");
        var pileSelectedCards = AccessTools.Field(typeof(NCombatPileCardSelectScreen), "_selectedCards");
        var playCombat = AccessTools.Method(typeof(CombatRoomHandler), nameof(CombatRoomHandler.HandleAsync),
            [typeof(Rng), typeof(CancellationToken)]);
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
        var waitForEventOptions = AccessTools.Method(typeof(EventRoomHandler), "WaitForEventOptions", [typeof(Node), typeof(CancellationToken)]);
        var addEventOptions = AccessTools.Method(typeof(NEventLayout), nameof(NEventLayout.AddOptions), [typeof(IEnumerable<EventOption>)]);
        var until = AccessTools.Method(typeof(WaitHelper), nameof(WaitHelper.Until),
            [typeof(Func<bool>), typeof(CancellationToken), typeof(TimeSpan?), typeof(Func<string>)]);
        var forTask = AccessTools.Method(typeof(WaitHelper), nameof(WaitHelper.ForTask),
            [typeof(Task), typeof(CancellationToken), typeof(TimeSpan?), typeof(string)]);
        var withTimeout = AccessTools.Method(typeof(WaitHelper), nameof(WaitHelper.WithTimeout),
            [typeof(Func<CancellationToken, Task>), typeof(TimeSpan), typeof(CancellationToken)]);
        var watchdogCheck = AccessTools.Method(typeof(Watchdog), nameof(Watchdog.Check), Type.EmptyTypes);
        var actPlayersReady = AccessTools.Field(typeof(ActChangeSynchronizer), "_readyPlayers");
        var initializePreview = typeof(NTransformPreview).GetMethod(nameof(NTransformPreview.Initialize), [typeof(IEnumerable<CardTransformation>)]);
        var uninitializePreview = typeof(NTransformPreview).GetMethod(nameof(NTransformPreview.Uninitialize), Type.EmptyTypes);
        var cleanUpRun = typeof(RunManager).GetMethod(nameof(RunManager.CleanUp), [typeof(bool)]);
        if (!IsPatchTarget(mainMenu, typeof(Task), isStatic: false)
            || !IsPatchTarget(quit, typeof(void), isStatic: true)
            || random is not { IsStatic: false } || random.FieldType != typeof(Rng)
            || !IsPatchTarget(selector, typeof(IDisposable), isStatic: true)
            || !IsPatchTarget(eventProceed, typeof(Task), isStatic: false)
            || !IsPatchTarget(setFtues, typeof(void), isStatic: false)
            || !IsPatchTarget(markFtue, typeof(void), isStatic: false)
            || !IsPatchTarget(obtainEpoch, typeof(void), isStatic: false)
            || !IsPatchTarget(nextRoom, typeof(NMapPoint), isStatic: true)
            || traverseMap is not { IsPublic: true } || traverseMap.DeclaringType != typeof(MapScreenHandler)
            || !IsPatchTarget(traverseMap, typeof(Task), isStatic: false)
            || screenHandlers is not { IsStatic: false } || screenHandlers.FieldType != typeof(Dictionary<Type, IScreenHandler>)
            || pileSelectedCards is not { IsStatic: false } || pileSelectedCards.FieldType != typeof(HashSet<CardModel>)
            || !IsPatchTarget(playCombat, typeof(Task), isStatic: false)
            || !IsPatchTarget(eventCombat, typeof(Task), isStatic: false)
            || !IsPatchTarget(drainOverlays, typeof(Task), isStatic: false)
            || !IsPatchTarget(shop, typeof(Task), isStatic: false)
            || !IsPatchTarget(treasure, typeof(Task), isStatic: false)
            || !IsPatchTarget(restSite, typeof(Task), isStatic: false)
            || !IsPatchTarget(drainUntil, typeof(Task), isStatic: false)
            || !IsPatchTarget(enableProceed, typeof(void), isStatic: false)
            || !IsPatchTarget(enableRelicSelection, typeof(void), isStatic: false)
            || !IsPatchTarget(eventRoom, typeof(Task), isStatic: false)
            || !IsPatchTarget(waitForEventOptions, typeof(Task<bool>), isStatic: false)
            || !IsPatchTarget(addEventOptions, typeof(void), isStatic: false)
            || !IsPatchTarget(until, typeof(Task), isStatic: true)
            || !IsPatchTarget(forTask, typeof(Task), isStatic: true)
            || !IsPatchTarget(withTimeout, typeof(Task), isStatic: true)
            || !IsPatchTarget(watchdogCheck, typeof(void), isStatic: false)
            || !IsPatchTarget(initializePreview, typeof(void), isStatic: false)
            || uninitializePreview is not { IsStatic: false } || uninitializePreview.ReturnType != typeof(void)
            || !IsPatchTarget(cleanUpRun, typeof(void), isStatic: false)
            || actPlayersReady is not { IsStatic: false } || actPlayersReady.FieldType != typeof(List<bool>))
            throw new NotSupportedException("Unsupported AutoSlay attach targets in this game build.");
        return new Targets(mainMenu!, quit!, random, selector!, eventProceed!, setFtues!, markFtue!, obtainEpoch!,
            nextRoom!, traverseMap, screenHandlers, pileSelectedCards, playCombat!, eventCombat!, drainOverlays!,
            shop!, treasure!, restSite!, drainUntil!, enableProceed!, enableRelicSelection!,
            eventRoom!, waitForEventOptions!, addEventOptions!, until!, forTask!, withTimeout!, watchdogCheck!, actPlayersReady,
            initializePreview!, cleanUpRun!);
    }

    private static bool IsPatchTarget(MethodInfo? method, Type result, bool isStatic) =>
        method is not null && method.IsStatic == isStatic && method.ReturnType == result
        && method.GetMethodBody()?.GetILAsByteArray() is { Length: > 32 };
#else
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
#endif

    internal static void Attach(AutoSlayer bot, RunState run, string seed, ulong netId, Action onQuit
#if STS2_API_V111
        , Func<AutoSlayer, bool> stopAttachedBot
#endif
        )
    {
        var coop = !RunManager.Instance.IsSingleplayerOrFakeMultiplayer;
#if STS2_API_V111
        if (coop) Sts2AutoSlayCoopMode.RequireConsoleCommand();
#endif
        Install();
#if STS2_API_V111
        Sts2AutoSlayTransformPreviews.PrepareAttachment(run, coop);
#endif
        var handlers = (Dictionary<Type, IScreenHandler>)_targets!.ScreenHandlers.GetValue(bot)!;
        handlers.TryAdd(typeof(NCombatPileCardSelectScreen), new Sts2AutoSlayCombatPileScreenHandler(_targets.PileSelectedCards));
        _mapChoices = new Sts2AutoSlayMapChoices();
        _seed = seed;
        _netId = netId;
        _onQuit = onQuit;
        AttachedBot = bot;
#if STS2_API_V111
        SoloMapGuard.Attach(bot, run, coop, stopAttachedBot);
#endif
        if (coop)
        {
            Sts2AutoSlayCoopMode.Install();
            _announcementRun = run;
            Sts2AutoSlayCoopMode.Announce(run, attached: true);
        }
    }

    internal static void Detach(AutoSlayer bot)
    {
        if (!ReferenceEquals(AttachedBot, bot)) return;
#if STS2_API_V111
        SoloMapGuard.Detach(bot);
#endif
        var run = _announcementRun;
        AttachedBot = null;
        _onQuit = null;
        _seed = null;
        _netId = 0;
        _announcementRun = null;
        _mapChoices = null;
        if (run is not null)
        {
            try
            {
                Sts2AutoSlayCoopMode.Announce(run, attached: false);
            }
            catch (Exception ex)
            {
                Log.Warn($"spirectl: AutoSlay co-op detach announcement failed: {ex.Message}");
            }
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
            harmony.Patch(targets.Quit, prefix: Hook(nameof(QuitPrefix)));
            harmony.Patch(targets.NextRoom, postfix: Hook(nameof(NextRoomPostfix)));
            harmony.Patch(targets.PlayCombat, prefix: Hook(nameof(PlayCombatPrefix)));
            harmony.Patch(targets.EventCombat, prefix: Hook(nameof(EventCombatPrefix)));
            harmony.Patch(targets.AddEventOptions, postfix: Hook(nameof(EventOptionsAddedPostfix)));
            harmony.Patch(targets.Until, prefix: Hook(nameof(WaitTimeoutPrefix)));
            harmony.Patch(targets.ForTask, prefix: Hook(nameof(ForTaskPrefix)));
            harmony.Patch(targets.WithTimeout, prefix: Hook(nameof(WithTimeoutPrefix)));
            harmony.Patch(targets.WatchdogCheck, prefix: Hook(nameof(WatchdogCheckPrefix)));
            harmony.Patch(targets.Shop, prefix: Hook(nameof(ShopPrefix)));
            harmony.Patch(targets.Treasure, prefix: Hook(nameof(TreasurePrefix)));
            harmony.Patch(targets.RestSite, prefix: Hook(nameof(RestSitePrefix)));
            harmony.Patch(targets.EnableProceed, postfix: Hook(nameof(ProceedEnabledPostfix)));
            harmony.Patch(targets.EnableRelicSelection, postfix: Hook(nameof(RelicSelectionEnabledPostfix)));
            harmony.Patch(targets.EventRoom, prefix: Hook(nameof(EventRoomPrefix)));
            harmony.Patch(targets.EventProceed, prefix: Hook(nameof(EventProceedPrefix)));
#if STS2_API_V111
            harmony.Patch(targets.TraverseMap, prefix: Hook(nameof(TraverseMapPrefix)), postfix: Hook(nameof(TraverseMapPostfix)));
            harmony.Patch(targets.InitializeTransformPreview, prefix: new HarmonyMethod(
                typeof(Sts2AutoSlayTransformPreviews), nameof(Sts2AutoSlayTransformPreviews.InitializePrefix)));
            harmony.Patch(targets.CleanUpRun, postfix: new HarmonyMethod(
                typeof(Sts2AutoSlayTransformPreviews), nameof(Sts2AutoSlayTransformPreviews.CleanUpPostfix)));
            harmony.Patch(targets.Selector, prefix: Hook(nameof(SelectorPrefix)));
            harmony.Patch(targets.SetFtuesEnabled, prefix: Hook(nameof(StartupProgressPrefix)));
            harmony.Patch(targets.MarkFtueAsComplete, prefix: Hook(nameof(StartupProgressPrefix)));
            harmony.Patch(targets.ObtainEpochOverride, prefix: Hook(nameof(StartupProgressPrefix)));
#else
            harmony.Patch(targets.Unlocks, prefix: Hook(nameof(UnlocksPrefix)));
            harmony.Patch(targets.TestSelector, prefix: Hook(nameof(SelectorPrefix)));
            harmony.Patch(targets.LocalSelector, prefix: Hook(nameof(SelectorPrefix)));
            if (targets.ScreenCheck is not null)
                harmony.Patch(targets.ScreenCheck, prefix: Hook(nameof(ScreenCheckPrefix)));
#endif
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

#if STS2_API_V111
    private static bool TraverseMapPrefix(ref Task __result, out V111MapTraversalGuard.Attachment? __state) =>
        SoloMapGuard.BeforeTraversal(ref __result, out __state);

    private static void TraverseMapPostfix(ref Task __result, V111MapTraversalGuard.Attachment? __state)
    {
        if (__state is not null) __result = SoloMapGuard.AfterTraversal(__result, __state);
    }

    internal sealed class V111MapTraversalGuard(Func<RunState?> currentRun, Func<RunState, int> totalFloor, Action<string> warn)
    {
        internal sealed record Attachment(AutoSlayer Bot, RunState Run);
        private sealed record Registration(Attachment Attachment, Func<AutoSlayer, bool> Stop);

        private Registration? _registration;

        internal void Attach(AutoSlayer bot, RunState run, bool coop, Func<AutoSlayer, bool> stop) =>
            _registration = coop ? null : new Registration(new Attachment(bot, run), stop);

        internal void Detach(AutoSlayer bot)
        {
            if (ReferenceEquals(_registration?.Attachment.Bot, bot)) _registration = null;
        }

        internal bool BeforeTraversal(ref Task result, out Attachment? traversal)
        {
            traversal = null;
            if (_registration is not { } registration) return true;
            if (!ReferenceEquals(currentRun(), registration.Attachment.Run))
            {
                result = CancelledTraversal();
                return false;
            }
            if (StopAtFloor(registration, Sts2AutoSlayActionHandler.V111FirstUnsupportedFloor - 1) is { } cancelled)
            {
                result = cancelled;
                return false;
            }
            traversal = registration.Attachment;
            return true;
        }

        internal async Task AfterTraversal(Task navigation, Attachment traversal)
        {
            await navigation;
            // A delayed completion can only stop the attachment that started this traversal.
            var cancelled = _registration is { } current && ReferenceEquals(current.Attachment, traversal)
                && ReferenceEquals(currentRun(), traversal.Run)
                ? StopAtFloor(current, Sts2AutoSlayActionHandler.V111FirstUnsupportedFloor)
                : CancelledTraversal();
            if (cancelled is not null) await cancelled;
        }

        private Task? StopAtFloor(Registration registration, int limit)
        {
            var floor = totalFloor(registration.Attachment.Run);
            if (floor < limit) return null;
            if (registration.Stop(registration.Attachment.Bot))
                warn($"Stopping at total floor {floor} to avoid abandoning the current run. Continue the run manually.");
            return CancelledTraversal();
        }

        private static Task CancelledTraversal() => Task.FromCanceled(new CancellationToken(canceled: true));
    }
#endif

    internal static ulong AttachSeed(string seed, ulong netId) =>
        unchecked(StringHelper.GetDeterministicHashCode(seed) + netId);

    private static bool MainMenuPrefix(AutoSlayer __instance, ref Task __result)
    {
        if (AttachedBot != __instance) return true;
#if STS2_API_V111
        FinishStartup(__instance);
#endif
        NGame.Instance!.DebugSeedOverride = null;
        var random = (Rng)_targets!.Random.GetValue(__instance)!;
        random.LoadFromSerializable(new Rng(AttachSeed(_seed!, _netId)).ToSerializable());
        __result = Task.CompletedTask;
        return false;
    }

#if STS2_API_V111
    // The attached game already exists, so startup reaches the menu hook without suspending.
    // Clear the guard at the menu hook before any ordinary run progression can resume.
    internal static void RunAttachSetup(AutoSlayer bot, Action start)
    {
        _setupBot = bot;
        try
        {
            start();
        }
        finally
        {
            _setupBot = null;
        }
    }

    internal static void FinishStartup(AutoSlayer bot)
    {
        if (!ReferenceEquals(_setupBot, bot))
            throw new InvalidOperationException("AutoSlay attach setup did not reach the menu synchronously.");
        _setupBot = null;
    }

    internal static bool StartupProgressPrefix() => _setupBot is null;
#else
    private static bool UnlocksPrefix() => AttachedBot is null;
#endif

    internal static bool SuppressSelector(bool attached, bool coop, ICardSelector selector, bool localOnly = false) =>
        attached && coop && !localOnly && selector is AutoSlayCardSelector;

    private static bool SelectorPrefix(ICardSelector __0,
#if STS2_API_V111
        bool __1,
#endif
        ref IDisposable __result)
    {
        var attached = AttachedBot is not null;
#if STS2_API_V111
        attached = attached && ReferenceEquals(_setupBot, AttachedBot);
        var localOnly = __1;
#else
        const bool localOnly = false;
#endif
        var coop = attached && !RunManager.Instance.IsSingleplayerOrFakeMultiplayer;
        if (!SuppressSelector(attached, coop, __0, localOnly)) return true;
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
                && ReferenceEquals(point, run.Map.GetPoint(point.coord))
                && CanSelectMapRow(point.coord.row, TestMode.IsOn, static key => SaveManager.Instance.SeenFtue(key)))
            .OrderBy(node => node.Point.coord)
            .ToArray();
        var random = (Rng)_targets!.Random.GetValue(bot)!;
        var choice = _mapChoices!.Pick(run.CurrentActIndex, run.CurrentMapCoord, nodes.Select(node => node.Point.coord).ToArray(), random);
        __result = choice is { } coord ? nodes.FirstOrDefault(node => node.Point.coord.Equals(coord)) : null;
    }

    internal static bool CanSelectMapRow(int row, bool testMode, Func<string, bool> seenTutorial) =>
        row != 0 || testMode || seenTutorial(MapSelectTutorial);

    private static bool PlayCombatPrefix(Rng __0, CancellationToken __1, ref Task __result)
    {
        if (AttachedBot is not { } bot || RunManager.Instance.IsSingleplayerOrFakeMultiplayer) return true;
        var drain = _targets!.DrainOverlays.CreateDelegate<Func<CancellationToken, bool, Task>>(bot);
#if STS2_API_V111
        var run = RunManager.Instance.DebugOnlyGetState();
        if (run?.BaseRoom is EventRoom && run.CurrentRoom is CombatRoom { ShouldResumeParentEventAfterCombat: true })
        {
            // When the stock run loop starts inside an event fight, return to its parent
            // before the loop hands control to map navigation.
            __result = CoopEventHandler(new EventRoomHandler(), bot).HandleAsync(__0, __1);
            return false;
        }
#endif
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
        __result = CoopEventHandler(__instance, bot).HandleAsync(__0, __1);
        return false;
    }

    private static Sts2AutoSlayEventHandler CoopEventHandler(EventRoomHandler stock, AutoSlayer bot) =>
        new(
#if STS2_API_V113
            _targets!.WaitForEventRoom.CreateDelegate<Func<CancellationToken, Task<Node>>>(stock),
#endif
            _targets!.WaitForEventOptions.CreateDelegate<Func<Node, CancellationToken, Task<bool>>>(stock),
            _targets.DrainOverlays.CreateDelegate<Func<CancellationToken, bool, Task>>(bot));

    private static bool EventProceedPrefix(ref Task __result)
    {
        if (AttachedBot is null || RunManager.Instance.IsSingleplayerOrFakeMultiplayer) return true;
        // The co-op event handler owns the local Proceed click.
        __result = Task.CompletedTask;
        return false;
    }

    private static void EventOptionsAddedPostfix()
    {
        if (CoopAttached) EventOptionsAdded?.Invoke();
    }

    private static bool CoopAttached =>
        AttachedBot is not null && !RunManager.Instance.IsSingleplayerOrFakeMultiplayer;

    private static void WaitTimeoutPrefix(ref TimeSpan? __2) =>
        __2 = Sts2AutoSlayPeerWaits.ExtendTimeout(__2, CoopAttached);

#if STS2_API_V111
    private static void ForTaskPrefix(ref Task __0, ref CancellationToken __1, ref TimeSpan? __2, string? __3)
    {
        var coop = CoopAttached;
        __2 = Sts2AutoSlayPeerWaits.ExtendTimeout(__2, coop);
        Sts2AutoSlayPeerWaits.PrepareTaskWait(ref __0, ref __1, ref __2, __3, AttachedBot is not null, coop,
            IsWaitingForPeer);
    }
#else
    private static void ForTaskPrefix(ref TimeSpan? __2) => WaitTimeoutPrefix(ref __2);
#endif

    private static void WithTimeoutPrefix(ref TimeSpan __1) =>
        __1 = Sts2AutoSlayPeerWaits.ExtendTimeout(__1, CoopAttached, __1 == AutoSlayConfig.runTimeout)!.Value;

    private static void WatchdogCheckPrefix(Watchdog __instance)
    {
        if (IsWaitingForPeer())
            __instance.Reset("Waiting for another player");
    }

    private static bool IsWaitingForPeer() => CoopAttached && Sts2AutoSlayPeerWaits.IsWaitingForPeer(_targets!);

#if STS2_API_V113
    private static bool ScreenCheckPrefix() =>
        !CoopAttached || !Sts2AutoSlayPeerWaits.IsWaitingForPeer(_targets!);
#endif

    private static bool QuitPrefix()
    {
        if (AttachedBot is not { } bot) return true;
        var onQuit = _onQuit;
        Detach(bot);
#if STS2_API_V113
        if (NGame.Instance is { } game) game.DebugSeedOverride = null;
#endif
        onQuit?.Invoke();
        return false;
    }
}
