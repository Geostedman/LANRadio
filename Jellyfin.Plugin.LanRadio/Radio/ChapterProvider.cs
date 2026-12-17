using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using MediaBrowser.Controller.Chapters;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LanRadio.Radio;

/// <summary>A chapter marker.</summary>
/// <param name="Name">Chapter name.</param>
/// <param name="Start">Start in seconds.</param>
public sealed record Chapter(string Name, double Start);

/// <summary>
/// Gets chapter markers for a media file: from Jellyfin's database first, then ffprobe
/// (Jellyfin doesn't always store chapters for audio like m4b/mp3 audiobooks).
/// </summary>
public sealed class ChapterProvider
{
    private readonly IChapterManager _chapterManager;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<Guid, IReadOnlyList<Chapter>> _cache = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="ChapterProvider"/> class.
    /// </summary>
    /// <param name="chapterManager">Chapter manager.</param>
    /// <param name="mediaEncoder">Media encoder (for the ffprobe path).</param>
    /// <param name="logger">Logger.</param>
    public ChapterProvider(IChapterManager chapterManager, IMediaEncoder mediaEncoder, ILogger logger)
    {
        _chapterManager = chapterManager;
        _mediaEncoder = mediaEncoder;
        _logger = logger;
    }

    /// <summary>Gets chapters for an entry.</summary>
    /// <param name="entry">Queue entry.</param>
    /// <returns>Chapters ordered by start (may be empty).</returns>
    public IReadOnlyList<Chapter> Get(MediaEntry entry)
    {
        return _cache.GetOrAdd(entry.ItemId, _ => Load(entry));
    }

    private IReadOnlyList<Chapter> Load(MediaEntry entry)
    {
        try
        {
            var fromDb = _chapterManager.GetChapters(entry.ItemId)
                .Select((c, i) => new Chapter(string.IsNullOrWhiteSpace(c.Name) ? "Chapter " + (i + 1) : c.Name, c.StartPositionTicks / (double)TimeSpan.TicksPerSecond))
                .OrderBy(c => c.Start)
                .ToList();
            if (fromDb.Count > 1)
            {
                return fromDb;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "LAN Radio: chapter lookup failed for {Item}", entry.ItemId);
        }

        return Probe(entry);
    }

    private IReadOnlyList<Chapter> Probe(MediaEntry entry)
    {
        var probe = _mediaEncoder.ProbePath;
        if (string.IsNullOrEmpty(probe))
        {
            return Array.Empty<Chapter>();
        }

        try
        {
            var psi = new ProcessStartInfo(probe)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var a in new[] { "-v", "error", "-print_format", "json", "-show_chapters", entry.Path })
            {
                psi.ArgumentList.Add(a);
            }

            using var p = Process.Start(psi)!;
            p.ErrorDataReceived += (_, _) => { };
            p.BeginErrorReadLine();
            var json = p.StandardOutput.ReadToEnd();
            p.WaitForExit(15000);

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("chapters", out var arr))
            {
                return Array.Empty<Chapter>();
            }

            var list = new List<Chapter>();
            var i = 0;
            foreach (var c in arr.EnumerateArray())
            {
                i++;
                var start = c.TryGetProperty("start_time", out var st)
                    && double.TryParse(st.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : 0;
                var title = c.TryGetProperty("tags", out var tags) && tags.TryGetProperty("title", out var t) ? t.GetString() : null;
                list.Add(new Chapter(string.IsNullOrWhiteSpace(title) ? "Chapter " + i : title!, start));
            }

            return list.Count > 1 ? list.OrderBy(c => c.Start).ToList() : Array.Empty<Chapter>();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "LAN Radio: ffprobe chapters failed for {Path}", entry.Path);
            return Array.Empty<Chapter>();
        }
    }
}
