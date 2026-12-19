#if ENABLE_STS2_LIVE_HOST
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
    }
}
#endif
