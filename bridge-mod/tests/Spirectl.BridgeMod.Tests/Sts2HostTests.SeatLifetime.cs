#if ENABLE_STS2_LIVE_HOST
using Spirectl.Sts2.Core.Logging;
using Spirectl.Sts2.Core.Protocol;
using Spirectl.Sts2.Live;
using Xunit;

namespace Spirectl.BridgeMod.Tests;

public sealed partial class Sts2HostTests
{
    [Fact]
    public void SeatLifetimeHookTargetsResolveInTheInstalledGameAssemblies()
    {
        // The lobby postfix binds its flag by name, so the name is part of the target.
        foreach (var lobbyCleanUp in new[]
                 {
                     Sts2SeatLifetimeHooks.LobbyCleanUpTarget(),
                     Sts2SeatLifetimeHooks.LoadRunLobbyCleanUpTarget(),
                 })
        {
            Assert.NotNull(lobbyCleanUp);
            Assert.Contains(lobbyCleanUp.GetParameters(),
                parameter => parameter.Name == "disconnectSession" && parameter.ParameterType == typeof(bool));
        }

        Assert.NotNull(Sts2SeatLifetimeHooks.RunCleanUpTarget());
    }

    [RequiresHarmonyRuntimeFact]
    [Trait("Category", RequiresHarmonyRuntimeFactAttribute.Category)]
    public void SeatLifetimeHookInstallsAgainstTheInstalledGameAssemblies()
    {
        var report = new Sts2CompatibilityReport();
        var log = new InMemoryLogStream();

        new Sts2CompatibilityHookInstaller(report, log).Install(
            nameof(Sts2SeatLifetimeHooks), Sts2SeatLifetimeHooks.Install);

        Assert.Empty(report.Snapshot());
        Assert.Equal(3, log.Read(new LogQuery(100, null, null, null)).Entries
            .Count(entry => entry.Message.StartsWith("Installed seat lifetime hook", StringComparison.Ordinal)));
    }
}
#endif
