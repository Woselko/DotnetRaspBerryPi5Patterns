using System.Diagnostics;
using CameraStreamServer.Models;
using CameraStreamServer.Streaming;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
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

    public IActionResult Privacy() => View();

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error()
        => View(new ErrorViewModel
        {
            RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier
        });

    /// <summary>
    /// MJPEG multipart stream. New connections replace previous viewers.
    /// </summary>
    [HttpGet]
    public async Task Stream()
    {
        var cancellationToken = HttpContext.RequestAborted;

        var bufferingFeature = HttpContext.Features.Get<IHttpResponseBodyFeature>();
        bufferingFeature?.DisableBuffering();

        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = MjpegHttpWriter.ContentType;
        Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
        Response.Headers.Pragma = "no-cache";
        Response.Headers.Connection = "close";

        try
        {
            await _streamHub.WriteToHttpAsync(Response.Body, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("MJPEG client request aborted");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MJPEG stream failed");
        }
    }

    /// <summary>
    /// Called via navigator.sendBeacon when leaving the page.
    /// </summary>
    [HttpPost]
    [IgnoreAntiforgeryToken]
    public IActionResult Hangup()
    {
        _streamHub.HangupAll("browser leave/refresh beacon");
        return Ok();
    }
}
