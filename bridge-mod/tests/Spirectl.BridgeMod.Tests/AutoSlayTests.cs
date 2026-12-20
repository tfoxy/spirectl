#if ENABLE_STS2_LIVE_HOST
extern alias Sts2Live;
extern alias GodotLive;
using System.Runtime.CompilerServices;
using Sts2Live::MegaCrit.Sts2.Core.AutoSlay;
using Sts2Live::MegaCrit.Sts2.Core.AutoSlay.Handlers;
using Sts2Live::MegaCrit.Sts2.Core.AutoSlay.Handlers.Rooms;
using Sts2Live::MegaCrit.Sts2.Core.AutoSlay.Helpers;
using Sts2Live::MegaCrit.Sts2.Core.Combat;
using Sts2Live::MegaCrit.Sts2.Core.DevConsole;
using Sts2Live::MegaCrit.Sts2.Core.Entities.Cards;
using Sts2Live::MegaCrit.Sts2.Core.Entities.Players;
using Sts2Live::MegaCrit.Sts2.Core.Entities.TreasureRelicPicking;
using Sts2Live::MegaCrit.Sts2.Core.Map;
using Sts2Live::MegaCrit.Sts2.Core.Models;
using Sts2Live::MegaCrit.Sts2.Core.Models.Relics;
using Sts2Live::MegaCrit.Sts2.Core.Multiplayer.Game;
using Sts2Live::MegaCrit.Sts2.Core.Nodes.CommonUi;
using Sts2Live::MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using Sts2Live::MegaCrit.Sts2.Core.Nodes.Screens.Map;
using Sts2Live::MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using Sts2Live::MegaCrit.Sts2.Core.Random;
using Sts2Live::MegaCrit.Sts2.Core.Runs;
using Sts2Live::MegaCrit.Sts2.Core.Saves;
using Sts2Live::MegaCrit.Sts2.Core.Saves.Managers;
using ICardSelector = Sts2Live::MegaCrit.Sts2.Core.TestSupport.ICardSelector;
#if STS2_API_V111
using System.Globalization;
using Sts2Live::MegaCrit.Sts2.Core.AutoSlay.Handlers.Screens;
using Sts2Live::MegaCrit.Sts2.Core.Commands;
using Sts2Live::MegaCrit.Sts2.Core.Entities.Merchant;
using Sts2Live::MegaCrit.Sts2.Core.Entities.Multiplayer;
using Sts2Live::MegaCrit.Sts2.Core.Models.Cards;
using Sts2Live::MegaCrit.Sts2.Core.Models.Events.Mocks;
using Sts2Live::MegaCrit.Sts2.Core.Multiplayer.Serialization;
using Sts2Live::MegaCrit.Sts2.Core.Nodes.Cards;
using Sts2Live::MegaCrit.Sts2.Core.Rooms;
using Announcement = Spirectl.Sts2.Live.Sts2AutoSlayCoopAnnouncements.Announcement;
using LiveCombat = Spirectl.Sts2.Live.Sts2AutoSlayCoopAnnouncements.LiveCombat;
#endif
using Node = GodotLive::Godot.Node;
#if STS2_API_V113
using Sts2Live::MegaCrit.Sts2.Core.AutoSlay.Navigation;
using Sts2Live::MegaCrit.Sts2.Core.Events;
using Sts2Live::MegaCrit.Sts2.Core.Nodes.Events;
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
        Assert.True(Sts2AutoSlayActionHandler.SupportsCurrentRun);
        Assert.Null(Sts2AutoSlayActionHandler.ValidateCurrentRun(true));
        var result = new Sts2AutoSlayActionHandler().Execute(new SemanticActionRequest(
            "attach", SemanticActionKind.AutoSlay, null, null, null, null, null, null, null, null, null, null,
            Values: new Dictionary<string, string> { ["operation"] = "start", ["currentRun"] = "true" }));
        Assert.False(result.Accepted);
        Assert.Equal(ActionFailureCode.InvalidAction, result.Error!.Code);
        Assert.Contains("requires a run in progress", result.Message);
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

