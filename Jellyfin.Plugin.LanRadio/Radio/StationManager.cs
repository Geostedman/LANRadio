using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.LanRadio.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LanRadio.Radio;

/// <summary>
/// Owns the running stations and keeps them in step with the plugin configuration.
/// </summary>
public sealed class StationManager : IHostedService, IDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<string, (string Signature, Station Station)> _stations = new(StringComparer.OrdinalIgnoreCase);
    private readonly QueueBuilder _queueBuilder;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly IApplicationPaths _paths;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<StationManager> _logger;
    private Plugin? _subscribed;
    private bool _stopped;

    /// <summary>
    /// Initializes a new instance of the <see cref="StationManager"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="mediaEncoder">Media encoder (for the ffmpeg path).</param>
    /// <param name="chapterManager">Chapter manager.</param>
    /// <param name="paths">App paths.</param>
    /// <param name="loggerFactory">Logger factory.</param>
    public StationManager(ILibraryManager libraryManager, IMediaEncoder mediaEncoder, MediaBrowser.Controller.Chapters.IChapterManager chapterManager, IApplicationPaths paths, ILoggerFactory loggerFactory)
    {
        _queueBuilder = new QueueBuilder(libraryManager);
        Chapters = new ChapterProvider(chapterManager, mediaEncoder, loggerFactory.CreateLogger<ChapterProvider>());
        _mediaEncoder = mediaEncoder;
        _paths = paths;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<StationManager>();
    }

    /// <summary>Gets the chapter provider.</summary>
    public ChapterProvider Chapters { get; }

    /// <summary>Gets the plugin configuration.</summary>
    public static PluginConfiguration Configuration => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        Reconcile();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _stopped = true;
            if (_subscribed is not null)
            {
                _subscribed.ConfigurationChanged -= OnConfigurationChanged;
                _subscribed = null;
            }

            foreach (var (_, station) in _stations.Values)
            {
                station.Stop();
            }

            _stations.Clear();
        }

        return Task.CompletedTask;
    }

    /// <summary>Gets a running station.</summary>
    /// <param name="id">Station id.</param>
    /// <returns>The station or null.</returns>
    public Station? Get(string id)
    {
        EnsureSubscribed();
        lock (_lock)
        {
            return _stations.TryGetValue(id, out var s) ? s.Station : null;
        }
    }

    /// <summary>Gets all running stations.</summary>
    /// <returns>Stations.</returns>
    public IReadOnlyList<Station> All()
    {
        EnsureSubscribed();
        lock (_lock)
        {
            return _stations.Values.Select(v => v.Station).OrderBy(s => s.Config.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        StopAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    private void EnsureSubscribed()
    {
        if (_subscribed is null && Plugin.Instance is not null)
        {
            Reconcile();
        }
    }

    private void OnConfigurationChanged(object? sender, BasePluginConfiguration e) => Reconcile();

    private void Reconcile()
    {
        lock (_lock)
        {
            if (_stopped)
            {
                return;
            }

            var plugin = Plugin.Instance;
            if (plugin is null)
            {
                return;
            }

            if (_subscribed is null)
            {
                plugin.ConfigurationChanged += OnConfigurationChanged;
                _subscribed = plugin;
            }

            var config = plugin.Configuration;
            var wanted = new Dictionary<string, StationConfig>(StringComparer.OrdinalIgnoreCase);
            foreach (var sc in config.Stations)
            {
                sc.Id = Slug(sc.Id, sc.Name);
                if (sc.Enabled && !wanted.ContainsKey(sc.Id))
                {
                    wanted[sc.Id] = sc;
                }
            }

            foreach (var id in _stations.Keys.ToList())
            {
                var signature = wanted.TryGetValue(id, out var sc) ? Signature(sc, config) : null;
                if (signature != _stations[id].Signature)
                {
                    _logger.LogInformation("LAN Radio: stopping station {Station}", id);
                    _stations[id].Station.Stop();
                    _stations.Remove(id);
                }
            }

            var workRoot = Path.Combine(_paths.TempDirectory, "lanradio");
            var stateRoot = plugin.DataFolderPath;
            foreach (var (id, sc) in wanted)
            {
                if (_stations.ContainsKey(id))
                {
                    continue;
                }

                var station = new Station(sc, config.SegmentSeconds, () => _mediaEncoder.EncoderPath, _queueBuilder, workRoot, stateRoot, _loggerFactory.CreateLogger<Station>(), config.BufferSeconds);
                station.Start();
                _stations[id] = (Signature(sc, config), station);
                _logger.LogInformation("LAN Radio: started station {Station} ({Name})", id, sc.Name);
            }
        }
    }

    private static string Signature(StationConfig sc, PluginConfiguration config)
        => JsonSerializer.Serialize(sc) + "|" + config.SegmentSeconds + "|" + config.BufferSeconds;

    /// <summary>Makes a URL-safe id.</summary>
    /// <param name="id">Requested id.</param>
    /// <param name="name">Fallback name.</param>
    /// <returns>Slug.</returns>
    public static string Slug(string? id, string? name)
    {
        var source = string.IsNullOrWhiteSpace(id) ? name ?? "station" : id;
        var chars = source.Trim().ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray();
        var slug = string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return string.IsNullOrEmpty(slug) ? "station" : slug[..Math.Min(slug.Length, 40)];
    }
}
