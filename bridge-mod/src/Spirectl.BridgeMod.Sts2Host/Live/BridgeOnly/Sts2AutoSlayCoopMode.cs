using System.Reflection;
#if STS2_API_V111
using System.Runtime.CompilerServices;
using Announcement = Spirectl.Sts2.Live.Sts2AutoSlayCoopAnnouncements.Announcement;
#endif
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.DevConsole;
using MegaCrit.Sts2.Core.DevConsole.ConsoleCommands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.Debug;
using MegaCrit.Sts2.Core.Runs;

namespace Spirectl.Sts2.Live;

/// <summary>
/// Execution mode for attached co-op AutoSlay bots.
/// </summary>
/// <remarks>
/// AutoSlay's execution mode changes how actions run and which checksums peers compare, so
/// every peer must switch at the same point of the run. Bots announce attach and detach with a
/// networked console command that runs in the shared action queue on every peer. AutoSlay mode
/// requires current announcements for every player. On v111, announcements expire at combat end.
/// Single-player runs keep the stock behaviour.
/// </remarks>
internal static class Sts2AutoSlayCoopMode
{
    private static readonly Ledger Bots = new();
    private static Func<bool>? _stockCheck;
    private static ConsoleTargets? _console;

    internal sealed record ConsoleTargets(
        ConstructorInfo Constructor, MethodInfo Register, FieldInfo NodeInstance, FieldInfo NodeConsole);

    internal static ConsoleTargets ResolveConsoleTargets()
    {
        var constructor = AccessTools.Constructor(typeof(DevConsole), [typeof(bool)]);
        var register = AccessTools.Method(typeof(DevConsole), "RegisterCommand", [typeof(AbstractConsoleCmd)]);
        var nodeInstance = AccessTools.Field(typeof(NDevConsole), "_instance");
        var nodeConsole = AccessTools.Field(typeof(NDevConsole), "_devConsole");
        if (constructor is null || register is not { IsStatic: false } || register.ReturnType != typeof(void)
            || nodeInstance is not { IsStatic: true } || nodeInstance.FieldType != typeof(NDevConsole)
            || nodeConsole is not { IsStatic: false } || nodeConsole.FieldType != typeof(DevConsole))
            throw new NotSupportedException("Unsupported dev console targets in this game build.");
        return new ConsoleTargets(constructor, register, nodeInstance, nodeConsole);
    }

    /// <summary>
    /// Registers the sync command with every game console, once per process at bridge start:
    /// a peer must know the command before the other peer's first announcement reaches it.
    /// The game discovers mod console commands only in a mod's entry assembly, so the bridge
    /// registers this one itself.
    /// </summary>
    internal static void InstallConsoleCommand()
    {
        if (_console is not null) return;
        var harmony = new Harmony("spirectl.autoslay.coop.console");
        try
        {
            var targets = ResolveConsoleTargets();
            _console = targets;
            Sts2MonoModNativeDependencies.EnsureLoaded();
            harmony.Patch(
                targets.Constructor, postfix: new HarmonyMethod(typeof(Sts2AutoSlayCoopMode), nameof(ConsolePostfix)));
            if (targets.NodeInstance.GetValue(null) is NDevConsole node
                && targets.NodeConsole.GetValue(node) is DevConsole existing)
                Register(existing);
        }
        catch (Exception ex)
        {
#if STS2_API_V111
            _console = null;
            harmony.UnpatchAll(harmony.Id);
#endif
            Log.Warn($"spirectl: AutoSlay co-op sync command unavailable: {ex.Message}");
        }
    }

    private static void ConsolePostfix(DevConsole __instance) => Register(__instance);

    private static void Register(DevConsole console) =>
        _console!.Register.Invoke(console, [new Sts2AutoSlaySyncConsoleCmd()]);

    /// <summary>Players whose bots have announced themselves, in queue order.</summary>
    internal sealed class Ledger
    {
#if STS2_API_V111
        private sealed record CombatBots(CombatId Id, HashSet<ulong> Players);

