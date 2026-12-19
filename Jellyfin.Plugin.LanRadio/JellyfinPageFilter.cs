using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Jellyfin.Plugin.LanRadio.Radio;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.LanRadio;

/// <summary>
/// Adds one script tag to Jellyfin's web page as it is served, so stations can appear on the home
/// page and in the top bar. Nothing on disk changes, so it survives updates and uninstalls cleanly.
/// </summary>
public sealed class JellyfinPageFilter : IStartupFilter
{
    private static readonly string ScriptTag =
        $"<script defer src=\"../Radio/home.js?v={typeof(JellyfinPageFilter).Assembly.GetName().Version}\"></script>";

    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(AddScriptAsync);
        next(app);
    };

    private static bool IsWebPage(HttpRequest request)
    {
        var path = request.Path.Value;
        return HttpMethods.IsGet(request.Method) && path is not null
            && (path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task AddScriptAsync(HttpContext context, RequestDelegate next)
    {
        if (!IsWebPage(context.Request) || !StationManager.Configuration.ShowInJellyfin)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        // Ask for the whole, uncompressed page: a browser's saved copy may predate the script.
        var headers = context.Request.Headers;
        headers.Remove("Accept-Encoding");
        headers.Remove("If-None-Match");
        headers.Remove("If-Modified-Since");
        headers.Remove("Range");

        var original = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = original;
        }

        var body = buffer.ToArray();
        if (context.Response.StatusCode == StatusCodes.Status200OK
            && context.Response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true
            && !context.Response.Headers.ContainsKey("Content-Encoding"))
        {
            var html = Encoding.UTF8.GetString(body);
            var at = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
            if (at >= 0)
            {
                body = Encoding.UTF8.GetBytes(html.Insert(at, ScriptTag));
                context.Response.Headers.Remove("ETag");
                context.Response.Headers.Remove("Last-Modified");
                context.Response.Headers.Remove("Accept-Ranges");
                context.Response.ContentLength = body.Length;
            }
        }

        if (body.Length > 0)
        {
            await original.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
        }
    }
}
