namespace Spirectl.Sts2;

internal static class Sts2HostLocalSeatRegistry
{
    private static readonly object Sync = new();
    private static HashSet<ulong> _hostLocalSeatNetIds = [];
    private static readonly Dictionary<ulong, string> SyntheticNamesByNetId = new();
    // Display-name overrides for REAL networked clients (e.g. a couch-coop headless ENet peer joining as
    // netId 1002). Unlike synthetic seats, these netIds are genuine remote players, so they must NOT be added
    // to _hostLocalSeatNetIds (that flag drives action ownership / remote-orchestration everywhere). This map
    // only feeds name resolution: the PlatformUtil.GetPlayerNameRaw hook + Sts2LobbyNameResolver both consult
    // ResolveSyntheticName, which now returns an override when no synthetic seat owns the netId. Not pruned by
    // ReplaceHostLocalSeats or a lobby/run cleanup (those end seats; real client names persist until cleared).
    private static readonly Dictionary<ulong, string> ClientNameOverridesByNetId = new();
    private static long _syntheticDemandGeneration;

    // What the host-local seats belong to, so they end with it. _seatLobby is set only for SeatOwner.Lobby, and
    // held weakly so a registration never keeps a discarded lobby alive.
    private static SeatOwner _seatOwner;
    private static WeakReference<object>? _seatLobby;

    private enum SeatOwner
    {
        // Registered but not bound yet (a fixture still building its lobby or run). No cleanup drops these; a
        // load that never binds them drops them itself.
        None,
        Lobby,
        Run,
    }

    internal static event Action<bool, long>? SyntheticSeatDemandChanged;

    internal static (bool Active, long Generation) DescribeSyntheticSeatDemand()
    {
        lock (Sync)
        {
            return (SyntheticNamesByNetId.Count > 0, _syntheticDemandGeneration);
        }
    }

    // Replaces every host-local seat. The new seats start unbound, so tearing down whatever ran before cannot drop
    // them; the caller binds them once their own lobby or run exists.
    public static void ReplaceHostLocalSeats(IEnumerable<ulong> netIds)
    {
        bool? active;
        long generation;
        lock (Sync)
        {
            (active, generation) = ReplaceSeatsLocked(netIds);
        }

        PublishSyntheticSeatDemand(active, generation);
    }

    // Runs the rest of a fixture load that has just replaced the seats. A load that succeeds binds them to its
    // lobby or run; one that fails or throws would leave them for the next lobby to adopt, so they are dropped.
    internal static async Task<T> DropUnboundSeatsAfterAsync<T>(Func<Task<T>> load)
    {
        try
        {
            return await load();
        }
        finally
        {
            DropUnboundSeats();
        }
    }

    // Seats a lobby or run holds are left alone.
    internal static void DropUnboundSeats()
    {
        bool? active;
        long generation;
        lock (Sync)
        {
            if (_seatOwner != SeatOwner.None)
            {
                return;
            }

            (active, generation) = ReplaceSeatsLocked([]);
        }

        PublishSyntheticSeatDemand(active, generation);
    }

    // Call before registering a seat added to this lobby: seats that belong to anything else are dropped first.
    internal static void BindSeatsToLobby(object lobby)
    {
        bool? active = null;
        long generation = 0;
        lock (Sync)
        {
            if (_seatOwner != SeatOwner.None && !IsOwningLobbyLocked(lobby))
            {
                (active, generation) = ReplaceSeatsLocked([]);
            }

            _seatOwner = SeatOwner.Lobby;
            _seatLobby = new WeakReference<object>(lobby);
        }

        PublishSyntheticSeatDemand(active, generation);
    }

    internal static void BindSeatsToRun()
    {
        lock (Sync)
        {
            _seatOwner = SeatOwner.Run;
            _seatLobby = null;
        }
    }

    // A lobby that keeps its session open has become a run, which takes its seats over.
    internal static void OnLobbyCleanedUp(object lobby, bool disconnectSession)
    {
        bool? active = null;
        long generation = 0;
        lock (Sync)
        {
            if (!IsOwningLobbyLocked(lobby))
            {
                return;
            }

            if (disconnectSession)
            {
                (active, generation) = ReplaceSeatsLocked([]);
            }
            else
            {
                _seatOwner = SeatOwner.Run;
                _seatLobby = null;
            }
        }

        PublishSyntheticSeatDemand(active, generation);
    }

    // hadRun says whether there was a run to clean up: a cleanup without one ends nothing.
    internal static void OnRunCleanedUp(bool hadRun)
    {
        bool? active;
        long generation;
        lock (Sync)
        {
            if (!hadRun || _seatOwner != SeatOwner.Run)
            {
                return;
            }

            (active, generation) = ReplaceSeatsLocked([]);
        }

        PublishSyntheticSeatDemand(active, generation);
    }

