#if ENABLE_STS2_LIVE_HOST
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Spirectl.Sts2.Core.SceneInspection;
using Spirectl.Sts2.Live;
using Xunit;

namespace Spirectl.BridgeMod.Tests;

public sealed class Sts2RuntimeSceneWatcherLifecycleTests : IDisposable
{
    public Sts2RuntimeSceneWatcherLifecycleTests()
    {
        Sts2MainThreadDispatcher.ResetForTests();
        Sts2SceneAnimationCallbacks.ResetForTests();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleSuspendCannotDismantleAResubscribedGeneration(bool resumeOnAnotherThread)
    {
        var scheduled = new ConcurrentQueue<Action>();
        using var wake = new ManualResetEventSlim();
        Sts2GodotSynchronizationContext? context = null;
        context = new Sts2GodotSynchronizationContext(() =>
        {
            scheduled.Enqueue(context.Drain);
            wake.Set();
        });
        Sts2MainThreadDispatcher.Capture(context);
        var watcher = new Sts2RuntimeSceneWatcher();
        try
        {
            var first = watcher.Subscribe(_ => { });

            Assert.Equal(1, Sts2MainThreadDispatcher.MainThreadTickLeaseCount);
            Assert.NotNull(Sts2SceneAnimationCallbacks.HasOpenWindow);

            var oldCleanup = Task.Run(first.Dispose);
            Assert.True(wake.Wait(TimeSpan.FromSeconds(2)), "last-unsubscribe cleanup was queued");

            var resumed = watcher.Subscribe(_ => { });
            Assert.Equal(1, Sts2MainThreadDispatcher.MainThreadTickLeaseCount);
            while (scheduled.TryDequeue(out var drain))
            {
                drain();
            }
            await oldCleanup.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(1, Sts2MainThreadDispatcher.MainThreadTickLeaseCount);
            Assert.NotNull(Sts2SceneAnimationCallbacks.HasOpenWindow);

            if (resumeOnAnotherThread)
            {
                await new NewThreadAwaiter();
            }

            DisposeWhileDraining(resumed, scheduled, wake);
            Assert.Equal(0, Sts2MainThreadDispatcher.MainThreadTickLeaseCount);
            Assert.Null(Sts2SceneAnimationCallbacks.HasOpenWindow);
        }
        finally
        {
            DisposeWhileDraining(watcher, scheduled, wake);
        }
    }

    [Fact]
    public async Task LateSubscriberGetsFreshFullCaptureAndNoEarlierPartialOrFull()
    {
        Sts2MainThreadDispatcher.Capture(new SynchronizationContext());
        using var watcher = new Sts2RuntimeSceneWatcher();
        var firstEvents = new ConcurrentQueue<RuntimeSceneDelta>();
        var lateEvents = new ConcurrentQueue<RuntimeSceneDelta>();
        var latestEvents = new ConcurrentQueue<RuntimeSceneDelta>();
        using var first = watcher.Subscribe(firstEvents.Enqueue);

        var firstAdmission = watcher.AdmitCapture()!.Value;
        Assert.True(firstAdmission.NeedsFull);
        using var late = watcher.Subscribe(lateEvents.Enqueue); // joins after the first full was claimed
        var firstFull = Delta(full: true);
        Assert.True(watcher.TryAcceptCapture(firstAdmission, firstFull));
        await watcher.Dispatch(firstFull, firstAdmission);
        Assert.Single(firstEvents);
        Assert.Empty(lateEvents);

        var lateAdmission = watcher.AdmitCapture()!.Value;
        Assert.True(lateAdmission.NeedsFull); // the first full acknowledged only its captured request version
        var lateFull = Delta(full: true);
        Assert.True(watcher.TryAcceptCapture(lateAdmission, lateFull));
        await watcher.Dispatch(lateFull, lateAdmission);
        Assert.Single(lateEvents);
        Assert.True(lateEvents.Single().Full);

        var partialAdmission = watcher.AdmitCapture()!.Value;
        Assert.False(partialAdmission.NeedsFull);
        Assert.Same(lateAdmission.Subscribers, partialAdmission.Subscribers); // no per-capture array allocation
        using var latest = watcher.Subscribe(latestEvents.Enqueue); // joins after a partial was claimed
        var partial = Delta(full: false);
        Assert.True(watcher.TryAcceptCapture(partialAdmission, partial));
        await watcher.Dispatch(partial, partialAdmission);
        Assert.Empty(latestEvents);

        var latestAdmission = watcher.AdmitCapture()!.Value;
        Assert.True(latestAdmission.NeedsFull);
        var latestFull = Delta(full: true);
        Assert.True(watcher.TryAcceptCapture(latestAdmission, latestFull));
        await watcher.Dispatch(latestFull, latestAdmission);
        Assert.Single(latestEvents);
        Assert.True(latestEvents.Single().Full);
    }

    [Fact]
    public async Task DiscardedGenerationAndUnavailableRootKeepFullRequestPending()
    {
        Sts2MainThreadDispatcher.Capture(new SynchronizationContext());
        using var watcher = new Sts2RuntimeSceneWatcher();
        var resumedEvents = new ConcurrentQueue<RuntimeSceneDelta>();
        var first = watcher.Subscribe(_ => { });
        var oldAdmission = watcher.AdmitCapture()!.Value;
        Assert.True(oldAdmission.NeedsFull);

        first.Dispose();
        using var resumed = watcher.Subscribe(resumedEvents.Enqueue);
        Assert.False(watcher.TryAcceptCapture(oldAdmission, Delta(full: true)));

        var unavailableRootAdmission = watcher.AdmitCapture()!.Value;
        Assert.True(unavailableRootAdmission.NeedsFull);
        Assert.True(watcher.TryAcceptCapture(unavailableRootAdmission, delta: null));

        var freshAdmission = watcher.AdmitCapture()!.Value;
        Assert.True(freshAdmission.NeedsFull);
        var freshFull = Delta(full: true);
        Assert.True(watcher.TryAcceptCapture(freshAdmission, freshFull));
        await watcher.Dispatch(freshFull, freshAdmission);
        Assert.Single(resumedEvents);
        Assert.True(resumedEvents.Single().Full);
    }

    [Fact]
    public async Task UnsubscribedEntryIsSkippedAfterAcceptanceBeforeAsyncDispatch()
    {
        Sts2MainThreadDispatcher.Capture(new SynchronizationContext());
        using var watcher = new Sts2RuntimeSceneWatcher();
        var departedEvents = new ConcurrentQueue<RuntimeSceneDelta>();
        var continuingEvents = new ConcurrentQueue<RuntimeSceneDelta>();
        var newcomerEvents = new ConcurrentQueue<RuntimeSceneDelta>();
        var departed = watcher.Subscribe(departedEvents.Enqueue);
        using var continuing = watcher.Subscribe(continuingEvents.Enqueue);

        var admission = watcher.AdmitCapture()!.Value;
        var full = Delta(full: true);
        Assert.True(watcher.TryAcceptCapture(admission, full));
        departed.Dispose();
        using var newcomer = watcher.Subscribe(newcomerEvents.Enqueue);
        await watcher.Dispatch(full, admission);

        Assert.Empty(departedEvents);
        Assert.Single(continuingEvents);
        Assert.Empty(newcomerEvents);
        Assert.True(watcher.AdmitCapture()!.Value.NeedsFull);
    }

    [Fact]
    public async Task DispatchPreservesCaptureOrderWhenFirstCallbackIsBlocked()
    {
        Sts2MainThreadDispatcher.Capture(new SynchronizationContext());
        using var watcher = new Sts2RuntimeSceneWatcher();
        using var releaseFirst = new ManualResetEventSlim();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new ConcurrentQueue<RuntimeSceneDelta>();
        var firstDelta = Delta(full: true);
        var secondDelta = Delta(full: false);
        var firstTimedOut = false;
        using var subscription = watcher.Subscribe(delta =>
        {
            if (ReferenceEquals(delta, firstDelta))
            {
                firstEntered.SetResult();
                firstTimedOut = !releaseFirst.Wait(TimeSpan.FromSeconds(5));
            }
            applied.Enqueue(delta);
        });
        var admission = watcher.AdmitCapture()!.Value;
        Assert.True(watcher.TryAcceptCapture(admission, firstDelta));
        var first = watcher.Dispatch(firstDelta, admission);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(watcher.TryAcceptCapture(admission, secondDelta));
        var second = watcher.Dispatch(secondDelta, admission);

        try
        {
            // A later pool worker would finish here with the former independent Task.Run dispatch.
            var completed = await Task.WhenAny(second, Task.Delay(500));
            Assert.NotSame(second, completed);
            Assert.Empty(applied);
        }
        finally
        {
            releaseFirst.Set();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2));
        }

