#if STS2_API_V111
using System.Globalization;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.DevConsole;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Spirectl.Sts2.Live;

internal sealed class Sts2AutoSlayCoopAnnouncements(
    ulong owner, Action<Action> nextFrame, Sts2AutoSlayCoopAnnouncements.RunHooks hooks) : IDisposable
{
    private static ulong _lastRequest;
    private static Sts2AutoSlayCoopAnnouncements? _local;
    private RunHooks? _hooks = hooks;
    private CombatId? _combat;
    private Announcement? _pending;
    private GameAction? _enqueued;
    private ulong _turn;
    private ulong? _cancelledOnTurn;
    private bool _attached;
    private bool _offRequested;
    private bool _wakeScheduled;

    internal sealed record RunHooks(
        object Run,
        Func<bool> IsCurrentRun,
        Func<LiveCombat?> ReadCombat,
        Func<CombatId, bool> HasBot,
        Action<Announcement> Submit,
        Action<Sts2AutoSlayCoopAnnouncements> Unsubscribe);

    internal readonly record struct LiveCombat(CombatId Id, RunLocation Location, bool PlayPhase);

    internal readonly record struct Announcement(bool Attached, RunLocation Origin, ulong Request)
    {
        internal const string Args = "on|off act col row room request";

        internal string Command
        {
            get
            {
                var (act, coord, room) = (Origin.mapLocation.actIndex, Origin.mapLocation.coord, Origin.roomId);
                return FormattableString.Invariant(
                    $"{Sts2AutoSlaySyncConsoleCmd.Name} {(Attached ? "on" : "off")} {act} {Field(coord?.col)} {Field(coord?.row)} {Field(room)} {Request}");
            }
        }

        private static string Field(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "-";

        internal ConsoleCmdGameAction ToAction(Player player) => new(player, Command, inCombat: true);

        internal static bool TryParse(string[] args, out Announcement announcement)
        {
            announcement = default;
            if (args.Length != 6 || args[0] is not ("on" or "off")
                || !TryField(args[1], out var act) || act is null
                || !TryField(args[2], out var col) || !TryField(args[3], out var row)
                || col.HasValue != row.HasValue || !TryField(args[4], out var room)
                || !ulong.TryParse(args[5], NumberStyles.None, CultureInfo.InvariantCulture, out var request)
                || request == 0 || args[5] != request.ToString(CultureInfo.InvariantCulture))
                return false;
            MapCoord? coord = col is { } x && row is { } y ? new MapCoord(x, y) : null;
            announcement = new Announcement(args[0] == "on", new RunLocation(act.Value, coord, room), request);
            return true;
        }

        private static bool TryField(string text, out int? value)
        {
            value = null;
            if (text == "-") return true;
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                || text != Field(number))
                return false;
            value = number;
            return true;
        }
    }

    internal static void SetLocalAttachment(RunManager runs, RunState run, Player player,
        Sts2AutoSlayCoopMode.Ledger ledger, bool attached)
    {
        if (!ReferenceEquals(_local?._hooks?.Run, run))
        {
            if (!attached) return;
            _local?.Dispose();

            var combat = CombatManager.Instance;
            var queue = runs.ActionQueueSet;
            var sync = runs.ActionQueueSynchronizer;
            _local = new Sts2AutoSlayCoopAnnouncements(player.NetId, Defer, new RunHooks(
                run,
                () => ReferenceEquals(runs.DebugOnlyGetState(), run),
                () => Sts2AutoSlayCoopMode.LiveCombatId() is { } id
                    ? new LiveCombat(id, run.RunLocation, sync.CombatState == ActionSynchronizerCombatState.PlayPhase)
                    : null,
                id => ledger.HasBot(run, id, player.NetId),
                announcement => sync.RequestEnqueue(announcement.ToAction(player)),
                scheduler =>
                {
                    combat.TurnStarted -= scheduler.TurnStarted;
                    combat.CombatEnded -= scheduler.CombatEnded;
                    queue.ActionEnqueued -= scheduler.ActionEnqueued;
                    if (ReferenceEquals(_local, scheduler)) _local = null;
                }));
            combat.TurnStarted += _local.TurnStarted;
            combat.CombatEnded += _local.CombatEnded;
            queue.ActionEnqueued += _local.ActionEnqueued;
        }
        _local!.SetAttached(attached);
    }

    internal static void ClearLocal() => _local?.Dispose();

    internal static void AcknowledgeLocal(RunState run, CombatId combat, ulong player, Announcement announcement) =>
        _local?.Applied(run, combat, player, announcement);

    private static void Defer(Action callback) => TaskHelper.RunSafely(AfterFrame(callback));

    private static async Task AfterFrame(Action callback)
    {
        var game = NGame.Instance ?? throw new InvalidOperationException("AutoSlay requires the game scene.");
        await game.ToSignal(game.GetTree(), SceneTree.SignalName.ProcessFrame);
        callback();
    }

    internal void SetAttached(bool attached)
    {
        _attached = attached;
        if (!attached && _combat is not null) _offRequested = true;
        Wake();
    }

    internal void TurnStarted(CombatState _)
    {
        _turn++;
        Wake();
    }

    internal void CombatEnded(CombatRoom _) => Wake();

    internal void ActionEnqueued(GameAction action)
    {
        if (_pending is not { } pending || _enqueued is not null
            || !Sts2AutoSlayCombatLoop.MatchesSubmission<ConsoleCmdGameAction>(action, owner, pending.Command)
            || action.ActionType != GameActionType.CombatPlayPhaseOnly)
            return;
        _enqueued = action;
        action.BeforeCancelled += BeforeCancelled;
    }

    private void BeforeCancelled(GameAction action)
    {
        if (!ReferenceEquals(_enqueued, action)) return;
        // A cancellation can arrive during submission. Settle it outside the queue callback.
        _cancelledOnTurn = _turn;
        Wake();
    }

    internal void Applied(object run, CombatId combat, ulong player, Announcement announcement)
    {
        if (!ReferenceEquals(_hooks?.Run, run) || _combat != combat || owner != player
            || _pending != announcement || _enqueued is null || _cancelledOnTurn is not null)
            return;
        ClearPending();
        Wake();
    }

    private void Wake()
    {
        if (_hooks is null || _wakeScheduled) return;
        _wakeScheduled = true;
        nextFrame(Flush);
    }

    private void Flush()
    {
        _wakeScheduled = false;
        if (_hooks is not { } current) return;
        if (!current.IsCurrentRun())
        {
            Dispose();
            return;
        }
        var live = current.ReadCombat();
        if (_combat != live?.Id)
        {
            ClearPending();
            _combat = live?.Id;
            _offRequested = false;
            _cancelledOnTurn = null;
        }
        else if (_cancelledOnTurn is not null)
        {
            ClearPending();
        }

        if (_pending is not null) return;
        var marked = live is { } fight && current.HasBot(fight.Id);
        if (!marked) _offRequested = false;
        if (!_attached && !marked)
        {
            Dispose();
            return;
        }
        var wanted = _attached && !_offRequested;
        if (live is not { PlayPhase: true } play || _cancelledOnTurn == _turn || wanted == marked) return;
        _cancelledOnTurn = null;
        var announcement = new Announcement(wanted, play.Location, checked(++_lastRequest));
        _pending = announcement; // The host can enqueue and apply synchronously.
        try
        {
            current.Submit(announcement);
        }
        catch
        {
            ClearPending();
            _cancelledOnTurn = _turn;
            throw;
        }
    }

    private void ClearPending()
    {
        if (_enqueued is { } action) action.BeforeCancelled -= BeforeCancelled;
        _enqueued = null;
        _pending = null;
    }

    public void Dispose()
    {
        var current = _hooks;
        _hooks = null;
        ClearPending();
        current?.Unsubscribe(this);
    }
}
#endif
