using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using LuaToolsGui.Models;

namespace LuaToolsGui.Services;

/// <summary>
/// Dual-account authentication manager:
/// <list type="bullet">
///   <item><b>AzusaDB (<c>db.000.moe</c>)</b>: GitHub OAuth receiving a permanent <c>sk-…</c> API key,
///   stored in <c>auth.dat</c> (DPAPI).</item>
///   <item><b>lua.tools</b>: Discord OAuth PKCE or 6-character Discord <c>/login</c> code redeemed into
///   a refreshing Supabase JWT session, stored independently in <c>luatools_auth.dat</c> (DPAPI).</item>
/// </list>
/// The two sessions are completely independent so signing in/out of one never disrupts the other, and
/// credentials are never sent across providers.
/// </summary>
public class AuthService
{
    private static readonly string DefaultAzusaAuthFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LuaToolsGui", "auth.dat");
    private static readonly string DefaultLuaToolsAuthFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LuaToolsGui", "luatools_auth.dat");

    private readonly AzusaDbService _azusaDb;
    private readonly HttpClient _http;
    private readonly string _azusaAuthFile;
    private readonly string _luaToolsAuthFile;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly SemaphoreSlim _oauthLock = new(1, 1);
    private readonly object _oauthCtsGate = new();
    private CancellationTokenSource? _activeOAuthCts;

    // ── AzusaDB (db.000.moe GitHub OAuth) state ─────────────────────
    public string? ApiKey { get; private set; }
    public string? DisplayName { get; private set; }
    public string? Email { get; private set; }
    public string? AvatarUrl { get; private set; }
    public string? Role { get; private set; }
    public HubcapStats? CurrentStats { get; private set; }

    /// <summary>True when a GitHub account is signed in via db.000.moe.</summary>
    public bool IsAzusaSignedIn => !string.IsNullOrEmpty(ApiKey);

    /// <summary>True when no GitHub / AzusaDB account is signed in.</summary>
    public bool IsAzusaGuest => !IsAzusaSignedIn;

    // ── lua.tools (Discord / Supabase) state ────────────────────────
    private string? _ltAccessToken;
    private string? _ltRefreshToken;
    private DateTimeOffset _ltExpiresAt;

    public string? LuaToolsDisplayName { get; private set; }
    public string? LuaToolsEmail { get; private set; }
    public string? LuaToolsAvatarUrl { get; private set; }

    /// <summary>True when a lua.tools (Discord) session is signed in.</summary>
    public bool IsLuaToolsSignedIn => !string.IsNullOrEmpty(_ltRefreshToken);

    /// <summary>True when no lua.tools (Discord) account is signed in.</summary>
    public bool IsLuaToolsGuest => !IsLuaToolsSignedIn;

    /// <summary>True when the lua.tools session is a Discord bot placeholder account (@bot.lua.tools).</summary>
    public bool IsLuaToolsBotProvisioned =>
        IsLuaToolsSignedIn && LuaToolsEmail?.EndsWith(AppConfig.BotAccountEmailDomain, StringComparison.OrdinalIgnoreCase) == true;

    // ── Combined convenience state ──────────────────────────────────
    /// <summary>True when at least one account (AzusaDB GitHub or lua.tools Discord) is signed in.</summary>
    public bool IsSignedIn => IsAzusaSignedIn || IsLuaToolsSignedIn;

    /// <summary>True when neither account is signed in.</summary>
    public bool IsGuest => !IsSignedIn;

    public event Action? AuthStateChanged;

    public AuthService(AzusaDbService azusaDb)
        : this(azusaDb, AppHttp.Create(TimeSpan.FromSeconds(30)), DefaultAzusaAuthFile, DefaultLuaToolsAuthFile)
    {
    }

    internal AuthService(AzusaDbService azusaDb, HttpClient http, string azusaAuthFile, string luaToolsAuthFile)
    {
        _azusaDb = azusaDb;
        _http = http;
        _azusaAuthFile = azusaAuthFile;
        _luaToolsAuthFile = luaToolsAuthFile;
    }

