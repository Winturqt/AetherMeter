using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AetherMeter.Data;
using Dalamud.Plugin.Services;

namespace AetherMeter.Services;

public enum ConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Error,
}

public sealed class OverlayWebSocketClient : IDisposable
{
    private static readonly byte[] SubscribePayload =
        Encoding.UTF8.GetBytes("""{"call":"subscribe","events":["CombatData"]}""");
    private static readonly byte[] RequestEndPayload =
        Encoding.UTF8.GetBytes("""{"call":"requestEnd"}""");

    private readonly IPluginLog log;
    private readonly object sync = new();
    private readonly SemaphoreSlim sendLock = new(1, 1);

    private CancellationTokenSource? cts;
    private ClientWebSocket? activeSocket;
    private Task? loopTask;
    private string currentUrl = "ws://127.0.0.1:10501/ws";
    private long lastObservedTotalDamage = -1;
    private long clearedTotalDamage = -1;
    private DateTimeOffset lastDamageChangedAt = DateTimeOffset.MinValue;
    private bool autoEndSentForCurrentEncounter;
    private bool awaitingFreshEncounter;

    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;
    public string? LastError { get; private set; }
    public EncounterData? CurrentEncounter { get; private set; }
    public bool AutoResetEnabled { get; set; } = true;
    public int AutoResetSeconds { get; set; } = 30;

    public OverlayWebSocketClient(IPluginLog log)
    {
        this.log = log;
    }

    public void Start(string webSocketUrl)
    {
        lock (this.sync)
        {
            StopLocked();

            this.currentUrl = string.IsNullOrWhiteSpace(webSocketUrl)
                ? "ws://127.0.0.1:10501/ws"
                : webSocketUrl.Trim();

            this.cts = new CancellationTokenSource();
            var token = this.cts.Token;
            this.loopTask = Task.Run(() => RunLoopAsync(this.currentUrl, token), token);
        }
    }

    public void Stop()
    {
        lock (this.sync)
        {
            StopLocked();
        }
    }

    private void StopLocked()
    {
        if (this.cts != null)
        {
            try
            {
                this.cts.Cancel();
            }
            catch
            {
                // Ignore cancellation races on shutdown.
            }

            this.cts.Dispose();
            this.cts = null;
        }

        this.loopTask = null;
        this.activeSocket = null;
        this.State = ConnectionState.Disconnected;
    }

