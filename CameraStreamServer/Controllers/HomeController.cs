using System.Diagnostics;
using CameraStreamServer.Models;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using RaspCameraLibrary.Settings.Codecs;
using RaspCameraLibrary.Settings.Enumerations;
using RaspCameraLibrary.Streaming;

namespace CameraStreamServer.Controllers;

public class HomeController : Controller
{
    private readonly ILogger<HomeController> _logger;

    public HomeController(ILogger<HomeController> logger)
    {
        _logger = logger;
    }

    public IActionResult Index() => View();

    public IActionResult Privacy() => View();

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error()
        => View(new ErrorViewModel
        {
            RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier
        });

    /// <summary>
    /// MJPEG multipart stream endpoint for &lt;img src="..."&gt; / players.
    /// </summary>
    [HttpGet]
    public async Task Stream(CancellationToken cancellationToken)
    {
        var bufferingFeature = HttpContext.Features.Get<IHttpResponseBodyFeature>();
        bufferingFeature?.DisableBuffering();

        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = MjpegHttpWriter.ContentType;
        Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
        Response.Headers.Pragma = "no-cache";
        Response.Headers.Connection = "keep-alive";

        // Temporary hardcoded profile — advanced configurable endpoint comes later.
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
            Output = "/dev/stdout"
        };

        await using var source = new MjpegFrameSource();

        try
        {
            _logger.LogInformation("Starting MJPEG stream on camera {CameraId}", settings.Camera);
            await source.StartAsync(settings, cancellationToken);
            await source.WriteToHttpStreamAsync(Response.Body, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("MJPEG stream cancelled by client");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MJPEG stream failed");
        }
        finally
        {
            _logger.LogInformation("Stopped MJPEG stream");
        }
    }
}
