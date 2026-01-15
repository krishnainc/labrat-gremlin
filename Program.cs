
// Program.cs
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Azure.Core;
using Azure.Identity;

using Gremlin.Net.Driver;
using Gremlin.Net.Driver.Exceptions;
using Gremlin.Net.Driver.Messages;              // RequestMessage, Tokens
using Gremlin.Net.Structure.IO.GraphSON;        // GraphSON2MessageSerializer

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;

// -------------------- Host --------------------
var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.WebHost.UseUrls("http://0.0.0.0:80");

// -------------------- Env helpers --------------------
string? GetHost()
{
    var host = Environment.GetEnvironmentVariable("AZURE_COSMOS_HOSTNAME");
    if (!string.IsNullOrWhiteSpace(host)) return host;

    var resourceEndpoint = Environment.GetEnvironmentVariable("AZURE_COSMOS_RESOURCEENDPOINT");
    if (string.IsNullOrWhiteSpace(resourceEndpoint)) return null;
    try
    {
        var uri = new Uri(resourceEndpoint.Replace("wss://", "https://"));
        return uri.Host;
    }
    catch { return null; }
}

string? GetUsername() =>
    Environment.GetEnvironmentVariable("AZURE_COSMOS_USERNAME"); // must be /dbs/<db>/colls/<graph>

int GetPort()
{
    var portStr = Environment.GetEnvironmentVariable("AZURE_COSMOS_PORT");
    return int.TryParse(portStr, out var p) ? p : 443;
}

string? GetMgmtScope() =>
    Environment.GetEnvironmentVariable("AZURE_COSMOS_SCOPE") ?? "https://management.azure.com/.default";

string? GetListKeyUrl() =>
    Environment.GetEnvironmentVariable("AZURE_COSMOS_LISTKEYURL");

string GetDataScope() =>
    Environment.GetEnvironmentVariable("AZURE_COSMOS_SCOPE_DATAPLANE")
    ?? Environment.GetEnvironmentVariable("GREM_SCOPE")
    ?? "https://cosmos.azure.com/.default";

// Optional tuning from env for repro/production
int GetReconnectAttempts()
{
    var s = Environment.GetEnvironmentVariable("GREM_RECONNECT");
    return int.TryParse(s, out var n) ? n : 3; // Default 3; set 0 for deterministic repro
}

int GetPoolSize()
{
    var s = Environment.GetEnvironmentVariable("GREM_POOLSIZE");
    return int.TryParse(s, out var n) ? n : 4; // Default 4; set 1 for repro
}

int GetMaxInProcess()
{
    var s = Environment.GetEnvironmentVariable("GREM_MAXINPROC");
    return int.TryParse(s, out var n) ? n : 32; // Default 32; set 1 for repro
}

bool KeepAliveEnabled() => (Environment.GetEnvironmentVariable("GREM_KEEPALIVE") == "1");

// -------------------- Hardened client factory --------------------
builder.Services.AddSingleton<GremlinClientFactory>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<GremlinClientFactory>>();
    var hostname = GetHost() ?? throw new ArgumentException("AZURE_COSMOS_HOSTNAME missing (or AZURE_COSMOS_RESOURCEENDPOINT malformed)");
    var username = GetUsername() ?? throw new ArgumentException("AZURE_COSMOS_USERNAME missing (format: /dbs/<db>/colls/<graph>)");

    return new GremlinClientFactory(
        hostname: hostname,
        username: username,
        port: GetPort(),
        credential: new DefaultAzureCredential(),
        logger: logger,
        new GremlinPoolOptions
        {
            PoolSize = GetPoolSize(),
            MaxInProcessPerConnection = GetMaxInProcess(),
            ReconnectAttempts = GetReconnectAttempts()
        });
});

var app = builder.Build();

// -------------------- Root & health --------------------
app.MapGet("/", () => Results.Ok(new { ok = true, message = "App is running" }));
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