    public void RequestEndEncounter(bool awaitFreshEncounter = false)
    {
        if (awaitFreshEncounter)
        {
            this.clearedTotalDamage = this.CurrentEncounter?.TotalDamage ?? this.lastObservedTotalDamage;
            this.awaitingFreshEncounter = true;
        }

        this.CurrentEncounter = null;
        this.lastObservedTotalDamage = -1;
        this.lastDamageChangedAt = DateTimeOffset.MinValue;
        this.autoEndSentForCurrentEncounter = true;

        var ws = this.activeSocket;
        if (ws == null || ws.State != WebSocketState.Open)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await this.sendLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (ws.State == WebSocketState.Open)
                    {
                        await ws.SendAsync(
                            new ArraySegment<byte>(RequestEndPayload),
                            WebSocketMessageType.Text,
                            endOfMessage: true,
                            CancellationToken.None).ConfigureAwait(false);
                        this.log.Debug("Sent requestEnd to OverlayPlugin WebSocket.");
                    }
                }
                finally
                {
                    this.sendLock.Release();
                }
            }
            catch (Exception ex)
            {
                this.log.Debug($"Failed to send requestEnd: {ex.Message}");
            }
        });
    }

    private async Task RunLoopAsync(string url, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);

            try
            {
                this.State = ConnectionState.Connecting;
                this.LastError = null;

                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                {
                    this.State = ConnectionState.Error;
                    this.LastError = $"Invalid WebSocket URL: {url}";
                    return;
                }

                await ws.ConnectAsync(uri, token).ConfigureAwait(false);
                this.activeSocket = ws;
                await ws.SendAsync(
                    new ArraySegment<byte>(SubscribePayload),
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    token).ConfigureAwait(false);

                this.State = ConnectionState.Connected;
                this.log.Information($"Connected to OverlayPlugin WebSocket at {url}");

                await ReceiveLoopAsync(ws, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                this.State = ConnectionState.Error;
                this.LastError = ex.Message;
                this.log.Debug($"OverlayPlugin WebSocket connection error: {ex.Message}");
            }
            finally
            {
                if (ReferenceEquals(this.activeSocket, ws))
                {
                    this.activeSocket = null;
                }
            }

            if (token.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        this.State = ConnectionState.Disconnected;
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken token)
    {
        var buffer = new byte[16 * 1024];

        while (ws.State == WebSocketState.Open && !token.IsCancellationRequested)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;

            do
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                if (result.Count > 0)
                {
                    ms.Write(buffer, 0, result.Count);
                }
            }
            while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Text || ms.Length == 0)
            {
                continue;
            }

            var json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            TryParseCombatData(json);
        }
    }

    private void TryParseCombatData(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("type", out var typeProp) ||
                !string.Equals(typeProp.GetString(), "CombatData", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!root.TryGetProperty("Encounter", out var encProp) || encProp.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var title = GetString(encProp, "title", "Encounter");
            var duration = GetString(encProp, "duration", "00:00");
            var durationSec = (int)GetDouble(encProp, "DURATION");
            var encDps = GetDouble(encProp, "ENCDPS");
            var totalDamage = (long)GetDouble(encProp, "damage");
            var isActive = root.TryGetProperty("isActive", out var activeProp) && ParseBool(activeProp);

            if (this.awaitingFreshEncounter)
            {
                // Ignore stale/ended echoes of the wiped or reset pull until a genuinely new active pull begins.
                if (!isActive || totalDamage <= 0 || totalDamage == this.clearedTotalDamage)
                {
                    return;
                }

                this.awaitingFreshEncounter = false;
                this.clearedTotalDamage = -1;
            }

            var combatants = new List<CombatantData>();
            if (root.TryGetProperty("Combatant", out var combProp) && combProp.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in combProp.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var c = entry.Value;
                    var name = GetString(c, "name", entry.Name);
                    var job = GetString(c, "Job", GetString(c, "JOB", string.Empty));
                    var dps = GetDouble(c, "ENCDPS", "encdps", "dps");
                    var rdpsRaw = GetDouble(c, "rdps", "rDPS", "RDPS");
                    var adpsRaw = GetDouble(c, "adps", "aDPS", "ADPS");
                    var rdps = rdpsRaw > 0d ? rdpsRaw : dps;
                    var adps = adpsRaw > 0d ? adpsRaw : dps;
                    var damage = (long)GetDouble(c, "damage");
                    var damagePct = GetDouble(c, "damage%", "damage-pct");
                    var critPct = GetDouble(c, "crithit%", "crit-pct");
                    var dhPct = GetDouble(c, "DirectHitPct", "directhit%");
                    var cdhPct = GetDouble(c, "CritDirectHitPct", "critdirecthit%");
                    var maxHit = GetString(c, "maxhit", string.Empty);
                    var deaths = (int)GetDouble(c, "deaths");
                    var isSelf = string.Equals(name, "YOU", StringComparison.OrdinalIgnoreCase);

                    // Skip non-combatant entries with zero damage and no job (e.g., Limit Break when unused).
                    if (damage <= 0 && string.IsNullOrWhiteSpace(job))
                    {
                        continue;
                    }

                    combatants.Add(new CombatantData(
                        Name: name,
                        Job: job,
                        Dps: dps,
                        Rdps: rdps,
                        Adps: adps,
                        Damage: damage,
                        DamagePercent: damagePct,
                        CritPercent: critPct,
                        DirectHitPercent: dhPct,
                        CritDirectHitPercent: cdhPct,
                        MaxHit: maxHit,
                        Deaths: deaths,
                        IsSelf: isSelf));
                }
            }

            combatants.Sort((a, b) => b.Dps.CompareTo(a.Dps));

            var now = DateTimeOffset.UtcNow;
            if (totalDamage != this.lastObservedTotalDamage && totalDamage > 0)
            {
                this.lastObservedTotalDamage = totalDamage;
                this.lastDamageChangedAt = now;
                this.autoEndSentForCurrentEncounter = false;
            }

            this.CurrentEncounter = new EncounterData(
                Title: title,
                Duration: duration,
                DurationSeconds: durationSec,
                EncounterDps: encDps,
                TotalDamage: totalDamage,
                IsActive: isActive,
                Combatants: combatants,
                UpdatedAt: now);

            if (this.AutoResetEnabled &&
                isActive &&
                !this.autoEndSentForCurrentEncounter &&
                this.lastDamageChangedAt != DateTimeOffset.MinValue &&
                (now - this.lastDamageChangedAt).TotalSeconds >= Math.Max(5, this.AutoResetSeconds))
            {
                RequestEndEncounter();
            }
        }
        catch (Exception ex)
        {
            this.log.Debug($"Failed to parse CombatData payload: {ex.Message}");
        }
    }

    private static string GetString(JsonElement obj, string key, string fallback)
    {
        if (!obj.TryGetProperty(key, out var prop))
        {
            return fallback;
        }

        return prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? fallback
            : prop.ToString();
    }

    private static double GetDouble(JsonElement obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!obj.TryGetProperty(key, out var prop))
            {
                continue;
            }

            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var num))
            {
                return double.IsFinite(num) ? num : 0d;
            }

            if (prop.ValueKind == JsonValueKind.String)
            {
                var raw = prop.GetString()?.Trim();
                if (string.IsNullOrEmpty(raw) || raw == "---" || raw == "NaN" || raw == "∞")
                {
                    continue;
                }

                raw = raw.Replace("%", string.Empty, StringComparison.Ordinal)
                         .Replace(",", string.Empty, StringComparison.Ordinal);

                if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                    double.IsFinite(parsed))
                {
                    return parsed;
                }
            }
        }

        return 0d;
    }

    private static bool ParseBool(JsonElement prop)
    {
        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => string.Equals(prop.GetString(), "true", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    public void Dispose()
    {
        Stop();
        this.sendLock.Dispose();
    }
}