        private readonly ConditionalWeakTable<object, CombatBots> _runs = new();

        private HashSet<ulong>? Players(object run, CombatId? combat) =>
            combat is { } id && _runs.TryGetValue(run, out var marks) && marks.Id == id ? marks.Players : null;

        public bool AllHaveBots(object run, CombatId? combat, IReadOnlyCollection<ulong> players) =>
            players.Count > 0 && Players(run, combat) is { } marked && players.All(marked.Contains);

        public bool HasBot(object run, CombatId combat, ulong owner) => Players(run, combat)?.Contains(owner) == true;

        public int Count(object run, CombatId combat) => Players(run, combat)?.Count ?? 0;

        public bool TryApply(object run, CombatId? combat, RunLocation location, ulong owner, Announcement announcement,
            IReadOnlyCollection<ulong> players, Action beforeEnable)
        {
            if (combat is not { } id || location != announcement.Origin || !players.Contains(owner)) return false;

            var marked = Players(run, id);
            if (marked is null)
            {
                marked = [];
                _runs.AddOrUpdate(run, new CombatBots(id, marked));
            }
            if (announcement.Attached)
            {
                // Cancel existing cycles while their frame delays still apply.
                if (!marked.Contains(owner) && players.All(player => player == owner || marked.Contains(player)))
                    beforeEnable();
                marked.Add(owner);
            }
            else
            {
                marked.Remove(owner);
            }
            return true;
        }

        public void Clear() => _runs.Clear();
#else
        private readonly HashSet<ulong> _players = [];
        private object? _run;

        public bool Mark(object run, ulong netId, bool attached)
        {
            if (!ReferenceEquals(run, _run))
            {
                _players.Clear();
                _run = run;
            }
            return attached ? _players.Add(netId) : _players.Remove(netId);
        }

        public bool AllHaveBots(object run, IReadOnlyCollection<ulong> players) =>
            ReferenceEquals(run, _run) && players.Count > 0 && players.All(_players.Contains);

        public int Count(object run) => ReferenceEquals(run, _run) ? _players.Count : 0;
#endif
    }

    /// <summary>Routes the game's AutoSlay mode check through the co-op ledger.</summary>
    internal static void Install()
    {
        if (_stockCheck is not null) return;
        _stockCheck = NonInteractiveMode.AutoSlayerCheck;
        NonInteractiveMode.AutoSlayerCheck = Check;
    }

    private static bool Check()
    {
        var runs = RunManager.Instance;
        if (runs is null) return _stockCheck!();
#if STS2_API_V111
        return UseStockMode(runs.IsSingleplayerOrFakeMultiplayer, _stockCheck!,
            static () => RunManager.Instance.DebugOnlyGetState() is { } run && AllHaveBots(run));
#else
        if (runs.IsSingleplayerOrFakeMultiplayer) return _stockCheck!();
        return runs.DebugOnlyGetState() is { } run && Bots.AllHaveBots(run, PlayerIds(run));
#endif
    }

    private static ulong[] PlayerIds(RunState run) => run.Players.Select(p => p.NetId).ToArray();

#if STS2_API_V111
    internal static bool UseStockMode(bool solo, Func<bool> stock, Func<bool> coop) => solo ? stock() : coop();

    internal static CombatId? LiveCombatId()
    {
        var combat = CombatManager.Instance;
        return combat.IsInProgress ? combat.CurrentCombatId : null;
    }

    internal static bool AllHaveBots(RunState run) =>
        LiveCombatId() is { } combat && Bots.AllHaveBots(run, combat, PlayerIds(run));

    internal static void Clear()
    {
        Sts2AutoSlayCoopAnnouncements.ClearLocal();
        Bots.Clear();
    }

    internal static void RequireConsoleCommand()
    {
        if (_console is null)
            throw new NotSupportedException("AutoSlay co-op requires the bridge's sync command.");
    }
#else
    internal static ConsoleCmdGameAction AnnouncementAction(Player player, bool attached, bool inCombat)
    {
        var command = $"{Sts2AutoSlaySyncConsoleCmd.Name} {(attached ? "on" : "off")}";
        return new ConsoleCmdGameAction(player, command, inCombat);
    }
#endif

