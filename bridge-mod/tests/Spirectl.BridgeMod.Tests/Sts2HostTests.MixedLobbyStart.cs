#if ENABLE_STS2_LIVE_HOST
using Spirectl.Sts2.Core.Logging;
using Spirectl.Sts2.Core.Protocol;
using Spirectl.Sts2.Live;
using Xunit;

namespace Spirectl.BridgeMod.Tests;

public sealed partial class Sts2HostTests
{
    [Fact]
    public void MixedLobbyStartHookTargetResolvesInTheInstalledGameAssemblies()
    {
        var startCheck = Sts2MixedLobbyStartHooks.StartCheckTarget();

        Assert.NotNull(startCheck);
        Assert.Equal(typeof(bool), startCheck.ReturnType);
    }

    [Fact]
    public void AHeldStartIsLoggedOnceUntilTheLobbyChangesOrIsNoLongerHeld()
    {
        var lobby = new object();
        bool Check(string? heldPlayers) => Sts2MixedLobbyStartHooks.ShouldLogHold(lobby, heldPlayers);

        Assert.True(Check("1,2,3"));
        Assert.False(Check("1,2,3"));
        Assert.True(Check("1,2,3,4"));
        Assert.False(Check(null));
        Assert.True(Check("1,2,3,4"));
    }

    [RequiresHarmonyRuntimeFact]
    [Trait("Category", RequiresHarmonyRuntimeFactAttribute.Category)]
    public void MixedLobbyStartHookInstallsAgainstTheInstalledGameAssemblies()
    {
        var report = new Sts2CompatibilityReport();
        var log = new InMemoryLogStream();

        new Sts2CompatibilityHookInstaller(report, log).Install(
            nameof(Sts2MixedLobbyStartHooks), Sts2MixedLobbyStartHooks.Install);

        Assert.Empty(report.Snapshot());
        Assert.Single(log.Read(new LogQuery(100, null, null, null)).Entries,
            entry => entry.Message.StartsWith("Installed mixed lobby start hook", StringComparison.Ordinal));
    }
}
#endif
