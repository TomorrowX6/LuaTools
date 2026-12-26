using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using LuaToolsGui.Models;

namespace LuaToolsGui.Services;

/// <summary>
/// GitHub OAuth sign-in backed directly by AzusaDB (https://db.000.moe).
/// Opens the browser to <c>/api/auth/github/login?desktop_port=…&amp;desktop_state=…</c>, receives the
/// user's permanent <c>sk-…</c> API key on the localhost callback, validates it against
/// <c>/api/v1/user/stats</c>, and persists the session encrypted with Windows DPAPI.
/// </summary>
public class AuthService(AzusaDbService azusaDb)
{
    private static readonly string AuthFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LuaToolsGui", "auth.dat");

    public string? ApiKey { get; private set; }
    public string? DisplayName { get; private set; }
    public string? Email { get; private set; }
    public string? AvatarUrl { get; private set; }
    public string? Role { get; private set; }
    public HubcapStats? CurrentStats { get; private set; }

    /// <summary>True when a GitHub account is signed in via db.000.moe. Guests have no session.</summary>
    public bool IsSignedIn => !string.IsNullOrEmpty(ApiKey);

    /// <summary>True when browsing as a guest (no account signed in).</summary>
    public bool IsGuest => !IsSignedIn;

    public event Action? AuthStateChanged;

    // ── Session restore ─────────────────────────────────────────────

    /// <summary>
    /// Restore a persisted GitHub session if one exists. Validates against db.000.moe when online:
    /// clears the session on 401/403 (rotated key or suspended account), keeps the cached session when
    /// offline so startup never drops a valid login due to a transient network hiccup.
    /// </summary>
    public async Task<bool> InitializeAsync()
    {
        StoredAuth? stored = LoadStored();
        if (stored is null || !AzusaDbService.IsValidKeyFormat(stored.ApiKey))
        {
            if (stored is not null) ClearSession();
            return false;
        }

        ApiKey = stored.ApiKey;
        DisplayName = stored.DisplayName;
        Email = stored.Email;
        AvatarUrl = stored.AvatarUrl;
        Role = stored.Role;

        var (stats, status) = await azusaDb.GetStatsWithStatusAsync(stored.ApiKey);
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            ClearSession();
            AuthStateChanged?.Invoke();
            return false;
        }
        if (stats is not null)
        {
            ApplyStats(stored.ApiKey, stats);
        }