    /// <summary>Queues the local player's attach or detach announcement for every peer.</summary>
    internal static void Announce(RunState run, bool attached)
    {
        var runs = RunManager.Instance;
        if (runs is null || runs.IsSingleplayerOrFakeMultiplayer) return;
        if (!ReferenceEquals(runs.DebugOnlyGetState(), run) || LocalContext.GetMe(run) is not { } me) return;
#if STS2_API_V111
        Sts2AutoSlayCoopAnnouncements.SetLocalAttachment(runs, run, me, Bots, attached);
#else
        runs.ActionQueueSynchronizer.RequestEnqueue(
            AnnouncementAction(me, attached, CombatManager.Instance.IsInProgress));
#endif
    }

    /// <summary>Applies one announcement as it executes from the shared queue.</summary>
#if STS2_API_V111
    internal static CmdResult Apply(Player player, Announcement announcement)
    {
        var runs = RunManager.Instance;
        if (runs.IsSingleplayerOrFakeMultiplayer || runs.DebugOnlyGetState() is not { } run
            || LiveCombatId() is not { } combat)
            return new CmdResult(false, "No co-op combat in progress.");

        var players = PlayerIds(run);
        if (!Bots.TryApply(run, combat, run.RunLocation, player.NetId, announcement, players,
                () => Sts2AutoSlayTransformPreviews.CancelCycles(run)))
            return new CmdResult(false, "AutoSlay announcement does not match the current combat.");

        Sts2AutoSlayCoopAnnouncements.AcknowledgeLocal(run, combat, player.NetId, announcement);
        return new CmdResult(true, Report(player, announcement.Attached, Bots.Count(run, combat), players.Length,
            Bots.AllHaveBots(run, combat, players)));
    }
#else
    internal static string Apply(Player player, bool attached)
    {
        var runs = RunManager.Instance;
        var run = runs.DebugOnlyGetState()
            ?? throw new InvalidOperationException("No run in progress.");
        Bots.Mark(run, player.NetId, attached);
        var players = PlayerIds(run);
        return Report(player, attached, Bots.Count(run), players.Length, Bots.AllHaveBots(run, players));
    }
#endif

    private static string Report(Player player, bool attached, int count, int total, bool allHaveBots)
    {
        var mode = allHaveBots ? "AutoSlay" : "interactive";
        var message = $"Co-op bot {(attached ? "attached" : "detached")} for player {player.NetId}; "
            + $"{count}/{total} bots, {mode} execution";
        AutoSlayLog.Info(message);
        return message;
    }
}

/// <summary>Networked console command that co-op AutoSlay bots use to announce attach and detach.</summary>
public sealed class Sts2AutoSlaySyncConsoleCmd : AbstractConsoleCmd
{
    internal const string Name = "spirectl-autoslay-sync";

    public override string CmdName => Name;
#if STS2_API_V111
    public override string Args => Announcement.Args;
#else
    public override string Args => "on|off";
#endif
    public override string Description => "Marks the issuing player's attached AutoSlay bot (spirectl co-op).";
    public override bool IsNetworked => true;

    // Available whatever the console's debug setting, so co-op peers always agree on the mode.
    public override bool DebugOnly => false;

    public override CmdResult Process(Player? issuingPlayer, string[] args)
    {
#if STS2_API_V111
        if (issuingPlayer is null || !Announcement.TryParse(args, out var announcement))
            return new CmdResult(false, $"usage: {Name} {Args}");
        return Sts2AutoSlayCoopMode.Apply(issuingPlayer, announcement);
#else
        if (issuingPlayer is null || args.Length != 1 || args[0] is not ("on" or "off"))
            return new CmdResult(false, $"usage: {Name} on|off");
        return new CmdResult(true, Sts2AutoSlayCoopMode.Apply(issuingPlayer, args[0] == "on"));
#endif
    }
}
