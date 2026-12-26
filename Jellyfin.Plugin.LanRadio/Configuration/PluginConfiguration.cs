using System;
using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.LanRadio.Configuration;

/// <summary>
/// Plugin configuration.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets the stations.</summary>
#pragma warning disable CA2227, CA1002 // XML serializer needs a settable list
    public List<StationConfig> Stations { get; set; } = new();
#pragma warning restore CA2227, CA1002

    /// <summary>Gets or sets a value indicating whether clients outside the LAN may listen.</summary>
    public bool AllowRemoteListeners { get; set; }

    /// <summary>Gets or sets a value indicating whether listeners may skip / seek the station.</summary>
    public bool AllowListenerControls { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether listeners can set a sleep timer that pauses the station for everyone.</summary>
    public bool AllowSleepTimer { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether listeners can cast stations to Chromecasts / Google speakers.</summary>
    public bool AllowCasting { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether stations appear on Jellyfin's home page and top bar.</summary>
    public bool ShowInJellyfin { get; set; } = true;

    /// <summary>Gets or sets extra Cast device addresses (comma separated) for networks where discovery doesn't find them.</summary>
    public string CastDeviceAddresses { get; set; } = string.Empty;

    /// <summary>Gets or sets the HLS segment length in seconds (2-10). Lower = less delay between join and audio.</summary>
    public int SegmentSeconds { get; set; } = 4;

    /// <summary>Gets or sets how many seconds ahead listeners download, to get through weak spots in their connection.</summary>
    public int BufferSeconds { get; set; } = 60;

    /// <summary>Gets or sets the URL of hls.js used by browsers without native HLS (e.g. desktop Firefox).</summary>
    public string HlsJsUrl { get; set; } = "https://cdn.jsdelivr.net/npm/hls.js@1/dist/hls.min.js";
}

/// <summary>
/// One station.
/// </summary>
public class StationConfig
{
    /// <summary>Gets or sets the URL slug, e.g. "audiobooks" → /Radio/audiobooks/.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the display name.</summary>
    public string Name { get; set; } = "My Station";

    /// <summary>Gets or sets a value indicating whether the station is enabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets the Jellyfin item id of the source (playlist, album, folder, collection, series, single item).</summary>
    public string SourceItemId { get; set; } = string.Empty;

    /// <summary>Gets or sets the source display name (informational only).</summary>
    public string SourceName { get; set; } = string.Empty;

    /// <summary>Gets or sets the mode: "Audio" or "Video".</summary>
    public string Mode { get; set; } = "Audio";

    /// <summary>Gets or sets a value indicating whether to shuffle the queue.</summary>
    public bool Shuffle { get; set; }

    /// <summary>Gets or sets a value indicating whether to start over after the last item.</summary>
    public bool Loop { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the station pauses (and remembers its position) when nobody is listening.
    /// Great for audiobooks. When false the station runs 24/7 like real radio.
    /// </summary>
    public bool PauseWhenNoListeners { get; set; } = true;

    /// <summary>Gets or sets the AAC audio bitrate in kbps.</summary>
    public int AudioBitrateKbps { get; set; } = 128;

    /// <summary>Gets or sets the max video height (video mode).</summary>
    public int VideoMaxHeight { get; set; } = 720;

    /// <summary>Gets or sets the video bitrate in kbps (video mode).</summary>
    public int VideoBitrateKbps { get; set; } = 3000;

    /// <summary>Gets a value indicating whether this is a video station.</summary>
    public bool IsVideo => string.Equals(Mode, "Video", StringComparison.OrdinalIgnoreCase);
}
