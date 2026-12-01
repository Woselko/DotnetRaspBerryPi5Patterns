using System.Collections.Concurrent;
using System.Threading.Channels;
using RaspCameraLibrary.Settings.Codecs;
using RaspCameraLibrary.Streaming;

namespace CameraStreamServer.Streaming;

/// <summary>
/// Per-camera shared rpicam-vid processes with fan-out to HTTP clients.
/// Each camera id has its own process, viewers, and idle shutdown.
/// </summary>
public sealed class SharedMjpegHub : IHostedService, IAsyncDisposable
{
    private static readonly TimeSpan IdleStopDelay = TimeSpan.FromSeconds(3);

    private readonly ILogger<SharedMjpegHub> _logger;
    private readonly ConcurrentDictionary<uint, CameraSlot> _slots = new();
    private bool _disposed;

    public SharedMjpegHub(ILogger<SharedMjpegHub> logger)
    {
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
        => await DisposeAsync().ConfigureAwait(false);

    public void Hangup(uint cameraId, string reason = "client hangup")
    {
        if (_slots.TryGetValue(cameraId, out var slot))
        {
            slot.Hangup(reason);
        }
    }

    public void HangupAll(string reason = "client hangup")
    {
        foreach (var slot in _slots.Values)
        {
            slot.Hangup(reason);
        }
    }

    public Task WriteToHttpAsync(
        Stream responseBody,
        MjpegStreamRequest request,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);

        var slot = _slots.GetOrAdd(
            request.CameraId,
            id => new CameraSlot(id, _logger));

        return slot.WriteToHttpAsync(responseBody, request, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        HangupAll("app shutdown");

        foreach (var slot in _slots.Values)
        {
            await slot.DisposeAsync().ConfigureAwait(false);
        }

        _slots.Clear();
    }

    private sealed class CameraSlot : IAsyncDisposable
    {
        private readonly uint _cameraId;
        private readonly ILogger _logger;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly ConcurrentDictionary<Guid, Viewer> _viewers = new();

        private MjpegFrameSource? _source;
        private MjpegStreamRequest? _activeRequest;
        private CancellationTokenSource? _runCts;
        private CancellationTokenSource? _idleCts;
        private Task? _broadcastTask;
        private bool _disposed;

        public CameraSlot(uint cameraId, ILogger logger)
        {
            _cameraId = cameraId;
            _logger = logger;
        }

        public void Hangup(string reason)
        {
            var kicked = KickAllViewers(reason);
            if (kicked > 0 || _viewers.IsEmpty)
            {
                ScheduleIdleStop();
            }
        }

        public async Task WriteToHttpAsync(
            Stream responseBody,
            MjpegStreamRequest request,
            CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            CancelIdleStop();
            await EnsureStartedAsync(request).ConfigureAwait(false);

            KickAllViewers("replaced by new viewer");

            var id = Guid.NewGuid();
            var viewer = new Viewer();
            if (!_viewers.TryAdd(id, viewer))
            {
                viewer.Dispose();
                throw new InvalidOperationException("Failed to register MJPEG viewer.");
            }

            CancelIdleStop();

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                viewer.KickCts.Token);
            using var abortRegistration = linkedCts.Token.Register(() => viewer.Frames.Writer.TryComplete());

            _logger.LogInformation(
                "Camera {CameraId}: viewer connected ({Count} active)",
                _cameraId,
                _viewers.Count);

            try
            {
                await foreach (var frame in viewer.Frames.Reader.ReadAllAsync(linkedCts.Token).ConfigureAwait(false))
                {
                    if (linkedCts.IsCancellationRequested)
                    {
                        break;
                    }

                    try
                    {
                        await MjpegHttpWriter.WriteFrameAsync(responseBody, frame, linkedCts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (
                        ex is OperationCanceledException
                            or IOException
                            or ObjectDisposedException
                            or InvalidOperationException)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _viewers.TryRemove(id, out _);
                viewer.Dispose();
                _logger.LogInformation(
                    "Camera {CameraId}: viewer disconnected ({Count} active)",
                    _cameraId,
                    _viewers.Count);

                if (_viewers.IsEmpty)
                {
                    ScheduleIdleStop();
                }
            }
        }

        private int KickAllViewers(string reason)
        {
            var count = 0;
            foreach (var pair in _viewers)
            {
                if (!_viewers.TryRemove(pair.Key, out var viewer))
                {
                    continue;
                }

                try
                {
                    viewer.KickCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                viewer.Frames.Writer.TryComplete();
                count++;
            }

            if (count > 0)
            {
                _logger.LogInformation(
                    "Camera {CameraId}: kicked {Count} viewer(s): {Reason}",
                    _cameraId,
                    count,
                    reason);
            }

            return count;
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

                if (!_viewers.IsEmpty || _disposed)
                {
                    return;
                }

                await _gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (!_viewers.IsEmpty || _disposed)
                    {
                        return;
                    }

                    _logger.LogInformation(
                        "Camera {CameraId}: no viewers for {IdleSeconds}s — stopping",
                        _cameraId,
                        IdleStopDelay.TotalSeconds);
                    await StopInternalAsync().ConfigureAwait(false);
                }
                finally
                {
                    _gate.Release();
                }
            }, CancellationToken.None);
        }

        private async Task EnsureStartedAsync(MjpegStreamRequest request)
        {
            if (_source is { IsRunning: true } && _activeRequest == request)
            {
                return;
            }

            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_source is { IsRunning: true } && _activeRequest == request)
                {
                    return;
                }

                // Parameter change while running → restart capture process.
                await StopInternalAsync().ConfigureAwait(false);

                var settings = new Mjpeg
                {
                    Camera = request.CameraId,
                    Width = request.Width,
                    Height = request.Height,
                    Timeout = 0,
                    Flush = true,
                    HFlip = request.HFlip,
                    VFlip = request.VFlip,
                    Framerate = request.Framerate,
                    WhiteBalance = request.ResolveWhiteBalance(),
                    Output = "/dev/stdout",
                    NoPreview = true
                };

                _runCts = new CancellationTokenSource();
                _source = new MjpegFrameSource();
                _activeRequest = request;

                _logger.LogInformation(
                    "Camera {CameraId}: starting MJPEG {Width}x{Height} @{Framerate}fps",
                    request.CameraId,
                    request.Width,
                    request.Height,
                    request.Framerate);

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
                    foreach (var viewer in _viewers.Values)
                    {
                        viewer.Frames.Writer.TryWrite(frame);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Camera {CameraId}: broadcast loop failed", _cameraId);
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
                _logger.LogInformation("Camera {CameraId}: capture process stopped", _cameraId);
            }

            _runCts?.Dispose();
            _runCts = null;
            _broadcastTask = null;
            _activeRequest = null;
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CancelIdleStop();
            KickAllViewers("slot dispose");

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

    private sealed class Viewer : IDisposable
    {
        public Channel<byte[]> Frames { get; } =
            System.Threading.Channels.Channel.CreateBounded<byte[]>(
                new BoundedChannelOptions(2)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                    SingleWriter = false
                });

        public CancellationTokenSource KickCts { get; } = new();

        public void Dispose()
        {
            Frames.Writer.TryComplete();
            KickCts.Dispose();
        }
    }
}
