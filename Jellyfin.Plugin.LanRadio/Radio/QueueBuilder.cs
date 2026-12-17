using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using AudioItem = MediaBrowser.Controller.Entities.Audio.Audio;

namespace Jellyfin.Plugin.LanRadio.Radio;

/// <summary>
/// One playable item in a station's queue.
/// </summary>
public sealed class MediaEntry
{
    /// <summary>Gets the item id.</summary>
    public Guid ItemId { get; init; }

    /// <summary>Gets the media file path (or URL).</summary>
    public string Path { get; init; } = string.Empty;

    /// <summary>Gets the title.</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>Gets the subtitle (artist / album / series).</summary>
    public string Subtitle { get; init; } = string.Empty;

    /// <summary>Gets the id of the nearest item that has a primary image.</summary>
    public Guid? ImageItemId { get; init; }

    /// <summary>Gets the duration in seconds, if known.</summary>
    public double? DurationSeconds { get; init; }

    /// <summary>Gets a value indicating whether the item has a video track.</summary>
    public bool HasVideo { get; init; }
}

/// <summary>
/// Turns a Jellyfin item (playlist, album, folder, collection, series...) into an ordered list of playable files.
/// </summary>
public sealed class QueueBuilder
{
    private readonly ILibraryManager _libraryManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="QueueBuilder"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager.</param>
    public QueueBuilder(ILibraryManager libraryManager)
    {
        _libraryManager = libraryManager;
    }

    /// <summary>Builds the queue for a source item id.</summary>
    /// <param name="sourceItemId">Item id string.</param>
    /// <returns>Ordered entries.</returns>
    public List<MediaEntry> Build(string sourceItemId)
    {
        if (!Guid.TryParse(sourceItemId, out var id))
        {
            return new List<MediaEntry>();
        }

        var root = _libraryManager.GetItemById(id);
        if (root is null)
        {
            return new List<MediaEntry>();
        }

        var items = new List<BaseItem>();
        Collect(root, items, new HashSet<Guid>(), 0);
        return items.Select(i => ToEntry(i, root)).ToList();
    }

    private static void Collect(BaseItem item, List<BaseItem> acc, HashSet<Guid> seen, int depth)
    {
        if (depth > 8 || !seen.Add(item.Id))
        {
            return;
        }

        if (IsPlayable(item))
        {
            acc.Add(item);
            return;
        }

        if (item is not Folder folder)
        {
            return;
        }

        if (item is Playlist || item is BoxSet)
        {
            // Linked children keep the user's order.
            foreach (var child in folder.GetLinkedChildren())
            {
                Collect(child, acc, seen, depth + 1);
            }

            return;
        }

        var children = folder.GetRecursiveChildren(IsPlayable);
        foreach (var child in SortNatural(children))
        {
            if (seen.Add(child.Id))
            {
                acc.Add(child);
            }
        }
    }

    private static IEnumerable<BaseItem> SortNatural(IEnumerable<BaseItem> items)
    {
        return items
            .OrderBy(i => i is Episode ep ? ep.SeriesName ?? string.Empty : string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i is AudioItem a ? a.Album ?? string.Empty : string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.ParentIndexNumber ?? 0)
            .ThenBy(i => i.IndexNumber ?? int.MaxValue)
            .ThenBy(i => i.SortName ?? i.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.Path, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsPlayable(BaseItem item)
    {
        return !item.IsFolder
            && !item.IsVirtualItem
            && !string.IsNullOrEmpty(item.Path)
            && (item.MediaType == MediaType.Audio || item.MediaType == MediaType.Video);
    }

    private static MediaEntry ToEntry(BaseItem item, BaseItem root)
    {
        string subtitle = item switch
        {
            AudioItem a => string.Join(" — ", new[] { string.Join(", ", a.Artists ?? Array.Empty<string>()), a.Album ?? string.Empty }.Where(s => !string.IsNullOrWhiteSpace(s))),
            Episode e => $"{e.SeriesName} · S{e.ParentIndexNumber ?? 0:00}E{e.IndexNumber ?? 0:00}",
            _ => item.ProductionYear?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty
        };

        return new MediaEntry
        {
            ItemId = item.Id,
            Path = item.Path,
            Title = item.Name ?? System.IO.Path.GetFileNameWithoutExtension(item.Path),
            Subtitle = subtitle,
            ImageItemId = FindImage(item) ?? FindImage(root),
            DurationSeconds = item.RunTimeTicks.HasValue ? item.RunTimeTicks.Value / (double)TimeSpan.TicksPerSecond : null,
            HasVideo = item.MediaType == MediaType.Video
        };
    }

    private static Guid? FindImage(BaseItem? item)
    {
        for (var i = 0; item is not null && i < 5; i++, item = item.GetParent())
        {
            if (item.HasImage(ImageType.Primary))
            {
                return item.Id;
            }
        }

        return null;
    }
}
