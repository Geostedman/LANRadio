using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.LanRadio.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LanRadio.Radio;

/// <summary>
/// A live station. One ffmpeg process at a time encodes the current item in real time into
/// MPEG-TS segments; the station publishes them on a wall clock into a sliding-window live
/// HLS playlist. Every listener plays the same playlist near its live edge, so everyone hears
/// the same thing at (nearly) the same moment.
/// </summary>
public sealed partial class Station : IDisposable
{
    private const int PastSegments = 5;        // aired segments that stay in the live playlist
    private const int ShortWindow = 8;         // segments listed for players that start near the end of the playlist
    private const int ShortLead = 3;           // ...and how many of those are ahead of their air time
    private const int KeepExpired = 6;         // segments kept on disk after leaving the playlist
    private const int ListenerLatencySegments = 3;
    private static readonly TimeSpan ErrorShown = TimeSpan.FromSeconds(20);

    // ffmpeg's real-time pacing (-readrate 1) runs a few percent slow on some servers, which drains
    // the station's buffer until players stall. Encode a bit faster than real time instead and
    // pause the encoder (resuming at the exact same spot) once it is far enough ahead.
    private const string ReadRate = "1.1";
    private static readonly TimeSpan ListenerTimeout = TimeSpan.FromSeconds(25);

    // Segments are published this many ahead of their air time, for the web page's own player to
    // download early. It costs no delay: what's on air is decided by the air times, not by the buffer.
    private readonly int _leadSegments;
    private readonly TimeSpan _idleAfter;      // a listener may be out of reach for as long as its buffer lasts
    private DateTime _lastTouch;

    private readonly object _lock = new();
    private readonly StationConfig _config;
    private readonly int _segmentSeconds;
    private readonly Func<string> _ffmpegPath;
    private readonly QueueBuilder _queueBuilder;
    private readonly ILogger _logger;
    private readonly string _workDir;
    private readonly string _statePath;
    private readonly string _bookmarksPath;
    private readonly List<Segment> _published = new();
    private readonly Queue<Segment> _expired = new();
    private readonly Queue<Segment> _pending = new();
    private readonly Dictionary<string, DateTime> _listeners = new();
    private readonly ConcurrentQueue<Command> _commands = new();
    private readonly Random _random = new();

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private List<MediaEntry> _queue = new();
    private DateTime _idleLoadAfter;
    private int _index;
    private double _startOffset;
    private Guid? _resumeItemId;
    private Producer? _producer;
    private int _producerCounter;
    private long _nextSequence;
    private long _discontinuitySequence;
    private DateTime _nextAir;
    private int _consecutiveFailures;
    private DateTime _retryAfter;
    private DateTime _lastSave;
    private string _state = "Idle";
    private string? _error;
    private DateTime _errorAt;
    private bool _finished;
    private long _jumpId;
    private long _jumpSn = -1;
    private bool _clearOnPublish;
    private bool _paused;
    private bool _chimeNext;                                // the next sound follows a resume: start it with the chime
    private DateTime? _sleepAt;     // sleep timer: pause for everyone at this time...
    private int? _sleepIndex;       // ...or once this item (0-based)
    private double? _sleepPosition; // ...reaches this position (end of chapter)
    private bool _idle = true;

    /// <summary>
    /// Initializes a new instance of the <see cref="Station"/> class.
    /// </summary>
    /// <param name="config">Station config.</param>
    /// <param name="segmentSeconds">Segment length.</param>
    /// <param name="ffmpegPath">ffmpeg path provider.</param>
    /// <param name="queueBuilder">Queue builder.</param>
    /// <param name="workRoot">Root folder for segments.</param>
    /// <param name="stateRoot">Root folder for saved positions.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="bufferSeconds">How far ahead listeners may download.</param>
    public Station(StationConfig config, int segmentSeconds, Func<string> ffmpegPath, QueueBuilder queueBuilder, string workRoot, string stateRoot, ILogger logger, int bufferSeconds = 60)
    {
        _config = config;
        _segmentSeconds = Math.Clamp(segmentSeconds, 2, 10);
        _leadSegments = Math.Max(ShortLead, (int)Math.Ceiling(Math.Clamp(bufferSeconds, 0, 180) / (double)_segmentSeconds));
        _idleAfter = TimeSpan.FromSeconds(Math.Max(ListenerTimeout.TotalSeconds, (_leadSegments * _segmentSeconds) + 15));
        _ffmpegPath = ffmpegPath;
        _queueBuilder = queueBuilder;
        _logger = logger;
        _workDir = Path.Combine(workRoot, config.Id);
        _statePath = Path.Combine(stateRoot, "position-" + config.Id + ".json");
        _bookmarksPath = Path.Combine(stateRoot, "bookmarks-" + config.Id + ".json");
    }

    /// <summary>Gets the config.</summary>
    public StationConfig Config => _config;

    /// <summary>Starts the station loop.</summary>
    public void Start()
    {
        ResetWorkDir();
        LoadSavedPosition();
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    /// <summary>Stops the station, kills ffmpeg and saves the position.</summary>
    public void Stop()
    {
        if (_cts is null)
        {
            return;
        }

        _cts.Cancel();
        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }

        lock (_lock)
        {
            SavePosition();
            KillProducer();
        }

        TryDeleteDirectory(_workDir);
        _cts.Dispose();
        _cts = null;
    }

    /// <inheritdoc />
    public void Dispose() => Stop();

    /// <summary>Records that a listener is connected.</summary>
    /// <param name="clientKey">Client key.</param>
    public void Touch(string clientKey)
    {
        lock (_lock)
        {
            _lastTouch = _listeners[clientKey] = DateTime.UtcNow;
        }
    }

