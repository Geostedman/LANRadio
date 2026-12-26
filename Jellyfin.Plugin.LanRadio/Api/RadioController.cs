using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using Jellyfin.Plugin.LanRadio.Cast;
using Jellyfin.Plugin.LanRadio.Radio;
using MediaBrowser.Common.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.LanRadio.Api;

/// <summary>
/// Public (LAN-only by default) endpoints for the listener page and the live stream.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("Radio")]
public class RadioController : ControllerBase
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly StationManager _manager;
    private readonly INetworkManager _networkManager;
    private readonly CastManager _cast;

    /// <summary>
    /// Initializes a new instance of the <see cref="RadioController"/> class.
    /// </summary>
    /// <param name="manager">Station manager.</param>
    /// <param name="networkManager">Network manager.</param>
    /// <param name="cast">Cast manager.</param>
    public RadioController(StationManager manager, INetworkManager networkManager, CastManager cast)
    {
        _manager = manager;
        _networkManager = networkManager;
        _cast = cast;
    }

    /// <summary>Station list page.</summary>
    /// <returns>HTML.</returns>
    [HttpGet("")]
    public IActionResult Index()
    {
        if (!Allowed())
        {
            return Forbid403();
        }

        if (!Request.Path.Value!.EndsWith('/'))
        {
            return Redirect(Request.PathBase + Request.Path + "/");
        }

        return Page("index.html");
    }

    /// <summary>Station list as JSON.</summary>
    /// <returns>JSON.</returns>
    [HttpGet("list")]
    public IActionResult List()
    {
        if (!Allowed())
        {
            return Forbid403();
        }

        var list = _manager.All().Select(s => new { id = s.Config.Id, name = s.Config.Name, mode = s.Config.IsVideo ? "Video" : "Audio" });
        return Json(list);
    }

    /// <summary>What every station is playing, for Jellyfin's home page.</summary>
    /// <returns>JSON.</returns>
    [HttpGet("now")]
    public IActionResult Now()
    {
        if (!Allowed())
        {
            return Forbid403();
        }

        NoCache();
        return Json(_manager.All().Select(s => s.GetSummary()));
    }

    /// <summary>Script that shows the stations in Jellyfin's web interface.</summary>
    /// <returns>JavaScript.</returns>
    [HttpGet("home.js")]
    public IActionResult HomeScript() => Allowed() ? Page("home.js", contentType: "text/javascript; charset=utf-8") : Forbid403();

    /// <summary>Player page for a station.</summary>
    /// <param name="id">Station id.</param>
    /// <returns>HTML.</returns>
    [HttpGet("{id}")]
    public IActionResult Player([FromRoute] string id)
    {
        if (!Allowed())
        {
            return Forbid403();
        }

        var station = _manager.Get(id);
        if (station is null)
        {
            return NotFound("No such station.");
        }

        if (!Request.Path.Value!.EndsWith('/'))
        {
            return Redirect(Request.PathBase + Request.Path + "/");
        }

        return Page("player.html", station.Config.Name);
    }

    /// <summary>Home screen app description for the station list.</summary>
    /// <returns>Web app manifest.</returns>
    [HttpGet("app.webmanifest")]
    public IActionResult ListManifest() => Allowed() ? WebManifest("LAN Radio", "./", string.Empty) : Forbid403();

    /// <summary>Home screen app description for a station.</summary>
    /// <param name="id">Station id.</param>
    /// <returns>Web app manifest.</returns>
    [HttpGet("{id}/app.webmanifest")]
    public IActionResult StationManifest([FromRoute] string id)
    {
        if (!Allowed())
        {
            return Forbid403();
        }

        var station = _manager.Get(id);
        return station is null ? NotFound() : WebManifest(station.Config.Name, "../", "../");
    }

    /// <summary>App icon.</summary>
    /// <param name="size">Pixel size: 180, 192 or 512.</param>
    /// <returns>PNG.</returns>
    [HttpGet("icon-{size:int}.png")]
    public IActionResult Icon([FromRoute] int size)
    {
        if (!Allowed())
        {
            return Forbid403();
        }

        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"{typeof(Plugin).Namespace}.Web.icon-{size}.png");
        if (stream is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "public, max-age=86400";
        return File(stream, "image/png");
    }

    /// <summary>Live HLS playlist.</summary>
    /// <param name="id">Station id.</param>
    /// <param name="c">Client id.</param>
    /// <returns>m3u8.</returns>
    [HttpGet("{id}/live.m3u8")]
    public IActionResult Playlist([FromRoute] string id, [FromQuery] string? c, [FromQuery] int ahead = 0)
    {
        if (!Allowed())
        {
            return Forbid403();
        }

        var station = _manager.Get(id);
        if (station is null)
        {
            return NotFound();
        }

        station.Touch(ClientKey(c));
        NoCache();
        return Content(station.BuildPlaylist(ahead == 1), "application/vnd.apple.mpegurl");
    }

    /// <summary>A media segment.</summary>
    /// <param name="id">Station id.</param>
    /// <param name="file">Segment file name.</param>
    /// <returns>MPEG-TS.</returns>
    [HttpGet("{id}/seg/{file}")]
    public IActionResult Segment([FromRoute] string id, [FromRoute] string file)
    {
        if (!Allowed())
        {
            return Forbid403();
        }

        var path = _manager.Get(id)?.GetSegmentPath(file);
        if (path is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "public, max-age=300";
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return File(stream, "video/mp2t");
    }

    /// <summary>Station status (also counts as a listener heartbeat when c is given).</summary>
    /// <param name="id">Station id.</param>
    /// <param name="c">Client id.</param>
    /// <param name="listening">Whether this client is currently listening / wants to listen.</param>
    /// <returns>JSON.</returns>
    [HttpGet("{id}/status")]
    public IActionResult Status([FromRoute] string id, [FromQuery] string? c, [FromQuery] bool listening = false)
    {
        if (!Allowed())
        {
            return Forbid403();
        }

        var station = _manager.Get(id);
        if (station is null)
        {
            return NotFound();
        }

        if (listening)
        {
            station.Touch(ClientKey(c));
        }
        else if (!string.IsNullOrEmpty(c))
        {
            station.Leave(ClientKey(c));
        }

        NoCache();
        var config = StationManager.Configuration;
        return Json(new
        {
            station = station.GetStatus(),
            allowControls = config.AllowListenerControls,
            allowSleepTimer = config.AllowSleepTimer,
            allowCasting = config.AllowCasting,
            casting = _cast.CastingTo(station.Config.Id).Select(d => new { address = d.Address, name = d.Name }),
            hlsJsUrl = config.HlsJsUrl
        });
    }

    /// <summary>The station's queue (parts / tracks).</summary>
    /// <param name="id">Station id.</param>
    /// <returns>JSON.</returns>
    [HttpGet("{id}/queue")]
    public IActionResult Queue([FromRoute] string id)
    {
        if (!Allowed())
        {
            return Forbid403();
        }

        var station = _manager.Get(id);
        return station is null ? NotFound() : Json(station.GetQueue());
    }

    /// <summary>Chapter markers for an item in the station's queue.</summary>
    /// <param name="id">Station id.</param>
    /// <param name="itemId">Item id.</param>
    /// <returns>JSON.</returns>
    [HttpGet("{id}/chapters")]
    public IActionResult Chapters([FromRoute] string id, [FromQuery] Guid itemId)
    {
        if (!Allowed())
        {
            return Forbid403();
        }

        var entry = _manager.Get(id)?.FindEntry(itemId);
        if (entry is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "public, max-age=300";

        // Many video files name their chapters after the time they start at; a number says more.
        return Json(_manager.Chapters.Get(entry).Select((c, i) => new
        {
            name = string.IsNullOrWhiteSpace(c.Name) || System.Text.RegularExpressions.Regex.IsMatch(c.Name, @"^\d{1,2}:\d{2}:\d{2}([.,:]\d+)?$")
                ? "Chapter " + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : c.Name,
            start = Math.Round(c.Start, 2)
        }));
    }

    /// <summary>Station control: next, prev, back, forward, restart, seek.</summary>
    /// <param name="id">Station id.</param>
    /// <param name="command">Command.</param>
    /// <param name="index">For seek: 1-based queue index.</param>
    /// <param name="position">For seek: seconds into that item.</param>
    /// <returns>No content.</returns>
    [HttpPost("{id}/control/{command}")]
    public IActionResult Control([FromRoute] string id, [FromRoute] string command, [FromQuery] int? index, [FromQuery] double? position)
    {
        if (!Allowed())
        {
            return Forbid403();
        }

        if (!StationManager.Configuration.AllowListenerControls)
        {
            return StatusCode(StatusCodes.Status403Forbidden, "Listener controls are disabled.");
        }

        var station = _manager.Get(id);
        if (station is null)
        {
            return NotFound();
        }

        if (command is not ("next" or "prev" or "back" or "forward" or "restart" or "seek" or "pause" or "resume" or "undo" or "redo" or "sleeprewind"))
        {
            return BadRequest("Unknown command.");
        }

        if (command == "seek" && (position is null || double.IsNaN(position.Value) || position < 0))
        {
            return BadRequest("seek needs position (seconds).");
        }

        station.Enqueue(command, index, position);
        return NoContent();
    }

    /// <summary>Sets the sleep timer (pauses the station for everyone): minutes, or index + position (end of chapter); neither clears it.</summary>
    /// <param name="id">Station id.</param>
    /// <param name="minutes">Minutes from now.</param>
    /// <param name="index">1-based queue index.</param>
    /// <param name="position">Seconds into that item.</param>
    /// <returns>No content.</returns>
    [HttpPost("{id}/sleep")]
    public IActionResult Sleep([FromRoute] string id, [FromQuery] double? minutes, [FromQuery] int? index, [FromQuery] double? position)
    {
        if (!Allowed())
        {
            return Forbid403();
        }

        if (!StationManager.Configuration.AllowSleepTimer)
        {
            return StatusCode(StatusCodes.Status403Forbidden, "The sleep timer is disabled.");
        }

        var station = _manager.Get(id);
        if (station is null)
        {
            return NotFound();
        }

        if (minutes is { } m && (double.IsNaN(m) || m <= 0 || m > 24 * 60))
        {
            return BadRequest("minutes must be between 0 and 1440.");
        }

        station.SetSleep(minutes, index, position);
        return NoContent();
    }

    /// <summary>Lists the station's bookmarks.</summary>
    /// <param name="id">Station id.</param>
    /// <returns>JSON.</returns>
    [HttpGet("{id}/bookmarks")]
    public IActionResult Bookmarks([FromRoute] string id)
    {
        if (ControlCheck(id, out var station) is { } denied)
        {
            return denied;
        }

        NoCache();
        return Json(station!.GetBookmarks());
    }

    /// <summary>Bookmarks the place being heard now.</summary>
    /// <param name="id">Station id.</param>
    /// <param name="name">Name.</param>
    /// <returns>No content.</returns>
    [HttpPost("{id}/bookmarks")]
    public IActionResult AddBookmark([FromRoute] string id, [FromQuery] string? name)
    {
        if (ControlCheck(id, out var station) is { } denied)
        {
            return denied;
        }

        return station!.AddBookmark(BookmarkName(name)) ? NoContent() : Conflict("Couldn't add the bookmark.");
    }

    /// <summary>Renames a bookmark.</summary>
    /// <param name="id">Station id.</param>
    /// <param name="bookmark">Bookmark id.</param>
    /// <param name="name">New name.</param>
    /// <returns>No content.</returns>
    [HttpPost("{id}/bookmarks/{bookmark}")]
    public IActionResult RenameBookmark([FromRoute] string id, [FromRoute] string bookmark, [FromQuery] string? name)
    {
        if (ControlCheck(id, out var station) is { } denied)
        {
            return denied;
        }

        return station!.ChangeBookmark(bookmark, BookmarkName(name)) ? NoContent() : NotFound("Couldn't rename that bookmark.");
    }

    /// <summary>Removes a bookmark.</summary>
    /// <param name="id">Station id.</param>
    /// <param name="bookmark">Bookmark id.</param>
    /// <returns>No content.</returns>
    [HttpDelete("{id}/bookmarks/{bookmark}")]
    public IActionResult DeleteBookmark([FromRoute] string id, [FromRoute] string bookmark)
    {
        if (ControlCheck(id, out var station) is { } denied)
        {
            return denied;
        }

        return station!.ChangeBookmark(bookmark, null) ? NoContent() : NotFound("Couldn't remove that bookmark.");
    }

    /// <summary>Lists Chromecasts / Google speakers on the network.</summary>
    /// <param name="id">Station id.</param>
    /// <param name="refresh">Search again instead of using the last result.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Devices.</returns>
    [HttpGet("{id}/cast/devices")]
    public async Task<IActionResult> CastDevices([FromRoute] string id, [FromQuery] bool refresh, CancellationToken ct)
    {
        if (CastCheck(id, out _) is { } denied)
        {
            return denied;
        }

        var devices = await _cast.DiscoverAsync(refresh, ct).ConfigureAwait(false);
        NoCache();
        return Json(devices.Select(d => new { address = d.Address, name = d.Name, model = d.Model }));
    }

    /// <summary>Casts the station to a device.</summary>
    /// <param name="id">Station id.</param>
    /// <param name="device">Device IP address.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The device.</returns>
    [HttpPost("{id}/cast/start")]
    public async Task<IActionResult> CastStart([FromRoute] string id, [FromQuery] string device, CancellationToken ct)
    {
        if (CastCheck(id, out var station) is { } denied)
        {
            return denied;
        }

        if (!IPAddress.TryParse(device, out var ip) || !_networkManager.IsInLocalNetwork(ip))
        {
            return BadRequest("Pick a device on your local network.");
        }

        // The device fetches the stream itself, from the address this phone used to reach the server.
        var baseUrl = $"{Request.Scheme}://{Request.Host}{Request.PathBase}";
        try
        {
            var d = await _cast.StartAsync(station!, ip.ToString(), baseUrl, ct).ConfigureAwait(false);
            return Json(new { address = d.Address, name = d.Name });
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or SocketException or InvalidOperationException or AuthenticationException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, "Couldn't cast to that device: " + ex.Message);
        }
    }

    /// <summary>Stops casting to a device.</summary>
    /// <param name="id">Station id.</param>
    /// <param name="device">Device IP address.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>No content.</returns>
    [HttpPost("{id}/cast/stop")]
    public async Task<IActionResult> CastStop([FromRoute] string id, [FromQuery] string device, CancellationToken ct)
    {
        if (CastCheck(id, out _) is { } denied)
        {
            return denied;
        }

        if (!IPAddress.TryParse(device, out var ip) || !_networkManager.IsInLocalNetwork(ip))
        {
            return BadRequest("Pick a device on your local network.");
        }

        try
        {
            await _cast.StopAsync(ip.ToString(), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or SocketException or AuthenticationException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, "Couldn't reach that device: " + ex.Message);
        }

        return NoContent();
    }

    private IActionResult? CastCheck(string id, out Station? station)
    {
        station = null;
        if (!Allowed())
        {
            return Forbid403();
        }

        if (!StationManager.Configuration.AllowCasting)
        {
            return StatusCode(StatusCodes.Status403Forbidden, "Casting is turned off in the LAN Radio settings.");
        }

        station = _manager.Get(id);
        return station is null ? NotFound() : null;
    }

    private static string BookmarkName(string? name)
    {
        name = name?.Trim() ?? string.Empty;
        return name.Length == 0 ? "Bookmark" : name[..Math.Min(name.Length, 100)];
    }

    private IActionResult? ControlCheck(string id, out Station? station)
    {
        station = null;
        if (!Allowed())
        {
            return Forbid403();
        }

        if (!StationManager.Configuration.AllowListenerControls)
        {
            return StatusCode(StatusCodes.Status403Forbidden, "Listener controls are disabled.");
        }

        station = _manager.Get(id);
        return station is null ? NotFound() : null;
    }

    private bool Allowed()
    {
        if (StationManager.Configuration.AllowRemoteListeners)
        {
            return true;
        }

        var ip = HttpContext.Connection.RemoteIpAddress;
        if (ip is null || IPAddress.IsLoopback(ip))
        {
            return true;
        }

        return _networkManager.IsInLocalNetwork(ip);
    }

    private IActionResult Forbid403() => StatusCode(StatusCodes.Status403Forbidden, "LAN Radio is only available on the local network.");

    private string ClientKey(string? c)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "?";
        return string.IsNullOrWhiteSpace(c) ? ip : ip + "/" + c[..Math.Min(c.Length, 64)];
    }

    private void NoCache()
    {
        Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
    }

    private ContentResult Json(object value) => Content(JsonSerializer.Serialize(value, JsonOptions), "application/json");

    private IActionResult Page(string name, string? appName = null, string contentType = "text/html; charset=utf-8")
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(typeof(Plugin).Namespace + ".Web." + name);
        if (stream is null)
        {
            return NotFound();
        }

        using var reader = new StreamReader(stream);
        NoCache();
        var html = reader.ReadToEnd();
        if (!string.IsNullOrWhiteSpace(appName))
        {
            // The name suggested when adding the page to a home screen.
            const string Tag = "<meta name=\"apple-mobile-web-app-title\" content=\"";
            html = html.Replace(Tag + "LAN Radio\"", Tag + WebUtility.HtmlEncode(appName) + "\"", StringComparison.Ordinal);
        }

        return Content(html, contentType);
    }

    // Scope covers all stations so switching between them stays inside the app.
    private IActionResult WebManifest(string name, string scope, string iconBase)
    {
        NoCache();
        var json = JsonSerializer.Serialize(
            new
            {
                name,
                short_name = name,
                start_url = "./",
                scope,
                display = "standalone",
                background_color = "#101418",
                theme_color = "#101418",
                icons = new[]
                {
                    new { src = iconBase + "icon-192.png?v=2", sizes = "192x192", type = "image/png", purpose = "any" },
                    new { src = iconBase + "icon-512.png?v=2", sizes = "512x512", type = "image/png", purpose = "any" },
                    new { src = iconBase + "icon-512.png?v=2", sizes = "512x512", type = "image/png", purpose = "maskable" }
                }
            },
            JsonOptions);
        return Content(json, "application/manifest+json; charset=utf-8");
    }
}
