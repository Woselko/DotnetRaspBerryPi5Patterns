using System.Collections.Concurrent;
using System.Threading.Channels;
using RaspCameraLibrary.Settings.Codecs;
using RaspCameraLibrary.Settings.Enumerations;
using RaspCameraLibrary.Streaming;

namespace CameraStreamServer.Streaming;

/// <summary>
/// Keeps a single rpicam-vid process alive and fans frames out to HTTP clients.
/// Prevents "Device or resource busy" when the browser refreshes the page.
/// </summary>
public sealed class SharedMjpegHub : IHostedService, IAsyncDisposable
{
    private readonly ILogger<SharedMjpegHub> _logger;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, Channel<byte[]>> _subscribers = new();

    private MjpegFrameSource? _source;
    private CancellationTokenSource? _runCts;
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
        await EnsureStartedAsync().ConfigureAwait(false);

        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        if (!_subscribers.TryAdd(id, channel))
        {
            throw new InvalidOperationException("Failed to register MJPEG subscriber.");
        }

        _logger.LogDebug("MJPEG subscriber {SubscriberId} connected ({Count} total)", id, _subscribers.Count);

        try
        {
            await foreach (var frame in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await MjpegHttpWriter.WriteFrameAsync(responseBody, frame, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _subscribers.TryRemove(id, out _);
            channel.Writer.TryComplete();
            _logger.LogDebug("MJPEG subscriber {SubscriberId} disconnected ({Count} remaining)", id, _subscribers.Count);
        }
    }

    private async Task EnsureStartedAsync()
    {
        if (_source is { IsRunning: true })
        {
            return;
        }

        await _startLock.WaitAsync().ConfigureAwait(false);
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
            // Do NOT link to HTTP request tokens — camera must survive page refreshes.
            await _source.StartAsync(settings, CancellationToken.None).ConfigureAwait(false);
            _broadcastTask = Task.Run(() => BroadcastLoopAsync(_runCts.Token), CancellationToken.None);
        }
        finally
        {
            _startLock.Release();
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

        foreach (var subscriber in _subscribers.Values)
        {
            subscriber.Writer.TryComplete();
        }
        _subscribers.Clear();

        await _startLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopInternalAsync().ConfigureAwait(false);
        }
        finally
        {
            _startLock.Release();
            _startLock.Dispose();
        }
    }
}
