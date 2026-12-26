using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using LuaToolsGui.Models;
using LuaToolsGui.Services.Downloads;

namespace LuaToolsGui.Services;

/// <summary>
/// Talks directly to AzusaDB (https://db.000.moe) using the user's personal <c>sk-…</c> API key.
/// Status checks (<c>/api/v1/status/{appid}</c>) are public and require no key; quota lookups
/// (<c>/api/v1/user/stats</c>) and full Lua downloads (<c>/api/v1/lua/{appid}</c>) authenticate via
/// <c>Authorization: Bearer {key}</c>. Stats/status calls never throw so the UI degrades cleanly.
/// </summary>
public partial class AzusaDbService
{
    public const string SourceName = "AzusaDB";

    private readonly HttpClient _http;

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public AzusaDbService()
        : this(CreateDefaultClient())
    {
    }

    private static HttpClient CreateDefaultClient()
    {
        var client = AppHttp.Create(TimeSpan.FromMinutes(5), new Uri(AppConfig.AzusaDbBaseUrl));
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "LuaTools/1.0");
        return client;
    }

    internal AzusaDbService(HttpClient http) => _http = http;

    [GeneratedRegex("^sk-[0-9a-f]{48}$")]
    private static partial Regex KeyFormatRegex();

    /// <summary>Local format check. AzusaDB keys are "sk-" followed by 48 lowercase hex chars.</summary>
    public static bool IsValidKeyFormat(string? key) => key is not null && KeyFormatRegex().IsMatch(key);

    /// <summary>Usage stats for a key along with the raw HTTP status so callers can distinguish
    /// revoked/banned keys (401/403) from transient network outages.</summary>
    public async Task<(HubcapStats? Stats, HttpStatusCode? Status)> GetStatsWithStatusAsync(
        string key, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/user/stats");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var res = await _http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return (null, res.StatusCode);
            return (await ReadJsonAsync<HubcapStats>(res, ct), res.StatusCode);
        }
        catch { return (null, null); }
    }

    /// <summary>Usage stats for a key. Null on any network/auth failure, never throws.</summary>
    public async Task<HubcapStats?> GetStatsAsync(string key, CancellationToken ct = default) =>
        (await GetStatsWithStatusAsync(key, ct)).Stats;

    /// <summary>Whether a Lua file exists for an app on AzusaDB (public, no key or quota needed). Null on failure.</summary>
    public async Task<HubcapManifestStatus?> CheckStatusAsync(string appid, CancellationToken ct = default)
    {
        try
        {
            using var res = await _http.GetAsync($"/api/v1/status/{Uri.EscapeDataString(appid)}", ct);
            if (!res.IsSuccessStatusCode) return null;
            return await ReadJsonAsync<HubcapManifestStatus>(res, ct);
        }
        catch { return null; }
    }

    /// <summary>Download the full <c>.lua</c> file for an app directly from AzusaDB (counts toward the
    /// key's daily limit). Throws <see cref="ApiException"/> on failure so the download flow can report it.</summary>
    public async Task<DownloadedFile> DownloadLuaAsync(
        string appid, string key, IProgress<DownloadProgress>? progress, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/lua/{Uri.EscapeDataString(appid)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode)
        {
            string message = res.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => Resources.Strings.AzusaDb_Err_InvalidKey,
                HttpStatusCode.TooManyRequests => Resources.Strings.AzusaDb_Err_LimitReached,
                HttpStatusCode.NotFound => Resources.Strings.AzusaDb_Err_NoLua,
                _ => string.Format(Resources.Strings.AzusaDb_Err_DownloadFailed, (int)res.StatusCode),
            };
            throw new ApiException(message, res.StatusCode);
        }
        return await HttpFileDownloader.SaveResponseAsync(res, $"{appid}.lua", progress, ct);
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpResponseMessage res, CancellationToken ct) =>
        JsonSerializer.Deserialize<T>(await res.Content.ReadAsStringAsync(ct), JsonOpts);
}