// -------------------- CURRENT STYLE: AAD token per request --------------------
app.MapGet("/gremlin/aad-now", async () =>
{
    try
    {
        var host = GetHost();
        var username = GetUsername();
        var port = GetPort();
        var dataScope = GetDataScope();

        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(username))
            return Results.Problem("Missing host/username env vars.");

        var credential = new DefaultAzureCredential();
        var token = await credential.GetTokenAsync(new TokenRequestContext(new[] { dataScope }));

        var server = new GremlinServer(host!, port, enableSsl: true, username: username, password: token.Token);

        // Use serializer-based constructor (positional args)
        using var client = new GremlinClient(server, new GraphSON2MessageSerializer());

        var request = GremlinHelpers.BuildEvalRequest("g.V().limit(1)");
        var vertices = await client.SubmitAsync<dynamic>(request);
        return Results.Ok(new { method = "aad-now", listSize = vertices.Count, tokenExpiresOn = token.ExpiresOn.UtcDateTime });
    }
    catch (ResponseException rex)
    {
        var attrs = rex.StatusAttributes;
        return Results.Problem($"Gremlin ResponseException: {rex.Message}. StatusAttributes: {GremlinHelpers.DumpAttrs(attrs)}");
    }
    catch (Exception ex)
    {
        return Results.Problem($"Gremlin AAD-now failed: {ex.Message}");
    }
});

// -------------------- HARDENED STYLE: reusable client + safe refresh --------------------
app.MapGet("/gremlin/aad-factory", async (GremlinClientFactory factory) =>
{
    try
    {
        var client = await factory.GetClientAsync(); // refreshes 5 min before real expiry, disposes previous
        var request = GremlinHelpers.BuildEvalRequest("g.V().limit(1)");
        var vertices = await client.SubmitAsync<dynamic>(request);
        return Results.Ok(new { method = "aad-factory", listSize = vertices.Count, tokenExpiresOn = factory.TokenExpiresOnUtc });
    }
    catch (ResponseException rex)
    {
        var attrs = rex.StatusAttributes;
        return Results.Problem($"Gremlin ResponseException: {rex.Message}. StatusAttributes: {GremlinHelpers.DumpAttrs(attrs)}");
    }
    catch (Exception ex)
    {
        return Results.Problem($"Gremlin AAD-factory failed: {ex.Message}");
    }
});

// -------------------- RESILIENT STYLE: recreate + retry-once --------------------
app.MapGet("/gremlin/aad-factory-resilient", async (GremlinClientFactory factory) =>
{
    try
    {
        var vertices = await GremlinHelpers.SubmitWithResilienceAsync(factory, "g.V().limit(1)");
        return Results.Ok(new { method = "aad-factory-resilient", listSize = vertices.Count, tokenExpiresOn = factory.TokenExpiresOnUtc });
    }
    catch (ResponseException rex)
    {
        return Results.Problem($"Gremlin ResponseException: {rex.Message}. StatusAttributes: {GremlinHelpers.DumpAttrs(rex.StatusAttributes)}");
    }
    catch (Exception ex)
    {
        return Results.Problem($"Gremlin resilient path failed: {ex.Message}");
    }
});

// -------------------- Stress endpoint: loop calls to surface intermittent failures --------------------
app.MapGet("/gremlin/aad-stress", async (int iterations, int delayMs, bool useFactory, GremlinClientFactory factory) =>
{
    iterations = Math.Max(1, iterations);
    delayMs = Math.Max(0, delayMs);

    var host = GetHost();
    var username = GetUsername();
    var port = GetPort();
    var dataScope = GetDataScope();

    int ok = 0, fail = 0;
    string? lastError = null;

    for (int i = 0; i < iterations; i++)
    {
        try
        {
            GremlinClient client;
            if (useFactory)
            {
                client = await factory.GetClientAsync();
            }
            else
            {
                var credential = new DefaultAzureCredential();
                var token = await credential.GetTokenAsync(new TokenRequestContext(new[] { dataScope }));
                var server = new GremlinServer(host!, port, enableSsl: true, username: username!, password: token.Token);
                client = new GremlinClient(server, new GraphSON2MessageSerializer());
            }

            var v = await client.SubmitAsync<dynamic>(GremlinHelpers.BuildEvalRequest("g.V().limit(1)"));
            ok++;
        }
        catch (ResponseException rex)
        {
            fail++;
            lastError = $"ResponseException: {rex.Message}. StatusAttributes: {GremlinHelpers.DumpAttrs(rex.StatusAttributes)}";
        }
        catch (Exception ex)
        {
            fail++;
            lastError = ex.Message;
        }

        if (delayMs > 0) await Task.Delay(delayMs);
    }

    return Results.Ok(new { useFactory, iterations, ok, fail, lastError });
});

