using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LanRadio.Radio;

/// <summary>Remembered places: undo for jumps, where the sleep timer was set, and bookmarks.</summary>
public sealed partial class Station
{
    private const int MaxUndo = 10;
    private const int MaxBookmarks = 200;
    private static readonly TimeSpan UndoMerge = TimeSpan.FromSeconds(5);       // rapid taps count as one jump
    private static readonly TimeSpan UndoLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan SleepOfferLifetime = TimeSpan.FromMinutes(10); // once playing again

    private readonly List<Place> _undo = new();
    private readonly List<Place> _redo = new();
    private DateTime _lastJump;
    private Place? _sleepPlace;        // where the station was when the sleep timer was last set
    private bool _sleepStopped;        // the timer has fired: offer to go back to _sleepPlace
    private DateTime? _sleepOfferEnds;
    private List<Bookmark>? _bookmarks;

    /// <summary>Gets the bookmarks, in listening order.</summary>
    /// <returns>Bookmarks (serialized to JSON).</returns>
    public object GetBookmarks()
    {
        lock (_lock)
        {
            return Bookmarks()
                .Select(b => (Mark: b, Index: IndexOf(b.ItemId)))
                .OrderBy(b => b.Index < 0 ? int.MaxValue : b.Index).ThenBy(b => b.Mark.Position)
                .Select(b => new
                {
                    id = b.Mark.Id,
                    name = b.Mark.Name,
                    title = b.Mark.Title,
                    index = b.Index < 0 ? (int?)null : b.Index + 1, // null: no longer part of this station
                    position = Math.Round(b.Mark.Position, 2)
                }).ToList();
        }
    }

    /// <summary>Bookmarks the place listeners are hearing now.</summary>
    /// <param name="name">Name.</param>
    /// <returns>False when nothing is loaded or the list is full.</returns>
    public bool AddBookmark(string name)
    {
        lock (_lock)
        {
            if (CurrentPlace() is not { } place || Bookmarks().Count >= MaxBookmarks)
            {
                return false;
            }

            var title = _queue[IndexOf(place.ItemId)].Title;
            return UpdateBookmarks(list => list.Add(new Bookmark { Id = Guid.NewGuid().ToString("N"), ItemId = place.ItemId, Title = title, Name = name, Position = place.Position }));
        }
    }

    /// <summary>Renames a bookmark, or removes it when name is null.</summary>
    /// <param name="bookmarkId">Bookmark id.</param>
    /// <param name="name">New name, or null to remove.</param>
    /// <returns>False when there is no such bookmark or it could not be saved.</returns>
    public bool ChangeBookmark(string bookmarkId, string? name)
    {
        lock (_lock)
        {
            var i = Bookmarks().FindIndex(b => b.Id == bookmarkId);
            return i >= 0 && UpdateBookmarks(list =>
            {
                if (name is null)
                {
                    list.RemoveAt(i);
                }
                else
                {
                    list[i] = list[i] with { Name = name };
                }
            });
        }
    }

    private int IndexOf(Guid itemId) => _queue.FindIndex(e => e.ItemId == itemId);

    private Place? CurrentPlace()
    {
        if (Heard() is { } h && !_paused)
        {
            return IndexOf(h.Segment.Entry.ItemId) < 0 ? null : new Place(h.Segment.Entry.ItemId, h.Offset);
        }

        return _index < _queue.Count ? new Place(_queue[_index].ItemId, _startOffset) : null;
    }

    /// <summary>Remembers the current place before a jump, so it can be undone.</summary>
    private void RememberForUndo()
    {
        var now = DateTime.UtcNow;
        var sameJump = now - _lastJump < UndoMerge && _undo.Count > 0;
        _lastJump = now;
        _redo.Clear();
        if (!sameJump && CurrentPlace() is { } place)
        {
            _undo.Add(place);
            if (_undo.Count > MaxUndo)
            {
                _undo.RemoveAt(0);
            }
        }
    }

    private void StepHistory(List<Place> from, List<Place> to)
    {
        if (TopOf(from) is not { } target)
        {
            return;
        }

        from.RemoveAt(from.Count - 1);
        if (CurrentPlace() is { } place)
        {
            to.Add(place);
        }

        // Keep the buttons available, but let the next jump count as a new one.
        _lastJump = DateTime.UtcNow - UndoMerge;
        Jump(IndexOf(target.ItemId), target.Position);
    }

    private Place? TopOf(List<Place> history)
        => history.Count > 0 && DateTime.UtcNow - _lastJump < UndoLifetime && IndexOf(history[^1].ItemId) >= 0 ? history[^1] : null;

    /// <summary>The place to offer after the sleep timer stopped the station.</summary>
    private Place? SleepOffer() => _sleepStopped && _sleepPlace is { } p && IndexOf(p.ItemId) >= 0 ? p : null;

    private void ForgetSleepPlace()
    {
        _sleepPlace = null;
        _sleepStopped = false;
        _sleepOfferEnds = null;
    }

    private void ExpireSleepOffer(DateTime now)
    {
        if (!_sleepStopped || _paused || _idle)
        {
            return;
        }

        _sleepOfferEnds ??= now + SleepOfferLifetime;
        if (now >= _sleepOfferEnds)
        {
            ForgetSleepPlace();
        }
    }

    private object? Describe(Place? place) => place is null ? null : new
    {
        index = IndexOf(place.ItemId) + 1,
        itemId = place.ItemId.ToString("N"),
        title = _queue[IndexOf(place.ItemId)].Title,
        position = Math.Round(place.Position, 2)
    };

    private List<Bookmark> Bookmarks()
    {
        if (_bookmarks is null)
        {
            // A file that can't be read must fail here, not be replaced by an empty list on the next save.
            _bookmarks = File.Exists(_bookmarksPath)
                ? JsonSerializer.Deserialize<List<Bookmark>>(File.ReadAllText(_bookmarksPath)) ?? new()
                : new();
        }

        return _bookmarks;
    }

    private bool UpdateBookmarks(Action<List<Bookmark>> change)
    {
        var list = new List<Bookmark>(Bookmarks());
        change(list);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_bookmarksPath)!);
            var temp = _bookmarksPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(list));
            File.Move(temp, _bookmarksPath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "LAN Radio: could not save bookmarks");
            return false;
        }

        _bookmarks = list;
        return true;
    }

    private sealed record Place(Guid ItemId, double Position);

    private sealed record Bookmark
    {
        public string Id { get; init; } = string.Empty;

        public Guid ItemId { get; init; }

        public string Title { get; init; } = string.Empty;

        public string Name { get; init; } = string.Empty;

        public double Position { get; init; }
    }
}
