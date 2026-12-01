using System.Diagnostics;
using RaspCameraLibrary.Settings;
using RaspCameraLibrary.Settings.Types;

namespace RaspCameraLibrary;

/// <summary>
/// rpicam-vid Wrapper
/// </summary>
public class VideoStream : Hello
{
    /// <summary>
    /// Camera CLI tool
    /// </summary>
    protected override CameraTool Tool => CameraTool.Vid;

    /// <summary>
    /// New frame received event
    /// </summary>
    public event Action<byte[]>? NewImageReceived;

    /// <summary>
    /// New Video info received event
    /// </summary>
    public event Action<string>? VideoInfoReceived;

    private static VideoStream Instance { get; } = new();

    /// <summary>
    /// Generate a ProcessStartInfo for rpicam-vid
    /// </summary>
    public static ProcessStartInfo CaptureStartInfo(VideoSettings settings) => Instance.StartInfo(settings);

    /// <summary>
    /// List cameras
    /// </summary>
    public static new async Task<List<Camera>?> ListCameras() => await Instance.List();

    /// <summary>
    /// Process owned by this instance (must not be static — multi-camera would fight over it).
    /// </summary>
    public Process? CaptureStreamProcess { get; private set; }

    /// <summary>
    /// Start frame reader from rpicam-vid stdout (MJPEG).
    /// </summary>
    public async Task StartFrameReaderAsync(
        ProcessStartInfo processStartInfo,
        CancellationToken cancellationToken = default,
        bool useShellExecute = false)
    {
        if (!processStartInfo.Arguments.Contains("--libav-format", StringComparison.Ordinal))
        {
            processStartInfo.Arguments += " --libav-format mjpeg";
        }

        processStartInfo.RedirectStandardOutput = true;
        processStartInfo.RedirectStandardError = true;
        processStartInfo.RedirectStandardInput = true;
        processStartInfo.UseShellExecute = false;
        processStartInfo.CreateNoWindow = true;

        var process = new Process { StartInfo = processStartInfo };
        CaptureStreamProcess = process;
        process.ErrorDataReceived += ProcessDataReceived;
        process.Start();
        process.BeginErrorReadLine();

        try
        {
            await using var frameOutputStream = process.StandardOutput.BaseStream;
            var readBuffer = new byte[64 * 1024];
            var pending = new List<byte>(readBuffer.Length * 2);

            while (!cancellationToken.IsCancellationRequested)
            {
                if (process.HasExited)
                {
                    break;
                }

                var length = await frameOutputStream
                    .ReadAsync(readBuffer.AsMemory(0, readBuffer.Length), cancellationToken)
                    .ConfigureAwait(false);

                if (length == 0)
                {
                    break;
                }

                pending.AddRange(readBuffer.AsSpan(0, length));
                var consumed = EmitCompleteJpegFrames(pending);
                if (consumed > 0)
                {
                    pending.RemoveRange(0, consumed);
                }

                // Guard against unbounded growth if stream is corrupt.
                if (pending.Count > 8 * 1024 * 1024)
                {
                    pending.Clear();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            process.ErrorDataReceived -= ProcessDataReceived;
            await StopProcessAsync(process).ConfigureAwait(false);

            if (ReferenceEquals(CaptureStreamProcess, process))
            {
                CaptureStreamProcess = null;
            }
        }
    }

    /// <summary>
    /// Start video process without reading frames.
    /// </summary>
    public Task StartVideoStream(
        ProcessStartInfo processStartInfo,
        CancellationToken cancellationToken = default,
        bool useShellExecute = false)
    {
        if (!processStartInfo.Arguments.Contains("--libav-format", StringComparison.Ordinal))
        {
            processStartInfo.Arguments += " --libav-format mjpeg";
        }

        processStartInfo.RedirectStandardOutput = true;
        processStartInfo.RedirectStandardError = true;
        processStartInfo.RedirectStandardInput = true;
        processStartInfo.UseShellExecute = false;
        processStartInfo.CreateNoWindow = true;

        var process = new Process { StartInfo = processStartInfo };
        CaptureStreamProcess = process;
        process.ErrorDataReceived += ProcessDataReceived;
        process.Start();
        process.BeginErrorReadLine();
        return Task.CompletedTask;
    }

    public Task StopVideoStream() => StopProcessAsync(CaptureStreamProcess);

    private static async Task StopProcessAsync(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (Exception)
        {
        }
    }

    private void ProcessDataReceived(object sender, DataReceivedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Data))
        {
            return;
        }

        // Avoid Console spam for every FPS line — it blocks and makes multi-cam choppy.
        VideoInfoReceived?.Invoke(e.Data);
    }

    /// <summary>
    /// Emit complete JPEG frames and return how many leading bytes can be discarded.
    /// Incomplete trailing bytes stay in <paramref name="buffer"/>.
    /// </summary>
    private int EmitCompleteJpegFrames(List<byte> buffer)
    {
        if (buffer.Count < 4)
        {
            return 0;
        }

        var data = buffer;
        var frameStart = -1;
        var consumed = 0;

        for (var i = 0; i < data.Count - 1; i++)
        {
            if (data[i] == 0xFF && data[i + 1] == 0xD8)
            {
                frameStart = i;
            }
            else if (frameStart >= 0 && data[i] == 0xFF && data[i + 1] == 0xD9)
            {
                var length = i - frameStart + 2;
                var frame = new byte[length];
                data.CopyTo(frameStart, frame, 0, length);
                NewImageReceived?.Invoke(frame);
                consumed = i + 2;
                frameStart = -1;
                i++; // skip EOI second byte
            }
        }

        return consumed;
    }

    public void SendExtractedJPEGFrames(byte[] videoBytes)
    {
        var buffer = new List<byte>(videoBytes);
        EmitCompleteJpegFrames(buffer);
    }

    public List<byte[]> ExtractJPEGFrames(byte[] videoBytes)
    {
        var frames = new List<byte[]>();
        var data = videoBytes;
        var frameStart = -1;

        for (var i = 0; i < data.Length - 1; i++)
        {
            if (data[i] == 0xFF && data[i + 1] == 0xD8)
            {
                frameStart = i;
            }
            else if (frameStart >= 0 && data[i] == 0xFF && data[i + 1] == 0xD9)
            {
                var length = i - frameStart + 2;
                var frame = new byte[length];
                Array.Copy(data, frameStart, frame, 0, length);
                frames.Add(frame);
                frameStart = -1;
                i++;
            }
        }

        return frames;
    }
}
