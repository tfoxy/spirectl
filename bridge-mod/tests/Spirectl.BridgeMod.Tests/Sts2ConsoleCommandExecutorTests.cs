using System.Collections;
using System.Reflection;
using Spirectl.Sts2.Core.ConsoleCommands;
using Spirectl.Sts2.Core.Logging;
using Spirectl.Sts2.Core.Protocol;
#if ENABLE_STS2_LIVE_HOST
using Spirectl.Sts2.Live;
#endif
using Xunit;

namespace Spirectl.BridgeMod.Tests;

public sealed class Sts2ConsoleCommandExecutorTests
{
#if ENABLE_STS2_LIVE_HOST
    [Fact]
    public void ConstructorDoesNotCreateGameDevConsole()
    {
        var logStream = new InMemoryLogStream(
            capacity: 10,
            source: DataSourceKind.Live,
            provisional: false);

        var executor = new Sts2ConsoleCommandExecutor(logStream);
        var consoleField = typeof(Sts2ConsoleCommandExecutor).GetField(
            "_console",
            BindingFlags.Instance | BindingFlags.NonPublic);

        Assert.NotNull(consoleField);
        Assert.Null(consoleField.GetValue(executor));
        Assert.Equal(
            "MegaCrit.Sts2.Core.DevConsole.DevConsole",
            consoleField.FieldType.FullName);
    }

    // The line is what gets submitted; a request may carry no arguments, or ones that differ from it.
    [Theory]
    [InlineData("room Shpo", true)]
    [InlineData("ROOM Shpo", true)]
    [InlineData("room Shop", false)]
    [InlineData("room Shop ", false)]
    [InlineData("room shop", false)]
    [InlineData("room", false)]
    [InlineData("gold lots", false)]
    public void NetworkedSubmissionAdvisesOnTheSubmittedLine(string line, bool unknown)
    {
        var executorType = typeof(Sts2ConsoleCommandExecutor);
        var gameAssembly = executorType
            .GetField("_console", BindingFlags.Instance | BindingFlags.NonPublic)!
            .FieldType.Assembly;
        var submitNetworked = executorType
            .GetMethod("SubmitNetworked", BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(typeof(string));
        var commands = (IDictionary)Activator.CreateInstance(submitNetworked.GetParameters()[0].ParameterType)!;
        foreach (var (name, type) in new[] { ("room", "RoomConsoleCmd"), ("gold", "GoldConsoleCmd") })
        {
            commands.Add(name, Activator.CreateInstance(gameAssembly.GetType(
                "MegaCrit.Sts2.Core.DevConsole.ConsoleCommands." + type, throwOnError: true)!));
        }

        var executor = new Sts2ConsoleCommandExecutor(new InMemoryLogStream(
            capacity: 10,
            source: DataSourceKind.Live,
            provisional: false));
        var submitted = new List<string>();
        Func<string, string> submit = sent =>
        {
            submitted.Add(sent);
            return "enqueued";
        };

        var (result, notices) = ((string, IReadOnlyList<ConsoleCommandNoticeSnapshot>))submitNetworked.Invoke(
            executor,
            [commands, null, line, submit])!;

        Assert.Equal("enqueued", result);
        Assert.Equal(line, Assert.Single(submitted));
        Assert.Equal("networked-console-path", notices[0].Code);
        if (unknown)
        {
            Assert.Equal(2, notices.Count);
            Assert.Equal(ConsoleArgumentAdvice.UnknownArgumentCode, notices[1].Code);
            Assert.Contains("Near matches: Shop", notices[1].Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Single(notices);
        }
    }
#else
    [Fact]
    public void SourceKeepsGameDevConsoleLazy()
    {
        var repositoryRoot = FindRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(
            repositoryRoot,
            "bridge-mod/src/Spirectl.BridgeMod.Sts2Host/Live/BridgeOnly/Sts2ConsoleCommandExecutor.cs"));

        Assert.Contains("private DevConsole? _console;", source, StringComparison.Ordinal);
        Assert.Contains(
            "=> _console ??= new DevConsole(shouldAllowDebugCommands: true);",
            source,
            StringComparison.Ordinal);
        Assert.DoesNotContain("readonly DevConsole _console = new", source, StringComparison.Ordinal);
    }
#endif

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "spirectl.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not find repository root.");
    }
}
