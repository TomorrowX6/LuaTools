using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using LuaToolsGui.Models;
using LuaToolsGui.Services;
using Xunit;

namespace LuaToolsGui.Tests;

public class DualAuthTests : IDisposable
{
    private readonly string _tmpDir = Path.Combine(Path.GetTempPath(), $"lt_dual_auth_{Guid.NewGuid():N}");

    private string AzusaFile => Path.Combine(_tmpDir, "auth.dat");
    private string LuaToolsFile => Path.Combine(_tmpDir, "luatools_auth.dat");

    public void Dispose()
    {
        try { if (Directory.Exists(_tmpDir)) Directory.Delete(_tmpDir, recursive: true); } catch { }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(responder(request));
    }

    [Fact]
    public async Task SignInLuaToolsWithCode_RestoresRefreshesAndIsolatesFromAzusaSession()
    {
        int refreshCalls = 0;
        var handler = new StubHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.EndsWith("/api/auth/code/redeem", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new { user_id = "u-1", token = "magic-token-hash" });
            }
            if (url.EndsWith("/auth/v1/verify", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new
                {
                    access_token = "lt-jwt-initial",
                    refresh_token = "lt-refresh-1",
                    expires_in = 10, // inside 2-min refresh window on next InitializeAsync
                    user = new
                    {
                        id = "u-1",
                        email = "user@example.com",
                        user_metadata = new
                        {
                            custom_claims = new { global_name = "DiscordTester" },
                            avatar_url = "https://cdn.discordapp.com/avatars/1/a.png",
                        },
                    },
                });
            }
            if (url.Contains("grant_type=refresh_token", StringComparison.OrdinalIgnoreCase))
            {
                refreshCalls++;
                return JsonResponse(new
                {
                    access_token = "lt-jwt-refreshed",
                    refresh_token = "lt-refresh-2",
                    expires_in = 3600,
                    user = new
                    {
                        id = "u-1",
                        email = "user@example.com",
                        user_metadata = new
                        {
                            custom_claims = new { global_name = "DiscordTester" },
                            avatar_url = "https://cdn.discordapp.com/avatars/1/a.png",
                        },
                    },
                });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var azusa = new AzusaDbService(new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));
        var auth = new AuthService(azusa, http, AzusaFile, LuaToolsFile);

        Assert.True(auth.IsGuest);
        Assert.False(auth.IsAzusaSignedIn);
        Assert.False(auth.IsLuaToolsSignedIn);

        // Redeem 6-character Discord /login code
        await auth.SignInLuaToolsWithCodeAsync("a3x9k2");
        Assert.True(auth.IsLuaToolsSignedIn);
        Assert.False(auth.IsAzusaSignedIn);
        Assert.True(auth.IsSignedIn);
        Assert.Equal("DiscordTester", auth.LuaToolsDisplayName);
        Assert.Equal("user@example.com", auth.LuaToolsEmail);
        Assert.True(File.Exists(LuaToolsFile));
        Assert.False(File.Exists(AzusaFile));

        // Re-open in a fresh AuthService instance: near-expiry token should refresh automatically
        var auth2 = new AuthService(azusa, http, AzusaFile, LuaToolsFile);
        bool restored = await auth2.InitializeAsync();
        Assert.True(restored);
        Assert.True(auth2.IsLuaToolsSignedIn);
        Assert.False(auth2.IsAzusaSignedIn);
        Assert.Equal(1, refreshCalls);
        Assert.Equal("lt-jwt-refreshed", await auth2.GetLuaToolsAccessTokenAsync());

        // Signing out AzusaDB does NOT sign out lua.tools
        auth2.SignOut();
        Assert.True(auth2.IsLuaToolsSignedIn);
        Assert.Equal("lt-jwt-refreshed", await auth2.GetLuaToolsAccessTokenAsync());

        // Signing out lua.tools clears its token and deletes its DPAPI file
        auth2.SignOutLuaTools();
        Assert.False(auth2.IsLuaToolsSignedIn);
        Assert.True(auth2.IsGuest);
        Assert.False(File.Exists(LuaToolsFile));
        await Assert.ThrowsAsync<AuthException>(() => auth2.GetLuaToolsAccessTokenAsync());
    }

    [Fact]
    public async Task AzusaSession_NeverLeaksSkKeyIntoLuaToolsAccessToken()
    {
        string skKey = "sk-" + new string('a', 48);
        Directory.CreateDirectory(_tmpDir);

        // Persist a valid DPAPI AzusaDB session in auth.dat
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(new StoredAuth
        {
            ApiKey = skKey,
            DisplayName = "TomorrowX6",
            Email = "@TomorrowX6 · Admin",
            Role = "Admin",
        });
        byte[] enc = System.Security.Cryptography.ProtectedData.Protect(
            plain, null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
        File.WriteAllBytes(AzusaFile, enc);

        var azusaHttp = new HttpClient(new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/v1/user/stats", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new
                {
                    user_id = "1",
                    username = "TomorrowX6",
                    github_login = "TomorrowX6",
                    role = "Admin",
                    daily_usage = 2,
                    daily_limit = 2233,
                    can_make_requests = true,
                    api_key_permanent = true,
                });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var azusa = new AzusaDbService(azusaHttp);
        using var ltHttp = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var auth = new AuthService(azusa, ltHttp, AzusaFile, LuaToolsFile);

        bool restored = await auth.InitializeAsync();
        Assert.True(restored);
        Assert.True(auth.IsAzusaSignedIn);
        Assert.False(auth.IsLuaToolsSignedIn);
        Assert.Equal(skKey, auth.ApiKey);

        // Even with an active AzusaDB session, requesting a lua.tools token MUST throw (never return sk-...)
        await Assert.ThrowsAsync<AuthException>(() => auth.GetLuaToolsAccessTokenAsync());
    }

    private static HttpResponseMessage JsonResponse(object payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
}