        AuthStateChanged?.Invoke();
        return true;
    }

    // ── Interactive GitHub OAuth sign-in ────────────────────────────

    /// <summary>
    /// Opens GitHub OAuth via db.000.moe in the default browser and captures the localhost callback.
    /// </summary>
    public async Task SignInAsync(CancellationToken ct = default)
    {
        string expectedState = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        string authorizeUrl =
            $"{AppConfig.AzusaDbBaseUrl}/api/auth/github/login" +
            $"?desktop_port={AppConfig.OAuthCallbackPort}" +
            $"&desktop_state={Uri.EscapeDataString(expectedState)}";

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{AppConfig.OAuthCallbackPort}/");
        listener.Start();

        Process.Start(new ProcessStartInfo(authorizeUrl) { UseShellExecute = true });

        string apiKey;
        try
        {
            apiKey = await WaitForCallbackAsync(listener, expectedState, ct);
        }
        finally
        {
            listener.Stop();
        }

        if (!AzusaDbService.IsValidKeyFormat(apiKey))
            throw new AuthException(Resources.Strings.Settings_AzusaDbKeyBad);

        var (stats, status) = await azusaDb.GetStatsWithStatusAsync(apiKey, ct);
        if (stats is null)
        {
            throw new AuthException(status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized
                ? Resources.Strings.AzusaDb_Err_InvalidKey
                : Resources.Strings.Settings_AzusaDbKeyError);
        }

        ApplyStats(apiKey, stats);
        AuthStateChanged?.Invoke();
    }

    /// <summary>Refresh the signed-in user's profile and daily quota from db.000.moe.</summary>
    public async Task<HubcapStats?> RefreshStatsAsync(CancellationToken ct = default)
    {
        string? key = ApiKey;
        if (string.IsNullOrEmpty(key)) return null;

        var (stats, status) = await azusaDb.GetStatsWithStatusAsync(key, ct);
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            ClearSession();
            AuthStateChanged?.Invoke();
            return null;
        }
        if (stats is not null)
        {
            ApplyStats(key, stats);
            AuthStateChanged?.Invoke();
        }
        return stats;
    }

    /// <summary>Returns the current Bearer credential for authenticated API calls. Throws for guests.</summary>
    public Task<string> GetValidAccessTokenAsync()
    {
        if (string.IsNullOrEmpty(ApiKey))
            throw new AuthException(Resources.Strings.Auth_Err_NotSignedIn);
        return Task.FromResult(ApiKey);
    }

    /// <summary>Sign out and return to guest browsing.</summary>
    public void SignOut()
    {
        ClearSession();
        AuthStateChanged?.Invoke();
    }

    // ── Internals ───────────────────────────────────────────────────

    private static async Task<string> WaitForCallbackAsync(
        HttpListener listener, string expectedState, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));

        while (true)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                throw new AuthException(Resources.Strings.Auth_Err_Timeout);
            }

            var qs = HttpUtility.ParseQueryString(ctx.Request.Url?.Query ?? "");
            string? apiKey = qs.Get("api_key");
            string? error = qs.Get("error");
            string? state = qs.Get("state");

            if (apiKey is null && error is null)
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                continue;
            }

            bool stateValid = !string.IsNullOrEmpty(state)
                && CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(state),
                    Encoding.UTF8.GetBytes(expectedState));
            bool ok = stateValid && !string.IsNullOrWhiteSpace(apiKey);
            string? errText = !stateValid ? "Invalid OAuth state." : error;

            byte[] page = Encoding.UTF8.GetBytes(ResultPage(ok, errText));
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = page.Length;
            await ctx.Response.OutputStream.WriteAsync(page, timeout.Token);
            ctx.Response.Close();

            if (!ok) throw new AuthException(errText ?? "Sign-in was denied.");
            return apiKey!.Trim();
        }
    }

    private void ApplyStats(string apiKey, HubcapStats stats)
    {
        ApiKey = apiKey;
        CurrentStats = stats;

        string name = !string.IsNullOrWhiteSpace(stats.GithubLogin)
            ? stats.GithubLogin!
            : (!string.IsNullOrWhiteSpace(stats.Username) ? stats.Username! : $"User #{stats.UserId}");
        string role = string.IsNullOrWhiteSpace(stats.Role) ? "User" : stats.Role!;

        DisplayName = name;
        Role = role;
        Email = !string.IsNullOrWhiteSpace(stats.GithubLogin)
            ? $"@{stats.GithubLogin} · {role}"
            : role;
        AvatarUrl = !string.IsNullOrWhiteSpace(stats.AvatarUrl)
            ? stats.AvatarUrl
            : (!string.IsNullOrWhiteSpace(stats.GithubLogin)
                ? $"https://github.com/{Uri.EscapeDataString(stats.GithubLogin!)}.png?size=128"
                : null);

        SaveStored(new StoredAuth
        {
            ApiKey = apiKey,
            DisplayName = DisplayName,
            Email = Email,
            AvatarUrl = AvatarUrl,
            Role = Role,
        });
    }

    private void ClearSession()
    {
        ApiKey = null;
        CurrentStats = null;
        DisplayName = Email = AvatarUrl = Role = null;
        try { File.Delete(AuthFile); } catch { /* best effort */ }
    }

    private static StoredAuth? LoadStored()
    {
        try
        {
            if (!File.Exists(AuthFile)) return null;
            byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(AuthFile), null, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<StoredAuth>(plain);
        }
        catch
        {
            return null;
        }
    }

    private static void SaveStored(StoredAuth auth)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AuthFile)!);
        byte[] enc = ProtectedData.Protect(
            JsonSerializer.SerializeToUtf8Bytes(auth), null, DataProtectionScope.CurrentUser);

        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.WriteAllBytes(AuthFile, enc);
                return;
            }
            catch (IOException) when (attempt < 3)
            {
                Thread.Sleep(150);
            }
            catch
            {
                return;
            }
        }
    }

    private static string ResultPage(bool ok, string? error) => $$"""
        <!doctype html>
        <html><head><meta charset="utf-8"><title>AzusaDB · LuaTools</title>
        <style>
          body { background:#0b0e14; color:#e5e7eb; font-family:'Segoe UI',sans-serif;
                 display:flex; align-items:center; justify-content:center; height:100vh; margin:0; }
          .card { text-align:center; padding:2.5rem 3rem; background:#141a26;
                  border:1px solid rgba(255,255,255,.08); border-radius:14px; }
          h1 { font-size:1.3rem; margin:0 0 .5rem; color:{{(ok ? "#22d3ee" : "#f87171")}}; }
          p { color:#9ca3af; font-size:.95rem; margin:0; }
        </style></head>
        <body><div class="card">
          <h1>{{(ok ? "Signed in with GitHub!" : "Sign-in failed")}}</h1>
          <p>{{(ok ? "You can close this tab and return to LuaTools." : WebUtility.HtmlEncode(error ?? "Please try again from the app."))}}</p>
        </div></body></html>
        """;
}

public class AuthException(string message) : Exception(message);
