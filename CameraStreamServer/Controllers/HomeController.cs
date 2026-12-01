using System.Diagnostics;
using CameraStreamServer.Models;
using CameraStreamServer.Streaming;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using RaspCameraLibrary;
using RaspCameraLibrary.Streaming;

namespace CameraStreamServer.Controllers;

public class HomeController : Controller
{
    private readonly ILogger<HomeController> _logger;
    private readonly SharedMjpegHub _streamHub;

    public HomeController(ILogger<HomeController> logger, SharedMjpegHub streamHub)
    {
        _logger = logger;
        _streamHub = streamHub;
    }

    public IActionResult Index() => View();

    public IActionResult Cameras() => View();

    public IActionResult Privacy() => View();

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error()
        => View(new ErrorViewModel
        {
            RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier
        });

    /// <summary>
    /// Detect connected cameras for the multi-camera UI.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> ApiCameras(CancellationToken cancellationToken)
    {
        try
        {
            var cameras = await CameraSelector.GetCamerasAsync(cancellationToken);
            var payload = cameras.Select(c => new
            {
                id = c.Id ?? 0,
                name = c.Name ?? $"Camera {c.Id}",
                width = c.Width,
                height = c.Height,
                path = c.Path,
                modes = c.Modes.Select(m => new
                {
                    name = m.Name,
                    width = m.Width,
                    height = m.Height,
                    fps = m.Fps
                })
            });

            return Json(payload);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list cameras");
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = ex.Message });
        }
    }

    /// <summary>
    /// MJPEG multipart stream. Query params configure capture.
    /// </summary>
    [HttpGet]
    public async Task Stream(
        uint camera = 0,
        uint width = 1280,
        uint height = 720,
        uint fps = 10,
        bool hflip = true,
        bool vflip = true,
        string wb = "incandescent")
    {
        var cancellationToken = HttpContext.RequestAborted;
        var request = new MjpegStreamRequest(camera, width, height, fps, hflip, vflip, wb);

        var bufferingFeature = HttpContext.Features.Get<IHttpResponseBodyFeature>();
        bufferingFeature?.DisableBuffering();

        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = MjpegHttpWriter.ContentType;
        Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
        Response.Headers.Pragma = "no-cache";
        Response.Headers.Connection = "close";

        try
        {
            await _streamHub.WriteToHttpAsync(Response.Body, request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("MJPEG client request aborted for camera {CameraId}", camera);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MJPEG stream failed for camera {CameraId}", camera);
        }
    }

    /// <summary>
    /// Called via navigator.sendBeacon when leaving the page or stopping a camera.
    /// </summary>
    [HttpPost]
    [IgnoreAntiforgeryToken]
    public IActionResult Hangup(uint? camera = null)
    {
        if (camera is null)
        {
            _streamHub.HangupAll("browser leave/refresh beacon");
        }
        else
        {
            _streamHub.Hangup(camera.Value, "browser stop/hangup");
        }

        return Ok();
    }
}
