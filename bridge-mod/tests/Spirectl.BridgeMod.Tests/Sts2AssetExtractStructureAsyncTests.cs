#if ENABLE_STS2_LIVE_HOST
using Spirectl.Sts2.Core.Artifacts;
using Spirectl.Sts2.Core.Logging;
using Spirectl.Sts2.Core.Protocol;
using Spirectl.Sts2.Live;
using Xunit;

namespace Spirectl.BridgeMod.Tests;

public sealed class Sts2AssetExtractStructureAsyncTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapturedThreadExtractSerializesInlineWithoutDispatcherContinuation(bool resourceDocument)
    {
        var request = Request();
        var provider = new Sts2AssetExtractProvider(new InMemoryLogStream());
        var probe = new SerializationThreadProbe();
        var completion = new TaskCompletionSource<(AssetExtractOperationResult Result, int ThreadId)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new Sts2GodotSynchronizationContext(() => { });
        var dispatcher = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(context);
                Sts2MainThreadDispatcher.Capture(context);
                var result = provider.Extract(request, offload =>
                    SerializeFixtureAsync(request, probe, resourceDocument, offload));
                completion.SetResult((result, Environment.CurrentManagedThreadId));
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        }) { IsBackground = true };
        dispatcher.Start();

        try
        {
            var (result, threadId) = await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(result.Error);
            Assert.Equal(threadId, probe.ThreadId);
            Assert.True(probe.WasOnDispatcher);
            Assert.Equal(ExpectedFixtureBytes(resourceDocument), result.Contents);
            Assert.Equal(0, context.QueueDepth);
        }
        finally
        {
            try
            {
                // If the regression returns, unblock its managed continuation for cleanup only.
                // Success above must complete without draining this queue.
                context.Drain();
                Assert.True(dispatcher.Join(TimeSpan.FromSeconds(5)));
            }
            finally
            {
                Sts2MainThreadDispatcher.ResetForTests();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerExtractSerializesSnapshotOnPool(bool resourceDocument)
    {
        using var dispatcher = new SingleDispatchThread();
        await dispatcher.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var request = Request();
        var provider = new Sts2AssetExtractProvider(new InMemoryLogStream());
        var probe = new SerializationThreadProbe();
        try
        {
            var result = await Task.Run(() => provider.Extract(request, offload =>
            {
                Assert.True(Sts2MainThreadDispatcher.DescribeStatus().IsOnCapturedThread);
                return SerializeFixtureAsync(request, probe, resourceDocument, offload);
            })).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Null(result.Error);
            Assert.False(probe.WasOnDispatcher);
            Assert.NotEqual(Sts2MainThreadDispatcher.DescribeStatus().CapturedThreadId, probe.ThreadId);
            Assert.Equal(ExpectedFixtureBytes(resourceDocument), result.Contents);
            Assert.Equal(0, dispatcher.Context.QueueDepth);
        }
        finally
        {
            Sts2MainThreadDispatcher.ResetForTests();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PoolSerializationFailurePreservesRuntimeFailure(bool resourceDocument)
    {
        var scene = SceneWithProperty(double.NaN);
        var resource = ResourceWithProperty(double.NaN);
        var expected = Assert.Throws<ArgumentException>(() =>
        {
            if (resourceDocument)
                Sts2GodotSceneStateEncoding.Serialize(resource);
            else
                Sts2GodotSceneStateEncoding.Serialize(scene);
        });
        using var dispatcher = new SingleDispatchThread();
        await dispatcher.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var request = Request();
        var provider = new Sts2AssetExtractProvider(new InMemoryLogStream());
        try
        {
            var result = await Task.Run(() => provider.Extract(request, async offload =>
            {
                Assert.True(Sts2MainThreadDispatcher.DescribeStatus().IsOnCapturedThread);
                var bytes = resourceDocument
                    ? await Sts2GodotSceneStateEncoding.SerializeAsync(resource, offload).ConfigureAwait(false)
                    : await Sts2GodotSceneStateEncoding.SerializeAsync(scene, offload).ConfigureAwait(false);
                return Success(request, bytes);
            })).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.NotNull(result.Error);
            Assert.Equal(AssetExtractFailureCode.RuntimeFailure, result.Error.Code);
            Assert.Equal("failed to extract a live asset from the running bridge host.", result.Error.Message);
            Assert.Contains(result.Error.Details, detail => detail.Field == "exception"
                && detail.Value == expected.GetType().Name && detail.Note == expected.Message);
            Assert.Contains(result.Error.Details, detail => detail.Field == "live_host"
                && detail.Value == "main-thread-extract-failed");
            Assert.Equal(DataSourceKind.Live, result.Source);
            Assert.Equal(request.RequestId, result.RequestId);
            Assert.Empty(result.Contents);
            Assert.Equal(0, dispatcher.Context.QueueDepth);
        }
        finally
        {
            Sts2MainThreadDispatcher.ResetForTests();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotCompletesAfterShutdownAndCallerCancellation(bool resourceDocument)
    {
        using var release = new ManualResetEventSlim();
        var probe = new BlockingValue(release);
        using var dispatcher = new SingleDispatchThread();
        await dispatcher.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var request = Request();
        var provider = new Sts2AssetExtractProvider(new InMemoryLogStream());
        var extraction = Task.Run(() => provider.Extract(request, async offload =>
        {
            Assert.True(Sts2MainThreadDispatcher.DescribeStatus().IsOnCapturedThread);
            var bytes = resourceDocument
                ? await Sts2GodotSceneStateEncoding.SerializeAsync(ResourceWithProperty(probe), offload).ConfigureAwait(false)
                : await Sts2GodotSceneStateEncoding.SerializeAsync(SceneWithProperty(probe), offload).ConfigureAwait(false);
            return Success(request, bytes);
        }));
        try
        {
            await probe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // The dispatcher has returned from the async delegate and shut down, while
            // serialization is still in flight. No further drain is available.
            await dispatcher.Closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(extraction.IsCompleted);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                extraction.WaitAsync(cancellation.Token));
            release.Set();

            var result = await extraction.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(result.Error);
            Assert.NotEmpty(result.Contents);
            Assert.Equal(0, dispatcher.Context.QueueDepth);
        }
        finally
        {
            release.Set();
            try
            {
                await extraction.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                Sts2MainThreadDispatcher.ResetForTests();
            }
        }
    }

    private static async Task<AssetExtractOperationResult> SerializeFixtureAsync(
        AssetExtractRequestSnapshot request,
        object value,
        bool resourceDocument,
        bool offload)
    {
        var bytes = resourceDocument
            ? await Sts2GodotSceneStateEncoding.SerializeAsync(ResourceWithProperty(value), offload).ConfigureAwait(false)
            : await Sts2GodotSceneStateEncoding.SerializeAsync(SceneWithProperty(value), offload).ConfigureAwait(false);
        return Success(request, bytes);
    }

    private static byte[] ExpectedFixtureBytes(bool resourceDocument)
    {
        var value = new Dictionary<string, object?> { ["value"] = 42 };
        return resourceDocument
            ? Sts2GodotSceneStateEncoding.Serialize(ResourceWithProperty(value))
            : Sts2GodotSceneStateEncoding.Serialize(SceneWithProperty(value));
    }

    private sealed class SerializationThreadProbe
    {
        internal int ThreadId;
        internal bool WasOnDispatcher;

        public int Value
        {
            get
            {
                ThreadId = Environment.CurrentManagedThreadId;
                WasOnDispatcher = Sts2MainThreadDispatcher.DescribeStatus().IsOnCapturedThread;
                return 42;
            }
        }
    }

    private static AssetExtractRequestSnapshot Request()
        => new("structure-test", "resources", "res://test.tscn", "res://test.tscn", "json",
            Timeout: TimeSpan.FromSeconds(5));

    private static AssetExtractOperationResult Success(AssetExtractRequestSnapshot request, byte[] bytes)
        => AssetExtractOperationResult.SuccessRaw(request.RequestId, DataSourceKind.Live, false,
            "json", "application/json", bytes, Sts2GodotSceneStateEncoding.RenderMode, []);

    private static GodotResourceDto ResourceWithProperty(object value)
        => new("resource", "Resource", null, [], [],
            new Dictionary<string, object?> { ["value"] = value }, []);

    private static GodotSceneStateDto SceneWithProperty(object value)
        => new("scene",
            [new(0, 0, "Root", "Node", null, null, null, null, [], [new("value", value)])],
            [], [], [], [], "res://test.tscn", []);

    private sealed class BlockingValue(ManualResetEventSlim release)
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Value
        {
            get
            {
                Entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("The test did not release serialization.");
                return 42;
            }
        }
    }

    private sealed class SingleDispatchThread : IDisposable
    {
        private readonly ManualResetEventSlim _posted = new();
        private readonly Sts2MainThreadShutdownGate _shutdown = new();
        private readonly Thread _thread;
        internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Sts2GodotSynchronizationContext Context { get; }

        internal SingleDispatchThread()
        {
            Context = new Sts2GodotSynchronizationContext(() => _shutdown.Run(_posted.Set));
            _thread = new Thread(() =>
            {
                try
                {
                    SynchronizationContext.SetSynchronizationContext(Context);
                    Sts2MainThreadDispatcher.Capture(Context);
                    Ready.SetResult();
                    if (!_posted.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException("No extract was dispatched.");
                    Context.Drain();
                    _shutdown.Close();
                    Closed.SetResult();
                }
                catch (Exception ex)
                {
                    Ready.TrySetException(ex);
                    Closed.TrySetException(ex);
                }
            });
            _thread.Start();
        }

        public void Dispose()
        {
            _posted.Set();
            _thread.Join();
            _posted.Dispose();
        }
    }
}
#endif