#if STS2_API_V111
    [Theory]
    [InlineData(true, 47, null, false, false)]
    [InlineData(true, 47, RoomType.Monster, true, false)]
    [InlineData(true, 48, null, false, true)]
    [InlineData(true, 48, RoomType.Unassigned, false, true)]
    [InlineData(true, 48, RoomType.Monster, true, true)]
    [InlineData(true, 48, RoomType.Monster, false, false)]
    [InlineData(true, 49, RoomType.Monster, false, true)]
    [InlineData(true, 52, null, true, true)]
    [InlineData(false, 48, null, true, false)] // Co-op attachment
    [InlineData(false, 49, RoomType.Monster, false, false)]
    [InlineData(false, null, null, false, false)] // Fresh start has no attachment floor
    public void V111PreflightRefusesSoloAttachmentsDuringFloor48TravelOrAtFloor49AndLater(bool solo,
        int? currentRunFloor, RoomType? currentRoomType, bool traveling, bool refused)
    {
        var result = Sts2AutoSlayActionHandler.ValidateV111AttachmentFloor(CurrentRunRequest(), solo, currentRunFloor,
            currentRoomType, () => traveling);
        if (refused)
        {
            Assert.NotNull(result);
            Assert.False(result.Accepted);
            Assert.Equal(ActionFailureCode.InvalidAction, result.Error!.Code);
            Assert.Contains("total floor 49", result.Message);
            Assert.Contains("Continue the run manually", result.Message);
            if (currentRunFloor == 48)
                Assert.Contains("Wait for the next room to load", result.Message);
        }
        else
            Assert.Null(result);
    }

    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, true, false)]
    public void V111AttachmentRefusesOnlySoloCombatReturningToAnEvent(bool solo, bool hasParentEvent,
        bool returnsToParent, bool refused)
    {
        var combat = new CombatRoom(new CombatState()) { ShouldResumeParentEventAfterCombat = returnsToParent };
        AbstractRoom baseRoom = hasParentEvent ? NewV111EventRoom() : combat;
        var result = Sts2AutoSlayActionHandler.ValidateV111Attachment(CurrentRunRequest(), solo, combat, baseRoom,
            () => throw new InvalidOperationException("Combat does not read event inventory."));

        if (refused)
        {
            Assert.False(result!.Accepted);
            Assert.Equal(ActionFailureCode.InvalidAction, result.Error!.Code);
            Assert.Contains("Finish the fight, return to the event, and retry.", result.Message);
        }
        else
            Assert.Null(result);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void V111AttachmentRefusesOnlySoloOpenFakeMerchantInventory(bool solo, bool inventoryOpen, bool refused)
    {
        var room = NewV111EventRoom();
        var result = Sts2AutoSlayActionHandler.ValidateV111Attachment(CurrentRunRequest(), solo, room, room,
            () => inventoryOpen);

        if (refused)
        {
            Assert.False(result!.Accepted);
            Assert.Equal(ActionFailureCode.InvalidAction, result.Error!.Code);
            Assert.Contains("Close the inventory and retry.", result.Message);
        }
        else
            Assert.Null(result);
    }

    private static EventRoom NewV111EventRoom() => new((EventModel)RuntimeHelpers.GetUninitializedObject(typeof(MockEventModel)));

    private static SemanticActionRequest CurrentRunRequest() => new(
        "attach", SemanticActionKind.AutoSlay, null, null, null, null, null, null, null, null, null, null,
        Values: new Dictionary<string, string> { ["operation"] = "start", ["currentRun"] = "true" });
#endif

#if !STS2_API_V111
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
    [InlineData(false)]
    [InlineData(true)]
    public void NewerLanesKeepUnstampedAnnouncementsAndTheRequestedCombatFlag(bool inCombat)
    {
        var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
        var sync = Sts2AutoSlayCoopMode.AnnouncementAction(player, attached: true, inCombat);
        Assert.Equal("spirectl-autoslay-sync on", sync.Cmd);
        Assert.Equal(inCombat, sync.InCombat);
        Assert.Equal("on|off", new Sts2AutoSlaySyncConsoleCmd().Args);
    }
#endif

    [Fact]
    public void SyncConsoleCommandIsNetworkedAndRequiresAnIssuer()
    {
        var cmd = new Sts2AutoSlaySyncConsoleCmd();
        Assert.True(cmd.IsNetworked);
        Assert.False(cmd.DebugOnly);
        Assert.False(cmd.Process(null, ["on"]).success);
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

#if STS2_API_V111
    [Fact]
    public void V111TransformTargetsUsePublicPreviewAndRunLifecycleMethods()
    {
        var targets = Sts2AutoSlayCoopHooks.ResolveTargets();
        Assert.Equal(typeof(NTransformPreview), targets.InitializeTransformPreview.DeclaringType);
        Assert.Equal(nameof(NTransformPreview.Initialize), targets.InitializeTransformPreview.Name);
        Assert.True(targets.InitializeTransformPreview.IsPublic);
        Assert.Equal(typeof(IEnumerable<CardTransformation>),
            Assert.Single(targets.InitializeTransformPreview.GetParameters()).ParameterType);
        Assert.Equal(typeof(void), targets.InitializeTransformPreview.ReturnType);
        var uninitialize = typeof(NTransformPreview).GetMethod(nameof(NTransformPreview.Uninitialize), Type.EmptyTypes);
        Assert.NotNull(uninitialize);
        Assert.False(uninitialize.IsStatic);
        Assert.Equal(typeof(void), uninitialize.ReturnType);
        Assert.Equal(typeof(RunManager), targets.CleanUpRun.DeclaringType);
        Assert.Equal(nameof(RunManager.CleanUp), targets.CleanUpRun.Name);
        Assert.Equal(typeof(bool), Assert.Single(targets.CleanUpRun.GetParameters()).ParameterType);
    }

    [Theory]
    [InlineData(false, false, false, false, false)] // Ordinary solo
    [InlineData(false, false, true, false, false)] // Fresh bot
    [InlineData(false, true, false, false, false)] // Inactive solo attachment
    [InlineData(false, true, true, false, true)] // Active solo attachment
    [InlineData(true, true, true, false, false)] // Partial co-op sync
    [InlineData(true, true, true, true, true)] // Full co-op sync
    [InlineData(true, false, false, true, true)] // Co-op before queued detach
    public void V111TransformInitializerEnumeratesOnceAndKeepsFixedPreviews(
        bool coop, bool attached, bool active, bool synchronized, bool suppressCycling)
    {
        var original = (StrikeIronclad)RuntimeHelpers.GetUninitializedObject(typeof(StrikeIronclad));
        var fixedReplacement = (DefendIronclad)RuntimeHelpers.GetUninitializedObject(typeof(DefendIronclad));
        CardTransformation random = new(original);
        CardTransformation fixedTransform = new(original, fixedReplacement);
        var enumerations = 0;
        IEnumerable<CardTransformation> Transformations()
        {
            Assert.Equal(1, ++enumerations);
            yield return random;
            yield return fixedTransform;
        }

        var input = Transformations();
        var previewInput = Sts2AutoSlayTransformPreviews.PreviewInput(input, coop, attached, active, synchronized);
        if (!suppressCycling) Assert.Same(input, previewInput);
        Assert.Equal(0, enumerations);
        Assert.Equal(suppressCycling ? [fixedTransform] : new[] { random, fixedTransform }, previewInput.ToArray());
        Assert.Equal(1, enumerations);
    }

    [Fact]
    public void V111SoloTransformCancelsAlreadyOpenPreviewsAtAttachment()
    {
        var run = (RunState)RuntimeHelpers.GetUninitializedObject(typeof(RunState));
        var previousRun = (RunState)RuntimeHelpers.GetUninitializedObject(typeof(RunState));
        var previews = new Sts2AutoSlayTransformPreviews.Tracker();
        var stale = NewTransformPreview();
        var covered = NewTransformPreview();
        var top = NewTransformPreview();
        var canceled = new List<NTransformPreview>();
        previews.Track(previousRun, stale);

        previews.PrepareAttachment(run, coop: false, [covered, top], _ => true, canceled.Add);
        Assert.Equal([covered, top], canceled);

        previews.Clear();
        canceled.Clear();
        previews.PrepareAttachment(run, coop: false, [], _ => true, canceled.Add);
        Assert.Empty(canceled);
        GC.KeepAlive(stale);
        GC.KeepAlive(covered);
        GC.KeepAlive(top);
    }

    [Fact]
    public void V111TransformCancelsStackedPreviewsBeforeQueuedEnableEvenAfterLocalStop()
    {
        var ledger = new Sts2AutoSlayCoopMode.Ledger();
        var combat = new CombatId(4);
        var location = new RunLocation(0, new MapCoord(2, 1), 0);
        var run = (RunState)RuntimeHelpers.GetUninitializedObject(typeof(RunState));
        ulong[] players = [1, 2];
        var previews = new Sts2AutoSlayTransformPreviews.Tracker();
        var covered = NewTransformPreview();
        var top = NewTransformPreview();
        var canceled = new List<NTransformPreview>();
        previews.PrepareAttachment(run, coop: true, [covered], _ => true, canceled.Add);
        Assert.Empty(canceled);
        void Cancel()
        {
            Assert.False(ledger.AllHaveBots(run, combat, players));
            previews.CancelCycles(run, _ => true, canceled.Add);
        }

        Assert.True(ledger.TryApply(run, combat, location, 1, new Announcement(true, location, 1), players, Cancel));
        Assert.Empty(canceled);
        previews.Track(run, top);

        // A locally requested stop leaves the on/off announcements in queue order.
        Assert.True(ledger.TryApply(run, combat, location, 2, new Announcement(true, location, 1), players, Cancel));
        Assert.True(ledger.AllHaveBots(run, combat, players));
        Assert.Equal([covered, top], canceled);
        Assert.Empty(Sts2AutoSlayTransformPreviews.PreviewInput([default], coop: true, attached: false,
            active: false, ledger.AllHaveBots(run, combat, players)));
        Assert.Single(Sts2AutoSlayTransformPreviews.PreviewInput([default], coop: true, attached: false,
            active: false, ledger.AllHaveBots(run, null, players)));

        Assert.True(ledger.TryApply(run, combat, location, 2, new Announcement(true, location, 1), players, Cancel));
        Assert.True(ledger.TryApply(run, combat, location, 1, new Announcement(false, location, 2), players, Cancel));
        Assert.False(ledger.AllHaveBots(run, combat, players));
        Assert.Equal([covered, top], canceled);
        Assert.Single(Sts2AutoSlayTransformPreviews.PreviewInput([default], coop: true, attached: false,
            active: false, ledger.AllHaveBots(run, combat, players)));
    }

    [Fact]
    public void V111TransformTrackingIgnoresStalePreviewsAndOtherRuns()
    {
        var previews = new Sts2AutoSlayTransformPreviews.Tracker();
        var run = (RunState)RuntimeHelpers.GetUninitializedObject(typeof(RunState));
        var nextRun = (RunState)RuntimeHelpers.GetUninitializedObject(typeof(RunState));
        var expired = TrackUnrootedTransformPreview(previews, run);
        var disposed = NewTransformPreview();
        var active = NewTransformPreview();
        var canceled = new List<NTransformPreview>();
        previews.Track(run, disposed);
        previews.Track(run, active);
        previews.Track(run, active);
        GC.Collect();
        Assert.False(expired.TryGetTarget(out _));

        previews.CancelCycles(nextRun, _ => true, canceled.Add);
        Assert.Empty(canceled);
        previews.CancelCycles(run, preview => !ReferenceEquals(preview, disposed), canceled.Add);
        Assert.Same(active, Assert.Single(canceled));
        canceled.Clear();

        previews.Track(nextRun, disposed);
        previews.CancelCycles(run, _ => true, canceled.Add);
        previews.Clear();
        previews.CancelCycles(nextRun, _ => true, canceled.Add);
        Assert.Empty(canceled);
    }

    private static NTransformPreview NewTransformPreview()
    {
        var preview = (NTransformPreview)RuntimeHelpers.GetUninitializedObject(typeof(NTransformPreview));
        GC.SuppressFinalize(preview);
        return preview;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<NTransformPreview> TrackUnrootedTransformPreview(
        Sts2AutoSlayTransformPreviews.Tracker previews, RunState run)
    {
        var preview = NewTransformPreview();
        previews.Track(run, preview);
        return new WeakReference<NTransformPreview>(preview);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void V111SyncRemainsPlayOnlyAfterSerialization(bool attached)
    {
        var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
        var announcement = new Announcement(attached, new RunLocation(1, new MapCoord(2, 13), 0), 42);
        var sent = announcement.ToAction(player);
        var remote = RoundTrip(sent, player);
        Assert.NotSame(sent, remote);
        foreach (var action in new[] { sent, remote })
        {
            Assert.Equal(GameActionType.CombatPlayPhaseOnly, action.ActionType);
            Assert.Equal(player.NetId, action.OwnerId);
            Assert.True(Announcement.TryParse(action.Cmd.Split(' ')[1..], out var decoded));
            Assert.Equal(announcement, decoded);
        }
    }

    private static ConsoleCmdGameAction RoundTrip(ConsoleCmdGameAction sent, Player player)
    {
        var net = Assert.IsType<NetConsoleCmdGameAction>(sent.ToNetAction());
        var writer = new PacketWriter();
        net.Serialize(writer);
        var reader = new PacketReader();
        reader.Reset(writer.Buffer);
        var received = new NetConsoleCmdGameAction();
        received.Deserialize(reader);
        return Assert.IsType<ConsoleCmdGameAction>(received.ToGameAction(player));
    }

    [Fact]
    public void V111PeersAgreeWhenTheHostAnnouncesBeforeTheGuestAttaches()
    {
        using var host = new SyncPeer(owner: 1);
        using var guest = new SyncPeer(owner: 2);
        guest.Combat = guest.Combat!.Value with { Id = new CombatId(77) };
        host.Attach(true);
        var hostOn = Assert.Single(host.Sent);
        Assert.True(host.Deliver(1, hostOn));
        Assert.True(guest.Deliver(1, hostOn));
        Assert.False(host.AllHaveBots);
        Assert.False(guest.AllHaveBots);
        Assert.Empty(guest.Sent);

        guest.Attach(true);
        var guestOn = Assert.Single(guest.Sent);
        Assert.True(host.Deliver(2, guestOn));
        Assert.True(guest.Deliver(2, guestOn));
        Assert.True(host.AllHaveBots);
        Assert.True(guest.AllHaveBots);

        host.Attach(false);
        Assert.True(host.AllHaveBots);
        Assert.True(guest.AllHaveBots);
        var hostOff = host.Sent[1];
        Assert.False(hostOff.Attached);
        Assert.True(host.Deliver(1, hostOff));
        Assert.True(guest.Deliver(1, hostOff));
        host.Frame();
        Assert.False(host.AllHaveBots);
        Assert.False(guest.AllHaveBots);
        Assert.Equal(1, host.Unsubscribed);
    }

    [Fact]
    public void V111AttachedBotWaitsThroughAutomaticTurnsAndReannouncesOnceInTheNextFight()
    {
        using var peer = new SyncPeer(owner: 1);
        var first = peer.Combat!.Value;
        peer.Combat = null;
        peer.Attach(true);
        peer.Combat = first;
        peer.Turn();
        peer.Combat = first with { PlayPhase = false };
        peer.Frame(); // The play phase closed before the callback.
        peer.Turn();
        peer.Frame(); // An automatic turn never enters play.
        Assert.Empty(peer.Sent);
        Assert.Empty(peer.Frames);

        peer.Combat = first;
        peer.Turn();
        peer.Frame();
        var firstOn = Assert.Single(peer.Sent);
        Assert.True(peer.Deliver(1, firstOn));
        peer.Frame();
        peer.Turn();
        peer.Frame();
        Assert.Single(peer.Sent);

        peer.Combat = null;
        peer.End();
        Assert.False(peer.HasBot);
        var eventFight = new LiveCombat(new CombatId(2), new RunLocation(0, new MapCoord(2, 4), 1), true);
        peer.Combat = eventFight;
        peer.Turn();
        peer.Frame(); // A deferred end callback can observe the new combat.
        Assert.False(peer.HasBot);
        Assert.False(peer.Deliver(1, firstOn));
        var secondOn = peer.Sent[1];
        Assert.Equal(eventFight.Location, secondOn.Origin);
        Assert.True(secondOn.Request > firstOn.Request);
        Assert.True(peer.Deliver(1, secondOn));
        peer.Turn();
        peer.Frame();
        Assert.Equal(2, peer.Sent.Count);
    }

    [Fact]
    public void V111OppositeIntentsWaitForApplyAndCancelledOffRetriesOnlyInLaterPlay()
    {
        using var peer = new SyncPeer(owner: 1);
        peer.Attach(true, frame: false);
        peer.Attach(false);
        Assert.Empty(peer.Sent); // Stopped before submission, so there is no off to send.
        Assert.Equal(1, peer.Unsubscribed);

        using var active = new SyncPeer(owner: 1);
        active.Attach(true);
        var on = Assert.Single(active.Sent);
        active.Attach(false, frame: false);
        active.Attach(true);
        Assert.Single(active.Sent);

        var wrongOwner = active.Enqueue(2, on);
        Assert.Throws<ManagedCancellation>(wrongOwner.Cancel);
        var wrongToken = active.Enqueue(1, on with { Request = on.Request + 1 });
        Assert.Throws<ManagedCancellation>(wrongToken.Cancel);
        Assert.Empty(active.Frames);
        // A peer's valid mark applies without acknowledging the local request.
        Assert.True(active.Deliver(2, on));
        active.Frame();
        Assert.Single(active.Sent);
        Assert.True(active.Deliver(1, on));
        active.Frame();
        var off = active.Sent[1];
        Assert.False(off.Attached);

        var cancelled = active.Enqueue(1, off);
        Assert.Throws<ManagedCancellation>(cancelled.Cancel);
        active.Frame();
        active.Attach(true);
        Assert.Equal(2, active.Sent.Count);
        Assert.True(active.HasBot); // The cancelled off did not clear the applied on.
        var play = active.Combat!.Value;
        active.Combat = play with { PlayPhase = false };
        active.Turn();
        active.Frame();
        Assert.Equal(2, active.Sent.Count);
        active.Combat = play;
        active.Turn();
        active.Frame();
        var retriedOff = active.Sent[2];
        Assert.False(retriedOff.Attached);
        Assert.True(retriedOff.Request > off.Request);
        Assert.True(active.Deliver(1, retriedOff));
        active.Frame();
        var reattached = active.Sent[3];
        Assert.True(reattached.Attached);
        Assert.True(reattached.Request > retriedOff.Request);
        Assert.Equal(4, active.Sent.Count);
    }

    [Fact]
    public void V111SynchronousEnqueueAndApplyCanSettleBeforeSubmissionReturns()
    {
        using var peer = new SyncPeer(owner: 1, synchronous: true);
        peer.Attach(true);
        Assert.True(peer.HasBot);
        peer.Attach(false);
        Assert.False(peer.HasBot);
        peer.Frame();
        Assert.Collection(peer.Sent, value => Assert.True(value.Attached), value => Assert.False(value.Attached));
        Assert.Equal(1, peer.Unsubscribed);
    }

    [Fact]
    public void V111CombatExitDropsPendingIntentAndTeardownInvalidatesQueuedCallbacks()
    {
        using var peer = new SyncPeer(owner: 1);
        peer.Attach(true);
        Assert.True(peer.Deliver(1, Assert.Single(peer.Sent)));
        peer.Attach(false);
        var oldOff = peer.Enqueue(1, peer.Sent[1]);
        peer.Combat = null;
        peer.End();
        Assert.Throws<ManagedCancellation>(oldOff.Cancel);
        peer.Frame();
        Assert.Equal(1, peer.Unsubscribed);
        Assert.Equal(2, peer.Sent.Count);

        using var oldRun = new SyncPeer(owner: 1);
        oldRun.Attach(true);
        var oldOn = oldRun.Enqueue(1, Assert.Single(oldRun.Sent));
        oldRun.Turn();
        Assert.Single(oldRun.Frames);
        oldRun.Dispose();

        using var newRun = new SyncPeer(owner: 1);
        newRun.Attach(true);
        Assert.True(newRun.Deliver(1, Assert.Single(newRun.Sent)));
        Assert.Throws<ManagedCancellation>(oldOn.Cancel);
        oldRun.Frame();
        Assert.Empty(oldRun.Frames);
        Assert.Single(oldRun.Sent);
        Assert.Equal(1, oldRun.Unsubscribed);
        Assert.True(newRun.HasBot);
    }

    [Fact]
    public void V111DeferredWorkStopsWhenItsRunIsReplaced()
    {
        using var peer = new SyncPeer(owner: 1);
        peer.Attach(true, frame: false);
        peer.IsCurrentRun = false;
        peer.Frame();
        Assert.Empty(peer.Sent);
        Assert.Equal(1, peer.Unsubscribed);
    }

    [Fact]
    public void V111RejectsOldOriginsIncludingOtherCoordinatesAndEventSubrooms()
    {
        using var peer = new SyncPeer(owner: 1);
        var combat = peer.Combat!.Value;
        var room = combat.Location;
        var stale = new[]
        {
            new RunLocation(1, room.mapLocation.coord, 0),
            new RunLocation(0, new MapCoord(3, 4), 0),
            new RunLocation(0, new MapCoord(2, 5), 0),
            new RunLocation(0, room.mapLocation.coord, 1),
            new RunLocation(0, null, 0),
            new RunLocation(0, room.mapLocation.coord, null),
        };
        foreach (var origin in stale)
            Assert.False(peer.Deliver(2, new Announcement(true, origin, 9)));
        Assert.False(peer.Deliver(3, new Announcement(true, room, 9)));
        peer.Combat = null;
        Assert.False(peer.Deliver(2, new Announcement(true, room, 9)));
        peer.Combat = combat;
        Assert.Equal(0, peer.Ledger.Count(peer.Run, combat.Id));
        Assert.True(peer.Deliver(2, new Announcement(true, room, 10)));
        Assert.Equal(1, peer.Ledger.Count(peer.Run, combat.Id));
    }

    [Theory]
    [InlineData("on")]
    [InlineData("go 1 - - 0 1")]
    [InlineData("on 1 - 4 0 1")]
    [InlineData("on - - - 0 1")]
    [InlineData("on +1 - - 0 1")]
    [InlineData("on 1 - - room 1")]
    [InlineData("on 1 - - 0 0")]
    [InlineData("on 1 - - 0 01")]
    [InlineData("off 1 - - 0 18446744073709551616")]
    public void V111RejectsMalformedSyncArguments(string args) =>
        Assert.False(Announcement.TryParse(args.Split(' '), out _));

    [Fact]
    public void V111EncodesNullableLocationAndRequestInInvariantForm()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-EG");
            var announcement = new Announcement(false, new RunLocation(1, null, null), 123456);
            Assert.Equal("spirectl-autoslay-sync off 1 - - - 123456", announcement.Command);
            Assert.True(Announcement.TryParse(announcement.Command.Split(' ')[1..], out var decoded));
            Assert.Equal(announcement, decoded);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void V111PassiveMembershipDoesNotRetainARunOrCarryAcrossTeardown()
    {
        var ledger = new Sts2AutoSlayCoopMode.Ledger();
        var combat = new CombatId(1);
        var room = new RunLocation(0, null, 0);
        var passive = MarkUnrootedRun(ledger, combat, room);
        GC.Collect();
        Assert.False(passive.TryGetTarget(out _));

        var oldRun = new object();
        Assert.True(ledger.TryApply(oldRun, combat, room, 2, new Announcement(true, room, 2), [1, 2], () => { }));
        ledger.Clear();
        Assert.False(ledger.HasBot(oldRun, combat, 2));
        Assert.False(ledger.HasBot(new object(), combat, 2));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<object> MarkUnrootedRun(
        Sts2AutoSlayCoopMode.Ledger ledger, CombatId combat, RunLocation room)
    {
        var run = (RunState)RuntimeHelpers.GetUninitializedObject(typeof(RunState));
        Assert.True(ledger.TryApply(run, combat, room, 2, new Announcement(true, room, 1), [1, 2], () => { }));
        Assert.True(ledger.HasBot(run, combat, 2));
        return new WeakReference<object>(run);
    }

    [Fact]
    public void V111SoloModeUsesTheStockCheck()
    {
        Assert.True(Sts2AutoSlayCoopMode.UseStockMode(true, () => true, () => throw new InvalidOperationException()));
        Assert.False(Sts2AutoSlayCoopMode.UseStockMode(false, () => throw new InvalidOperationException(), () => false));
    }

    private sealed class SyncPeer : IDisposable
    {
        private static readonly ulong[] Players = [1, 2];
        private readonly ulong _owner;
        private readonly bool _synchronous;
        private Sts2AutoSlayCoopAnnouncements? _scheduler;

        internal SyncPeer(ulong owner, bool synchronous = false)
        {
            _owner = owner;
            _synchronous = synchronous;
        }

        internal Sts2AutoSlayCoopMode.Ledger Ledger { get; } = new();
        internal object Run { get; } = new();
        internal LiveCombat? Combat { get; set; } = new(new CombatId(1), new RunLocation(0, new MapCoord(2, 4), 0), true);
        internal bool IsCurrentRun { get; set; } = true;
        internal List<Announcement> Sent { get; } = [];
        internal Queue<Action> Frames { get; } = new();
        internal int Unsubscribed { get; private set; }
        internal bool AllHaveBots => Ledger.AllHaveBots(Run, Combat?.Id, Players);
        internal bool HasBot => Combat is { } combat && Ledger.HasBot(Run, combat.Id, _owner);

        internal void Frame()
        {
            var waiting = Frames.ToArray();
            Frames.Clear();
            foreach (var callback in waiting) callback();
        }

        internal void Attach(bool attached, bool frame = true)
        {
            if (attached && _scheduler is null)
            {
                _scheduler = new Sts2AutoSlayCoopAnnouncements(_owner, Frames.Enqueue, new(
                    Run, () => IsCurrentRun, () => Combat, id => Ledger.HasBot(Run, id, _owner),
                    announcement =>
                    {
                        Sent.Add(announcement);
                        if (_synchronous) Assert.True(Deliver(_owner, announcement));
                    },
                    _ =>
                    {
                        _scheduler = null;
                        Unsubscribed++;
                    }));
            }
            _scheduler?.SetAttached(attached);
            if (frame) Frame();
        }

        internal void Turn() => _scheduler?.TurnStarted(null!);
        internal void End() => _scheduler?.CombatEnded(null!);

        internal ConsoleCmdGameAction Enqueue(ulong owner, Announcement announcement)
        {
            var action = new ManagedSyncAction(owner, announcement.Command);
            _scheduler?.ActionEnqueued(action);
            return action;
        }

        internal bool Deliver(ulong owner, Announcement announcement)
        {
            Enqueue(owner, announcement);
            if (!Ledger.TryApply(Run, Combat?.Id, Combat?.Location ?? default, owner, announcement, Players, () => { }))
                return false;
            _scheduler?.Applied(Run, Combat!.Value.Id, owner, announcement);
            return true;
        }

        public void Dispose() => _scheduler?.Dispose();
    }

    private sealed class ManagedSyncAction(ulong owner, string command)
        : ConsoleCmdGameAction((Player)RuntimeHelpers.GetUninitializedObject(typeof(Player)), command, inCombat: true)
    {
        public override ulong OwnerId => owner;

        // The cancellation signal is managed. Stop before the game schedules native completion.
        protected override void CancelAction() => throw new ManagedCancellation();
    }

    private sealed class ManagedCancellation : Exception;

    [Fact]
    public void V111AttachTargetsUseTheStockMenuAndSubstantiveProgressOperations()
    {
        var targets = Sts2AutoSlayCoopHooks.ResolveTargets();
        Assert.False(targets.MainMenu.IsStatic);
        Assert.Equal(typeof(Task), targets.MainMenu.ReturnType);
        Assert.Equal(typeof(CancellationToken), Assert.Single(targets.MainMenu.GetParameters()).ParameterType);
        Assert.True(targets.Quit.IsStatic);
        Assert.Equal(typeof(int), Assert.Single(targets.Quit.GetParameters()).ParameterType);
        Assert.Equal(typeof(CardSelectCmd), targets.Selector.DeclaringType);
        Assert.Equal(new[] { typeof(ICardSelector), typeof(bool) }, targets.Selector.GetParameters().Select(p => p.ParameterType));
        Assert.False(targets.EventProceed.IsStatic);
        Assert.Equal(typeof(Task), targets.EventProceed.ReturnType);
        Assert.Equal(typeof(CancellationToken), Assert.Single(targets.EventProceed.GetParameters()).ParameterType);
        Assert.Equal(typeof(ProgressSaveManager), targets.SetFtuesEnabled.DeclaringType);
        Assert.Equal(typeof(bool), Assert.Single(targets.SetFtuesEnabled.GetParameters()).ParameterType);
        Assert.Equal(typeof(ProgressSaveManager), targets.MarkFtueAsComplete.DeclaringType);
        Assert.Equal(typeof(string), Assert.Single(targets.MarkFtueAsComplete.GetParameters()).ParameterType);
        Assert.Equal(typeof(ProgressState), targets.ObtainEpochOverride.DeclaringType);
        Assert.Equal(new[] { typeof(string), typeof(EpochState) }, targets.ObtainEpochOverride.GetParameters().Select(p => p.ParameterType));
    }

    [Fact]
    public void V111CombatAndTravelUseStockOuterTargetsAndWaitBoundary()
    {
        var targets = Sts2AutoSlayCoopHooks.ResolveTargets();
        Assert.Equal(typeof(CombatRoomHandler), targets.PlayCombat.DeclaringType);
        Assert.Equal(nameof(CombatRoomHandler.HandleAsync), targets.PlayCombat.Name);
        Assert.Equal(new[] { typeof(Rng), typeof(CancellationToken) }, targets.PlayCombat.GetParameters().Select(p => p.ParameterType));
        Assert.Equal(typeof(EventRoomHandler), targets.EventCombat.DeclaringType);
        Assert.Equal(typeof(CancellationToken), Assert.Single(targets.EventCombat.GetParameters()).ParameterType);
        Assert.True(targets.NextRoom.IsStatic);
        Assert.Equal(typeof(NMapPoint), targets.NextRoom.ReturnType);
        Assert.Equal(typeof(NMapScreen), Assert.Single(targets.NextRoom.GetParameters()).ParameterType);
        Assert.Equal(typeof(MapScreenHandler), targets.TraverseMap.DeclaringType);
        Assert.Equal(nameof(MapScreenHandler.HandleAsync), targets.TraverseMap.Name);
        Assert.True(targets.TraverseMap.IsPublic);
        Assert.False(targets.TraverseMap.IsStatic);
        Assert.Equal(typeof(Task), targets.TraverseMap.ReturnType);
        Assert.Equal(new[] { typeof(Rng), typeof(CancellationToken) }, targets.TraverseMap.GetParameters().Select(p => p.ParameterType));
        Assert.Equal(typeof(Dictionary<Type, IScreenHandler>), targets.ScreenHandlers.FieldType);
        Assert.Equal(typeof(HashSet<CardModel>), targets.PileSelectedCards.FieldType);
        Assert.Equal(typeof(WaitHelper), targets.ForTask.DeclaringType);
        Assert.Equal(nameof(WaitHelper.ForTask), targets.ForTask.Name);
        Assert.Equal(new[] { typeof(Task), typeof(CancellationToken), typeof(TimeSpan?), typeof(string) },
            targets.ForTask.GetParameters().Select(p => p.ParameterType));
        Assert.Equal(typeof(Watchdog), targets.WatchdogCheck.DeclaringType);
        Assert.Equal(nameof(Watchdog.Check), targets.WatchdogCheck.Name);
    }

    [Theory]
    [InlineData(48)]
    [InlineData(49)]
    [InlineData(52)]
    public async Task V111SoloMapLimitCancelsBeforeSelectionOrFurtherPlay(int floor)
    {
        var map = new V111MapHarness(floor);
        var selected = false;
        var continued = false;
        var traversal = map.Traverse(() =>
        {
            selected = true;
            return Task.CompletedTask;
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ContinueAfterMap(traversal, () => continued = true));
        Assert.True(traversal.IsCanceled);
        Assert.False(selected);
        Assert.False(continued);
        Assert.Equal(1, map.StopCount);
        Assert.Contains($"total floor {floor}", Assert.Single(map.Warnings));
    }

    [Theory]
    [InlineData(47, false)]
    [InlineData(48, false)]
    [InlineData(48, true)]
    public async Task V111SoloMapTraversalCancelsIfCurrentRunChanged(int floor, bool runMissing)
    {
        var map = new V111MapHarness(floor);
        map.CurrentRun = runMissing ? null : (RunState)RuntimeHelpers.GetUninitializedObject(typeof(RunState));
        var selected = false;
        var continued = false;
        var traversal = map.Traverse(() =>
        {
            selected = true;
            return Task.CompletedTask;
        });
        var continuation = ContinueAfterMap(traversal, () => continued = true);

        Assert.False(selected);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => continuation);
        Assert.True(traversal.IsCanceled);
        Assert.False(continued);
        Assert.Equal(0, map.StopCount);
    }

    [Theory]
    [InlineData(47, false)]
    [InlineData(48, false)]
    [InlineData(49, true)]
    [InlineData(52, true)]
    public async Task V111SoloMapLimitChecksFloorAfterPendingTravel(int destinationFloor, bool stopped)
    {
        var map = new V111MapHarness(47);
        var transition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continued = false;
        var traversal = map.Traverse(() => transition.Task);
        var continuation = ContinueAfterMap(traversal, () => continued = true);
        Assert.False(continuation.IsCompleted);

        map.Floor = destinationFloor;
        transition.SetResult();
        if (stopped)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => continuation);
            Assert.True(traversal.IsCanceled);
        }
        else
            await continuation;

        Assert.Equal(!stopped, continued);
        Assert.Equal(stopped ? 1 : 0, map.StopCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task V111SoloMapLimitPreservesNavigationFailureAndCancellation(bool cancelled)
    {
        var map = new V111MapHarness(47);
        var transition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var traversal = map.Traverse(() => transition.Task);
        var failure = new InvalidOperationException("Navigation failed.");
        var token = new CancellationToken(canceled: true);
        map.Floor = 49;
        if (cancelled)
        {
            transition.SetCanceled(token);
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => traversal);
            Assert.Equal(token, error.CancellationToken);
            Assert.True(traversal.IsCanceled);
        }
        else
        {
            transition.SetException(failure);
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => traversal));
            Assert.True(traversal.IsFaulted);
        }
        Assert.Equal(0, map.StopCount);
        Assert.Empty(map.Warnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task V111PendingMapCompletionCannotStopAnotherBotOrRun(bool replaceBot)
    {
        var map = new V111MapHarness(47);
        var transition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var traversal = map.Traverse(() => transition.Task);
        if (replaceBot)
        {
            map.Guard.Detach(map.Bot);
            map.Guard.Attach(new AutoSlayer(), map.Run, coop: false,
                _ => throw new InvalidOperationException("The new bot must keep running."));
        }
        else
            map.CurrentRun = (RunState)RuntimeHelpers.GetUninitializedObject(typeof(RunState));

        map.Floor = 49;
        transition.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => traversal);
        Assert.Equal(0, map.StopCount);
        Assert.Empty(map.Warnings);
    }

    [Theory]
    [InlineData(null)] // Fresh bot
    [InlineData(true)] // Co-op attachment
    public void V111MapLimitLeavesFreshAndCoopNavigationUntouched(bool? coop)
    {
        var map = new V111MapHarness(49, coop);
        var stock = new TaskCompletionSource().Task;
        Assert.Same(stock, map.Traverse(() => stock));
        Assert.Equal(0, map.StopCount);
        Assert.Empty(map.Warnings);
    }

    [Fact]
    public async Task V111MapLimitReportsStoppedAfterCleanupAndAllowsReattachmentAndVictory()
    {
        var map = new V111MapHarness(48);
        var handler = new Sts2AutoSlayActionHandler();
        var path = Path.GetTempFileName();
        var status = CurrentRunRequest() with { Values = new Dictionary<string, string> { ["operation"] = "status" } };
        try
        {
            handler.TrackBot(map.Bot, "QA123", "standard", path, currentRun: true, localPlayerId: null);
            map.Guard.Attach(map.Bot, map.Run, coop: false, handler.TryStopV111Attachment);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var traversal = map.Traverse(() => throw new InvalidOperationException("Floor 48 must stay open."));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => traversal);
            }
            Assert.Single(map.Warnings);
            const string stackFrame = "   at AutoSlayTest.TraverseMap()";
            File.WriteAllLines(path, ["12:00:00.000 [ERROR] [AutoSlay] Run failed with seed=QA123: A task was canceled.", stackFrame]);
            var stopping = handler.Execute(status).Values!;
            Assert.Equal("True", stopping["running"]);
            Assert.False(stopping.ContainsKey("outcome"));

            map.Guard.Detach(map.Bot);
            handler.OnAttachedQuit();
            var stopped = handler.Execute(status).Values!;
            Assert.Equal("False", stopped["running"]);
            Assert.Equal("stopped", stopped["outcome"]);
            Assert.Equal(stackFrame, stopped["lastLogLine"]);
            var stock = Task.CompletedTask;
            Assert.Same(stock, map.Traverse(() => stock));

            var nextBot = new AutoSlayer();
            handler.TrackBot(nextBot, "QA123", "standard", path, currentRun: true, localPlayerId: null);
            map.Guard.Attach(nextBot, map.Run, coop: false, handler.TryStopV111Attachment);
            Assert.False(handler.TryStopV111Attachment(map.Bot));
            Assert.False(handler.Execute(status).Values!.ContainsKey("outcome"));
            map.Floor = 47;
            await map.Traverse(() =>
            {
                map.Floor = 48;
                return Task.CompletedTask;
            });
            // Final victory completes from the room without another map traversal.
            File.WriteAllText(path, "12:00:00.000 [INFO] [AutoSlay] Run completed successfully with seed=QA123");
            map.Guard.Detach(nextBot);
            handler.OnAttachedQuit();
            var completed = handler.Execute(status).Values!;
            Assert.Equal("False", completed["running"]);
            Assert.Equal("completed", completed["outcome"]);
            Assert.Single(map.Warnings);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static async Task ContinueAfterMap(Task traversal, Action continueRun)
    {
        await traversal;
        continueRun();
    }

    private sealed class V111MapHarness
    {
        internal RunState Run { get; } = (RunState)RuntimeHelpers.GetUninitializedObject(typeof(RunState));
        internal RunState? CurrentRun { get; set; }
        internal AutoSlayer Bot { get; } = new();
        internal int Floor { get; set; }
        internal int StopCount { get; private set; }
        internal List<string> Warnings { get; } = [];
        internal Sts2AutoSlayCoopHooks.V111MapTraversalGuard Guard { get; }

        internal V111MapHarness(int floor, bool? coop = false)
        {
            Floor = floor;
            CurrentRun = Run;
            Guard = new(() => CurrentRun, run =>
            {
                Assert.Same(Run, run);
                return Floor;
            }, Warnings.Add);
            if (coop is { } isCoop)
                Guard.Attach(Bot, Run, isCoop, bot =>
                {
                    Assert.Same(Bot, bot);
                    StopCount++;
                    return true;
                });
        }

        internal Task Traverse(Func<Task> navigate)
        {
            var result = Task.CompletedTask;
            if (Guard.BeforeTraversal(ref result, out var traversal)) result = navigate();
            return traversal is null ? result : Guard.AfterTraversal(result, traversal);
        }
    }

    [Fact]
    public void V111RoomTargetsResolveAgainstTheSelectedGameBuild()
    {
        var targets = Sts2AutoSlayCoopHooks.ResolveTargets();
        var roomTargets = new[]
        {
            (targets.Shop, typeof(ShopRoomHandler)), (targets.RestSite, typeof(RestSiteRoomHandler)),
            (targets.Treasure, typeof(TreasureRoomHandler)), (targets.EventRoom, typeof(EventRoomHandler)),
        };
        foreach (var (target, type) in roomTargets)
        {
            Assert.Equal(type, target.DeclaringType);
            Assert.False(target.IsStatic);
            Assert.Equal(typeof(Task), target.ReturnType);
            Assert.Equal(new[] { typeof(Rng), typeof(CancellationToken) }, target.GetParameters().Select(p => p.ParameterType));
        }

        Assert.Equal(typeof(AutoSlayer), targets.DrainUntil.DeclaringType);
        Assert.Equal(new[] { typeof(Task), typeof(CancellationToken) }, targets.DrainUntil.GetParameters().Select(p => p.ParameterType));
        Assert.Equal(typeof(Task), targets.DrainUntil.ReturnType);
        Assert.Equal(typeof(NProceedButton), targets.EnableProceed.DeclaringType);
        Assert.Empty(targets.EnableProceed.GetParameters());
        Assert.Equal(typeof(NTreasureRoomRelicCollection), targets.EnableRelicSelection.DeclaringType);
        Assert.Equal(typeof(bool), Assert.Single(targets.EnableRelicSelection.GetParameters()).ParameterType);
        Assert.Equal(typeof(EventRoomHandler), targets.WaitForEventOptions.DeclaringType);
        Assert.Equal(typeof(Task<bool>), targets.WaitForEventOptions.ReturnType);
        Assert.Equal(new[] { typeof(Node), typeof(CancellationToken) },
            targets.WaitForEventOptions.GetParameters().Select(p => p.ParameterType));
        Assert.Equal(typeof(Action<List<RelicPickingResult>>),
            typeof(TreasureRoomRelicSynchronizer).GetEvent(nameof(TreasureRoomRelicSynchronizer.RelicsAwarded))!.EventHandlerType);
        Assert.Equal(typeof(Task<bool>), typeof(MerchantEntry).GetMethod(nameof(MerchantEntry.OnTryPurchaseWrapper),
            [typeof(MerchantInventory), typeof(bool)])!.ReturnType);
    }

    [Fact]
    public void V111TreasureSamplesTwoInitializedVisibleHoldersAndDoesNotRevote()
    {
        var holders = new[]
        {
            new { Index = 0, Visible = true, Initialized = true },
            new { Index = 1, Visible = true, Initialized = true },
            new { Index = 2, Visible = false, Initialized = true },
            new { Index = 3, Visible = true, Initialized = false },
        };
        var random = new Rng(19);
        var sampled = Enumerable.Range(0, 16).Select(_ => Sts2AutoSlayRoomHandlers.PickVisibleRelic(
            holders, 2, visible: true, voted: false, holder => holder.Visible && holder.Initialized, _ => true, random)!.Index);
        Assert.Equal(new[] { 0, 1 }, sampled.Distinct().Order());

        Assert.Null(Sts2AutoSlayRoomHandlers.PickVisibleRelic(holders, 2, visible: true, voted: true,
            _ => throw new InvalidOperationException("A cast vote must skip holder inspection."), _ => true, random));
        Assert.Null(Sts2AutoSlayRoomHandlers.PickVisibleRelic(holders, 3, visible: true, voted: false,
            holder => holder.Visible && holder.Initialized, _ => true, random));
        Assert.Same(holders[1], Sts2AutoSlayRoomHandlers.PickVisibleRelic(holders, 2, visible: true, voted: false,
            holder => holder.Visible && holder.Initialized, holder => holder.Index == 1, random));
    }

    [Fact]
    public void V111TreasureHandsOffOnlyAfterRelicsFinishAndTravelOpens()
    {
        var relicPicking = new TaskCompletionSource();
        Assert.False(Sts2AutoSlayRoomHandlers.HasLeftTreasure(relicPicking.Task, travelMapOpen: true));

        relicPicking.SetResult();
        Assert.False(Sts2AutoSlayRoomHandlers.HasLeftTreasure(relicPicking.Task, travelMapOpen: false));
        Assert.True(Sts2AutoSlayRoomHandlers.HasLeftTreasure(relicPicking.Task, travelMapOpen: true));
        Assert.False(Sts2AutoSlayRoomHandlers.HasLeftTreasure(
            Task.FromCanceled(new CancellationToken(canceled: true)), travelMapOpen: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task V111StopUnwindsStockWaitWithUnresolvedPeerSignal(bool alsoWaitingForQueuedAction)
    {
        using var stop = new CancellationTokenSource();
        var peerSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queuedAction = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The map waits for room entry. Combat can also race a UI signal against a queued action.
        var pending = alsoWaitingForQueuedAction ? Task.WhenAny(peerSignal.Task, queuedAction.Task) : peerSignal.Task;
        Action? peerSignalHandlers = null;
        async Task WaitForPeerAsync()
        {
            void OnPeerSignal() => peerSignal.TrySetResult();
            peerSignalHandlers += OnPeerSignal;
            try
            {
                await WaitAtV111TaskBoundary(pending, stop.Token, null,
                    () => throw new InvalidOperationException("Stop must not check peer state."));
            }
            finally
            {
                peerSignalHandlers -= OnPeerSignal;
            }
        }

        var waiting = WaitForPeerAsync();
        Assert.NotNull(peerSignalHandlers);
        Assert.False(waiting.IsCompleted);
        stop.Cancel();
        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(stop.Token, canceled.CancellationToken);
        Assert.Null(peerSignalHandlers);
        Assert.False(peerSignal.Task.IsCompleted);
        Assert.False(queuedAction.Task.IsCompleted);
    }

    [Fact]
    public void V111UnattachedWaitKeepsTheStockTaskTokenAndDeadline()
    {
        using var stop = new CancellationTokenSource();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stockTask = pending.Task;
        var stockToken = stop.Token;
        TimeSpan? stockTimeout = TimeSpan.FromSeconds(1);
        bool UnexpectedPeerCheck() => throw new InvalidOperationException("The deadline did not elapse.");
        Sts2AutoSlayPeerWaits.PrepareTaskWait(ref stockTask, ref stockToken, ref stockTimeout,
            null, attached: false, coop: false, UnexpectedPeerCheck);
        Assert.Same(pending.Task, stockTask);
        Assert.Equal(stop.Token, stockToken);
        Assert.Equal(TimeSpan.FromSeconds(1), stockTimeout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task V111AttachedWaitPreservesCompletionAndFaults(bool coop)
    {
        using var stop = new CancellationTokenSource();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool UnexpectedPeerCheck() => throw new InvalidOperationException("The deadline did not elapse.");

        var completed = WaitAtV111TaskBoundary(pending.Task, stop.Token, null, UnexpectedPeerCheck, coop);
        pending.SetResult();
        await completed;

        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var faulted = WaitAtV111TaskBoundary(failed.Task, stop.Token, null, UnexpectedPeerCheck, coop);
        var error = new TimeoutException("peer signal failed");
        failed.SetException(error);
        Assert.Same(error, await Assert.ThrowsAsync<TimeoutException>(() => faulted));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task V111AttachedWaitCancelsWhileItsSignalIsUnresolved(bool coop)
    {
        using var stop = new CancellationTokenSource();
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = WaitAtV111TaskBoundary(signal.Task, stop.Token, null,
            () => throw new InvalidOperationException("The deadline did not elapse."), coop);

        Assert.False(waiting.IsCompleted);
        stop.Cancel();
        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => waiting.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(stop.Token, canceled.CancellationToken);
        Assert.False(signal.Task.IsCompleted);
    }

    [Fact]
    public async Task V111SoloWaitKeepsTheOriginalDeadlineWithoutPeerExemption()
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = WaitAtV111TaskBoundary(signal.Task, CancellationToken.None, TimeSpan.Zero, () => true, coop: false);

        var error = await Assert.ThrowsAsync<AutoSlayTimeoutException>(
            () => waiting.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("Local task stalled", error.Message);
        Assert.False(signal.Task.IsCompleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task V111PeerWaitCanCompleteOrStopAfterItsDeadline(bool cancel)
    {
        using var stop = new CancellationTokenSource();
        var peerSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadlineChecked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = WaitAtV111TaskBoundary(peerSignal.Task, stop.Token, TimeSpan.Zero, () =>
        {
            deadlineChecked.SetResult();
            return Sts2AutoSlayPeerWaits.WaitingForHostVote(localVote: null, hostVote: null, selectablePage: true);
        });

        await deadlineChecked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(waiting.IsCompleted);
        if (cancel)
        {
            stop.Cancel();
            var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(stop.Token, canceled.CancellationToken);
            Assert.False(peerSignal.Task.IsCompleted);
        }
        else
        {
            peerSignal.SetResult();
            await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task V111LocalWaitStillFailsAtItsDeadline()
    {
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = WaitAtV111TaskBoundary(pending.Task, CancellationToken.None, TimeSpan.Zero, () => false);

        var error = await Assert.ThrowsAsync<AutoSlayTimeoutException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("Local task stalled", error.Message);
        Assert.False(pending.Task.IsCompleted);
    }

    private static Task WaitAtV111TaskBoundary(Task pending, CancellationToken ct, TimeSpan? timeout,
        Func<bool> waitingForPeer, bool coop = true)
    {
        const string timeoutMessage = "Local task stalled";
        Sts2AutoSlayPeerWaits.PrepareTaskWait(ref pending, ref ct, ref timeout, timeoutMessage, attached: true, coop, waitingForPeer);
        Assert.Equal(Timeout.InfiniteTimeSpan, timeout);
        Assert.False(ct.CanBeCanceled);
        return WaitHelper.ForTask(pending, ct, timeout, timeoutMessage);
    }

    [Fact]
    public void V111EventModelMustBelongToTheEnteredVisit()
    {
        var canonical = (EventModel)RuntimeHelpers.GetUninitializedObject(typeof(MockEventModel));
        var other = (EventModel)RuntimeHelpers.GetUninitializedObject(typeof(MockEventModel));
        var local = canonical.ToMutable();
        var peer = canonical.ToMutable();
        var location = new RunLocation(0, new MapCoord(1, 2), 1);
        var previousRoom = new RunLocation(location.mapLocation, 0);
        var previousNode = new RunLocation(0, new MapCoord(1, 1), 1);
        var childCombat = new RunLocation(location.mapLocation, 2);

        Assert.Null(Sts2AutoSlayEventHandler.GetReadyModel([], 2, 1, canonical, location, location));
        Assert.Null(Sts2AutoSlayEventHandler.GetReadyModel([peer, other.ToMutable()], 2, 1, canonical, location, location));
        Assert.Null(Sts2AutoSlayEventHandler.GetReadyModel([peer, local], 2, 1, canonical, location, previousRoom));
        Assert.Null(Sts2AutoSlayEventHandler.GetReadyModel([peer, local], 2, 1, canonical, location, previousNode));
        Assert.Same(local, Sts2AutoSlayEventHandler.GetReadyModel([peer, local], 2, 1, canonical, location, location));
        Assert.Same(local, Sts2AutoSlayEventHandler.GetReadyModel([peer, local], 2, 1, canonical, location, childCombat));
    }

    [Fact]
    public async Task V111EventReadinessChecksRoomEnteredOnTheNextFrame()
    {
        Action? roomEntered = null;
        var ready = false;
        var frameRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = Sts2AutoSlayEventHandler.WaitForEventReadyAsync(() =>
        {
            Assert.NotNull(roomEntered);
            return ready;
        }, wake => roomEntered += wake, wake => roomEntered -= wake, _ =>
        {
            frameRequested.SetResult();
            return nextFrame.Task;
        }, CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        ready = true;
        roomEntered!();
        await frameRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(waiting.IsCompleted);
        nextFrame.SetResult();
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(roomEntered);
    }

    [Fact]
    public async Task V111EventReadinessUnsubscribesWhenStoppedBeforeRoomEntered()
    {
        using var stop = new CancellationTokenSource();
        Action? roomEntered = null;
        var waiting = Sts2AutoSlayEventHandler.WaitForEventReadyAsync(() => false,
            wake => roomEntered += wake, wake => roomEntered -= wake,
            _ => throw new InvalidOperationException("Unexpected frame."), stop.Token);
        Assert.NotNull(roomEntered);
        stop.Cancel();
        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(stop.Token, canceled.CancellationToken);
        Assert.Null(roomEntered);
    }

    [Fact]
    public async Task V111EventReadinessPropagatesWatchdogFailureAndUnsubscribes()
    {
        Action? roomEntered = null;
        using var stop = new CancellationTokenSource();
        var error = new AutoSlayTimeoutException("Local event readiness stalled");
        var waiting = Sts2AutoSlayEventHandler.WaitForEventReadyAsync(() => false,
            wake => roomEntered += wake, wake => roomEntered -= wake,
            _ => throw new InvalidOperationException("Unexpected frame."), stop.Token,
            waitForTask: (pending, ct) =>
            {
                Assert.False(pending.IsCompleted);
                Assert.Equal(stop.Token, ct);
                return Task.FromException(error);
            });
        Assert.Same(error, await Assert.ThrowsAsync<AutoSlayTimeoutException>(
            () => waiting.WaitAsync(TimeSpan.FromSeconds(5), stop.Token)));
        Assert.Null(roomEntered);
    }

    [Fact]
    public async Task V111EventReadinessUnsubscribesWhenTheDeferredReadThrows()
    {
        Action? roomEntered = null;
        var entered = false;
        var error = new InvalidOperationException("Could not read the entered event.");
        var waiting = Sts2AutoSlayEventHandler.WaitForEventReadyAsync(() => entered ? throw error : false,
            wake => roomEntered += wake, wake => roomEntered -= wake, _ => Task.CompletedTask, CancellationToken.None);
        entered = true;
        roomEntered!();
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(
            () => waiting.WaitAsync(TimeSpan.FromSeconds(5))));
        Assert.Null(roomEntered);
    }

    [Fact]
    public void V111RoomExitKeepsReturningEventCombatAndUnfinishedEventsDistinct()
    {
        var parent = new object();
        var combat = new object();
        var next = new object();
        Assert.False(Sts2AutoSlayEventHandler.HasLeftEvent(parent, parent, parent, finished: false, travelMapOpen: true));
        Assert.False(Sts2AutoSlayEventHandler.HasLeftEvent(parent, parent, combat, finished: true, travelMapOpen: true));
        Assert.False(Sts2AutoSlayEventHandler.HasLeftEvent(parent, parent, parent, finished: true, travelMapOpen: false));
        Assert.True(Sts2AutoSlayEventHandler.HasLeftEvent(parent, parent, parent, finished: true, travelMapOpen: true));
        Assert.True(Sts2AutoSlayEventHandler.HasLeftEvent(parent, null, null, finished: false, travelMapOpen: false));
        Assert.True(Sts2AutoSlayEventHandler.HasLeftEvent(parent, next, next, finished: false, travelMapOpen: false));
    }

    [Fact]
    public void V111CompletedEventLeavesOnlyWhenItsParentOpensTheTravelMap()
    {
        var parent = new object();
        var fight = new object();
        var transitions = new[]
        {
            (Room: parent, Finished: false, TravelMap: true), // Open when attaching to an unfinished event.
            (Room: fight, Finished: true, TravelMap: true), // Rewards can precede the parent's return.
            (Room: parent, Finished: true, TravelMap: false),
            (Room: parent, Finished: true, TravelMap: true),
        };
        Assert.Equal(3, Array.FindIndex(transitions, state => Sts2AutoSlayEventHandler.HasLeftEvent(
            parent, parent, state.Room, state.Finished, state.TravelMap)));
        Assert.True(Sts2AutoSlayEventHandler.HasLeftEvent(parent, parent, parent, finished: true, travelMapOpen: true));
    }

    [Fact]
    public void V111ProgressProtectionEndsAtTheAttachedMenuAndOnSetupFailure()
    {
        var bot = new AutoSlayer();
        Assert.True(Sts2AutoSlayCoopHooks.StartupProgressPrefix());

        Sts2AutoSlayCoopHooks.RunAttachSetup(bot, () =>
        {
            Assert.False(Sts2AutoSlayCoopHooks.StartupProgressPrefix());
            Assert.Throws<InvalidOperationException>(() => Sts2AutoSlayCoopHooks.FinishStartup(new AutoSlayer()));
            Assert.False(Sts2AutoSlayCoopHooks.StartupProgressPrefix());
            Sts2AutoSlayCoopHooks.FinishStartup(bot);
            Assert.True(Sts2AutoSlayCoopHooks.StartupProgressPrefix());
        });

        var failure = new IOException("Setup failed");
        Assert.Same(failure, Assert.Throws<IOException>(() => Sts2AutoSlayCoopHooks.RunAttachSetup(bot, () =>
        {
            Assert.False(Sts2AutoSlayCoopHooks.StartupProgressPrefix());
            throw failure;
        })));
        Assert.True(Sts2AutoSlayCoopHooks.StartupProgressPrefix());
    }
#endif

#if STS2_API_V113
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
#endif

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

    [Fact]
    public void CombatBuffMatchesOnlyItsExactConsoleCommand()
    {
        var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
        const string command = "power PLATING 999 0";
#if STS2_API_V111
        var sync = new Announcement(true, new RunLocation(0, null, 0), 1).ToAction(player);
#else
        var sync = Sts2AutoSlayCoopMode.AnnouncementAction(player, attached: true, inCombat: true);
#endif
        var buff = new ConsoleCmdGameAction(player, command, true);

        Assert.Equal(player.NetId, sync.OwnerId);
        Assert.False(Sts2AutoSlayCombatLoop.MatchesSubmission<ConsoleCmdGameAction>(sync, player.NetId, command));
        Assert.False(Sts2AutoSlayCombatLoop.MatchesSubmission<ConsoleCmdGameAction>(buff, player.NetId, "power PLATING 1 0"));
        Assert.True(Sts2AutoSlayCombatLoop.MatchesSubmission<ConsoleCmdGameAction>(buff, player.NetId, command));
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
        Assert.False(Sts2AutoSlayCoopHooks.SuppressSelector(true, true, autoSlay, localOnly: true));
        Assert.False(Sts2AutoSlayCoopHooks.SuppressSelector(true, false, autoSlay));
        Assert.False(Sts2AutoSlayCoopHooks.SuppressSelector(true, false, gameplay));
        Assert.False(Sts2AutoSlayCoopHooks.SuppressSelector(false, true, autoSlay));
        Assert.False(Sts2AutoSlayCoopHooks.SuppressSelector(false, true, gameplay));
        Assert.False(Sts2AutoSlayCoopHooks.SuppressSelector(false, false, autoSlay));
        Assert.False(Sts2AutoSlayCoopHooks.SuppressSelector(false, false, gameplay));
    }

    [Fact]
    public void StartingMapRowRespectsTheGamesTutorialGate()
    {
        var progress = (ProgressSaveManager)RuntimeHelpers.GetUninitializedObject(typeof(ProgressSaveManager));
        progress.Progress = new ProgressState { EnableFtues = true };
        Assert.False(Sts2AutoSlayCoopHooks.CanSelectMapRow(0, false, progress.SeenFtue));
        Assert.True(Sts2AutoSlayCoopHooks.CanSelectMapRow(1, false, progress.SeenFtue));
        Assert.True(Sts2AutoSlayCoopHooks.CanSelectMapRow(0, true, progress.SeenFtue));

        progress.Progress.EnableFtues = false;
        Assert.True(Sts2AutoSlayCoopHooks.CanSelectMapRow(0, false, progress.SeenFtue));

        progress.Progress.EnableFtues = true;
        progress.Progress.MarkFtueAsComplete(Sts2AutoSlayCoopHooks.MapSelectTutorial);
        Assert.True(Sts2AutoSlayCoopHooks.CanSelectMapRow(0, false, progress.SeenFtue));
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
    public void CurrentRunBuildsStartArgumentsWithModeOnlyOnBuildsThatAcceptIt()
    {
        var start = Sts2AutoSlayActionHandler.ResolveStart();
        var count = start.GetParameters().Length;
        var args = Sts2AutoSlayActionHandler.BuildStartArguments(start, "seed", null, "/log", false, observedMode: "blitz");
        Assert.Null(args.Error);
        if (count == 2)
            Assert.Equal(new object?[] { "seed", "/log" }, args.Arguments);
        else
            Assert.Equal("blitz", args.Arguments![1]);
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