        Assert.False(firstTimedOut);
        Assert.Equal(new[] { firstDelta, secondDelta }, applied.ToArray());
    }

    [Fact]
    public async Task CallbackFailureDoesNotSkipOtherSubscribersOrLaterDeltas()
    {
        Sts2MainThreadDispatcher.Capture(new SynchronizationContext());
        using var watcher = new Sts2RuntimeSceneWatcher();
        var received = new ConcurrentQueue<RuntimeSceneDelta>();
        var failures = 0;
        using var failing = watcher.Subscribe(_ =>
        {
            Interlocked.Increment(ref failures);
            throw new InvalidOperationException("subscriber failed");
        });
        using var continuing = watcher.Subscribe(received.Enqueue);
        var admission = watcher.AdmitCapture()!.Value;
        var firstDelta = Delta(full: true);
        var secondDelta = Delta(full: false);

        var first = watcher.Dispatch(firstDelta, admission);
        var second = watcher.Dispatch(secondDelta, admission);
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(2, failures);
        Assert.Equal(new[] { firstDelta, secondDelta }, received.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedDispatchSkipsDeactivatedSubscribers(bool disposeWatcher)
    {
        Sts2MainThreadDispatcher.Capture(new SynchronizationContext());
        using var watcher = new Sts2RuntimeSceneWatcher();
        using var releaseFirst = new ManualResetEventSlim();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new ConcurrentQueue<RuntimeSceneDelta>();
        var newcomerEvents = new ConcurrentQueue<RuntimeSceneDelta>();
        var firstDelta = Delta(full: true);
        using var blocking = watcher.Subscribe(delta =>
        {
            if (!ReferenceEquals(delta, firstDelta)) return;
            firstEntered.SetResult();
            releaseFirst.Wait(TimeSpan.FromSeconds(5));
        });
        using var departed = watcher.Subscribe(received.Enqueue);
        var admission = watcher.AdmitCapture()!.Value;
        var first = watcher.Dispatch(firstDelta, admission);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = watcher.Dispatch(Delta(full: false), admission);
        IDisposable? newcomer = null;

        try
        {
            if (disposeWatcher)
            {
                watcher.Dispose();
            }
            else
            {
                departed.Dispose();
                newcomer = watcher.Subscribe(newcomerEvents.Enqueue);
                Assert.True(watcher.AdmitCapture()!.Value.NeedsFull);
            }
        }
        finally
        {
            releaseFirst.Set();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2));
            newcomer?.Dispose();
        }

        Assert.Empty(received);
        Assert.Empty(newcomerEvents);
    }

    // Unsubscribe and watcher disposal block until their teardown runs on the captured thread. The fake context has no
    // main loop and an await can leave the test on another thread, so dispose aside and drain the context here.
    private static void DisposeWhileDraining(
        IDisposable disposable,
        ConcurrentQueue<Action> scheduled,
        ManualResetEventSlim wake)
    {
        var disposal = Task.Run(disposable.Dispose);
        WaitHandle[] progress = [wake.WaitHandle, ((IAsyncResult)disposal).AsyncWaitHandle];
        while (!disposal.IsCompleted)
        {
            Assert.NotEqual(WaitHandle.WaitTimeout, WaitHandle.WaitAny(progress, TimeSpan.FromSeconds(2)));
            wake.Reset();
            while (scheduled.TryDequeue(out var drain))
            {
                drain();
            }
        }

        disposal.GetAwaiter().GetResult();
    }

    // Resumes the awaiting test on a thread of its own, which is never the captured one.
    private readonly struct NewThreadAwaiter : INotifyCompletion
    {
        public bool IsCompleted => false;

        public NewThreadAwaiter GetAwaiter() => this;

        public void GetResult() { }

        public void OnCompleted(Action continuation) => new Thread(() => continuation()) { IsBackground = true }.Start();
    }

    private static RuntimeSceneDelta Delta(bool full)
        => new(full, "test", "screen:test", [], [], full ? Array.Empty<string>() : null);

    public void Dispose()
    {
        Sts2SceneAnimationCallbacks.ResetForTests();
        Sts2MainThreadDispatcher.ResetForTests();
    }
}
#endif