// -------------------- Service Connector: listKeys → key-based --------------------
app.MapGet("/gremlin/count", async () =>
{
    try
    {
        var host = GetHost();
        var username = GetUsername();
        var port = GetPort();
        var mgmtScope = GetMgmtScope();
        var listKeyUrl = GetListKeyUrl();

        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(username) ||
            string.IsNullOrWhiteSpace(mgmtScope) || string.IsNullOrWhiteSpace(listKeyUrl))
        {
            return Results.Problem("Missing host/username/mgmtScope/listKeyUrl env vars.");
        }

        var credential = new DefaultAzureCredential();
        var token = await credential.GetTokenAsync(new TokenRequestContext(new[] { mgmtScope }));

        // Call ARM listKeys
        string raw;
        using (var http = new System.Net.Http.HttpClient())
        {
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token.Token);
            using var resp = await http.PostAsync(listKeyUrl, content: null);
            resp.EnsureSuccessStatusCode();
            raw = await resp.Content.ReadAsStringAsync();
        }

        // Parse possible shapes: {primaryMasterKey} or {properties:{primaryMasterKey}}
        string? primaryKey = null;
        using (var doc = JsonDocument.Parse(raw))
        {
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("primaryMasterKey", out var pk) && pk.ValueKind == JsonValueKind.String)
                    primaryKey = pk.GetString();
                else if (root.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object &&
                         props.TryGetProperty("primaryMasterKey", out var pk2) && pk2.ValueKind == JsonValueKind.String)
                    primaryKey = pk2.GetString();
            }
        }

        if (string.IsNullOrWhiteSpace(primaryKey))
            return Results.Problem($"primaryMasterKey not found in listKeys response. Sample: {raw[..Math.Min(300, raw.Length)]}");

        // Connect with KEY (not ARM token)
        var server = new GremlinServer(host!, port, enableSsl: true, username: username!, password: primaryKey);
        using var client = new GremlinClient(server, new GraphSON2MessageSerializer());

        var v = await client.SubmitAsync<dynamic>(GremlinHelpers.BuildEvalRequest("g.V().limit(1)"));
        return Results.Ok(new { method = "listKeys", listSize = v.Count });
    }
    catch (ResponseException rex)
    {
        return Results.Problem($"Gremlin ResponseException: {rex.Message}. StatusAttributes: {GremlinHelpers.DumpAttrs(rex.StatusAttributes)}");
    }
    catch (Exception ex)
    {
        return Results.Problem($"Gremlin listKeys path failed: {ex.Message}");
    }
});

// -------------------- Repro endpoints: park & reuse same client after idle --------------------
GremlinClient? parkedClient = null;
DateTimeOffset parkedAtUtc = DateTimeOffset.MinValue;

app.MapGet("/gremlin/park", async (GremlinClientFactory factory) =>
{
    try
    {
        parkedClient = await factory.GetClientAsync();      // obtain the long-lived client
        parkedAtUtc = DateTimeOffset.UtcNow;

        // Execute a trivial query to ensure the socket is open right now
        //var _ = await parkedClient.SubmitAsync<dynamic>(GremlinHelpers.BuildEvalRequest("g.inject(1)"));
        var _ = await parkedClient.SubmitAsync<dynamic>(GremlinHelpers.BuildEvalRequest("g.V().limit(1)"));

        return Results.Ok(new { parked = true, parkedAtUtc });
    }
    catch (Exception ex)
    {
        return Results.Problem($"Park failed: {ex.Message}");
    }
});