    // ── Session restore ─────────────────────────────────────────────

    /// <summary>
    /// Restore both persisted sessions (AzusaDB GitHub and lua.tools Discord) in parallel.
    /// Returns true if at least one session is active.
    /// </summary>
    public async Task<bool> InitializeAsync()
    {
        var azTask = InitializeAzusaAsync();
        var ltTask = InitializeLuaToolsAsync();
        await Task.WhenAll(azTask, ltTask);
        AuthStateChanged?.Invoke();
        return IsSignedIn;
    }

    private async Task InitializeAzusaAsync()
    {
        StoredAuth? stored = LoadStored<StoredAuth>(_azusaAuthFile);
        if (stored is null || !AzusaDbService.IsValidKeyFormat(stored.ApiKey))
        {
            if (stored is not null) ClearAzusaSession();
            return;
        }

        ApiKey = stored.ApiKey;
        DisplayName = stored.DisplayName;
        Email = stored.Email;
        AvatarUrl = stored.AvatarUrl;
        Role = stored.Role;

        var (stats, status) = await _azusaDb.GetStatsWithStatusAsync(stored.ApiKey);
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            ClearAzusaSession();
            return;
        }
        if (stats is not null)
            ApplyAzusaStats(stored.ApiKey, stats);
    }

    private async Task InitializeLuaToolsAsync()
    {
        StoredLuaToolsAuth? stored = LoadStored<StoredLuaToolsAuth>(_luaToolsAuthFile);
        if (stored is null || string.IsNullOrEmpty(stored.RefreshToken))
            return;

        _ltAccessToken = stored.AccessToken;
        _ltRefreshToken = stored.RefreshToken;
        _ltExpiresAt = stored.ExpiresAt;
        LuaToolsDisplayName = stored.DisplayName;
        LuaToolsEmail = stored.Email;
        LuaToolsAvatarUrl = stored.AvatarUrl;

        if (_ltExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2))
            return;

        try
        {
            await RefreshLuaToolsAsync();
        }
        catch
        {
            ClearLuaToolsSession();
        }
    }

    // ── AzusaDB GitHub OAuth sign-in ────────────────────────────────

    /// <summary>
    /// Opens GitHub OAuth via db.000.moe in the default browser and captures the localhost callback.
    /// </summary>
    public async Task SignInAsync(CancellationToken ct = default)
    {
        string apiKey = await RunExclusiveOAuthAsync(async oauthCt =>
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

            try
            {
                return await WaitForAzusaCallbackAsync(listener, expectedState, oauthCt);
            }
            finally
            {
                listener.Stop();
            }
        }, ct);

        if (!AzusaDbService.IsValidKeyFormat(apiKey))
            throw new AuthException(Resources.Strings.Settings_AzusaDbKeyBad);

        var (stats, status) = await _azusaDb.GetStatsWithStatusAsync(apiKey, ct);
        if (stats is null)
        {
            throw new AuthException(status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized
                ? Resources.Strings.AzusaDb_Err_InvalidKey
                : Resources.Strings.Settings_AzusaDbKeyError);
        }

        ApplyAzusaStats(apiKey, stats);
        AuthStateChanged?.Invoke();
    }

    /// <summary>Refresh the signed-in GitHub user's profile and daily quota from db.000.moe.</summary>
    public async Task<HubcapStats?> RefreshStatsAsync(CancellationToken ct = default)
    {
        string? key = ApiKey;
        if (string.IsNullOrEmpty(key)) return null;

        var (stats, status) = await _azusaDb.GetStatsWithStatusAsync(key, ct);
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            ClearAzusaSession();
            AuthStateChanged?.Invoke();
            return null;
        }
        if (stats is not null)
        {
            ApplyAzusaStats(key, stats);
            AuthStateChanged?.Invoke();
        }
        return stats;
    }

    /// <summary>Sign out of the AzusaDB (GitHub) session without affecting lua.tools.</summary>
    public void SignOut()
    {
        ClearAzusaSession();
        AuthStateChanged?.Invoke();
    }

    // ── lua.tools Discord OAuth PKCE & /login bot code sign-in ──────

    /// <summary>
    /// Full PKCE sign-in for lua.tools: opens Discord OAuth in the default browser and captures the
    /// redirect on the localhost listener.
    /// </summary>
    public async Task SignInLuaToolsAsync(CancellationToken ct = default)
    {
        string verifier = CreateCodeVerifier();
        string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        string code = await RunExclusiveOAuthAsync(async oauthCt =>
        {
            string authorizeUrl =
                $"{AppConfig.SupabaseUrl}/auth/v1/authorize?provider=discord" +
                $"&redirect_to={Uri.EscapeDataString(AppConfig.OAuthCallbackUrl)}" +
                $"&code_challenge={challenge}&code_challenge_method=s256";

            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://localhost:{AppConfig.OAuthCallbackPort}/");
            listener.Start();

            Process.Start(new ProcessStartInfo(authorizeUrl) { UseShellExecute = true });

            try
            {
                return await WaitForDiscordCallbackAsync(listener, oauthCt);
            }
            finally
            {
                listener.Stop();
            }
        }, ct);

        var session = await ExchangeDiscordCodeAsync(code, verifier, ct);
        ApplyLuaToolsSession(session);
        AuthStateChanged?.Invoke();
    }

    /// <summary>
    /// Sign in to lua.tools with a 6-character Discord bot code (from <c>/login</c>): redeem it for a
    /// magic-link token, then verify that token into a real Supabase session.
    /// </summary>
    public async Task SignInLuaToolsWithCodeAsync(string code, CancellationToken ct = default)
    {
        var redeemReq = new HttpRequestMessage(HttpMethod.Post, $"{AppConfig.ApiBaseUrl}/api/auth/code/redeem")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { code = code.Trim().ToUpperInvariant() }),
                Encoding.UTF8, "application/json"),
        };

        using var redeemRes = await _http.SendAsync(redeemReq, ct);
        string redeemBody = await redeemRes.Content.ReadAsStringAsync(ct);
        if (!redeemRes.IsSuccessStatusCode)
            throw new AuthException(redeemRes.StatusCode switch
            {
                HttpStatusCode.Gone => Resources.Strings.Settings_BotCode_Expired,
                HttpStatusCode.NotFound => Resources.Strings.Settings_BotCode_Invalid,
                HttpStatusCode.BadRequest => Resources.Strings.Settings_BotCode_Invalid,
                _ => Resources.Strings.Settings_BotCode_ServerError,
            });

        var redeem = JsonSerializer.Deserialize<CodeRedeemResponse>(redeemBody);
        if (redeem is null || string.IsNullOrEmpty(redeem.Token))
            throw new AuthException(Resources.Strings.Settings_BotCode_ServerError);

        var session = await VerifyMagicTokenAsync(redeem.Token, ct);
        ApplyLuaToolsSession(session);
        AuthStateChanged?.Invoke();
    }

    /// <summary>Returns a valid lua.tools Supabase JWT access token, refreshing first when close to
    /// expiry. Never returns the AzusaDB <c>sk-…</c> key. Throws <see cref="AuthException"/> if not
    /// signed in to lua.tools.</summary>
    public async Task<string> GetLuaToolsAccessTokenAsync()
    {
        if (string.IsNullOrEmpty(_ltRefreshToken))
            throw new AuthException(Resources.Strings.Auth_Err_NotSignedIn);

        if (_ltExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(2))
        {
            await _refreshLock.WaitAsync();
            try
            {
                if (string.IsNullOrEmpty(_ltRefreshToken))
                    throw new AuthException(Resources.Strings.Auth_Err_NotSignedIn);
                if (_ltExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(2))
                    await RefreshLuaToolsAsync();
            }
            finally
            {
                _refreshLock.Release();
            }
        }
        return _ltAccessToken!;
    }

    /// <summary>Sign out of the lua.tools (Discord) session without affecting AzusaDB (GitHub).</summary>
    public void SignOutLuaTools()
    {
        ClearLuaToolsSession();
        AuthStateChanged?.Invoke();
    }

    /// <summary>Legacy alias retained for callers expecting the AzusaDB Bearer key.</summary>
    public Task<string> GetValidAccessTokenAsync()
    {
        if (string.IsNullOrEmpty(ApiKey))
            throw new AuthException(Resources.Strings.Auth_Err_NotSignedIn);
        return Task.FromResult(ApiKey);
    }

    // ── Internals ───────────────────────────────────────────────────

    /// <summary>Serialize interactive browser OAuth flows sharing <see cref="AppConfig.OAuthCallbackPort"/>.
    /// Starting a new flow cancels any abandoned in-flight listener so switching between GitHub and Discord
    /// sign-in never hits a port-in-use error.</summary>
    private async Task<T> RunExclusiveOAuthAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        CancellationTokenSource? prior;
        lock (_oauthCtsGate)
        {
            prior = _activeOAuthCts;
        }
        try { prior?.Cancel(); } catch { }

        await _oauthLock.WaitAsync(ct);
        CancellationTokenSource? linked = null;
        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lock (_oauthCtsGate)
            {
                _activeOAuthCts = linked;
            }
            return await action(linked.Token);
        }
        finally
        {
            lock (_oauthCtsGate)
            {
                if (_activeOAuthCts == linked) _activeOAuthCts = null;
            }
            linked?.Dispose();
            _oauthLock.Release();
        }
    }

    private async Task<SupabaseSession> VerifyMagicTokenAsync(string tokenHash, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"{AppConfig.SupabaseUrl}/auth/v1/verify")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { type = "magiclink", token_hash = tokenHash }),
                Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("apikey", AppConfig.SupabaseAnonKey);

        using var res = await _http.SendAsync(req, ct);
        string body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new AuthException(Resources.Strings.Settings_BotCode_ServerError);

        return JsonSerializer.Deserialize<SupabaseSession>(body)
               ?? throw new AuthException(Resources.Strings.Settings_BotCode_ServerError);
    }

    private async Task<SupabaseSession> ExchangeDiscordCodeAsync(string code, string verifier, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"{AppConfig.SupabaseUrl}/auth/v1/token?grant_type=pkce")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { auth_code = code, code_verifier = verifier }),
                Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("apikey", AppConfig.SupabaseAnonKey);

        using var res = await _http.SendAsync(req, ct);
        string body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new AuthException(string.Format(Resources.Strings.Auth_Err_TokenExchangeFailed, (int)res.StatusCode, body));

        return JsonSerializer.Deserialize<SupabaseSession>(body)
               ?? throw new AuthException(Resources.Strings.Auth_Err_TokenExchangeEmpty);
    }

    private async Task RefreshLuaToolsAsync()
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"{AppConfig.SupabaseUrl}/auth/v1/token?grant_type=refresh_token")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { refresh_token = _ltRefreshToken }),
                Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("apikey", AppConfig.SupabaseAnonKey);

        using var res = await _http.SendAsync(req);
        string body = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode)
            throw new AuthException(string.Format(Resources.Strings.Auth_Err_RefreshFailed, (int)res.StatusCode));

        var session = JsonSerializer.Deserialize<SupabaseSession>(body)
                      ?? throw new AuthException(Resources.Strings.Auth_Err_RefreshEmpty);
        ApplyLuaToolsSession(session);
    }

    private static async Task<string> WaitForAzusaCallbackAsync(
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

            byte[] page = Encoding.UTF8.GetBytes(ResultPage("AzusaDB · LuaTools", "Signed in with GitHub!", "#22d3ee", ok, errText));
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = page.Length;
            await ctx.Response.OutputStream.WriteAsync(page, timeout.Token);
            ctx.Response.Close();

            if (!ok) throw new AuthException(errText ?? "Sign-in was denied.");
            return apiKey!.Trim();
        }
    }

    private static async Task<string> WaitForDiscordCallbackAsync(HttpListener listener, CancellationToken ct)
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
            string? code = qs.Get("code");
            string? error = qs.Get("error_description") ?? qs.Get("error");

            if (code is null && error is null)
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                continue;
            }

            bool ok = !string.IsNullOrWhiteSpace(code);
            byte[] page = Encoding.UTF8.GetBytes(ResultPage("LuaTools", "Signed in with Discord!", "#a78bfa", ok, error));
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = page.Length;
            await ctx.Response.OutputStream.WriteAsync(page, timeout.Token);
            ctx.Response.Close();

            if (!ok) throw new AuthException(error ?? "Sign-in was denied.");
            return code!;
        }
    }

    private void ApplyAzusaStats(string apiKey, HubcapStats stats)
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

        SaveStored(_azusaAuthFile, new StoredAuth
        {
            ApiKey = apiKey,
            DisplayName = DisplayName,
            Email = Email,
            AvatarUrl = AvatarUrl,
            Role = Role,
        });
    }

    private void ApplyLuaToolsSession(SupabaseSession session)
    {
        _ltAccessToken = session.AccessToken;
        _ltRefreshToken = session.RefreshToken;
        _ltExpiresAt = DateTimeOffset.UtcNow.AddSeconds(session.ExpiresIn);

        if (session.User is not null)
        {
            var meta = session.User.Metadata;
            LuaToolsDisplayName = meta?.CustomClaims?.GlobalName ?? meta?.FullName ?? meta?.Name ?? session.User.Email;
            LuaToolsEmail = session.User.Email;
            LuaToolsAvatarUrl = meta?.AvatarUrl;
        }

        SaveStored(_luaToolsAuthFile, new StoredLuaToolsAuth
        {
            RefreshToken = _ltRefreshToken,
            AccessToken = _ltAccessToken,
            ExpiresAt = _ltExpiresAt,
            DisplayName = LuaToolsDisplayName,
            Email = LuaToolsEmail,
            AvatarUrl = LuaToolsAvatarUrl,
        });
    }

    private void ClearAzusaSession()
    {
        ApiKey = null;
        CurrentStats = null;
        DisplayName = Email = AvatarUrl = Role = null;
        try { File.Delete(_azusaAuthFile); } catch { /* best effort */ }
    }

    private void ClearLuaToolsSession()
    {
        _ltAccessToken = null;
        _ltRefreshToken = null;
        _ltExpiresAt = default;
        LuaToolsDisplayName = LuaToolsEmail = LuaToolsAvatarUrl = null;
        try { File.Delete(_luaToolsAuthFile); } catch { /* best effort */ }
    }

    private static T? LoadStored<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<T>(plain);
        }
        catch
        {
            return null;
        }
    }

    private static void SaveStored<T>(string path, T auth)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] enc = ProtectedData.Protect(
            JsonSerializer.SerializeToUtf8Bytes(auth), null, DataProtectionScope.CurrentUser);

        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.WriteAllBytes(path, enc);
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

    private static string CreateCodeVerifier()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(48);
        return Base64Url(bytes);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string ResultPage(string title, string okHeading, string okColor, bool ok, string? error) => $$"""
        <!doctype html>
        <html><head><meta charset="utf-8"><title>{{title}}</title>
        <style>
          body { background:#0b0e14; color:#e5e7eb; font-family:'Segoe UI',sans-serif;
                 display:flex; align-items:center; justify-content:center; height:100vh; margin:0; }
          .card { text-align:center; padding:2.5rem 3rem; background:#141a26;
                  border:1px solid rgba(255,255,255,.08); border-radius:14px; }
          h1 { font-size:1.3rem; margin:0 0 .5rem; color:{{(ok ? okColor : "#f87171")}}; }
          p { color:#9ca3af; font-size:.95rem; margin:0; }
        </style></head>
        <body><div class="card">
          <h1>{{(ok ? okHeading : "Sign-in failed")}}</h1>
          <p>{{(ok ? "You can close this tab and return to LuaTools." : WebUtility.HtmlEncode(error ?? "Please try again from the app."))}}</p>
        </div></body></html>
        """;
}

public class AuthException(string message) : Exception(message);