    /// <summary>Records that a listener stopped listening on purpose: no need to wait for it to come back.</summary>
    /// <param name="clientKey">Client key.</param>
    public void Leave(string clientKey)
    {
        lock (_lock)
        {
            var soon = DateTime.UtcNow - _idleAfter + ListenerTimeout;
            if (_listeners.TryGetValue(clientKey, out var seen) && seen > soon && _idleAfter > ListenerTimeout)
            {
                _listeners[clientKey] = seen - _idleAfter + ListenerTimeout;
            }
        }
    }

    /// <summary>Queues a control command (next, prev, back, forward, restart, seek).</summary>
    /// <param name="command">Command.</param>
    /// <param name="index">For seek: 1-based queue index (null = item being heard).</param>
    /// <param name="position">For seek: position in seconds within that item.</param>
    public void Enqueue(string command, int? index = null, double? position = null)
        => _commands.Enqueue(new Command(command.ToLowerInvariant(), index, position));

    /// <summary>What a Cast device needs: what's playing and whether the station just jumped.</summary>
    /// <returns>Snapshot.</returns>
    public CastSnapshot CastInfo()
    {
        lock (_lock)
        {
            var h = Heard();
            var e = h?.Segment.Entry ?? (_index < _queue.Count ? _queue[_index] : null);
            var jumpReady = _jumpSn < 0 || (_published.Count > 0 && _published[^1].Sequence >= _jumpSn);
            return new CastSnapshot(_jumpId, jumpReady, e?.Title ?? _config.Name, e?.Subtitle, e?.ImageItemId);
        }
    }

    /// <summary>Sets or clears the sleep timer, which pauses the station for everyone.</summary>
    /// <param name="minutes">Pause after this many minutes.</param>
    /// <param name="index">Or: pause when this item (1-based)...</param>
    /// <param name="position">...reaches this position in seconds (end of chapter).</param>
    public void SetSleep(double? minutes, int? index, double? position)
    {
        lock (_lock)
        {
            _sleepAt = minutes is > 0 ? DateTime.UtcNow.AddMinutes(minutes.Value) : null;
            _sleepIndex = minutes is null && index is > 0 && position is >= 0 ? index - 1 : null;
            _sleepPosition = _sleepIndex.HasValue ? position : null;
            ForgetSleepPlace();
            if (_sleepAt.HasValue || _sleepIndex.HasValue)
            {
                _sleepPlace = CurrentPlace();
            }

            _logger.LogInformation("LAN Radio station {Station}: sleep timer {Timer}", _config.Id,
                _sleepAt.HasValue ? "at " + _sleepAt.Value.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " UTC"
                : _sleepIndex.HasValue ? $"at item {_sleepIndex + 1} position {_sleepPosition:0}s" : "off");
        }
    }

    private void ClearSleep()
    {
        _sleepAt = null;
        _sleepIndex = null;
        _sleepPosition = null;
    }

    private bool SleepDue(DateTime now)
    {
        if (_sleepAt is { } at)
        {
            return now >= at;
        }

        if (_sleepIndex is { } idx && _sleepPosition is { } pos && Heard() is { } h)
        {
            return h.Segment.QueueIndex > idx || (h.Segment.QueueIndex == idx && h.Offset >= pos);
        }

        return false;
    }

    /// <summary>Finds a queue entry by item id.</summary>
    /// <param name="itemId">Item id.</param>
    /// <returns>Entry or null.</returns>
    public MediaEntry? FindEntry(Guid itemId)
    {
        lock (_lock)
        {
            return _queue.FirstOrDefault(e => e.ItemId == itemId);
        }
    }

    /// <summary>Gets the queue for the page's parts list.</summary>
    /// <returns>Queue summary.</returns>
    public object GetQueue()
    {
        lock (_lock)
        {
            return _queue.Select((e, i) => new
            {
                index = i + 1,
                itemId = e.ItemId.ToString("N"),
                title = e.Title,
                durationSeconds = e.DurationSeconds
            }).ToList();
        }
    }

    /// <summary>Gets the path of a segment file if it is one of ours and exists.</summary>
    /// <param name="fileName">File name.</param>
    /// <returns>Full path or null.</returns>
    public string? GetSegmentPath(string fileName)
    {
        if (fileName.Length > 40 || !fileName.StartsWith('p') || !fileName.EndsWith(".ts", StringComparison.Ordinal)
            || fileName.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_' || c == '.')))
        {
            return null;
        }

        var path = Path.Combine(_workDir, fileName);
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// The part of the playlist for built-in players (iPhone's own, AirPlay, Chromecast): they start a
    /// few segments before the end, so the end must stay close to what is on air.
    /// </summary>
    private List<Segment> ShortList(DateTime now)
    {
        var limit = now.AddSeconds((ShortLead * _segmentSeconds) + 0.25);
        var count = Math.Max(Math.Min(2, _published.Count), _published.TakeWhile(s => s.Air <= limit).Count());
        return _published.Take(count).TakeLast(ShortWindow).ToList();
    }

    /// <summary>Builds the live HLS playlist.</summary>
    /// <param name="ahead">Whether to list everything that can be downloaded early.</param>
    /// <returns>m3u8 text.</returns>
    public string BuildPlaylist(bool ahead = false)
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            var list = ahead ? _published : ShortList(now);
            var first = list.Count > 0 ? list[0].Sequence : _nextSequence;
            var sb = new StringBuilder();
            var target = (int)Math.Ceiling(Math.Max(_segmentSeconds, list.Count == 0 ? 0 : list.Max(s => s.Duration)));
            sb.Append("#EXTM3U\n#EXT-X-VERSION:3\n");
            sb.Append(CultureInfo.InvariantCulture, $"#EXT-X-TARGETDURATION:{target}\n");
            sb.Append(CultureInfo.InvariantCulture, $"#EXT-X-MEDIA-SEQUENCE:{first}\n");
            sb.Append(CultureInfo.InvariantCulture, $"#EXT-X-DISCONTINUITY-SEQUENCE:{_discontinuitySequence + _published.Count(s => s.Discontinuity && s.Sequence < first)}\n");
            if (ahead && list.Count > 0)
            {
                // Start at what is on air now, not near the end of the buffer.
                var total = list.Sum(s => s.Duration);
                var left = Math.Clamp((list[^1].Air - now).TotalSeconds + list[^1].Duration, 0.1, total);
                sb.Append(CultureInfo.InvariantCulture, $"#EXT-X-START:TIME-OFFSET=-{left:0.000},PRECISE=YES\n");
            }

            foreach (var seg in list)
            {
                if (seg.Discontinuity)
                {
                    sb.Append("#EXT-X-DISCONTINUITY\n");
                }

                sb.Append(CultureInfo.InvariantCulture, $"#EXT-X-PROGRAM-DATE-TIME:{seg.Air:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}\n");
                sb.Append(CultureInfo.InvariantCulture, $"#EXTINF:{seg.Duration:0.000},\nseg/{seg.FileName}\n");
            }

            if (_finished && _pending.Count == 0 && _producer is null && (list.Count == 0 || list[^1] == _published[^1]))
            {
                sb.Append("#EXT-X-ENDLIST\n");
            }

            return sb.ToString();
        }
    }

