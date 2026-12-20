#if STS2_API_V113
using System.Reflection;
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
/// networked console command that runs in the shared action queue on every peer, and the mode
/// follows only those announcements: AutoSlay mode once every player of the run has an attached
/// bot, the game's interactive mode otherwise. Single-player runs keep the stock behaviour.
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
        if (constructor is null || register?.ReturnType != typeof(void)
            || nodeInstance is not { IsStatic: true } || nodeInstance.FieldType != typeof(NDevConsole)
            || nodeConsole?.FieldType != typeof(DevConsole))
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
        try
        {
            var targets = ResolveConsoleTargets();
            _console = targets;
            Sts2MonoModNativeDependencies.EnsureLoaded();
            new Harmony("spirectl.autoslay.coop.console").Patch(
                targets.Constructor, postfix: new HarmonyMethod(typeof(Sts2AutoSlayCoopMode), nameof(ConsolePostfix)));
            if (targets.NodeInstance.GetValue(null) is NDevConsole node
                && targets.NodeConsole.GetValue(node) is DevConsole existing)
                Register(existing);
        }
        catch (Exception ex)
        {
            // Without the command, co-op bots stay in interactive mode: slower, still in sync.
            Log.Warn($"spirectl: AutoSlay co-op sync command unavailable: {ex.Message}");
        }
    }

    private static void ConsolePostfix(DevConsole __instance) => Register(__instance);

    private static void Register(DevConsole console) =>
        _console!.Register.Invoke(console, [new Sts2AutoSlaySyncConsoleCmd()]);

    /// <summary>Players of one run whose bots have announced themselves, in queue order.</summary>
    internal sealed class Ledger
    {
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
        if (runs is null || runs.IsSingleplayerOrFakeMultiplayer) return _stockCheck!();
        return runs.DebugOnlyGetState() is { } run && Bots.AllHaveBots(run, PlayerIds(run));
    }

    private static ulong[] PlayerIds(RunState run) => run.Players.Select(p => p.NetId).ToArray();

    /// <summary>Queues the local player's attach or detach announcement for every peer.</summary>
    internal static void Announce(bool attached)
    {
        var runs = RunManager.Instance;
        if (runs is null || runs.IsSingleplayerOrFakeMultiplayer) return;
        if (runs.DebugOnlyGetState() is not { } run || LocalContext.GetMe(run) is not { } me) return;
        var command = $"{Sts2AutoSlaySyncConsoleCmd.Name} {(attached ? "on" : "off")}";
        runs.ActionQueueSynchronizer.RequestEnqueue(
            new ConsoleCmdGameAction(me, command, CombatManager.Instance.IsInProgress));
    }

    /// <summary>Applies one announcement as it executes from the shared queue.</summary>
    internal static string Apply(Player player, bool attached)
    {
        var run = RunManager.Instance.DebugOnlyGetState()
            ?? throw new InvalidOperationException("No run in progress.");
        Bots.Mark(run, player.NetId, attached);
        var players = PlayerIds(run);
        var mode = Bots.AllHaveBots(run, players) ? "AutoSlay" : "interactive";
        var message = $"Co-op bot {(attached ? "attached" : "detached")} for player {player.NetId}; "
            + $"{Bots.Count(run)}/{players.Length} bots, {mode} execution";
        AutoSlayLog.Info(message);
        return message;
    }
}

/// <summary>Networked console command that co-op AutoSlay bots use to announce attach and detach.</summary>
public sealed class Sts2AutoSlaySyncConsoleCmd : AbstractConsoleCmd
{
    internal const string Name = "spirectl-autoslay-sync";

    public override string CmdName => Name;
    public override string Args => "on|off";
    public override string Description => "Marks the issuing player's attached AutoSlay bot (spirectl co-op).";
    public override bool IsNetworked => true;

    // Available whatever the console's debug setting, so co-op peers always agree on the mode.
    public override bool DebugOnly => false;

    public override CmdResult Process(Player? issuingPlayer, string[] args)
    {
        if (issuingPlayer is null || args.Length != 1 || args[0] is not ("on" or "off"))
            return new CmdResult(false, $"usage: {Name} on|off");
        return new CmdResult(true, Sts2AutoSlayCoopMode.Apply(issuingPlayer, args[0] == "on"));
    }
}
#endif