app.MapGet("/gremlin/use-parked", async () =>
{
    try
    {
        if (parkedClient is null) return Results.Problem("No parked client. Call /gremlin/park first.");
        var res = await parkedClient.SubmitAsync<dynamic>(GremlinHelpers.BuildEvalRequest("g.V().limit(1)"));
        return Results.Ok(new { count = res.Count, parkedAtUtc });
    }
    catch (ResponseException rex)
    {
        return Results.Problem($"Use-parked ResponseException: {rex.Message}. StatusAttributes: {GremlinHelpers.DumpAttrs(rex.StatusAttributes)}");
    }
    catch (ServerUnavailableException sux)
    {
        return Results.Problem($"Use-parked ServerUnavailableException: {sux.Message}");
    }
    catch (Exception ex)
    {
        return Results.Problem($"Use-parked failed: {ex.Message}");
    }
});

// -------------------- Optional keep-alive scheduler --------------------
if (KeepAliveEnabled())
{
    var keepAliveInterval = TimeSpan.FromMinutes(40); // < 60 to avoid idle close
    var keepAliveLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("KeepAlive");
    _ = Task.Run(async () =>
    {
        var factory = app.Services.GetRequiredService<GremlinClientFactory>();
        while (true)
        {
            try
            {
                var _ = await GremlinHelpers.SubmitWithResilienceAsync(factory, "g.inject(1)");
                keepAliveLogger.LogInformation("KeepAlive succeeded at {ts}", DateTimeOffset.UtcNow);
            }
            catch (Exception ex)
            {
                keepAliveLogger.LogWarning("KeepAlive failed at {ts}: {msg}", DateTimeOffset.UtcNow, ex.Message);
            }
            await Task.Delay(keepAliveInterval);
        }
    });
}

app.Run();

// -------------------- Helpers (static class: no local functions) --------------------
public static class GremlinHelpers
{
    public static RequestMessage BuildEvalRequest(string gremlinScript) =>
        RequestMessage.Build(Tokens.OpsEval)
            .AddArgument(Tokens.ArgsGremlin, gremlinScript)
            .Create();

    public static string DumpAttrs(IReadOnlyDictionary<string, object>? attrs)
    {
        if (attrs == null || attrs.Count == 0) return "(none)";
        return string.Join("; ", attrs.Select(kv => $"{kv.Key}={kv.Value}"));
    }

    public static int? TryGetSubstatus(IReadOnlyDictionary<string, object>? attrs)
    {
        if (attrs == null) return null;
        if (attrs.TryGetValue("x-ms-status-subcode", out var v) && v != null)
        {
            switch (v)
            {
                case int i: return i;
                case long l when l >= int.MinValue && l <= int.MaxValue: return (int)l;
                case string s when int.TryParse(s, out var parsed): return parsed;
            }
        }
        return null;
    }

    public static bool IsAvailabilityOrWsClose(ResponseException rex)
    {
        // Numeric-safe comparisons across Gremlin.Net versions
        var code = (int)rex.StatusCode; // e.g., 503, 408, 429, 500
        bool isServiceUnavailable = code == 503;

        int? sub = TryGetSubstatus(rex.StatusAttributes);
        bool isWsClose = sub == 1006 || sub == 1002; // Abnormal/protocol WS close

        return isServiceUnavailable || isWsClose;
    }

    public static bool IsTransientResponse(ResponseException rex)
    {
        var code = (int)rex.StatusCode;
        return code == 408       // RequestTimeout
            || code == 500       // ServerError
            || code == 429;      // TooManyRequests
    }

    public static bool IsTransientException(Exception ex) =>
        ex is TimeoutException || ex is OperationCanceledException;

