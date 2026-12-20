#if ENABLE_STS2_LIVE_HOST
extern alias Sts2Live;
#if STS2_API_V113
extern alias GodotLive;
#endif
using Sts2Live::MegaCrit.Sts2.Core.AutoSlay;
using Sts2Live::MegaCrit.Sts2.Core.AutoSlay.Handlers;
using Sts2Live::MegaCrit.Sts2.Core.Models;
using Sts2Live::MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
#if STS2_API_V113
using Node = GodotLive::Godot.Node;
using Sts2Live::MegaCrit.Sts2.Core.AutoSlay.Helpers;
using Sts2Live::MegaCrit.Sts2.Core.AutoSlay.Navigation;
using Sts2Live::MegaCrit.Sts2.Core.Combat;
using Sts2Live::MegaCrit.Sts2.Core.Entities.Cards;
using Sts2Live::MegaCrit.Sts2.Core.Events;
using Sts2Live::MegaCrit.Sts2.Core.Map;
using Sts2Live::MegaCrit.Sts2.Core.Models.Relics;
using Sts2Live::MegaCrit.Sts2.Core.Multiplayer.Game;
using Sts2Live::MegaCrit.Sts2.Core.Nodes.CommonUi;
using Sts2Live::MegaCrit.Sts2.Core.Nodes.Events;
using Sts2Live::MegaCrit.Sts2.Core.Nodes.Screens.Map;
using Sts2Live::MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using Sts2Live::MegaCrit.Sts2.Core.Random;
using Sts2Live::MegaCrit.Sts2.Core.Runs;
using Sts2Live::MegaCrit.Sts2.Core.TestSupport;
#endif
using Spirectl.Sts2.Core.Actions;
using Spirectl.Sts2.Core.State;
using Spirectl.Sts2.Live;
using Xunit;

namespace Spirectl.BridgeMod.Tests;

public sealed class AutoSlayTests
{
    [Theory]
    [InlineData(null, null, null, null, false, false)]
    [InlineData("start", null, null, null, false, true)]
    [InlineData("status", null, null, null, false, true)]
    [InlineData("stop", null, null, null, false, true)]
    [InlineData("start", " ", null, null, false, false)]
    [InlineData("start", null, "", null, false, false)]
    [InlineData("start", null, null, "", false, false)]
    [InlineData("status", "seed", null, null, false, false)]
    [InlineData("stop", null, null, null, true, false)]
    public void ValidatesOperationsAndStartOnlyArguments(string? operation, string? seed, string? mode, string? logFile, bool showPopups, bool valid)
    {
        Assert.Equal(valid, Sts2AutoSlayActionHandler.ValidateArguments(operation, seed, mode, logFile, showPopups) is null);
    }

    [Fact]
    public void CurrentRunRequiresStartAndDerivesModeFromTheRun()
    {
        Assert.Null(Sts2AutoSlayActionHandler.ValidateArguments("start", null, null, null, false, currentRun: true));
        Assert.Contains("--run-mode", Sts2AutoSlayActionHandler.ValidateArguments("start", null, "blitz", null, false, currentRun: true));
        Assert.NotNull(Sts2AutoSlayActionHandler.ValidateArguments("status", null, null, null, false, currentRun: true));
        Assert.NotNull(Sts2AutoSlayActionHandler.ValidateArguments("stop", null, null, null, false, currentRun: true));
    }

    [Fact]
    public void CurrentRunRequiresACompatibleGameAndRunInProgress()
    {
#if STS2_API_V113
        Assert.True(Sts2AutoSlayActionHandler.SupportsCurrentRun);
        var refusal = Sts2AutoSlayActionHandler.ValidateCurrentRun(false);
        Assert.Equal(ActionFailureCode.InvalidAction, refusal!.Value.Code);
        Assert.Contains("requires a run in progress", refusal.Value.Message);
        Assert.Null(Sts2AutoSlayActionHandler.ValidateCurrentRun(true));
#else
        Assert.False(Sts2AutoSlayActionHandler.SupportsCurrentRun);
        var result = new Sts2AutoSlayActionHandler().Execute(new SemanticActionRequest(
            "attach", SemanticActionKind.AutoSlay, null, null, null, null, null, null, null, null, null, null,
            Values: new Dictionary<string, string> { ["operation"] = "start", ["currentRun"] = "true" }));
        Assert.False(result.Accepted);
        Assert.Equal(ActionFailureCode.NotImplemented, result.Error!.Code);
        Assert.Contains("not supported", result.Message);
#endif
    }

