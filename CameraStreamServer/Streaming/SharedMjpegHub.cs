using System.Collections.Concurrent;
using System.Threading.Channels;
using RaspCameraLibrary.Settings.Codecs;
using RaspCameraLibrary.Settings.Enumerations;
using RaspCameraLibrary.Streaming;

namespace CameraStreamServer.Streaming;

/// <summary>
/// Keeps a single rpicam-vid process alive while viewers are connected,
/// with a short idle grace period so page refresh does not reopen the device.
/// Stops the camera when nobody is watching.
/// </summary>
public sealed class SharedMjpegHub : IHostedService, IAsyncDisposable
{
    /// <summary>
    /// Keep camera warm briefly after the last viewer disconnects (page refresh).
    /// </summary>
    private static readonly TimeSpan IdleStopDelay = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Drop a viewer if writing a frame blocks too long (dead TCP / zombie img request).
    /// </summary>
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(3);

    private readonly ILogger<SharedMjpegHub> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, Channel<byte[]>> _subscribers = new();

    private MjpegFrameSource? _source;
    private CancellationTokenSource? _runCts;
    private CancellationTokenSource? _idleCts;
    private Task? _broadcastTask;
    private bool _disposed;

    public SharedMjpegHub(ILogger<SharedMjpegHub> logger)
    {
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
        => await DisposeAsync().ConfigureAwait(false);

    /// <summary>
    /// Subscribe current HTTP response to the shared camera stream.
    /// </summary>
    public async Task WriteToHttpAsync(Stream responseBody, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        CancelIdleStop();
        await EnsureStartedAsync().ConfigureAwait(false);

        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(2)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        if (!_subscribers.TryAdd(id, channel))
        {
            throw new InvalidOperationException("Failed to register MJPEG subscriber.");
        }

        // Unblock ReadAllAsync immediately when the HTTP request is aborted (refresh / leave page).
        using var abortRegistration = cancellationToken.Register(() => channel.Writer.TryComplete());

        _logger.LogInformation("MJPEG viewer connected ({Count} active)", _subscribers.Count);

        try
        {
            await foreach (var frame in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    writeCts.CancelAfter(WriteTimeout);
                    await MjpegHttpWriter.WriteFrameAsync(responseBody, frame, writeCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (
                    ex is OperationCanceledException
                        or IOException
                        or ObjectDisposedException
                        or InvalidOperationException)
                {
                    _logger.LogDebug(ex, "MJPEG viewer {ViewerId} write ended", id);
                    break;
                }
            }
        }
        finally
        {
            _subscribers.TryRemove(id, out _);
            channel.Writer.TryComplete();
            _logger.LogInformation("MJPEG viewer disconnected ({Count} active)", _subscribers.Count);

            if (_subscribers.IsEmpty)
            {
                ScheduleIdleStop();
            }
        }
    }

    private void CancelIdleStop()
    {
        var idle = Interlocked.Exchange(ref _idleCts, null);
        if (idle is null)
        {
            return;
        }

        try
        {
            idle.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        idle.Dispose();
    }

    private void ScheduleIdleStop()
    {
        CancelIdleStop();

        var idleCts = new CancellationTokenSource();
        if (Interlocked.CompareExchange(ref _idleCts, idleCts, null) is not null)
        {
            idleCts.Dispose();
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(IdleStopDelay, idleCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (!_subscribers.IsEmpty || _disposed)
            {
                return;
            }

            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!_subscribers.IsEmpty || _disposed)
                {
                    return;
                }

                _logger.LogInformation(
                    "No MJPEG viewers for {IdleSeconds}s — stopping camera",
                    IdleStopDelay.TotalSeconds);
                await StopInternalAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }, CancellationToken.None);
    }

    private async Task EnsureStartedAsync()
    {
        if (_source is { IsRunning: true })
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_source is { IsRunning: true })
            {
                return;
            }

            await StopInternalAsync().ConfigureAwait(false);

            var settings = new Mjpeg
            {
                Camera = 0,
                Width = 1280,
                Height = 720,
                Timeout = 0,
                Flush = true,
                HFlip = true,
                VFlip = true,
                Framerate = 10,
                WhiteBalance = WhiteBalance.Incandescent,
                Output = "/dev/stdout",
                NoPreview = true
            };

            _runCts = new CancellationTokenSource();
            _source = new MjpegFrameSource();

            _logger.LogInformation("Starting shared MJPEG capture on camera {CameraId}", settings.Camera);
            await _source.StartAsync(settings, CancellationToken.None).ConfigureAwait(false);
            _broadcastTask = Task.Run(() => BroadcastLoopAsync(_runCts.Token), CancellationToken.None);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task BroadcastLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_source is null)
            {
                return;
            }

            await foreach (var frame in _source.ReadFramesAsync(cancellationToken).ConfigureAwait(false))
            {
                foreach (var subscriber in _subscribers.Values)
                {
                    subscriber.Writer.TryWrite(frame);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Shared MJPEG broadcast loop failed");
        }
    }

    private async Task StopInternalAsync()
    {
        if (_runCts is not null)
        {
            await _runCts.CancelAsync().ConfigureAwait(false);
        }

        if (_broadcastTask is not null)
        {
            try
            {
                await _broadcastTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (_source is not null)
        {
            await _source.DisposeAsync().ConfigureAwait(false);
            _source = null;
            _logger.LogInformation("Shared MJPEG camera process stopped");
        }

        _runCts?.Dispose();
        _runCts = null;
        _broadcastTask = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelIdleStop();

        foreach (var subscriber in _subscribers.Values)
        {
            subscriber.Writer.TryComplete();
        }
        _subscribers.Clear();

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopInternalAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }
}
