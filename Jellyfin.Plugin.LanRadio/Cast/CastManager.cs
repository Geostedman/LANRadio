using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.LanRadio.Radio;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LanRadio.Cast;

/// <summary>A Cast device on the network.</summary>
/// <param name="Address">IP address.</param>
/// <param name="Name">Friendly name.</param>
/// <param name="Model">Model name.</param>
public sealed record CastDevice(string Address, string Name, string? Model);

/// <summary>
/// Finds Chromecasts / Google speakers and casts stations to them. The server talks to the
/// device itself, so casting works from any browser (no HTTPS, no Cast SDK on the phone).
/// </summary>
public sealed class CastManager : IDisposable
{
    private static readonly TimeSpan DiscoveryCache = TimeSpan.FromMinutes(2);
    private readonly ILogger<CastManager> _logger;
    private readonly StationManager _stations;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly SemaphoreSlim _discoverLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private List<CastDevice> _devices = new();
    private DateTime _discoveredAt;

    /// <summary>Initializes a new instance of the <see cref="CastManager"/> class.</summary>
    /// <param name="stations">Station manager.</param>
    /// <param name="logger">Logger.</param>
    public CastManager(StationManager stations, ILogger<CastManager> logger)
    {
        _stations = stations;
        _logger = logger;
        _ = Task.Run(() => MonitorAsync(_cts.Token));
    }

    /// <summary>Devices currently casting a station.</summary>
    /// <param name="stationId">Station id.</param>
    /// <returns>Devices.</returns>
    public IReadOnlyList<CastDevice> CastingTo(string stationId)
        => _sessions.Values.Where(s => s.StationId == stationId).Select(s => s.Device).ToList();

    /// <summary>Finds Cast devices (cached for two minutes unless refresh is set).</summary>
    /// <param name="refresh">Ignore the cache.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Devices, sorted by name.</returns>
    public async Task<IReadOnlyList<CastDevice>> DiscoverAsync(bool refresh, CancellationToken ct)
    {
        await _discoverLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!refresh && _devices.Count > 0 && DateTime.UtcNow - _discoveredAt < DiscoveryCache)
            {
                return _devices;
            }

            var addresses = new HashSet<string>();
            foreach (var a in (StationManager.Configuration.CastDeviceAddresses ?? string.Empty)
                         .Split(new[] { ',', ';', ' ', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                addresses.Add(a);
            }

            // mDNS is the normal way; some networks (and some hosts' firewalls) drop it, so also
            // look for the Cast port on the server's own subnets.
            var mdns = MdnsAsync(ct);
            var scan = ScanAsync(ct);
            foreach (var a in await mdns.ConfigureAwait(false))
            {
                addresses.Add(a);
            }

            foreach (var a in await scan.ConfigureAwait(false))
            {
                addresses.Add(a);
            }

            var found = await Task.WhenAll(addresses.Select(a => DescribeAsync(a, ct))).ConfigureAwait(false);
            _devices = found.Where(d => d is not null).Select(d => d!).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
            _discoveredAt = DateTime.UtcNow;
            _logger.LogInformation("LAN Radio: found {Count} Cast device(s)", _devices.Count);
            return _devices;
        }
        finally
        {
            _discoverLock.Release();
        }
    }

    /// <summary>Casts a station to a device.</summary>
    /// <param name="station">Station.</param>
    /// <param name="address">Device IP.</param>
    /// <param name="baseUrl">Server address the device can reach, e.g. http://192.168.1.20:8096.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The device.</returns>
    public async Task<CastDevice> StartAsync(Station station, string address, string baseUrl, CancellationToken ct)
    {
        var device = (await DiscoverAsync(false, ct).ConfigureAwait(false)).FirstOrDefault(d => d.Address == address)
                     ?? await DescribeAsync(address, ct).ConfigureAwait(false)
                     ?? throw new InvalidOperationException("No Cast device answered at " + address + ".");

        var session = new Session(station.Config.Id, device, baseUrl.TrimEnd('/'));
        _sessions[address] = session;
        try
        {
            await LoadAsync(session, station, ct).ConfigureAwait(false);
        }
        catch
        {
            _sessions.TryRemove(address, out _);
            throw;
        }

        _logger.LogInformation("LAN Radio: casting {Station} to {Device} ({Address})", station.Config.Id, device.Name, address);
        return device;
    }

    /// <summary>Stops casting to a device.</summary>
    /// <param name="address">Device IP.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task StopAsync(string address, CancellationToken ct)
    {
        _sessions.TryRemove(address, out var session);
        await using var client = await CastClient.ConnectAsync(address, ct).ConfigureAwait(false);
        var status = await client.GetReceiverStatusAsync(ct).ConfigureAwait(false);
        var app = CastClient.FindApp(status, CastClient.DefaultMediaReceiver);
        if (app is { } a && (session is null || session.SessionId is null || session.SessionId == a.SessionId))
        {
            await client.StopAsync(a.SessionId, ct).ConfigureAwait(false);
        }

        _logger.LogInformation("LAN Radio: stopped casting to {Address}", address);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
        _http.Dispose();
        _discoverLock.Dispose();
    }

    private async Task LoadAsync(Session s, Station station, CancellationToken ct)
    {
        var info = station.CastInfo();
        var url = $"{s.BaseUrl}/Radio/{Uri.EscapeDataString(s.StationId)}/live.m3u8?c=cast-{Uri.EscapeDataString(s.Device.Address)}";
        var image = info.ImageItemId is { } img ? $"{s.BaseUrl}/Items/{img:N}/Images/Primary?maxHeight=720" : null;
        await using var client = await CastClient.ConnectAsync(s.Device.Address, ct).ConfigureAwait(false);
        s.SessionId = await client.LoadAsync(url, "application/x-mpegurl", info.Title, info.Subtitle ?? station.Config.Name, image, ct).ConfigureAwait(false);
        s.JumpId = info.JumpId;
        s.CheckedAt = DateTime.UtcNow;
    }