    /// <summary>Gets a short summary for Jellyfin's home page.</summary>
    /// <returns>Summary (serialized to JSON).</returns>
    public object GetSummary()
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            var place = CurrentPlace();
            var entry = place is null ? null : _queue[IndexOf(place.ItemId)];
            return new
            {
                id = _config.Id,
                name = _config.Name,
                state = _state,
                listeners = _listeners.Count(kv => now - kv.Value < ListenerTimeout),
                itemId = entry?.ItemId.ToString("N"),
                title = entry?.Title,
                imageItemId = entry?.ImageItemId?.ToString("N"),
                duration = entry?.DurationSeconds,
                position = Math.Round(place?.Position ?? 0, 1)
            };
        }
    }

    /// <summary>Gets a status snapshot for the web page.</summary>
    /// <returns>Status object (serialized to JSON).</returns>
    public object GetStatus()
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            // Group consecutive segments of one continuous run (new item or seek = new group).
            var groups = new List<List<Segment>>();
            foreach (var seg in _published)
            {
                if (groups.Count == 0 || seg.Discontinuity || groups[^1][^1].QueueIndex != seg.QueueIndex || groups[^1][^1].Silence != seg.Silence)
                {
                    groups.Add(new List<Segment>());
                }

                groups[^1].Add(seg);
            }

            var timeline = new List<object>();
            foreach (var group in groups)
            {
                var e = group[0].Entry;
                timeline.Add(new
                {
                    fromSn = group[0].Sequence,
                    toSn = group[^1].Sequence,
                    index = group[0].QueueIndex + 1,
                    itemId = e.ItemId.ToString("N"),
                    title = e.Title,
                    subtitle = e.Subtitle,
                    imageItemId = e.ImageItemId?.ToString("N"),
                    hasVideo = e.HasVideo,
                    durationSeconds = e.DurationSeconds,
                    starts = group.Select(s => Math.Round(s.SourceEnd - s.Duration, 2)).ToList(),
                    airs = group.Select(s => new DateTimeOffset(s.Air, TimeSpan.Zero).ToUnixTimeMilliseconds()).ToList(),
                    durs = group.Select(s => Math.Round(s.Duration, 3)).ToList(),
                    position = group[^1].SourceEnd,
                    silence = group[0].Silence
                });
            }

            // Where the station is in its queue even when nothing is playing (paused, no listeners).
            object? cursor = null;
            if (Heard() is { } h)
            {
                cursor = Cursor(h.Segment.QueueIndex, h.Segment.Entry, h.Offset);
            }
            else if (_index < _queue.Count)
            {
                cursor = Cursor(_index, _queue[_index], _startOffset);
            }

            return new
            {
                id = _config.Id,
                name = _config.Name,
                mode = _config.IsVideo ? "Video" : "Audio",
                state = _state,
                error = _error,
                ready = _published.Count >= 2 || (_finished && _published.Count > 0),
                listeners = _listeners.Count(kv => now - kv.Value < ListenerTimeout),
                queueLength = _queue.Count,
                headSn = _published.Count > 0 ? _published[^1].Sequence : (long?)null,
                latencySegments = ListenerLatencySegments,
                bufferSeconds = _leadSegments * _segmentSeconds,
                shortFirstAir = ShortList(now).FirstOrDefault() is { } f ? new DateTimeOffset(f.Air, TimeSpan.Zero).ToUnixTimeMilliseconds() : (long?)null,
                segmentSeconds = _segmentSeconds,
                serverTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                jumpId = _jumpId,
                jumpSn = _jumpSn,
                paused = _paused,
                sleep = _sleepAt.HasValue
                    ? new { at = (long?)new DateTimeOffset(_sleepAt.Value, TimeSpan.Zero).ToUnixTimeMilliseconds(), index = (int?)null, position = (double?)null }
                    : _sleepIndex.HasValue ? new { at = (long?)null, index = (int?)(_sleepIndex.Value + 1), position = _sleepPosition } : null,
                undo = Describe(TopOf(_undo)),
                redo = Describe(TopOf(_redo)),
                sleepRewind = Describe(SleepOffer()),
                cursor,
                timeline
            };
        }
    }

    private static object Cursor(int index, MediaEntry e, double position) => new
    {
        index = index + 1,
        itemId = e.ItemId.ToString("N"),
        title = e.Title,
        subtitle = e.Subtitle,
        imageItemId = e.ImageItemId?.ToString("N"),
        hasVideo = e.HasVideo,
        durationSeconds = e.DurationSeconds,
        position = Math.Round(position, 2)
    };

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                lock (_lock)
                {
                    Tick();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "LAN Radio station {Station} loop error", _config.Id);
                lock (_lock)
                {
                    _state = "Error";
                    _error = ex.Message;
                    _errorAt = DateTime.UtcNow;
                    KillProducer();
                    _retryAfter = DateTime.UtcNow.AddSeconds(10);
                }
            }

            try
            {
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }

    private void Tick()
    {
        var now = DateTime.UtcNow;
        foreach (var stale in _listeners.Where(kv => now - kv.Value > _idleAfter).Select(kv => kv.Key).ToList())
        {
            _listeners.Remove(stale);
        }

        // Several commands in quick succession (dragging, repeated taps): only the last seek matters.
        // Pause/resume for everyone is handled separately so a seek can't swallow it.
        Command? last = null, pauseResume = null;
        while (_commands.TryDequeue(out var cmd))
        {
            if (cmd.Name is "pause" or "resume")
            {
                pauseResume = cmd;
            }
            else if (cmd.Name == "sleeprewind")
            {
                // Go back to where the sleep timer was set, and play.
                if (SleepOffer() is { } place)
                {
                    last = new Command("seek", IndexOf(place.ItemId) + 1, place.Position);
                    pauseResume = new Command("resume", null, null);
                    ForgetSleepPlace();
                }
            }
            else
            {
                last = cmd;
            }
        }

        // Pause for everyone = the station streams silence. Players keep "playing", so phones
        // (iPhones especially) don't put the page to sleep, and Resume needs no tap on any device.
        var slept = !_paused && pauseResume is null && SleepDue(now);
        if (slept)
        {
            _logger.LogInformation("LAN Radio station {Station}: sleep timer reached", _config.Id);
            pauseResume = new Command("pause", null, null);
        }

        if (pauseResume?.Name == "pause" && !_paused)
        {
            ClearSleep();
            if (slept)
            {
                _sleepStopped = _sleepPlace is not null;
                _sleepOfferEnds = null;
            }
            else
            {
                ForgetSleepPlace();
            }

            if (Heard() is { } h)
            {
                _index = h.Segment.QueueIndex;
                _startOffset = Math.Max(0, h.Offset - 1);
            }
            else if (_producer is { QueueIndex: >= 0 } p)
            {
                _index = p.QueueIndex;
                _startOffset = p.StartOffset;
            }

            _paused = true;
            _chimeNext = false;
            _logger.LogInformation("LAN Radio station {Station}: paused for everyone", _config.Id);
            SavePosition();
            KillProducer();
            DiscardPending();
            MarkJump();
            _state = "Paused";
        }
        else if (pauseResume?.Name == "resume" && _paused)
        {
            _paused = false;
            _chimeNext = true;
            _logger.LogInformation("LAN Radio station {Station}: resumed", _config.Id);
            KillProducer();
            DiscardPending();
            MarkJump();
            _finished = false;
            _state = _idle ? "Idle" : "Starting";
        }

        ExpireSleepOffer(now);

        var active = !_config.PauseWhenNoListeners || _listeners.Count > 0;
        if (!active)
        {
            if (!_idle)
            {
                GoIdle();
                _idle = true;
                SavePosition();
            }

            // Load the queue anyway so the page can show where the station will continue from.
            if (_queue.Count == 0 && now >= _idleLoadAfter && !LoadQueue())
            {
                _idleLoadAfter = now.AddMinutes(1);
            }

            // Seeking while nobody listens just moves the start point.
            if (last is not null && (_queue.Count > 0 || LoadQueue()))
            {
                HandleCommand(last);
                SavePosition();
            }

            return;
        }

        if (_idle)
        {
            _idle = false;
            _state = _paused ? "Paused" : "Starting";
            _nextAir = default;
        }

        if (now < _retryAfter)
        {
            return;
        }

        if (_queue.Count == 0 && !LoadQueue())
        {
            _state = "Error";
            _error = "The station's source has no playable items. Pick a playlist, album, folder or item in the dashboard.";
            _retryAfter = now.AddSeconds(15);
            return;
        }

        if (last is not null)
        {
            HandleCommand(last);
        }

        PollProducer();

        if (_producer is { } running && PendingSeconds() > (_config.IsVideo ? 90 : 300))
        {
            HoldProducer(running);
        }

        if (_producer is null && (_paused || !_finished) && PendingSeconds() < _segmentSeconds + 1)
        {
            StartProducer();
        }

        Publish(now);

        // Playing again since the last problem: stop showing it (a long book would keep it for hours).
        if (_error is not null && _state is ("Playing" or "Paused") && now - _errorAt > ErrorShown
            && _published.Count > 0 && _published[^1].Air > now)
        {
            _error = null;
        }

        if (now - _lastSave > TimeSpan.FromSeconds(15))
        {
            SavePosition();
        }
    }

    private bool LoadQueue()
    {
        var queue = _queueBuilder.Build(_config.SourceItemId);
        if (queue.Count == 0)
        {
            return false;
        }

        if (_config.Shuffle)
        {
            for (var i = queue.Count - 1; i > 0; i--)
            {
                var j = _random.Next(i + 1);
                (queue[i], queue[j]) = (queue[j], queue[i]);
            }
        }

        _queue = queue;
        _error = null;

        if (_resumeItemId.HasValue)
        {
            var idx = _queue.FindIndex(e => e.ItemId == _resumeItemId.Value);
            if (idx >= 0)
            {
                _index = idx;
            }
            else
            {
                _index = 0;
                _startOffset = 0;
            }

            _resumeItemId = null;
        }

        if (_index >= _queue.Count)
        {
            _index = 0;
            _startOffset = 0;
        }

        _logger.LogInformation("LAN Radio station {Station}: {Count} items queued", _config.Id, _queue.Count);
        return true;
    }

    private void HandleCommand(Command cmd)
    {
        // Position the listeners are (approximately) hearing right now.
        var heard = Heard();
        var heardIndex = heard?.Segment.QueueIndex ?? _index;
        var heardOffset = heard?.Offset ?? _startOffset;

        if (cmd.Name is not ("undo" or "redo"))
        {
            RememberForUndo();
        }

        switch (cmd.Name)
        {
            case "seek":
                Jump(cmd.Index.HasValue ? cmd.Index.Value - 1 : heardIndex, Math.Max(0, cmd.Position ?? 0));
                break;
            case "next":
                Jump(heardIndex + 1, 0);
                break;
            case "prev":
                Jump(heardOffset > 15 ? heardIndex : heardIndex - 1, 0);
                break;
            case "back":
                Jump(heardIndex, Math.Max(0, heardOffset - 30));
                break;
            case "forward":
                Jump(heardIndex, heardOffset + 30);
                break;
            case "undo":
                StepHistory(_undo, _redo);
                break;
            case "redo":
                StepHistory(_redo, _undo);
                break;
            case "restart":
                _queue.Clear();
                _index = 0;
                _startOffset = 0;
                KillProducer();
                DiscardPending();
                _finished = false;
                LoadQueue();
                MarkJump();
                break;
        }
    }

    private void Jump(int index, double offset)
    {
        if (_queue.Count == 0)
        {
            return;
        }

        if (_paused)
        {
            // Paused: only move the resume point; the silence keeps playing.
            index = ((index % _queue.Count) + _queue.Count) % _queue.Count;
            _index = index;
            _startOffset = offset;
            _finished = false;
            SavePosition();
            return;
        }

        KillProducer();
        DiscardPending();
        _finished = false;

        index = ((index % _queue.Count) + _queue.Count) % _queue.Count;
        var duration = _queue[index].DurationSeconds;
        if (duration.HasValue && offset >= duration.Value - 2)
        {
            index = (index + 1) % _queue.Count;
            offset = 0;
        }

        _index = index;
        _startOffset = offset;
        MarkJump();
    }

    private void MarkJump()
    {
        // Drop the old audio from the live window as soon as the first new segment is ready
        // (never leave the playlist empty: iPhone players treat that as end of stream).
        // Players see the new jump id and reload, so everyone hears the new position together.
        _clearOnPublish = true;
        _jumpId++;
        _jumpSn = _nextSequence;
    }

    private void GoIdle()
    {
        var state = _paused ? "Paused" : "Idle";
        _logger.LogInformation("LAN Radio station {Station}: no listeners, stopping ({State})", _config.Id, state);
        SavePosition();

        // Resume from what listeners last heard, not from the encoder's read-ahead.
        var heard = Heard();
        if (_paused)
        {
            // Already set when the station was paused.
        }
        else if (heard is { } h)
        {
            _index = h.Segment.QueueIndex;

            // The station waited a while in case the listener came back: don't lose that part.
            var away = _lastTouch == default ? 0 : Math.Max(0, (DateTime.UtcNow - _lastTouch).TotalSeconds);
            _startOffset = Math.Max(0, h.Offset - away - 5);
        }
        else if (_producer is { Silence: false })
        {
            _index = _producer.QueueIndex;
            _startOffset = _producer.StartOffset;
        }

        KillProducer();
        DiscardPending();
        ClearPublished();
        _clearOnPublish = false;
        TrimExpired(0);
        _state = state;
    }

    private double PendingSeconds() => _pending.Sum(s => s.Duration);

    /// <summary>Stops an encoder that is far enough ahead; the next one continues where it left off.</summary>
    private void HoldProducer(Producer p)
    {
        ReadSegments(p);
        var last = _pending.LastOrDefault(s => s.QueueIndex == p.QueueIndex && s.Silence == p.Silence);
        if (!p.Silence)
        {
            // Not while paused: the silence isn't part of the item, so the place must stay put.
            _index = p.QueueIndex;
            _startOffset = last?.SourceEnd ?? p.StartOffset;
        }

        KillProducer();
        _logger.LogDebug("LAN Radio station {Station}: encoder {Ahead:0}s ahead, holding at {Offset:0}s", _config.Id, PendingSeconds(), _startOffset);
    }

    private void StartProducer()
    {
        if (_index >= _queue.Count)
        {
            _index = 0;
        }

        // Jellyfin's daily "Clean Cache Directory" task deletes empty folders in its temp folder,
        // which takes this one whenever the station sat idle. Make sure it is there every time.
        try
        {
            Directory.CreateDirectory(_workDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "LAN Radio station {Station}: could not create {Dir}", _config.Id, _workDir);
        }

        var entry = _queue[_index];
        var id = ++_producerCounter;
        var csv = Path.Combine(_workDir, $"p{id}.csv");
        var psi = new ProcessStartInfo(_ffmpegPath())
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = false,
            CreateNoWindow = true
        };

        var silence = _paused;
        foreach (var arg in silence ? BuildSilenceArguments(id, csv) : BuildArguments(entry, _startOffset, id, csv, _chimeNext))
        {
            psi.ArgumentList.Add(arg);
        }

        var chime = !silence && _chimeNext;
        if (chime)
        {
            _chimeNext = false;
        }

        var producer = new Producer(id, _index, entry, _startOffset, csv) { Silence = silence, Chime = chime };
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.ErrorDataReceived += (_, e) => producer.AddLog(e.Data);
        process.OutputDataReceived += (_, _) => { };

        _logger.LogDebug("LAN Radio {Station}: ffmpeg {Args}", _config.Id, string.Join(' ', psi.ArgumentList));
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            process.Dispose();
            _logger.LogWarning("LAN Radio station {Station}: could not start ffmpeg at {Path}", _config.Id, psi.FileName);
            throw new InvalidOperationException("The server couldn't start ffmpeg, which makes the sound. It may be in the middle of an update. Trying again every few seconds.", ex);
        }

        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        producer.Process = process;
        _producer = producer;
        if (silence)
        {
            _logger.LogInformation("LAN Radio station {Station}: paused, streaming silence", _config.Id);
            return;
        }

        _state = "Playing";
        _logger.LogInformation("LAN Radio station {Station}: playing {Title} from {Offset:0}s", _config.Id, entry.Title, _startOffset);
    }

    // While paused for everyone the station streams silence (in the station's own format), so
    // every player keeps "playing": phones don't suspend the page, and Resume reaches them all.
    // It isn't complete silence but a 30 Hz tone at -60 dB, far too low and faint to hear: browsers
    // freeze a background page after a few minutes when the sound it plays is truly silent.
    private IEnumerable<string> BuildSilenceArguments(int id, string csv)
    {
        var seg = _segmentSeconds.ToString(CultureInfo.InvariantCulture);
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-loglevel", "error",
            "-readrate", ReadRate, "-readrate_initial_burst", (_segmentSeconds * (_leadSegments + 1) + 2).ToString(CultureInfo.InvariantCulture),
            "-f", "lavfi", "-i", "aevalsrc=0.001*sin(2*PI*30*t)|0.001*sin(2*PI*30*t):s=48000"
        };

        var audio = new[] { "-c:a", "aac", "-b:a", _config.AudioBitrateKbps.ToString(CultureInfo.InvariantCulture) + "k", "-ac", "2", "-ar", "48000" };
        if (_config.IsVideo)
        {
            var h = Math.Min(720, Math.Clamp(_config.VideoMaxHeight, 144, 2160)) / 2 * 2;
            var w = (h * 16 / 9) / 2 * 2;
            args.AddRange(new[]
            {
                "-filter_complex", $"[0:a:0]asplit[a][w];[w]showwaves=s={w}x{h}:mode=cline:rate=25:colors=0x3a4552,format=yuv420p[v]",
                "-map", "[v]", "-map", "[a]",
                "-c:v", "libx264", "-preset", "veryfast", "-profile:v", "high", "-pix_fmt", "yuv420p", "-b:v", "300k",
                "-force_key_frames", "expr:gte(t,n_forced*" + seg + ")", "-sc_threshold", "0"
            });
        }
        else
        {
            args.AddRange(new[] { "-map", "0:a:0" });
        }

        args.AddRange(audio);
        args.AddRange(new[]
        {
            "-f", "segment", "-segment_time", seg, "-segment_time_delta", "0.05", "-segment_format", "mpegts",
            "-segment_list", csv, "-segment_list_type", "csv", "-segment_list_flags", "+live",
            Path.Combine(_workDir, $"p{id}_%05d.ts")
        });
        return args;
    }

    // Two rising notes mixed into the first second after a resume, so every device (also a locked
    // phone or a Chromecast) plays them at the same moment. Same notes as chime() in player.html.
    // They start half a second in, as a device may need that long to switch over; resuming goes
    // back a second, so they don't cover anything new.
    private static string ChimeFilter()
    {
        static string Note(int hz, string at) => $"gte(t,{at})*sin(2*PI*{hz}*(t-{at}))*min((t-{at})*100,1)*exp(-26*max(t-{at},0))";
        var notes = "0.28*(" + Note(523, "0.5") + "+" + Note(784, "0.61") + ")";
        // Added sample by sample: mixing in a second source (amix) makes ffmpeg hang on files with video.
        return $"aresample=48000,aformat=channel_layouts=stereo,aeval=exprs='val(0)+if(lt(t,1.2),{notes})|val(1)+if(lt(t,1.2),{notes})':c=same";
    }

    private IEnumerable<string> BuildArguments(MediaEntry entry, double offset, int id, string csv, bool chime)
    {
        var seg = _segmentSeconds.ToString(CultureInfo.InvariantCulture);
        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error", "-fflags", "+genpts" };

        // Read at real-time speed after a short burst, so the station has a small buffer
        // that hides the gap while ffmpeg starts on the next item.
        args.AddRange(new[] { "-readrate", ReadRate, "-readrate_initial_burst", (_segmentSeconds * (_leadSegments + 1) + 2).ToString(CultureInfo.InvariantCulture) });
        if (offset > 0.5)
        {
            args.AddRange(new[] { "-ss", offset.ToString("0.###", CultureInfo.InvariantCulture) });
        }

        args.AddRange(new[] { "-i", entry.Path });

        var audio = new[] { "-c:a", "aac", "-b:a", _config.AudioBitrateKbps.ToString(CultureInfo.InvariantCulture) + "k", "-ac", "2", "-ar", "48000" };

        if (_config.IsVideo)
        {
            var height = Math.Clamp(_config.VideoMaxHeight, 144, 2160).ToString(CultureInfo.InvariantCulture);
            var vb = Math.Clamp(_config.VideoBitrateKbps, 200, 50000);
            string[] video =
            {
                "-c:v", "libx264", "-preset", "veryfast", "-profile:v", "high", "-pix_fmt", "yuv420p",
                "-b:v", vb + "k", "-maxrate", vb + "k", "-bufsize", (vb * 2) + "k",
                "-force_key_frames", "expr:gte(t,n_forced*" + seg + ")", "-sc_threshold", "0"
            };

            if (entry.HasVideo)
            {
                args.AddRange(new[] { "-map", "0:V:0", "-map", "0:a:0?", "-sn", "-dn" });
                args.AddRange(new[] { "-vf", "scale=-2:'trunc(min(" + height + ",ih)/2)*2'" });
                args.AddRange(video);
                args.AddRange(audio);
                if (chime)
                {
                    args.AddRange(new[] { "-af", ChimeFilter() });
                }
            }
            else
            {
                // Audio item on a video station: draw a waveform so there is something to watch.
                var h = Math.Min(720, Math.Clamp(_config.VideoMaxHeight, 144, 2160)) / 2 * 2;
                var w = (h * 16 / 9) / 2 * 2;
                args.AddRange(new[]
                {
                    "-filter_complex",
                    "[0:a:0]" + (chime ? ChimeFilter() + "," : string.Empty) + $"asplit[a][w];[w]showwaves=s={w}x{h}:mode=cline:rate=25:colors=0x00a4dc,format=yuv420p[v]",
                    "-map", "[v]", "-map", "[a]", "-sn", "-dn"
                });
                args.AddRange(video);
                args.AddRange(audio);
            }
        }
        else
        {
            args.AddRange(new[] { "-map", "0:a:0", "-vn", "-sn", "-dn" });
            args.AddRange(audio);
            if (chime)
            {
                args.AddRange(new[] { "-af", ChimeFilter() });
            }
        }

        args.AddRange(new[]
        {
            "-f", "segment",
            "-segment_time", seg,
            "-segment_time_delta", "0.05",
            "-segment_format", "mpegts",
            "-segment_list", csv,
            "-segment_list_type", "csv",
            "-segment_list_flags", "+live",
            Path.Combine(_workDir, $"p{id}_%05d.ts")
        });

        return args;
    }

    private void PollProducer()
    {
        var p = _producer;
        if (p is null)
        {
            return;
        }

        var exited = p.Process?.HasExited ?? true;
        ReadSegments(p);
        if (!exited)
        {
            return;
        }

        p.Process?.WaitForExit(); // flush async stderr
        ReadSegments(p);
        var code = p.Process?.ExitCode ?? -1;
        _producer = null;
        TryDelete(p.CsvPath);

        if (p.Silence)
        {
            // Filler never ends on its own; if it died, the next tick starts another.
            if (p.SegmentCount == 0)
            {
                _logger.LogWarning("LAN Radio station {Station}: silence encoder failed (exit {Code}): {Log}", _config.Id, code, p.LogTail());
                _retryAfter = DateTime.UtcNow.AddSeconds(5);
            }

            p.Process?.Dispose();
            return;
        }

        if (p.SegmentCount == 0 && p.Chime)
        {
            // Never lose an item over the chime: play the same spot again without it.
            _logger.LogWarning("LAN Radio station {Station}: could not add the chime (exit {Code}): {Log}", _config.Id, code, p.LogTail());
            p.Process?.Dispose();
            return;
        }

        if (p.SegmentCount == 0)
        {
            _consecutiveFailures++;
            _logger.LogWarning("LAN Radio station {Station}: ffmpeg failed on {Path} (exit {Code}): {Log}", _config.Id, p.Entry.Path, code, p.LogTail());
            _error = "Could not play \"" + p.Entry.Title + "\": " + p.LogTail();
            _errorAt = DateTime.UtcNow;
            if (_consecutiveFailures >= Math.Min(_queue.Count, 5))
            {
                _state = "Error";
                _retryAfter = DateTime.UtcNow.AddSeconds(30);
                _consecutiveFailures = 0;
            }
        }
        else
        {
            _consecutiveFailures = 0;
            _error = null;
            if (code != 0)
            {
                _logger.LogWarning("LAN Radio station {Station}: ffmpeg exited with {Code} on {Path}: {Log}", _config.Id, code, p.Entry.Path, p.LogTail());
            }
        }

        p.Process?.Dispose();

        // Advance to the next item.
        _startOffset = 0;
        _index = p.QueueIndex + 1;
        if (_index >= _queue.Count)
        {
            if (_config.Loop)
            {
                _index = 0;
                if (_config.Shuffle)
                {
                    _queue.Clear(); // reshuffle on the next tick
                }
            }
            else
            {
                _finished = true;
                _state = "Finished";
            }
        }
    }

    private void ReadSegments(Producer p)
    {
        if (!File.Exists(p.CsvPath))
        {
            return;
        }

        string text;
        try
        {
            using var fs = new FileStream(p.CsvPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            text = reader.ReadToEnd();
        }
        catch (IOException)
        {
            return;
        }

        var lines = text.Split('\n');

        // The last element is either empty or a line still being written.
        for (var i = p.LinesRead; i < lines.Length - 1; i++)
        {
            var parts = lines[i].Trim().Split(',');
            p.LinesRead = i + 1;
            if (parts.Length < 3
                || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var start)
                || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var end))
            {
                continue;
            }

            var duration = end - start;
            if (duration <= 0.05)
            {
                TryDelete(Path.Combine(_workDir, parts[0]));
                continue;
            }

            _pending.Enqueue(new Segment
            {
                FileName = parts[0],
                Duration = duration,
                Discontinuity = p.SegmentCount == 0,
                QueueIndex = p.QueueIndex,
                Entry = p.Entry,
                SourceEnd = p.StartOffset + end,
                Silence = p.Silence
            });
            p.SegmentCount++;
        }
    }

    // Every segment gets an "air time": the wall-clock moment listeners should start hearing it.
    // Air times run continuously at real-time speed. A segment is published _leadSegments ahead of
    // its air time so players have it buffered, and players lock their position to the server
    // clock (via EXT-X-PROGRAM-DATE-TIME), so all devices play the same audio at the same moment.
    private void Publish(DateTime now)
    {
        while (_pending.Count > 0)
        {
            var seg = _pending.Peek();
            if (_clearOnPublish)
            {
                ClearPublished();
                _clearOnPublish = false;
            }

            if (_nextAir == default || _nextAir < now.AddSeconds(1))
            {
                // Fresh start, after a seek, or ffmpeg fell behind: (re)start the clock just ahead of now.
                _nextAir = now.AddSeconds(1.5);
            }

            if (now < _nextAir.AddSeconds(-_leadSegments * _segmentSeconds))
            {
                break;
            }

            _pending.Dequeue();
            seg.Sequence = _nextSequence++;
            seg.Air = _nextAir;
            _nextAir = _nextAir.AddSeconds(seg.Duration);
            _published.Add(seg);
            if (_state == "Starting")
            {
                _state = "Playing";
            }

            while (_published.Count > _leadSegments + PastSegments)
            {
                RemoveOldest();
            }

            TrimExpired(KeepExpired);
        }
    }

    private void RemoveOldest()
    {
        var old = _published[0];
        _published.RemoveAt(0);
        if (old.Discontinuity)
        {
            _discontinuitySequence++;
        }

        _expired.Enqueue(old);
    }

    private void ClearPublished()
    {
        while (_published.Count > 0)
        {
            RemoveOldest();
        }

        _nextAir = default;
    }

    /// <summary>The segment listeners are hearing now, and how far into its item that is.</summary>
    private (Segment Segment, double Offset)? Heard()
    {
        var now = DateTime.UtcNow;
        Segment? h = null;
        foreach (var s in _published)
        {
            if (s.Air <= now && !s.Silence)
            {
                h = s;
            }
        }

        h ??= _published.FirstOrDefault(s => !s.Silence);
        if (h is null)
        {
            return null;
        }

        var into = Math.Clamp((now - h.Air).TotalSeconds, 0, h.Duration);
        return (h, h.SourceEnd - h.Duration + into);
    }

    private void TrimExpired(int keep)
    {
        while (_expired.Count > keep)
        {
            TryDelete(Path.Combine(_workDir, _expired.Dequeue().FileName));
        }
    }

    private void DiscardPending()
    {
        while (_pending.Count > 0)
        {
            TryDelete(Path.Combine(_workDir, _pending.Dequeue().FileName));
        }
    }

    private void KillProducer()
    {
        var p = _producer;
        if (p is null)
        {
            return;
        }

        _producer = null;
        try
        {
            if (p.Process is { HasExited: false })
            {
                p.Process.Kill(true);
                p.Process.WaitForExit(3000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }

        p.Process?.Dispose();
        ReadSegmentsToDiscard(p);
        TryDelete(p.CsvPath);
    }

    private void ReadSegmentsToDiscard(Producer p)
    {
        // Delete any segment files the killed process left behind.
        try
        {
            foreach (var f in Directory.EnumerateFiles(_workDir, $"p{p.Id}_*.ts"))
            {
                var name = Path.GetFileName(f);
                if (!_published.Any(s => s.FileName == name) && !_expired.Any(s => s.FileName == name) && !_pending.Any(s => s.FileName == name))
                {
                    TryDelete(f);
                }
            }
        }
        catch (IOException)
        {
        }
    }

    private void SavePosition()
    {
        _lastSave = DateTime.UtcNow;
        Guid itemId;
        double offset;
        if ((_paused || _idle) && _index < _queue.Count)
        {
            itemId = _queue[_index].ItemId;
            offset = _startOffset;
        }
        else if (Heard() is { } heard)
        {
            itemId = heard.Segment.Entry.ItemId;
            offset = Math.Max(0, heard.Offset - 5);
        }
        else
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
            var json = JsonSerializer.Serialize(new SavedPosition
            {
                ItemId = itemId,
                Offset = offset,
                Paused = _paused,
                SleepItemId = _sleepStopped ? _sleepPlace?.ItemId : null,
                SleepOffset = _sleepStopped ? _sleepPlace?.Position ?? 0 : 0
            });
            File.WriteAllText(_statePath, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "LAN Radio: could not save position");
        }
    }

    private void LoadSavedPosition()
    {
        try
        {
            if (File.Exists(_statePath))
            {
                var saved = JsonSerializer.Deserialize<SavedPosition>(File.ReadAllText(_statePath));
                if (saved is not null)
                {
                    _resumeItemId = saved.ItemId;
                    _startOffset = saved.Offset;
                    if (saved.Paused)
                    {
                        // Stay paused across a server restart: a phone that still has the page open
                        // would otherwise set the station playing with nobody listening.
                        _paused = true;
                        _state = "Paused";
                    }

                    if (saved.SleepItemId is { } sleepItem)
                    {
                        _sleepPlace = new Place(sleepItem, saved.SleepOffset);
                        _sleepStopped = true;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _logger.LogDebug(ex, "LAN Radio: could not read saved position");
        }
    }

    private void ResetWorkDir()
    {
        TryDeleteDirectory(_workDir);
        Directory.CreateDirectory(_workDir);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class Segment
    {
        public long Sequence { get; set; }

        public string FileName { get; init; } = string.Empty;

        public double Duration { get; init; }

        public bool Discontinuity { get; init; }

        public int QueueIndex { get; init; }

        public Guid ItemId => Entry.ItemId;

        public MediaEntry Entry { get; init; } = new();

        public double SourceEnd { get; init; }

        public DateTime Air { get; set; }

        /// <summary>Gets a value indicating whether this is filler silence streamed while paused.</summary>
        public bool Silence { get; init; }
    }

    private sealed class Producer
    {
        private readonly Queue<string> _log = new();

        public Producer(int id, int queueIndex, MediaEntry entry, double startOffset, string csvPath)
        {
            Id = id;
            QueueIndex = queueIndex;
            Entry = entry;
            StartOffset = startOffset;
            CsvPath = csvPath;
        }

        public int Id { get; }

        public int QueueIndex { get; }

        public MediaEntry Entry { get; }

        public double StartOffset { get; }

        public string CsvPath { get; }

        public bool Silence { get; init; }

        public bool Chime { get; init; }

        public Process? Process { get; set; }

        public int LinesRead { get; set; }

        public int SegmentCount { get; set; }

        public void AddLog(string? line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            lock (_log)
            {
                _log.Enqueue(line);
                while (_log.Count > 8)
                {
                    _log.Dequeue();
                }
            }
        }

        public string LogTail()
        {
            lock (_log)
            {
                return _log.Count == 0 ? "(no output)" : string.Join(" | ", _log);
            }
        }
    }

    private sealed record Command(string Name, int? Index, double? Position);

    private sealed class SavedPosition
    {
        public Guid ItemId { get; set; }

        public double Offset { get; set; }

        public bool Paused { get; set; }

        public Guid? SleepItemId { get; set; }

        public double SleepOffset { get; set; }
    }
}

/// <summary>Station state for casting.</summary>
/// <param name="JumpId">Increments on every seek / pause / resume.</param>
/// <param name="JumpReady">Whether the audio after the last jump is published.</param>
/// <param name="Title">Current title.</param>
/// <param name="Subtitle">Current subtitle.</param>
/// <param name="ImageItemId">Item with artwork.</param>
public sealed record CastSnapshot(long JumpId, bool JumpReady, string Title, string? Subtitle, Guid? ImageItemId);