    private static bool IsOwningLobbyLocked(object lobby)
        => _seatOwner == SeatOwner.Lobby
           && _seatLobby is not null
           && _seatLobby.TryGetTarget(out var owner)
           && ReferenceEquals(owner, lobby);

    // The new seats are plain host-local ones, whatever their ids were before. Client display names are not seats
    // and are left alone.
    private static (bool? Active, long Generation) ReplaceSeatsLocked(IEnumerable<ulong> netIds)
    {
        var wasActive = SyntheticNamesByNetId.Count > 0;
        _hostLocalSeatNetIds = [.. netIds];
        _seatOwner = SeatOwner.None;
        _seatLobby = null;
        SyntheticNamesByNetId.Clear();
        return wasActive ? (false, ++_syntheticDemandGeneration) : (null, 0);
    }

    public static void RegisterSyntheticSeat(ulong netId, string displayName)
    {
        var name = NormalizeName(displayName)
            ?? throw new ArgumentException("Synthetic lobby seats require a non-empty display name.", nameof(displayName));
        var becameActive = false;
        long generation = 0;
        lock (Sync)
        {
            var wasActive = SyntheticNamesByNetId.Count > 0;
            _hostLocalSeatNetIds.Add(netId);
            SyntheticNamesByNetId[netId] = name;
            if (!wasActive)
            {
                becameActive = true;
                generation = ++_syntheticDemandGeneration;
            }
        }

        PublishSyntheticSeatDemand(becameActive ? true : null, generation);
    }

    public static void UnregisterSyntheticSeat(ulong netId)
    {
        var becameDormant = false;
        long generation = 0;
        lock (Sync)
        {
            var wasActive = SyntheticNamesByNetId.Count > 0;
            SyntheticNamesByNetId.Remove(netId);
            _hostLocalSeatNetIds.Remove(netId);
            if (wasActive && SyntheticNamesByNetId.Count == 0)
            {
                becameDormant = true;
                generation = ++_syntheticDemandGeneration;
            }
        }

        PublishSyntheticSeatDemand(becameDormant ? false : null, generation);
    }

    public static bool IsHostLocalSeat(ulong netId)
    {
        lock (Sync)
        {
            return _hostLocalSeatNetIds.Contains(netId);
        }
    }

    public static bool IsSyntheticHostLocalSeat(ulong netId)
    {
        lock (Sync)
        {
            return SyntheticNamesByNetId.ContainsKey(netId);
        }
    }

    // Register/clear a display-name override for a real networked client (no host-local-seat side effects).
    public static void RegisterClientName(ulong netId, string displayName)
    {
        var name = NormalizeName(displayName)
            ?? throw new ArgumentException("Client name overrides require a non-empty display name.", nameof(displayName));
        lock (Sync)
        {
            ClientNameOverridesByNetId[netId] = name;
        }
    }

    public static void UnregisterClientName(ulong netId)
    {
        lock (Sync)
        {
            ClientNameOverridesByNetId.Remove(netId);
        }
    }

    // The single name-resolution entry point used by the GetPlayerNameRaw hook and Sts2LobbyNameResolver.
    // A synthetic host-local seat name wins; otherwise a real-client override applies; otherwise null
    // (callers fall through to the platform lookup, which returns the raw netId for headless peers).
    public static string? ResolveSyntheticName(ulong netId)
    {
        lock (Sync)
        {
            return SyntheticNamesByNetId.TryGetValue(netId, out var synthetic)
                ? synthetic
                : ClientNameOverridesByNetId.GetValueOrDefault(netId);
        }
    }

    public static ulong? FindSyntheticSeatByName(string displayName, IReadOnlySet<ulong>? activeNetIds = null)
    {
        var name = NormalizeName(displayName);
        if (name is null)
        {
            return null;
        }

        lock (Sync)
        {
            foreach (var (netId, candidate) in SyntheticNamesByNetId)
            {
                if ((activeNetIds is null || activeNetIds.Contains(netId))
                    && string.Equals(candidate, name, StringComparison.Ordinal))
                {
                    return netId;
                }
            }
        }

        return null;
    }

    private static string? NormalizeName(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static void PublishSyntheticSeatDemand(bool? active, long generation)
    {
        if (active is not { } value)
        {
            return;
        }

        foreach (Action<bool, long> listener in SyntheticSeatDemandChanged?.GetInvocationList() ?? [])
        {
            listener(value, generation);
        }
    }
}
