using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SnapBeam.Models;

namespace SnapBeam.Services;

public sealed class ConnectedClientInfo
{
    public string ConnectionId { get; init; } = Guid.NewGuid().ToString("N")[..8];
    public string DeviceName { get; set; } = "iPhone";
    public string RemoteIp { get; init; } = string.Empty;
    public DateTime ConnectedAt { get; init; } = DateTime.Now;
    public WebSocket Socket { get; init; } = null!;
}

public sealed class LanServerService : IAsyncDisposable
{
    private readonly SettingsService _settingsService;
    private readonly PhotoStorageService _storageService;
    private readonly ConcurrentDictionary<string, ConnectedClientInfo> _clients = new();
    private WebApplication? _app;

    public event Action<CapturedPhoto>? PhotoReceived;
    public event Action<IReadOnlyList<ConnectedClientInfo>>? ClientsChanged;
    public event Action<string>? ServerError;

    public bool IsRunning => _app is not null;
    public int ConnectedCount => _clients.Count;

    public IReadOnlyList<ConnectedClientInfo> GetConnectedClients() => _clients.Values.ToList();

    public LanServerService(SettingsService settingsService, PhotoStorageService storageService)
    {
        _settingsService = settingsService;
        _storageService = storageService;
    }

    public async Task StartAsync()
    {
        await StopAsync();

        var port = _settingsService.Settings.Port;
        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ContentRootPath = AppContext.BaseDirectory,
                ApplicationName = "SnapBeam"
            });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Limits.MaxRequestBodySize = 60 * 1024 * 1024; // 60 MB max photo
                options.Listen(IPAddress.Any, port);
            });

            var app = builder.Build();
            app.UseWebSockets(new WebSocketOptions
            {
                KeepAliveInterval = TimeSpan.FromSeconds(10)
            });

            // Instant health/identity endpoint for <30ms cached IP reconnect
            app.MapGet("/ping", (HttpContext ctx) =>
            {
                var s = _settingsService.Settings;
                return Results.Json(new
                {
                    ok = true,
                    app = "SnapBeam",
                    version = "1.0.2",
                    id = s.InstanceId,
                    name = s.DeviceName,
                    port = s.Port
                });
            });

            // High-speed raw binary image upload endpoint
            app.MapPost("/upload", async (HttpContext ctx) =>
            {
                var deviceName = ctx.Request.Headers["X-SnapBeam-Device"].FirstOrDefault() ?? "iPhone";
                try { deviceName = Uri.UnescapeDataString(deviceName); } catch { }

                var contentType = ctx.Request.ContentType ?? "image/jpeg";
                var ext = contentType.Contains("png", StringComparison.OrdinalIgnoreCase) ? ".png" : ".jpg";

                using var ms = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
                var bytes = ms.ToArray();

                if (bytes.Length < 64)
                {
                    ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return Results.Json(new { ok = false, error = "Empty or invalid image payload" });
                }

                var photo = await _storageService.SaveIncomingPhotoAsync(bytes, deviceName, ext);
                PhotoReceived?.Invoke(photo);

                // Notify connected WS clients of confirmation
                _ = BroadcastWsAsync(new { type = "received", id = photo.Id, fileName = photo.FileName });

                return Results.Json(new
                {
                    ok = true,
                    id = photo.Id,
                    fileName = photo.FileName,
                    width = photo.Width,
                    height = photo.Height
                });
            });

            // Live WebSocket presence & heartbeat channel
            app.Map("/ws", async (HttpContext ctx) =>
            {
                if (!ctx.WebSockets.IsWebSocketRequest)
                {
                    ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                var deviceName = ctx.Request.Query["device"].FirstOrDefault() ?? "iPhone";
                using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
                var client = new ConnectedClientInfo
                {
                    DeviceName = deviceName,
                    RemoteIp = ctx.Connection.RemoteIpAddress?.ToString() ?? "",
                    Socket = ws
                };

                _clients[client.ConnectionId] = client;
                NotifyClientsChanged();

                try
                {
                    // Send immediate welcome packet
                    var s = _settingsService.Settings;
                    await SendJsonAsync(ws, new
                    {
                        type = "welcome",
                        id = s.InstanceId,
                        name = s.DeviceName,
                        version = "1.0.0"
                    }, ctx.RequestAborted);

                    var buffer = new byte[4096];
                    while (ws.State == WebSocketState.Open && !ctx.RequestAborted.IsCancellationRequested)
                    {
                        var result = await ws.ReceiveAsync(buffer, ctx.RequestAborted);
                        if (result.MessageType == WebSocketMessageType.Close)
                            break;

                        if (result.MessageType == WebSocketMessageType.Text)
                        {
                            var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                            HandleClientMessage(client, text, ws, ctx.RequestAborted);
                        }
                    }
                }
                catch
                {
                    // Client disconnected
                }
                finally
                {
                    _clients.TryRemove(client.ConnectionId, out _);
                    NotifyClientsChanged();
                    if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    {
                        try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
                    }
                }
            });

            await app.StartAsync();
            _app = app;
        }
        catch (Exception ex)
        {
            try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "snapbeam.log"), $"[{DateTime.Now:O}] LanServer error: {ex}\n"); } catch { }
            ServerError?.Invoke($"局域网服务启动失败 (端口 {port}): {ex.Message}");
        }
    }

    private void HandleClientMessage(ConnectedClientInfo client, string text, WebSocket ws, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("type", out var typeEl)) return;
            var type = typeEl.GetString();

            if (type == "ping")
            {
                _ = SendJsonAsync(ws, new { type = "pong", ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }, ct);
            }
            else if (type == "hello" && doc.RootElement.TryGetProperty("device", out var devEl))
            {
                var name = devEl.GetString();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    client.DeviceName = name;
                    NotifyClientsChanged();
                }
            }
        }
        catch { }
    }

    private async Task BroadcastWsAsync(object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        var bytes = Encoding.UTF8.GetBytes(json);
        foreach (var kv in _clients)
        {
            if (kv.Value.Socket.State == WebSocketState.Open)
            {
                try
                {
                    await kv.Value.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
                }
                catch { }
            }
        }
    }

    private static async Task SendJsonAsync(WebSocket ws, object payload, CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open) return;
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
    }

    private void NotifyClientsChanged()
    {
        ClientsChanged?.Invoke(_clients.Values.ToList());
    }

    public async Task StopAsync()
    {
        if (_app is not null)
        {
            try
            {
                await _app.StopAsync();
                await _app.DisposeAsync();
            }
            catch { }
            _app = null;
        }
        _clients.Clear();
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
