using Spirectl.Sts2.Core.ConsoleCommands;
using Xunit;

namespace Spirectl.BridgeMod.Tests;

public sealed class ConsoleArgumentAdviceTests
{
    private static readonly string[] Cards = ["STRIKE_IRONCLAD", "DEFEND_IRONCLAD", "BASH"];

    [Fact]
    public void KnownArgumentAddsNothing()
        => Assert.Null(Check(Cards, "BASH"));

    [Fact]
    public void ArgumentDifferingOnlyInCaseAddsNothing()
        => Assert.Null(Check(Cards, "strike_Ironclad"));

    [Fact]
    public void UnknownArgumentNamesItAndItsNearMatches()
    {
        var notice = Check(Cards, "STRIKE_IRONCLDA");

        Assert.NotNull(notice);
        Assert.Equal("console-argument-unknown", notice.Code);
        Assert.False(notice.Provisional);
        Assert.Equal(
            "'STRIKE_IRONCLDA' is not among the game's candidates for 'card'. Near matches: STRIKE_IRONCLAD. "
            + "The command was still submitted.",
            notice.Message);
    }

    [Fact]
    public void UnknownArgumentWithNothingSimilarSuggestsNothing()
    {
        var notice = Check(Cards, "zzzzzz");

        Assert.NotNull(notice);
        Assert.DoesNotContain("Near matches", notice.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NearMatchesStopAtFive()
    {
        var notice = Check(["CARD_1", "CARD_2", "CARD_3", "CARD_4", "CARD_5", "CARD_6"], "card");

        Assert.NotNull(notice);
        Assert.Contains("Near matches: CARD_1, CARD_2, CARD_3, CARD_4, CARD_5.", notice.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("CARD_6", notice.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CommandWithoutCandidatesAddsNothing()
        => Assert.Null(Check([], "anything"));

    [Theory]
    [InlineData("7")]
    [InlineData("-3")]
    [InlineData("1.5")]
    [InlineData("")]
    public void NumericAndEmptyArgumentsAddNothing(string argument)
        => Assert.Null(Check(["all", "0"], argument));

    [Fact]
    public void MissingArgumentAddsNothing()
        => Assert.Null(ConsoleArgumentAdvice.Check("card", [], _ => Cards));

    [Fact]
    public void CandidatesDecoratedWithDisplayNamesCompareByValue()
    {
        Assert.Null(Check(["BASH (Bash)"], "bash"));
        Assert.Contains("Near matches: BASH.", Check(["BASH (Bash)"], "BSAH")!.Message, StringComparison.Ordinal);
    }

    // A command can list subcommands for empty text and ids for typed text, so both lists count.
    [Fact]
    public void ArgumentListedOnlyForTheTypedTextIsKnown()
    {
        var notice = ConsoleArgumentAdvice.Check(
            "relic",
            ["ANCHOR"],
            prefix => prefix.Length == 0 ? ["add", "remove"] : ["ANCHOR"]);

        Assert.Null(notice);
    }

    private static ConsoleCommandNoticeSnapshot? Check(string[] candidates, string argument)
        => ConsoleArgumentAdvice.Check(
            "card",
            [argument],
            prefix => [.. candidates.Where(c => c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))]);
}
