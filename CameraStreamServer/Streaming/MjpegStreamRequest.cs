using Wb = RaspCameraLibrary.Settings.Enumerations.WhiteBalance;

namespace CameraStreamServer.Streaming;

/// <summary>
/// Per-camera MJPEG capture parameters from the UI / query string.
/// </summary>
public sealed record MjpegStreamRequest(
    uint CameraId,
    uint Width = 1280,
    uint Height = 720,
    uint Framerate = 10,
    bool HFlip = true,
    bool VFlip = true,
    string WhiteBalanceMode = "incandescent")
{
    public static MjpegStreamRequest Default(uint cameraId = 0) => new(cameraId);

    public Wb ResolveWhiteBalance() => WhiteBalanceMode.ToLowerInvariant() switch
    {
        "auto" => Wb.Auto,
        "incandescent" => Wb.Incandescent,
        "tungsten" => Wb.Tungsten,
        "fluorescent" => Wb.Fluorescent,
        "indoor" => Wb.Indoor,
        "daylight" => Wb.Daylight,
        "cloudy" => Wb.Cloudy,
        "custom" => Wb.Custom,
        _ => Wb.Auto
    };
}
