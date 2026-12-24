using Spirectl.Sts2;
using Spirectl.Sts2.Core.Actions;
using Spirectl.Sts2.Core.Logging;
using Spirectl.Sts2.Core.Protocol;
using Spirectl.Sts2.Core.SceneInspection;
using Spirectl.Sts2.Embedding;
using Spirectl.Sts2.Live;
using Spirectl.Proto.V0;
using Google.Protobuf;
using System.Buffers.Binary;
using System.Net.Sockets;
using Xunit;
using SceneHover = Spirectl.Sts2.Core.SceneInspection.RuntimeSceneControlHoverResult;
using SceneUnhover = Spirectl.Sts2.Core.SceneInspection.RuntimeSceneControlUnhoverResult;

namespace Spirectl.BridgeMod.Tests;

public sealed partial class Sts2HostTests
{
    [Fact]
    public async Task InjectedInputIsReleasedWhenTheUnixSocketBridgeServerStops()
    {
        var input = new DraggingActionHandler();
        await using var fixture = await InjectedInputServer.StartAsync(input);
        await using var client = await fixture.SendDragAsync();
        await input.Pressed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await fixture.Server.DisposeAsync();

        Assert.False(await input.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, input.Releases);
    }

    [Fact]
    public async Task InjectedInputDragFinishesAndReleasesWhenItsClientDisconnects()
    {
        var input = new DraggingActionHandler();
        await using var fixture = await InjectedInputServer.StartAsync(input);
        var client = await fixture.SendDragAsync();
        await input.Pressed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await client.DisposeAsync();
        Assert.Equal(0, input.Releases);
        input.Frames.Release(100);

        Assert.True(await input.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, input.Releases);
    }