    [Fact]
    public void StatusReportsCurrentRunSupportWithoutAnActiveRun()
    {
        var result = new Sts2AutoSlayActionHandler().Execute(new SemanticActionRequest(
            "status", SemanticActionKind.AutoSlay, null, null, null, null, null, null, null, null, null, null,
            Values: new Dictionary<string, string> { ["operation"] = "status" }));
        Assert.True(result.Accepted, result.Message);
        Assert.Equal(Sts2AutoSlayActionHandler.SupportsCurrentRun.ToString(), result.Values!["supportsCurrentRun"]);
        Assert.False(result.Values.ContainsKey("currentActIndex"));
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    public void CurrentRunRefusesAlreadyFinishedCombat(bool isPreFinishedCombatRoom, bool combatInProgress, bool refused)
    {
        var refusal = Sts2AutoSlayActionHandler.ValidateCurrentCombatRoom(isPreFinishedCombatRoom, combatInProgress);
        if (refused)
            Assert.Contains("cannot attach to a combat room whose fight has ended", refusal);
        else
            Assert.Null(refusal);
    }

#if STS2_API_V113
    [Fact]
    public void CoopModeSwitchesOnlyWhenEveryPlayerOfTheRunHasAnnouncedABot()
    {
        var ledger = new Sts2AutoSlayCoopMode.Ledger();
        var run = new object();
        ulong[] players = [1, 1000];
        Assert.False(ledger.AllHaveBots(run, players));
        // Announcements arrive in queue order; one bot alone keeps the game's interactive mode.
        ledger.Mark(run, 1, attached: true);
        Assert.False(ledger.AllHaveBots(run, players));
        ledger.Mark(run, 1000, attached: true);
        Assert.True(ledger.AllHaveBots(run, players));
        Assert.Equal(2, ledger.Count(run));
        // Either bot detaching returns every peer to interactive mode at the same point.
        ledger.Mark(run, 1000, attached: false);
        Assert.False(ledger.AllHaveBots(run, players));
        // A new run starts from an empty ledger.
        ledger.Mark(run, 1000, attached: true);
        var next = new object();
        Assert.False(ledger.AllHaveBots(next, players));
        ledger.Mark(next, 1, attached: true);
        Assert.Equal(1, ledger.Count(next));
        Assert.Equal(0, ledger.Count(run));
        Assert.False(ledger.AllHaveBots(next, []));
    }

    [Theory]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "on" }, true)]
    [InlineData(new[] { "off" }, true)]
    [InlineData(new[] { "maybe" }, false)]
    [InlineData(new[] { "on", "extra" }, false)]
    public void SyncConsoleCommandIsNetworkedAndValidatesItsArgument(string[] args, bool valid)
    {
        var cmd = new Sts2AutoSlaySyncConsoleCmd();
        Assert.True(cmd.IsNetworked);
        Assert.False(cmd.DebugOnly);
        if (!valid) Assert.False(cmd.Process(null, args).success);
    }

    [Fact]
    public void ConsoleTargetsResolveAgainstTheSelectedGameBuild()
    {
        var targets = Sts2AutoSlayCoopMode.ResolveConsoleTargets();
        Assert.Equal(typeof(bool), Assert.Single(targets.Constructor.GetParameters()).ParameterType);
        Assert.False(targets.Register.IsStatic);
        Assert.Single(targets.Register.GetParameters());
        Assert.True(targets.NodeInstance.IsStatic);
        Assert.False(targets.NodeConsole.IsStatic);
    }

    [Fact]
    public void AttachTargetsResolveAgainstTheSelectedGameBuild()
    {
        var targets = Sts2AutoSlayCoopHooks.ResolveTargets();
        Assert.False(targets.MainMenu.IsStatic);
        Assert.Equal(typeof(Task), targets.MainMenu.ReturnType);
        Assert.True(targets.Unlocks.IsStatic);
        Assert.InRange(targets.Unlocks.GetParameters().Length, 2, 3);
        Assert.True(targets.Quit.IsStatic);
        Assert.Equal(typeof(int), Assert.Single(targets.Quit.GetParameters()).ParameterType);
        Assert.False(targets.Random.IsStatic);
        Assert.True(targets.TestSelector.IsStatic);
        Assert.False(targets.LocalSelector.IsStatic);
        foreach (var selector in new[] { targets.TestSelector, targets.LocalSelector })
        {
            Assert.Equal(typeof(IDisposable), selector.ReturnType);
            Assert.Equal(typeof(ICardSelector), Assert.Single(selector.GetParameters()).ParameterType);
        }
        Assert.True(targets.NextRoom.IsStatic);
        Assert.Equal(typeof(NMapPoint), targets.NextRoom.ReturnType);
        Assert.Equal(typeof(NMapScreen), Assert.Single(targets.NextRoom.GetParameters()).ParameterType);
        Assert.False(targets.ScreenHandlers.IsStatic);
        Assert.Equal(typeof(Dictionary<Type, IScreenHandler>), targets.ScreenHandlers.FieldType);
        Assert.False(targets.PileSelectedCards.IsStatic);
        Assert.Equal(typeof(HashSet<CardModel>), targets.PileSelectedCards.FieldType);
        foreach (var method in new[] { targets.PlayCombat, targets.EventCombat, targets.DrainOverlays })
        {
            Assert.False(method.IsStatic);
            Assert.Equal(typeof(Task), method.ReturnType);
        }
        Assert.Equal(new[] { typeof(Rng), typeof(CancellationToken) }, targets.PlayCombat.GetParameters().Select(p => p.ParameterType));
        Assert.Equal(typeof(CancellationToken), Assert.Single(targets.EventCombat.GetParameters()).ParameterType);
        Assert.Equal(new[] { typeof(CancellationToken), typeof(bool) }, targets.DrainOverlays.GetParameters().Select(p => p.ParameterType));
        foreach (var method in new[] { targets.Shop, targets.Treasure, targets.RestSite, targets.EventRoom })
        {
            Assert.False(method.IsStatic);
            Assert.Equal(typeof(Task), method.ReturnType);
            Assert.Equal(new[] { typeof(Rng), typeof(CancellationToken) }, method.GetParameters().Select(p => p.ParameterType));
        }
        Assert.False(targets.DrainUntil.IsStatic);
        Assert.Equal(typeof(Task), targets.DrainUntil.ReturnType);
        Assert.Equal(new[] { typeof(Task), typeof(CancellationToken) }, targets.DrainUntil.GetParameters().Select(p => p.ParameterType));
        Assert.False(targets.EnableProceed.IsStatic);
        Assert.Equal(typeof(NProceedButton), targets.EnableProceed.DeclaringType);
        Assert.Equal(typeof(void), targets.EnableProceed.ReturnType);
        Assert.Empty(targets.EnableProceed.GetParameters());
        Assert.False(targets.EnableRelicSelection.IsStatic);
        Assert.Equal(typeof(NTreasureRoomRelicCollection), targets.EnableRelicSelection.DeclaringType);
        Assert.Equal(typeof(void), targets.EnableRelicSelection.ReturnType);
        Assert.Equal(typeof(bool), Assert.Single(targets.EnableRelicSelection.GetParameters()).ParameterType);
        Assert.False(targets.WaitForEventRoom.IsStatic);
        Assert.Equal(typeof(Task<Node>), targets.WaitForEventRoom.ReturnType);
        Assert.Equal(typeof(CancellationToken), Assert.Single(targets.WaitForEventRoom.GetParameters()).ParameterType);
        Assert.False(targets.WaitForEventOptions.IsStatic);
        Assert.Equal(typeof(Task<bool>), targets.WaitForEventOptions.ReturnType);
        Assert.Equal(new[] { typeof(Node), typeof(CancellationToken) }, targets.WaitForEventOptions.GetParameters().Select(p => p.ParameterType));
        Assert.False(targets.AddEventOptions.IsStatic);
        Assert.Equal(typeof(NEventLayout), targets.AddEventOptions.DeclaringType);
        Assert.Equal(typeof(void), targets.AddEventOptions.ReturnType);
        Assert.Equal(typeof(IEnumerable<EventOption>), Assert.Single(targets.AddEventOptions.GetParameters()).ParameterType);
        Assert.False(targets.EventProceed.IsStatic);
        Assert.Equal(typeof(Task), targets.EventProceed.ReturnType);
        Assert.Equal(new[] { typeof(RunState), typeof(RunPosition), typeof(CancellationToken) }, targets.EventProceed.GetParameters().Select(p => p.ParameterType));
        Assert.True(targets.Until.IsStatic);
        Assert.Equal(typeof(Task), targets.Until.ReturnType);
        Assert.Equal(new[] { typeof(Func<bool>), typeof(CancellationToken), typeof(TimeSpan?), typeof(Func<string>) },
            targets.Until.GetParameters().Select(p => p.ParameterType));
        Assert.True(targets.ForTask.IsStatic);
        Assert.Equal(typeof(Task), targets.ForTask.ReturnType);
        Assert.Equal(new[] { typeof(Task), typeof(CancellationToken), typeof(TimeSpan?), typeof(string) },
            targets.ForTask.GetParameters().Select(p => p.ParameterType));
        Assert.True(targets.WithTimeout.IsStatic);
        Assert.Equal(typeof(Task), targets.WithTimeout.ReturnType);
        Assert.Equal(new[] { typeof(Func<CancellationToken, Task>), typeof(TimeSpan), typeof(CancellationToken) },
            targets.WithTimeout.GetParameters().Select(p => p.ParameterType));
        Assert.False(targets.WatchdogCheck.IsStatic);
        Assert.Empty(targets.WatchdogCheck.GetParameters());
        Assert.Equal(typeof(void), targets.WatchdogCheck.ReturnType);
        var screenMonitor = typeof(Watchdog).Assembly.GetType("MegaCrit.Sts2.Core.AutoSlay.Helpers.ScreenInvariantMonitor");
        Assert.Equal(screenMonitor is not null, targets.ScreenCheck is not null);
        if (targets.ScreenCheck is { } screenCheck)
        {
            Assert.False(screenCheck.IsStatic);
            Assert.Equal(typeof(void), screenCheck.ReturnType);
            Assert.Equal(typeof(string), Assert.Single(screenCheck.GetParameters()).ParameterType);
        }
        Assert.False(targets.ActPlayersReady.IsStatic);
        Assert.Equal(typeof(List<bool>), targets.ActPlayersReady.FieldType);
        Assert.Equal(typeof(EventSynchronizer), targets.EventModels.DeclaringType);
        Assert.False(targets.EventModels.GetMethod!.IsStatic);
        Assert.Empty(targets.EventModels.GetIndexParameters());
        Assert.True(typeof(IEnumerable<EventModel>).IsAssignableFrom(targets.EventModels.PropertyType));
        Assert.Equal(typeof(MerchantSynchronizer).GetMethod("WaitForAllPlayersLeaving") is not null, targets.MerchantWait is not null);
        Assert.Equal(targets.MerchantWait is not null, targets.MerchantPlayersLeaving is not null);
        if (targets.MerchantWait is { } merchantWait)
        {
            Assert.False(merchantWait.IsStatic);
            Assert.Empty(merchantWait.GetParameters());
            Assert.Equal(typeof(Task), merchantWait.ReturnType);
            Assert.False(targets.MerchantPlayersLeaving!.IsStatic);
            Assert.Equal(typeof(List<TaskCompletionSource>), targets.MerchantPlayersLeaving.FieldType);
        }
    }

    [Theory]
    [InlineData(null, false, null)]
    [InlineData(5, false, 5)]
    [InlineData(null, true, 600)]
    [InlineData(5, true, 600)]
    [InlineData(120, true, 600)]
    [InlineData(600, true, 600)]
    [InlineData(900, true, 900)]
    public void CoopWaitsRaiseTheMinimumDeadlineOnlyWhileAttached(int? seconds, bool coop, int? expectedSeconds)
    {
        var timeout = seconds.HasValue ? TimeSpan.FromSeconds(seconds.Value) : (TimeSpan?)null;
        var expected = expectedSeconds.HasValue ? TimeSpan.FromSeconds(expectedSeconds.Value) : (TimeSpan?)null;
        Assert.Equal(expected, Sts2AutoSlayPeerWaits.ExtendTimeout(timeout, coop));
    }

    [Fact]
    public void CoopRunCapIsLongerAndUnboundedOrLongerRequestsArePreserved()
    {
        Assert.Equal(TimeSpan.FromHours(4), Sts2AutoSlayPeerWaits.ExtendTimeout(AutoSlayConfig.runTimeout, true, runCap: true));
        Assert.Equal(AutoSlayConfig.runTimeout, Sts2AutoSlayPeerWaits.ExtendTimeout(AutoSlayConfig.runTimeout, false, runCap: true));
        Assert.Equal(TimeSpan.FromHours(5), Sts2AutoSlayPeerWaits.ExtendTimeout(TimeSpan.FromHours(5), true, runCap: true));
        Assert.Equal(Timeout.InfiniteTimeSpan, Sts2AutoSlayPeerWaits.ExtendTimeout(Timeout.InfiniteTimeSpan, true));
    }

    [Theory]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, true, false)]
    public void OnlyLocalReadinessWithAnOutstandingConnectedPeerExcusesAStall(bool localReady, bool peerConnected,
        bool peerReady, bool expected)
    {
        var readiness = new[] { localReady, peerReady };
        var peers = peerConnected ? new[] { 1 } : Array.Empty<int>();
        Assert.Equal(expected, Sts2AutoSlayPeerWaits.WaitingForReadyPeer(0, peers, id => readiness[id]));
    }

    [Theory]
    [InlineData(null, null, true, true)]
    [InlineData(null, 0, true, false)]
    [InlineData(0, null, true, false)]
    [InlineData(null, null, false, false)]
    public void GuestWaitsForTheHostOnlyWhileAChoicePageCanBeVotedOn(int? localVote, int? hostVote,
        bool selectablePage, bool expected)
    {
        Assert.Equal(expected, Sts2AutoSlayPeerWaits.WaitingForHostVote((uint?)localVote, (uint?)hostVote, selectablePage));
    }

    [Theory]
    [InlineData(false, true, false, null, null, null, 3)]
    [InlineData(true, false, false, null, null, null, 3)]
    [InlineData(true, true, false, null, null, null, null)]
    [InlineData(true, true, false, null, 3, null, 3)]
    [InlineData(true, true, false, 3, 3, null, null)]
    [InlineData(true, false, false, 3, null, null, null)]
    [InlineData(true, true, false, null, null, 0, 0)]
    [InlineData(true, false, false, 3, null, 0, 0)]
    [InlineData(false, true, true, null, null, null, null)]
    [InlineData(true, true, true, null, 3, null, null)]
    [InlineData(true, true, true, null, null, 0, null)]
    public void EventChoiceRoutesLocalSharedAndProceedPages(bool shared, bool guest, bool chosen,
        int? localVote, int? hostVote, int? proceed, int? expected)
    {
        Assert.Equal(expected, Sts2AutoSlayEventHandler.ChooseIndex(shared, guest, chosen,
            (uint?)localVote, (uint?)hostVote, proceed,
            () => expected == 3 ? new[] { 3 } : throw new InvalidOperationException("Waiting or proceeding should not evaluate choices."),
            new Rng(17)));
    }

    [Fact]
    public void EventChoiceUsesTheHostsFullPageIndexOrFailsIfUnavailable()
    {
        var choices = new[] { 1, 3 };
        Assert.Equal(3, Sts2AutoSlayEventHandler.ChooseIndex(true, true, false, null, 3, null, () => choices, new Rng(17)));
        Assert.Throws<InvalidOperationException>(() =>
            Sts2AutoSlayEventHandler.ChooseIndex(true, true, false, null, 2, null, () => choices, new Rng(17)));
        Assert.Throws<InvalidOperationException>(() =>
            Sts2AutoSlayEventHandler.ChooseIndex(true, false, false, null, null, null, () => Array.Empty<int>(), new Rng(17)));
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, true, false)]
    public void ShopBuysOnlyStockedAffordableItemsAndSkipsRemoval(bool stocked, bool affordable, bool removal, bool expected)
    {
        Assert.Equal(expected, Sts2AutoSlayRoomHandlers.CanBuy(stocked, affordable, removal));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    public void RestSiteSelectsOnlyEnabledNonAllyOptions(bool enabled, bool targetsAlly, bool expected)
    {
        Assert.Equal(expected, Sts2AutoSlayRoomHandlers.CanChooseRest(enabled, targetsAlly));
    }

    [Theory]
    [InlineData(true, 4, 4, false, true)]
    [InlineData(true, 4, 4, true, false)]
    [InlineData(true, 2, 4, false, false)]
    [InlineData(true, 2, 2, false, true)]
    [InlineData(false, 2, 2, false, false)]
    [InlineData(true, 0, 0, false, false)]
    public void TreasurePicksOncePerReadyRound(bool visible, int activeCount, int displayedCount, bool voted, bool expected)
    {
        Assert.Equal(expected, Sts2AutoSlayRoomHandlers.CanPickRelics(visible, activeCount, displayedCount, voted));
    }

    [Theory]
    [InlineData(PlayerTurnPhase.Play, true, false, true, false, true, true)]
    [InlineData(PlayerTurnPhase.Start, true, false, true, false, true, false)]
    [InlineData(PlayerTurnPhase.AutoPrePlay, true, false, true, false, true, false)]
    [InlineData(PlayerTurnPhase.Play, false, false, true, false, true, false)]
    [InlineData(PlayerTurnPhase.Play, true, true, true, false, true, false)]
    [InlineData(PlayerTurnPhase.Play, true, false, false, false, true, false)]
    [InlineData(PlayerTurnPhase.Play, true, false, true, true, true, false)]
    [InlineData(PlayerTurnPhase.Play, true, false, true, false, false, false)]
    public void CombatActsOnlyInTheLocalPlayablePhase(PlayerTurnPhase phase, bool playPhase, bool ready,
        bool alive, bool disabled, bool idleHand, bool expected)
    {
        Assert.Equal(expected, Sts2AutoSlayCombatChoices.CanAct(phase, playPhase, ready, alive, disabled, idleHand));
    }

    [Fact]
    public void CombatCanActAgainWhenReadinessIsRevokedInTheSameTurn()
    {
        Assert.True(Sts2AutoSlayCombatChoices.CanAct(PlayerTurnPhase.Play, true, false, true, false, true));
        Assert.False(Sts2AutoSlayCombatChoices.CanAct(PlayerTurnPhase.Play, true, true, true, false, true));
        Assert.True(Sts2AutoSlayCombatChoices.CanAct(PlayerTurnPhase.Play, true, false, true, false, true));
    }

    [Fact]
    public void CombatTargetsRespectTheLocalPlayerAndLivingCreatures()
    {
        string[] players = ["host", "guest", "dead-ally"];
        string[] enemies = ["enemy", "dead-enemy"];
        IEnumerable<string?> Targets(TargetType target, string local) => Sts2AutoSlayCombatChoices.Targets(
            target, local, players, enemies, creature => !creature.StartsWith("dead", StringComparison.Ordinal));

        Assert.Equal(new[] { "guest" }, Targets(TargetType.Self, "guest"));
        Assert.Equal(new[] { "host" }, Targets(TargetType.AnyAlly, "guest"));
        Assert.Equal(new[] { "guest" }, Targets(TargetType.AnyAlly, "host"));
        Assert.Equal(new[] { "host", "guest" }, Targets(TargetType.AnyPlayer, "guest"));
        Assert.Equal(new[] { "enemy" }, Targets(TargetType.AnyEnemy, "guest"));
        Assert.Null(Assert.Single(Targets(TargetType.AllEnemies, "guest")));
        Assert.Empty(Sts2AutoSlayCombatChoices.Targets(TargetType.AnyAlly, "host", new[] { "host", "dead-ally" },
            enemies, creature => !creature.StartsWith("dead", StringComparison.Ordinal)));
    }

    [Fact]
    public void CombatPicksOnlyLegalUnattemptedActions()
    {
        string[] choices = ["unplayable", "tried", "one", "two"];
        HashSet<string> attempted = ["tried"];
        var random = new Rng(17);
        var expected = new[] { "one", "two" }[new Rng(17).NextInt(2)];
        var selected = Sts2AutoSlayCombatChoices.PickPlayable(choices, attempted, choice => choice != "unplayable", random);
        Assert.Equal(expected, selected);
        attempted.Add(selected!);
        selected = Sts2AutoSlayCombatChoices.PickPlayable(choices, attempted, choice => choice != "unplayable", random);
        Assert.NotNull(selected);
        Assert.NotEqual(expected, selected);
        attempted.Add(selected);
        Assert.Null(Sts2AutoSlayCombatChoices.PickPlayable(choices, attempted, choice => choice != "unplayable", random));
    }

    [Fact]
    public void AttachSeedIsRepeatableAndDifferentForEachPeer()
    {
        Assert.Equal(Sts2AutoSlayCoopHooks.AttachSeed("QA123", 1), Sts2AutoSlayCoopHooks.AttachSeed("QA123", 1));
        Assert.NotEqual(Sts2AutoSlayCoopHooks.AttachSeed("QA123", 1), Sts2AutoSlayCoopHooks.AttachSeed("QA123", 1000));
        Assert.NotEqual(Sts2AutoSlayCoopHooks.AttachSeed("QA123", 1), Sts2AutoSlayCoopHooks.AttachSeed("QA124", 1));
    }

    [Fact]
    public void AttachedBotSuppressesOnlyItsTestSelector()
    {
        var autoSlay = new AutoSlayCardSelector(new Rng(1));
        var gameplay = new VakuuCardSelector();
        Assert.True(Sts2AutoSlayCoopHooks.SuppressSelector(true, true, autoSlay));
        Assert.False(Sts2AutoSlayCoopHooks.SuppressSelector(true, true, gameplay));
        Assert.False(Sts2AutoSlayCoopHooks.SuppressSelector(true, false, autoSlay));
        Assert.False(Sts2AutoSlayCoopHooks.SuppressSelector(true, false, gameplay));
        Assert.False(Sts2AutoSlayCoopHooks.SuppressSelector(false, true, autoSlay));
        Assert.False(Sts2AutoSlayCoopHooks.SuppressSelector(false, true, gameplay));
        Assert.False(Sts2AutoSlayCoopHooks.SuppressSelector(false, false, autoSlay));
        Assert.False(Sts2AutoSlayCoopHooks.SuppressSelector(false, false, gameplay));
    }

    [Fact]
    public void MapChoiceIsStableForEachActAndLastVisitedCoordinate()
    {
        var choices = new Sts2AutoSlayMapChoices();
        var random = new Rng(17);
        var expected = new Rng(17);
        MapCoord[] firstRow = [new(0, 0), new(1, 0), new(2, 0)];
        MapCoord[] children = [new(1, 1), new(2, 1)];

        Assert.Null(choices.Pick(0, null, [], random));
        var first = firstRow[expected.NextInt(firstRow.Length)];
        Assert.Equal(first, choices.Pick(0, null, firstRow, random));
        Assert.Equal(first, choices.Pick(0, null, firstRow.Reverse().ToArray(), random));
        Assert.Null(choices.Pick(0, null, firstRow.Where(coord => coord != first).ToArray(), random));
        Assert.Equal(first, choices.Pick(0, null, firstRow, random));

        var next = children[expected.NextInt(children.Length)];
        Assert.Equal(next, choices.Pick(0, first, children, random));
        Assert.Equal(next, choices.Pick(0, first, children, random));
        var another = firstRow.First(coord => coord != first);
        var alternateNext = children[expected.NextInt(children.Length)];
        Assert.Equal(alternateNext, choices.Pick(0, another, children, random));
        var actTwo = firstRow[expected.NextInt(firstRow.Length)];
        Assert.Equal(actTwo, choices.Pick(1, null, firstRow, random));
        Assert.Equal(actTwo, choices.Pick(1, null, firstRow, random));
        var actTwoNext = children[expected.NextInt(children.Length)];
        Assert.Equal(actTwoNext, choices.Pick(1, first, children, random));
        Assert.Equal(expected.ToSerializable().counter, random.ToSerializable().counter);
    }

    [Fact]
    public void MapChoiceUsesSeededRandomnessEvenWithNoVisitedCoordinates()
    {
        MapCoord[] reachable = [new(0, 0), new(1, 0), new(2, 0)];
        var picks = Enumerable.Range(1, 16)
            .Select(id => new Sts2AutoSlayMapChoices().Pick(0, null, reachable,
                new Rng(Sts2AutoSlayCoopHooks.AttachSeed("QA123", (ulong)id))))
            .ToArray();
        Assert.All(picks, pick => Assert.Contains(pick!.Value, reachable));
        Assert.True(picks.Distinct().Count() > 1);
    }
#endif

    [Fact]
    public void EnchantTargetsResolveAndReplaceTheStockHandler()
    {
        var targets = Sts2AutoSlayDeckEnchantScreenHandler.ResolveTargets();
        Assert.False(targets.ScreenHandlers.IsStatic);
        Assert.Equal(typeof(Dictionary<Type, IScreenHandler>), targets.ScreenHandlers.FieldType);
        Assert.False(targets.SelectedCards.IsStatic);
        Assert.Equal(typeof(HashSet<CardModel>), targets.SelectedCards.FieldType);

        var bot = new AutoSlayer();
        var handlers = Assert.IsType<Dictionary<Type, IScreenHandler>>(targets.ScreenHandlers.GetValue(bot));
        var screenType = typeof(NDeckEnchantSelectScreen);
        var stock = handlers[screenType];
        Sts2AutoSlayDeckEnchantScreenHandler.Register(bot);
        Assert.NotSame(stock, handlers[screenType]);
        Assert.IsType<Sts2AutoSlayDeckEnchantScreenHandler>(handlers[screenType]);
    }

    [Theory]
    [InlineData(true, false, 0, false)]
    [InlineData(true, false, 2, false)]
    [InlineData(true, true, 0, false)]
    [InlineData(false, true, 2, false)]
    [InlineData(true, true, 2, true)]
    public void EnchantPreviewRequiresVisiblePopulatedSelection(
        bool previewVisible, bool previewPopulated, int selectedCount, bool expected) =>
        Assert.Equal(expected, Sts2AutoSlayDeckEnchantScreenHandler.IsPreviewReady(previewVisible, previewPopulated, selectedCount));

    [Theory]
    [InlineData(0, 3, 14, 0, false, false, 3, false)]
    [InlineData(3, 3, 14, 0, false, false, 3, false)]
    [InlineData(0, 3, 2, 0, false, false, 2, true)]
    [InlineData(0, 3, 1, 0, false, false, 1, true)]
    [InlineData(0, 3, 14, 1, false, false, 3, false)]
    [InlineData(0, 3, 14, 2, true, true, 2, false)]
    [InlineData(0, 3, 14, 0, true, false, 3, false)]
    [InlineData(0, 3, 2, 0, true, false, 2, true)]
    [InlineData(0, 3, 1, 0, true, false, 1, true)]
    [InlineData(0, 1, 14, 0, true, false, 1, false)]
    public void EnchantPicksUnselectedCardsUntilPreviewOrExhaustion(
        int min, int max, int cardCount, int initiallySelected, bool previewVisible, bool previewPopulated,
        int expectedSelected, bool needsMainConfirm)
    {
        var cards = Enumerable.Range(0, cardCount).ToArray();
        var selected = cards.Take(initiallySelected).ToHashSet();
        bool PreviewReady() => Sts2AutoSlayDeckEnchantScreenHandler.IsPreviewReady(previewVisible, previewPopulated, selected.Count);
        while (true)
        {
            var candidates = Sts2AutoSlayDeckEnchantScreenHandler.PickCandidates(PreviewReady(), cards, selected);
            if (candidates.Length == 0)
                break;
            Assert.Equal(cards.Where(card => !selected.Contains(card)), candidates);
            Assert.True(selected.Add(candidates[0]));
            if (selected.Count == max)
            {
                previewVisible = true;
                previewPopulated = true;
            }
        }

        Assert.Equal(expectedSelected, selected.Count);
        Assert.Equal(needsMainConfirm, !PreviewReady());
        Assert.InRange(selected.Count, min, max);
    }

    [Theory]
    [InlineData("12:00:00.000 [INFO] [AutoSlay] Run completed successfully with seed=QA123", false, "completed")]
    [InlineData("12:00:00.000 [ERROR] [AutoSlay] Run failed with seed=QA123: A task was canceled.\n   stack trace", false, "failed")]
    [InlineData("12:00:00.000 [ERROR] [AutoSlay] Run failed with seed=QA123: A task was canceled.\n   stack trace", true, "stopped")]
    [InlineData("12:00:00.000 [INFO] [AutoSlay] Starting run with seed=QA123", false, null)]
    public void ReadsTheVerdictForThisRun(string log, bool stopRequested, string? outcome)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, log);
            Assert.Equal(outcome, Sts2AutoSlayActionHandler.ReadOutcome(path, stopRequested));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ResolvesLoadedGameStartAndRejectsUnsupportedFlags()
    {
        var start = Sts2AutoSlayActionHandler.ResolveStart();
        var count = start.GetParameters().Length;
        var expected = Spirectl.Sts2.BridgeBuildInfo.BuiltAgainstGameVersion switch
        {
            "v0.111.0" => 2,
            "v0.113.0" => 3,
            "v0.115.0" => 4,
            _ => count,
        };
        Assert.InRange(count, 2, 4);
        Assert.Equal(expected, count);
        var basic = Sts2AutoSlayActionHandler.BuildStartArguments(start, "seed", null, "/log", false);
        Assert.Null(basic.Error);
        Assert.Equal(count, basic.Arguments!.Length);
        Assert.Equal("seed", basic.Arguments[0]);
        Assert.Equal("/log", basic.Arguments[count == 2 ? 1 : 2]);
        if (count >= 3) Assert.Null(basic.Arguments[1]);
        if (count == 4) Assert.Equal(false, basic.Arguments[3]);

        var mode = Sts2AutoSlayActionHandler.BuildStartArguments(start, "seed", "blitz", "/log", false);
        Assert.Equal(count >= 3, mode.Error is null);
        if (count >= 3) Assert.Equal("blitz", mode.Arguments![1]);

        var popups = Sts2AutoSlayActionHandler.BuildStartArguments(start, "seed", null, "/log", true);
        Assert.Equal(count == 4, popups.Error is null);
        if (count == 4) Assert.Equal(true, popups.Arguments![3]);

        Assert.NotNull(Sts2AutoSlayActionHandler.BuildStartArguments(start, "seed", "unknown", "/log", false).Error);
    }

    [Fact]
    public void ReadsLastNonEmptyLineWhileLogIsOpen()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var writer = new StreamWriter(path);
            writer.Write("first\nlast\n  \n\n");
            writer.Flush();
            Assert.Equal("last", Sts2AutoSlayActionHandler.ReadLastLogLine(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReturnsNullWhenLogCannotBeOpened()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "last\n");
            using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.True(File.Exists(path));
            Assert.Null(Sts2AutoSlayActionHandler.ReadLastLogLine(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void StartScreenValidationReportsBlockingModalBeforeWrongScreen()
    {
        var menu = new ScreenLocatorResult("main-menu", "Main Menu", "screen:main-menu:live", "active-screen", "Menu", "Menu");
        var other = menu with { ScreenType = "unknown", Source = "fallback" };
        var modal = new StateBlockingModalSnapshot("modal:disclaimer", "popup", "Popup", null, null,
            [new StateModalButtonSnapshot("modal-button:0", "Continue")]);

        Assert.Null(Sts2AutoSlayActionHandler.ValidateStartScreen(menu, null));
        Assert.Equal("autoslay start requires the main menu.", Sts2AutoSlayActionHandler.ValidateStartScreen(other, null));
        var expected = "sts2 act dismiss-modal --modal modal:disclaimer --button <button>";
        Assert.Contains(expected, Sts2AutoSlayActionHandler.ValidateStartScreen(menu, modal));
        Assert.Contains(expected, Sts2AutoSlayActionHandler.ValidateStartScreen(other, modal));
        Assert.Null(Sts2AutoSlayActionHandler.ValidateStartScreen(null, null, currentRun: true));
        Assert.Contains(expected, Sts2AutoSlayActionHandler.ValidateStartScreen(null, modal, currentRun: true));
    }
}
#endif
