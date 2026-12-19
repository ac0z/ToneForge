namespace ToneForge.Audio;

/// <summary>Supplies one fixed-format block at a time to the software scheduler.</summary>
public interface IFullDuplexBlockSource
{
    void FillBlock(int blockIndex, Span<float> destination);
}

/// <summary>
/// Accelerated, software-only three-worker scheduler. The capture producer, DSP worker, and
/// render worker run on separate tasks; semaphores limit capture to the fixed queue capacity
/// and prohibit a cold-start render underrun. This does not schedule a physical audio clock.
/// On any worker failure, the gate mutes immediately, all workers join, and the control task
/// invokes renderer Stop. A failed session cannot restart itself.
/// </summary>
public sealed class FullDuplexVirtualSessionCoordinator
{
    private readonly FullDuplexAudioEngine _engine;
    private readonly IFullDuplexBlockSource _source;
    private int _started;
    private Exception? _firstFailure;

    public FullDuplexVirtualSessionCoordinator(FullDuplexAudioEngine engine,
        IFullDuplexBlockSource source)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _source = source ?? throw new ArgumentNullException(nameof(source));
    }

    public async Task<FullDuplexVirtualRunResult> RunAsync(int blocks,
        CancellationToken cancellationToken = default, bool paced = false,
        int initialRenderCushionBlocks = 2)
    {
        if (blocks < 1) throw new ArgumentOutOfRangeException(nameof(blocks));
        if (initialRenderCushionBlocks is < 0 or > 2)
            throw new ArgumentOutOfRangeException(nameof(initialRenderCushionBlocks));
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("A virtual coordinator can run only one session.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var slots = new SemaphoreSlim(_engine.QueueBlocks, _engine.QueueBlocks);
        using var captured = new SemaphoreSlim(0);
        using var processed = new SemaphoreSlim(0);
        // Record DSP readiness independently of the render worker's readiness semaphore.
        // A semaphore-only underrun count would always be zero even if a device had asked
        // for the block at its scheduled time before DSP finished it.
        long[] processedReadyTicks = paced ? new long[blocks] : Array.Empty<long>();
        bool engineStarted = false;
        long startTick = 0;
        double maxCaptureLatenessMs = 0, maxRenderLatenessMs = 0,
            maxProcessedReadyLatenessMs = 0;
        long lateCaptureBlocks = 0, lateRenderBlocks = 0,
            processedReadyAfterDeadlineBlocks = 0;
        int workerFaults = 0;
        string? firstWorkerFault = null;
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            _engine.StartVirtual();
            engineStarted = true;
            startTick = System.Diagnostics.Stopwatch.GetTimestamp();

            void Fail(string worker, Exception exception)
            {
                Interlocked.Increment(ref workerFaults);
                Interlocked.CompareExchange(ref firstWorkerFault, worker, null);
                Interlocked.CompareExchange(ref _firstFailure, exception, null);
                _engine.EmergencyMute();
                linked.Cancel();
            }

            Task captureWorker = Task.Run(async () =>
            {
                float[] buffer = new float[_engine.BlockSamples];
                try
                {
                    for (int i = 0; i < blocks; i++)
                    {
                        long due = 0;
                        if (paced)
                        {
                            due = DueTick(startTick, i);
                            await WaitUntilAsync(due, linked.Token).ConfigureAwait(false);
                        }
                        await slots.WaitAsync(linked.Token).ConfigureAwait(false);
                        if (paced)
                        {
                            // Include time spent blocked by the bounded queue. Measuring
                            // before slot acquisition would hide producer backpressure.
                            double late = LatenessMilliseconds(due);
                            maxCaptureLatenessMs = Math.Max(maxCaptureLatenessMs, late);
                            if (late > 1000.0 * _engine.BlockFrames / _engine.SampleRate)
                                lateCaptureBlocks++;
                        }
                        _source.FillBlock(i, buffer);
                        if (!_engine.SubmitCapture(buffer, checked((long)i * _engine.BlockFrames)))
                            throw new IOException("Capture worker stopped or its queue overflowed.");
                        captured.Release();
                    }
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
                catch (Exception ex) { Fail("capture", ex); }
            }, CancellationToken.None);

            Task dspWorker = Task.Run(async () =>
            {
                try
                {
                    for (int i = 0; i < blocks; i++)
                    {
                        await captured.WaitAsync(linked.Token).ConfigureAwait(false);
                        if (!_engine.ProcessNext(checked((long)i * _engine.BlockFrames)))
                            throw new IOException("DSP worker stopped or its queue overflowed.");
                        if (paced)
                            Volatile.Write(ref processedReadyTicks[i],
                                System.Diagnostics.Stopwatch.GetTimestamp());
                        processed.Release();
                    }
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
                catch (Exception ex) { Fail("dsp", ex); }
            }, CancellationToken.None);

            Task renderWorker = Task.Run(async () =>
            {
                try
                {
                    for (int i = 0; i < blocks; i++)
                    {
                        await processed.WaitAsync(linked.Token).ConfigureAwait(false);
                        if (paced)
                        {
                            // Software clock only: the readiness semaphore also prevents a
                            // cold-start underrun, even with zero scheduling cushion.
                            long due = DueTick(startTick, i + initialRenderCushionBlocks);
                            long ready = Volatile.Read(ref processedReadyTicks[i]);
                            if (ready > due)
                            {
                                processedReadyAfterDeadlineBlocks++;
                                maxProcessedReadyLatenessMs = Math.Max(maxProcessedReadyLatenessMs,
                                    1000.0 * (ready - due) / System.Diagnostics.Stopwatch.Frequency);
                            }
                            await WaitUntilAsync(due, linked.Token).ConfigureAwait(false);
                            double late = LatenessMilliseconds(due);
                            maxRenderLatenessMs = Math.Max(maxRenderLatenessMs, late);
                            if (late > 1000.0 * _engine.BlockFrames / _engine.SampleRate)
                                lateRenderBlocks++;
                        }
                        if (!_engine.RenderNext(checked((long)i * _engine.BlockFrames)))
                            throw new IOException("Safety gate or virtual renderer stopped.");
                        slots.Release();
                    }
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
                catch (Exception ex) { Fail("render", ex); }
            }, CancellationToken.None);

            await Task.WhenAll(captureWorker, dspWorker, renderWorker).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref _firstFailure, ex, null);
        }
        finally
        {
            _engine.EmergencyMute();
            if (engineStarted) _engine.StopQuiescent();
        }
        FullDuplexAudioSnapshot snapshot = _engine.Snapshot();
        return new FullDuplexVirtualRunResult
        {
            RequestedBlocks = blocks,
            RenderedBlocks = snapshot.RendererBlocks,
            Succeeded = _firstFailure is null && !cancellationToken.IsCancellationRequested &&
                        snapshot.RendererBlocks == blocks && snapshot.RendererFailures == 0,
            FailureReason = _firstFailure?.Message ??
                (cancellationToken.IsCancellationRequested ? "Session cancelled." :
                 snapshot.RendererBlocks == blocks ? null : "Session stopped before all blocks rendered."),
            WorkerFaults = workerFaults,
            FirstWorkerFault = firstWorkerFault,
            Snapshot = snapshot,
            Pacing = new FullDuplexPacingSnapshot
            {
                Mode = paced ? "software-wall-clock" : "accelerated",
                InitialRenderCushionBlocks = paced ? initialRenderCushionBlocks : 0,
                MaxCaptureLatenessMilliseconds = paced ? maxCaptureLatenessMs : null,
                MaxRenderLatenessMilliseconds = paced ? maxRenderLatenessMs : null,
                ProcessedReadyAfterScheduledRenderDeadlineCount = paced ?
                    processedReadyAfterDeadlineBlocks : null,
                MaxProcessedReadyLatenessMilliseconds = paced ?
                    maxProcessedReadyLatenessMs : null,
                CaptureOverOnePeriodCount = paced ? lateCaptureBlocks : null,
                RenderOverOnePeriodCount = paced ? lateRenderBlocks : null
            }
        };
    }

    private long DueTick(long startTick, int blockIndex) =>
        checked(startTick + (long)Math.Round((double)blockIndex * _engine.BlockFrames *
            System.Diagnostics.Stopwatch.Frequency / _engine.SampleRate));

    private static double LatenessMilliseconds(long dueTick) =>
        Math.Max(0, 1000.0 * (System.Diagnostics.Stopwatch.GetTimestamp() - dueTick) /
            System.Diagnostics.Stopwatch.Frequency);

    private static async Task WaitUntilAsync(long dueTick, CancellationToken cancellationToken)
    {
        while (true)
        {
            long remaining = dueTick - System.Diagnostics.Stopwatch.GetTimestamp();
            if (remaining <= 0) return;
            double milliseconds = 1000.0 * remaining / System.Diagnostics.Stopwatch.Frequency;
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, milliseconds - 0.5)),
                cancellationToken).ConfigureAwait(false);
        }
    }
}

public sealed record FullDuplexVirtualRunResult
{
    public int RequestedBlocks { get; init; }
    public long RenderedBlocks { get; init; }
    public bool Succeeded { get; init; }
    public string? FailureReason { get; init; }
    public int WorkerFaults { get; init; }
    public string? FirstWorkerFault { get; init; }
    public bool PhysicalOutputOpened => false;
    public FullDuplexAudioSnapshot Snapshot { get; init; } = new();
    public FullDuplexPacingSnapshot Pacing { get; init; } = new();
}

public sealed record FullDuplexPacingSnapshot
{
    public string Mode { get; init; } = "accelerated";
    public int InitialRenderCushionBlocks { get; init; }
    public double? MaxCaptureLatenessMilliseconds { get; init; }
    public double? MaxRenderLatenessMilliseconds { get; init; }
    public long? ProcessedReadyAfterScheduledRenderDeadlineCount { get; init; }
    public double? MaxProcessedReadyLatenessMilliseconds { get; init; }
    public long? CaptureOverOnePeriodCount { get; init; }
    public long? RenderOverOnePeriodCount { get; init; }
}