    public static async Task<IReadOnlyCollection<dynamic>> SubmitWithResilienceAsync(
        GremlinClientFactory factory, string gremlinScript, CancellationToken ct = default)
    {
        var client = await factory.GetClientAsync();
        var request = BuildEvalRequest(gremlinScript);

        try
        {
            return await client.SubmitAsync<dynamic>(request, ct);
        }
        catch (ResponseException rex) when (IsAvailabilityOrWsClose(rex) || IsTransientResponse(rex))
        {
            await factory.ForceRefreshAsync();
            var fresh = await factory.GetClientAsync();
            var req2 = BuildEvalRequest(gremlinScript);
            return await fresh.SubmitAsync<dynamic>(req2, ct);
        }
        catch (ServerUnavailableException)
        {
            await factory.ForceRefreshAsync();
            var fresh = await factory.GetClientAsync();
            var req2 = BuildEvalRequest(gremlinScript);
            return await fresh.SubmitAsync<dynamic>(req2, ct);
        }
        catch (Exception ex) when (IsTransientException(ex))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300), ct);
            var fresh = await factory.GetClientAsync();
            var req2 = BuildEvalRequest(gremlinScript);
            return await fresh.SubmitAsync<dynamic>(req2, ct);
        }
    }
}

// -------------------- Hardened client factory --------------------
public sealed class GremlinClientFactory
{
    private readonly string _hostname;
    private readonly string _username;
    private readonly int _port;
    private readonly TokenCredential _credential;
    private readonly ILogger _logger;
    private readonly GremlinPoolOptions _opts;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private GremlinServer? _server;
    private GremlinClient? _client;
    private DateTimeOffset _expiresOn = DateTimeOffset.MinValue;

    public GremlinClientFactory(string hostname, string username, int port, TokenCredential credential, ILogger logger, GremlinPoolOptions opts)
    {
        _hostname = hostname;
        _username = username;
        _port = port;
        _credential = credential;
        _logger = logger;
        _opts = opts;
    }

    public DateTimeOffset TokenExpiresOnUtc => _expiresOn;

    public async Task<GremlinClient> GetClientAsync()
    {
        var threshold = TimeSpan.FromMinutes(5);
        if (_client != null && DateTimeOffset.UtcNow < _expiresOn.Subtract(threshold))
            return _client;

        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_client != null && DateTimeOffset.UtcNow < _expiresOn.Subtract(threshold))
                return _client;

            _logger.LogInformation("Refreshing Cosmos Gremlin AAD token for host: {Host}", _hostname);

            var tokenCtx = new TokenRequestContext(new[] { "https://cosmos.azure.com/.default" });
            var accessToken = await _credential.GetTokenAsync(tokenCtx, default).ConfigureAwait(false);

            _expiresOn = accessToken.ExpiresOn; // use real expiry
            var server = new GremlinServer(_hostname, _port, enableSsl: true, username: _username, password: accessToken.Token);

            var pool = new ConnectionPoolSettings
            {
                PoolSize = _opts.PoolSize,
                MaxInProcessPerConnection = _opts.MaxInProcessPerConnection,
                ReconnectionAttempts = _opts.ReconnectAttempts, // env-driven
                ReconnectionBaseDelay = TimeSpan.FromSeconds(1),
            };

            // Dispose old client to avoid stale sockets
            _client?.Dispose();

            _server = server;

            // Use serializer-based constructor (positional args)
            _client = new GremlinClient(
                gremlinServer: _server,
                messageSerializer: new GraphSON2MessageSerializer(),
                connectionPoolSettings: pool);

            _logger.LogInformation("Token refreshed; expires at {ExpiryUtc}", _expiresOn.UtcDateTime);
            return _client!;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task ForceRefreshAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            _expiresOn = DateTimeOffset.MinValue; // invalidate
            _client?.Dispose();
            _client = null;
            _server = null;
            _logger.LogWarning("GremlinClient forcibly refreshed due to availability/WS-close failure.");
        }
        finally
        {
            _lock.Release();
        }
    }
}

public sealed class GremlinPoolOptions
{
    public int PoolSize { get; init; } = 4;
    public int MaxInProcessPerConnection { get; init; } = 32;
    public int ReconnectAttempts { get; init; } = 3;
}