    // Keeps casts in step with the station: reloads after a seek / pause / resume (the TV's player
    // can't follow the live window jumping), and forgets casts stopped from the TV or phone app.
    private async Task MonitorAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(2000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            foreach (var (address, s) in _sessions.ToArray())
            {
                try
                {
                    var station = _stations.Get(s.StationId);
                    if (station is null)
                    {
                        _sessions.TryRemove(address, out _);
                        continue;
                    }

                    var info = station.CastInfo();
                    if (info.JumpId != s.JumpId && info.JumpReady)
                    {
                        _logger.LogDebug("LAN Radio: station {Station} jumped, reloading cast on {Address}", s.StationId, address);
                        await LoadAsync(s, station, ct).ConfigureAwait(false);
                        continue;
                    }

                    if (DateTime.UtcNow - s.CheckedAt > TimeSpan.FromSeconds(15))
                    {
                        s.CheckedAt = DateTime.UtcNow;
                        await using var client = await CastClient.ConnectAsync(address, ct).ConfigureAwait(false);
                        var app = CastClient.FindApp(await client.GetReceiverStatusAsync(ct).ConfigureAwait(false), CastClient.DefaultMediaReceiver);
                        if (app is null || (s.SessionId is not null && app.Value.SessionId != s.SessionId))
                        {
                            _logger.LogInformation("LAN Radio: cast on {Address} ended on the device", address);
                            _sessions.TryRemove(address, out _);
                        }

                        s.Failures = 0;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    s.Failures++;
                    _logger.LogDebug(ex, "LAN Radio: cast check failed for {Address}", address);
                    if (s.Failures >= 5)
                    {
                        _sessions.TryRemove(address, out _);
                    }
                }
            }
        }
    }

    private async Task<CastDevice?> DescribeAsync(string address, CancellationToken ct)
    {
        try
        {
            using var r = await _http.GetAsync($"http://{address}:8008/setup/eureka_info?params=name,device_info", ct).ConfigureAwait(false);
            if (r.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                var name = doc.RootElement.TryGetProperty("name", out var n) ? n.GetString() : null;
                string? model = null;
                if (doc.RootElement.TryGetProperty("device_info", out var di) && di.TryGetProperty("model_name", out var m))
                {
                    model = m.GetString();
                }

                return new CastDevice(address, string.IsNullOrWhiteSpace(name) ? "Cast device " + address : name!, model);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
        }

        // Newer firmware hides that page; the Cast port answering is enough.
        return await PortOpenAsync(address, 8009, 1500, ct).ConfigureAwait(false) ? new CastDevice(address, "Cast device " + address, null) : null;
    }

    private static async Task<bool> PortOpenAsync(string address, int port, int timeoutMs, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        try
        {
            await tcp.ConnectAsync(address, port, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<List<string>> ScanAsync(CancellationToken ct)
    {
        var targets = new List<string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
        {
            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.PrefixLength < 22 || IPAddress.IsLoopback(ua.Address))
                {
                    continue;
                }

                var b = ua.Address.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254)
                {
                    continue;
                }

                // The /24 around the server's address (homes almost always use one).
                for (var i = 1; i < 255; i++)
                {
                    if (i != b[3])
                    {
                        targets.Add($"{b[0]}.{b[1]}.{b[2]}.{i}");
                    }
                }
            }
        }

        var found = new ConcurrentBag<string>();
        using var gate = new SemaphoreSlim(64);
        await Task.WhenAll(targets.Distinct().Select(async ip =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (await PortOpenAsync(ip, 8009, 1500, ct).ConfigureAwait(false))
                {
                    found.Add(ip);
                }
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);
        return found.ToList();
    }

    private async Task<List<string>> MdnsAsync(CancellationToken ct)
    {
        var result = new HashSet<string>();
        try
        {
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            // PTR query for _googlecast._tcp.local, asking for unicast replies (QU bit).
            var q = new List<byte> { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
            foreach (var label in "_googlecast._tcp.local".Split('.'))
            {
                q.Add((byte)label.Length);
                q.AddRange(Encoding.ASCII.GetBytes(label));
            }

            q.AddRange(new byte[] { 0, 0, 12, 0x80, 1 });
            var packet = q.ToArray();
            var group = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353);
            var marker = Encoding.ASCII.GetBytes("_googlecast");
            var end = DateTime.UtcNow.AddSeconds(2);
            for (var i = 0; i < 2; i++)
            {
                await udp.SendAsync(packet, group, ct).ConfigureAwait(false);
            }

            while (DateTime.UtcNow < end)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(end - DateTime.UtcNow);
                try
                {
                    var r = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                    if (r.Buffer.AsSpan().IndexOf(marker) >= 0 && r.RemoteEndPoint.AddressFamily == AddressFamily.InterNetwork)
                    {
                        result.Add(r.RemoteEndPoint.Address.ToString());
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        catch (SocketException ex)
        {
            _logger.LogDebug(ex, "LAN Radio: mDNS discovery failed");
        }

        return result.ToList();
    }

    private sealed class Session
    {
        public Session(string stationId, CastDevice device, string baseUrl)
        {
            StationId = stationId;
            Device = device;
            BaseUrl = baseUrl;
        }

        public string StationId { get; }

        public CastDevice Device { get; }

        public string BaseUrl { get; }

        public string? SessionId { get; set; }

        public long JumpId { get; set; }

        public DateTime CheckedAt { get; set; }

        public int Failures { get; set; }
    }
}