    [Fact]
    public async Task InjectedInputDragRefusesSceneHoverAndUnhoverUntilItReleases()
    {
        Sts2MainThreadDispatcher.ResetForTests();
        var input = new DraggingActionHandler();
        var moves = new List<string>();
        var node = new RuntimeSceneNodeSnapshot(
            "node", "/root/Card", "Card", "Control", null, null, null, null, null, 0, []);
        var scene = new Sts2RuntimeSceneProvider(new Sts2ScreenLocator(), new InMemoryLogStream(), input.Drag)
        {
            ScrollForTests = _ =>
            {
                moves.Add("scroll");
                return null;
            },
            HoverForTests = request =>
            {
                moves.Add("hover");
                return SceneHover.Success(DataSourceKind.Live, false, "screen", "Screen", "1",
                    node, request.NodePath, null, true, new RuntimeSceneVector2Snapshot(1, 2), null, []);
            },
            UnhoverForTests = _ =>
            {
                moves.Add("unhover");
                return SceneUnhover.Success(DataSourceKind.Live, false, "screen", "Screen", "1",
                    null, string.Empty, null, false, new RuntimeSceneVector2Snapshot(0, 0), []);
            },
        };
        await using var fixture = await InjectedInputServer.StartAsync(input, scene);
        var hovers = new[]
        {
            new RuntimeSceneControlHoverRequest { NodePath = "/root/Card" },
            new RuntimeSceneControlHoverRequest { NodePath = "/root/Card", EnsureVisible = true },
        };
        Task<Spirectl.Proto.V0.RuntimeSceneControlHoverResult> Hover(RuntimeSceneControlHoverRequest request)
            => fixture.CallAsync(39, request, Spirectl.Proto.V0.RuntimeSceneControlHoverResult.Parser);
        Task<Spirectl.Proto.V0.RuntimeSceneControlUnhoverResult> Unhover()
            => fixture.CallAsync(55, new RuntimeSceneControlUnhoverRequest(),
                Spirectl.Proto.V0.RuntimeSceneControlUnhoverResult.Parser);

        await using var client = await fixture.SendDragAsync();
        await input.Pressed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var busy = input.Drag.Refusal(SemanticActionKind.MouseClick)!.Error!.Message;
        foreach (var error in new[]
            { (await Hover(hovers[0])).Error, (await Hover(hovers[1])).Error, (await Unhover()).Error })
        {
            Assert.Equal(BridgeErrorCode.InvalidAction, error.Code);
            Assert.Equal(busy, error.Message);
        }

        Assert.Empty(moves);

        input.Frames.Release(100);
        Assert.True(await input.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.NotNull((await Hover(hovers[0])).Success);
        Assert.NotNull((await Unhover()).Success);
        Assert.Equal(["hover", "unhover"], moves);
    }

    [Fact]
    public void InjectedInputDragStartingBetweenScrollPassesStopsScrollingAndHover()
    {
        Sts2MainThreadDispatcher.ResetForTests();
        var drag = new InjectedDrag();
        var frame = new TaskCompletionSource();
        Task<bool>? dragging = null;
        var scrolls = 0;
        var hovers = 0;
        var scene = new Sts2RuntimeSceneProvider(new Sts2ScreenLocator(), new InMemoryLogStream(), drag)
        {
            ScrollForTests = _ =>
            {
                scrolls++;
                // The drag takes the button after this pass, as one arriving during the settle wait does.
                dragging ??= drag.RunAsync((0, 0), (10, 10), new DragPlan(3, TimeSpan.Zero),
                    _ => true, (_, _) => true, () => false, () => frame.Task, () => TimeSpan.Zero);
                return new RuntimeSceneHoverScrollSnapshot("/root/Scroll", 0, 0, 0, scrolls);
            },
            HoverForTests = _ =>
            {
                hovers++;
                throw new InvalidOperationException("The pointer moved during a drag.");
            },
        };

        var result = scene.HoverControl(new RuntimeSceneControlHoverRequestSnapshot(
            "/root/Scroll/Card", EnsureVisible: true));

        Assert.True(drag.IsActive);
        Assert.Equal(1, scrolls);
        Assert.Equal(0, hovers);
        Assert.Equal(RuntimeSceneFailureCode.NotEnabled, result.Error!.Code);
        Assert.Equal(drag.Refusal(SemanticActionKind.HoverElement)!.Error!.Message, result.Error.Message);
        frame.SetResult();
        Assert.True(dragging!.IsCompletedSuccessfully);
    }

    // The real drag and input lifetime behind the real bridge router, with frames the test hands out.
    private sealed class DraggingActionHandler : IActionHandler, IInjectedInputControlSource
    {
        private readonly InjectedInputLifetime _input = new();
        private int _releases;

        public InjectedDrag Drag { get; } = new();

        public SemaphoreSlim Frames { get; } = new(1);
        public TaskCompletionSource Pressed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Releases => Volatile.Read(ref _releases);

        public ActionExecutionResult Execute(SemanticActionRequest request)
        {
            var generation = _input.Generation;
            var completed = Drag.RunAsync(
                (0, 0),
                (10, 10),
                new DragPlan(3, TimeSpan.Zero),
                _ => _input.Run(generation, () => { }),
                (_, pressed) => _input.Send(generation, "mouse:left", pressed,
                    () =>
                    {
                        if (pressed) Pressed.TrySetResult();
                        else Interlocked.Increment(ref _releases);
                    },
                    () => Interlocked.Increment(ref _releases)),
                () => generation != _input.Generation,
                () => Frames.WaitAsync(),
                () => TimeSpan.Zero).GetAwaiter().GetResult();
            Finished.TrySetResult(completed);
            return ActionExecutionResult.Success("action:drag", request.Kind, "Dragged.");
        }

        public void CancelInjectedInput()
        {
            _input.Cancel(() => new NoSuppression(), () => { });
            Frames.Release(100);
        }

        private sealed class NoSuppression : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class InjectedInputServer(
        UnixSocketBridgeServer server, string socketPath, DirectoryInfo directory) : IAsyncDisposable
    {
        public UnixSocketBridgeServer Server { get; } = server;

        public static async Task<InjectedInputServer> StartAsync(
            DraggingActionHandler input, IRuntimeSceneProvider? scene = null)
        {
            var scaffold = BridgeRuntimeBootstrap.CreateScaffold();
            var host = new HostedBridgeHost("ipc", false, "starting");
            var runtime = BridgeRuntime.Create(new BridgeRuntimeOptions
            {
                StateExtractor = scaffold.StateExtractor,
                ActionHandler = new Sts2BridgeActionHandler(input, scaffold.ActionHandler),
                LogStream = scaffold.LogStream,
                PerspectiveProvider = scaffold.PerspectiveProvider,
                RuntimeSceneProvider = scene,
                BridgeHost = host,
            });
            // Not under TMPDIR: a unix socket path has to fit in 108 bytes.
            var directory = Directory.CreateDirectory($"/tmp/s{Guid.NewGuid().ToString("N")[..12]}");
            UnixSocketBridgeServer? server = null;
            try
            {
                var socketPath = Path.Combine(directory.FullName, "b");
                server = new UnixSocketBridgeServer(runtime, host, socketPath);
                await server.StartAsync();
                return new InjectedInputServer(server, socketPath, directory);
            }
            catch
            {
                if (server is not null) await server.DisposeAsync();
                directory.Delete(recursive: true);
                throw;
            }
        }

        public Task<NetworkStream> SendDragAsync()
            => SendAsync(3, new ActionRequest { RequestId = "drag", MouseDrag = new MouseDragAction { ToX = 10, ToY = 10 } });

        public async Task<T> CallAsync<T>(ushort method, IMessage request, MessageParser<T> parser)
            where T : IMessage<T>
        {
            await using var stream = await SendAsync(method, request);
            var header = new byte[12];
            await stream.ReadExactlyAsync(header);
            var response = new byte[BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8))];
            await stream.ReadExactlyAsync(response);
            return parser.ParseFrom(response);
        }

        private async Task<NetworkStream> SendAsync(ushort method, IMessage request)
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath));
            var stream = new NetworkStream(socket, ownsSocket: true);
            var payload = request.ToByteArray();
            var header = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(header, 0x4c545053);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), method);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), checked((uint)payload.Length));
            await stream.WriteAsync(header);
            await stream.WriteAsync(payload);
            await stream.FlushAsync();
            return stream;
        }

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            directory.Delete(recursive: true);
        }
    }
}
