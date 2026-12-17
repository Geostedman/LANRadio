using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.LanRadio.Cast;

/// <summary>
/// Minimal Google Cast (CASTV2) sender: TLS to port 8009, length-prefixed protobuf CastMessage
/// frames carrying JSON payloads. Enough to launch the Default Media Receiver, load a stream,
/// read status and stop.
/// </summary>
public sealed class CastClient : IAsyncDisposable
{
    /// <summary>Google's Default Media Receiver app.</summary>
    public const string DefaultMediaReceiver = "CC1AD845";

    private const string NsConnection = "urn:x-cast:com.google.cast.tp.connection";
    private const string NsHeartbeat = "urn:x-cast:com.google.cast.tp.heartbeat";
    private const string NsReceiver = "urn:x-cast:com.google.cast.receiver";
    private const string NsMedia = "urn:x-cast:com.google.cast.media";
    private const string Sender = "sender-lanradio";

    private readonly TcpClient _tcp;
    private readonly SslStream _ssl;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int _requestId;

    private CastClient(TcpClient tcp, SslStream ssl)
    {
        _tcp = tcp;
        _ssl = ssl;
    }

    /// <summary>Connects to a Cast device.</summary>
    /// <param name="host">Device IP.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Connected client.</returns>
    public static async Task<CastClient> ConnectAsync(string host, CancellationToken ct)
    {
        var tcp = new TcpClient();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await tcp.ConnectAsync(host, 8009, timeout.Token).ConfigureAwait(false);
            // Cast devices use self-signed certificates.
            var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, timeout.Token).ConfigureAwait(false);
            var client = new CastClient(tcp, ssl);
            await client.SendAsync(NsConnection, "receiver-0", new JsonObject { ["type"] = "CONNECT" }, ct).ConfigureAwait(false);
            return client;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    /// <summary>Gets the receiver status (running apps, volume).</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The status object.</returns>
    public async Task<JsonObject> GetReceiverStatusAsync(CancellationToken ct)
    {
        var id = NextId();
        await SendAsync(NsReceiver, "receiver-0", new JsonObject { ["type"] = "GET_STATUS", ["requestId"] = id }, ct).ConfigureAwait(false);
        var reply = await WaitAsync(m => m.Namespace == NsReceiver && Id(m.Payload) == id, TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
        return reply.Payload["status"] as JsonObject ?? new JsonObject();
    }

    /// <summary>Finds a running app in a receiver status.</summary>
    /// <param name="status">Receiver status.</param>
    /// <param name="appId">App id.</param>
    /// <returns>Session id and transport id, or null.</returns>
    public static (string SessionId, string TransportId)? FindApp(JsonObject status, string appId)
    {
        if (status["applications"] is JsonArray apps)
        {
            foreach (var a in apps)
            {
                if (a is JsonObject o && (string?)o["appId"] == appId)
                {
                    return ((string?)o["sessionId"] ?? string.Empty, (string?)o["transportId"] ?? string.Empty);
                }
            }
        }

        return null;
    }

    /// <summary>Launches the Default Media Receiver (or reuses it) and loads a live stream.</summary>
    /// <param name="url">Stream URL (must be reachable by the device).</param>
    /// <param name="contentType">MIME type.</param>
    /// <param name="title">Title shown on the TV.</param>
    /// <param name="subtitle">Subtitle shown on the TV.</param>
    /// <param name="imageUrl">Artwork URL, optional.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Session id of the receiver app.</returns>
    public async Task<string> LoadAsync(string url, string contentType, string title, string? subtitle, string? imageUrl, CancellationToken ct)
    {
        var status = await GetReceiverStatusAsync(ct).ConfigureAwait(false);
        var app = FindApp(status, DefaultMediaReceiver);
        if (app is null)
        {
            var id = NextId();
            await SendAsync(NsReceiver, "receiver-0", new JsonObject { ["type"] = "LAUNCH", ["appId"] = DefaultMediaReceiver, ["requestId"] = id }, ct).ConfigureAwait(false);
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (app is null && DateTime.UtcNow < deadline)
            {
                var reply = await WaitAsync(m => m.Namespace == NsReceiver, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                if ((string?)reply.Payload["type"] == "LAUNCH_ERROR")
                {
                    throw new IOException("The device refused to start the media player: " + reply.Payload["reason"]);
                }

                if (reply.Payload["status"] is JsonObject s)
                {
                    app = FindApp(s, DefaultMediaReceiver);
                }
            }

            if (app is null)
            {
                throw new IOException("The media player did not start on the device.");
            }
        }

        var (sessionId, transportId) = app.Value;
        await SendAsync(NsConnection, transportId, new JsonObject { ["type"] = "CONNECT" }, ct).ConfigureAwait(false);

        var metadata = new JsonObject { ["metadataType"] = 0, ["title"] = title };
        if (!string.IsNullOrEmpty(subtitle))
        {
            metadata["subtitle"] = subtitle;
        }

        if (!string.IsNullOrEmpty(imageUrl))
        {
            metadata["images"] = new JsonArray(new JsonObject { ["url"] = imageUrl });
        }

        var loadId = NextId();
        await SendAsync(NsMedia, transportId, new JsonObject
        {
            ["type"] = "LOAD",
            ["requestId"] = loadId,
            ["sessionId"] = sessionId,
            ["autoplay"] = true,
            ["media"] = new JsonObject
            {
                ["contentId"] = url,
                ["contentUrl"] = url,
                ["contentType"] = contentType,
                ["streamType"] = "LIVE",
                ["hlsSegmentFormat"] = "ts",
                ["hlsVideoSegmentFormat"] = "mpeg2_ts",
                ["metadata"] = metadata
            }
        }, ct).ConfigureAwait(false);

        var result = await WaitAsync(m => m.Namespace == NsMedia && Id(m.Payload) == loadId, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        var type = (string?)result.Payload["type"];
        if (type is "LOAD_FAILED" or "LOAD_CANCELLED" or "INVALID_REQUEST")
        {
            throw new IOException("The device could not play the stream (" + type + (result.Payload["reason"] is { } r ? ": " + r : string.Empty) + ").");
        }

        return sessionId;
    }

    /// <summary>Stops an app session on the device.</summary>
    /// <param name="sessionId">Session id.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task StopAsync(string sessionId, CancellationToken ct)
    {
        var id = NextId();
        await SendAsync(NsReceiver, "receiver-0", new JsonObject { ["type"] = "STOP", ["sessionId"] = sessionId, ["requestId"] = id }, ct).ConfigureAwait(false);
        try
        {
            await WaitAsync(m => m.Namespace == NsReceiver && Id(m.Payload) == id, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await SendAsync(NsConnection, "receiver-0", new JsonObject { ["type"] = "CLOSE" }, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }

        await _ssl.DisposeAsync().ConfigureAwait(false);
        _tcp.Dispose();
        _writeLock.Dispose();
    }

    private static int? Id(JsonObject payload) => payload["requestId"] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private int NextId() => Interlocked.Increment(ref _requestId);

    private async Task<(string Namespace, JsonObject Payload)> WaitAsync(Func<(string Namespace, JsonObject Payload), bool> match, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            while (true)
            {
                var msg = await ReadAsync(cts.Token).ConfigureAwait(false);
                if (msg.Namespace == NsHeartbeat && (string?)msg.Payload["type"] == "PING")
                {
                    await SendAsync(NsHeartbeat, msg.Source, new JsonObject { ["type"] = "PONG" }, cts.Token).ConfigureAwait(false);
                    continue;
                }

                if (match((msg.Namespace, msg.Payload)))
                {
                    return (msg.Namespace, msg.Payload);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The Cast device did not answer in time.");
        }
    }

    private async Task SendAsync(string ns, string destination, JsonObject payload, CancellationToken ct)
    {
        var json = payload.ToJsonString();
        using var body = new MemoryStream();
        WriteVarintField(body, 1, 0);                 // protocol_version CASTV2_1_0
        WriteStringField(body, 2, Sender);            // source_id
        WriteStringField(body, 3, destination);       // destination_id
        WriteStringField(body, 4, ns);                // namespace
        WriteVarintField(body, 5, 0);                 // payload_type STRING
        WriteStringField(body, 6, json);              // payload_utf8
        var bytes = body.ToArray();
        var frame = new byte[4 + bytes.Length];
        frame[0] = (byte)(bytes.Length >> 24);
        frame[1] = (byte)(bytes.Length >> 16);
        frame[2] = (byte)(bytes.Length >> 8);
        frame[3] = (byte)bytes.Length;
        bytes.CopyTo(frame, 4);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _ssl.WriteAsync(frame, ct).ConfigureAwait(false);
            await _ssl.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<(string Source, string Namespace, JsonObject Payload)> ReadAsync(CancellationToken ct)
    {
        var head = new byte[4];
        await _ssl.ReadExactlyAsync(head, ct).ConfigureAwait(false);
        var len = (head[0] << 24) | (head[1] << 16) | (head[2] << 8) | head[3];
        if (len <= 0 || len > 1 << 20)
        {
            throw new IOException("Bad Cast frame.");
        }

        var buf = new byte[len];
        await _ssl.ReadExactlyAsync(buf, ct).ConfigureAwait(false);

        string source = string.Empty, ns = string.Empty, json = "{}";
        var pos = 0;
        while (pos < buf.Length)
        {
            var key = (int)ReadVarint(buf, ref pos);
            var field = key >> 3;
            switch (key & 7)
            {
                case 0:
                    ReadVarint(buf, ref pos);
                    break;
                case 2:
                    var l = (int)ReadVarint(buf, ref pos);
                    var s = Encoding.UTF8.GetString(buf, pos, l);
                    pos += l;
                    if (field == 2)
                    {
                        source = s;
                    }
                    else if (field == 4)
                    {
                        ns = s;
                    }
                    else if (field == 6)
                    {
                        json = s;
                    }

                    break;
                default:
                    throw new IOException("Unexpected Cast field type.");
            }
        }

        JsonObject payload;
        try
        {
            payload = JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            payload = new JsonObject();
        }

        return (source, ns, payload);
    }

    private static ulong ReadVarint(byte[] buf, ref int pos)
    {
        ulong result = 0;
        var shift = 0;
        while (true)
        {
            var b = buf[pos++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
        }
    }

    private static void WriteVarint(Stream s, ulong value)
    {
        while (value >= 0x80)
        {
            s.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }

        s.WriteByte((byte)value);
    }

    private static void WriteVarintField(Stream s, int field, ulong value)
    {
        WriteVarint(s, (ulong)(field << 3));
        WriteVarint(s, value);
    }

    private static void WriteStringField(Stream s, int field, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteVarint(s, (ulong)((field << 3) | 2));
        WriteVarint(s, (ulong)bytes.Length);
        s.Write(bytes);
    }
}
