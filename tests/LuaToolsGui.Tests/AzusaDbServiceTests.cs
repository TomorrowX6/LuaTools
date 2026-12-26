using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using LuaToolsGui.Models;
using LuaToolsGui.Services;
using Xunit;

namespace LuaToolsGui.Tests;

public class AzusaDbServiceTests
{
    private const string ValidKey = "sk-0123456789abcdef0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData("sk-0123456789abcdef0123456789abcdef0123456789abcdef", true)]
    [InlineData("sk-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", true)]
    [InlineData("smm_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", false)]
    [InlineData("sk-0123456789abcdef", false)]
    [InlineData("sk-0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValidKeyFormat_MatchesAzusaDbSpec(string? key, bool expected)
    {
        Assert.Equal(expected, AzusaDbService.IsValidKeyFormat(key));
    }

    [Fact]
    public void SourceMeta_DefaultsToAzusaDbFirst_ThenHubcap()
    {
        Assert.Equal("https://db.000.moe", AppConfig.AzusaDbBaseUrl);
        Assert.Equal("https://hubcapmanifest.com", AppConfig.HubcapBaseUrl);
        Assert.Equal("https://github.com/TomorrowX6/LuaTools", AppConfig.GithubReleasesRepo);
        Assert.True(SourceMeta.IsAzusaDb(AzusaDbService.SourceName));
        Assert.True(SourceMeta.IsHubcap(SourceMeta.HubcapSourceName));
        Assert.True(SourceMeta.Get(AzusaDbService.SourceName).RequiresUserKey);
        Assert.True(SourceMeta.Get(SourceMeta.HubcapSourceName).RequiresUserKey);

        string[] sources = ["Ryuu", SourceMeta.HubcapSourceName, "Sushi", "AzusaDB"];
        var ordered = sources
            .OrderByDescending(s => SourceMeta.Get(s).Priority)
            .ToArray();
        Assert.Equal("AzusaDB", ordered[0]);
        Assert.Equal(SourceMeta.HubcapSourceName, ordered[1]);
        Assert.Equal(4, ordered.Length);
    }

    [Theory]
    [InlineData("smm_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", true)]
    [InlineData("sk-0123456789abcdef0123456789abcdef0123456789abcdef", false)]
    [InlineData("smm_short", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Hubcap_IsValidKeyFormat_MatchesSpec(string? key, bool expected)
    {
        Assert.Equal(expected, HubcapService.IsValidKeyFormat(key));
    }

    [Fact]
    public async Task Hubcap_CheckStatus_GetStats_And_DownloadManifest_Work()
    {
        const string hubcapKey = "smm_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        string? seenStatusAuth = null;
        string? seenStatsQuery = null;
        string? seenDownloadPathAndQuery = null;

        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/v1/status/1091500")
            {
                seenStatusAuth = req.Headers.Authorization?.ToString();
                return JsonResp("""{"status":"available","manifest_file_exists":true}""");
            }
            if (req.RequestUri.AbsolutePath == "/api/v1/user/stats")
            {
                seenStatsQuery = req.RequestUri.Query;
                return JsonResp("""{"user_id":"1","daily_usage":2,"daily_limit":25,"can_make_requests":true,"api_key_expires_at":"2027-01-01T00:00:00Z"}""");
            }
            if (req.RequestUri.AbsolutePath == "/api/v1/manifest/1091500")
            {
                seenDownloadPathAndQuery = req.RequestUri.PathAndQuery;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([0x50, 0x4B, 0x03, 0x04]),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri(AppConfig.HubcapBaseUrl) };
        var svc = new HubcapService(http);

        var status = await svc.CheckStatusAsync(hubcapKey, "1091500");
        Assert.NotNull(status);
        Assert.True(status!.ManifestFileExists);
        Assert.Equal($"Bearer {hubcapKey}", seenStatusAuth);

        var stats = await svc.GetStatsAsync(hubcapKey);
        Assert.NotNull(stats);
        Assert.Equal($"?api_key={hubcapKey}", seenStatsQuery);
        Assert.Equal(2, stats!.DailyUsage);
        Assert.Equal(25, stats.DailyLimit);

        var file = await svc.DownloadManifestAsync("1091500", hubcapKey, null);
        try
        {
            Assert.Equal($"/api/v1/manifest/1091500?api_key={hubcapKey}", seenDownloadPathAndQuery);
            Assert.True(File.Exists(file.FilePath));
        }
        finally
        {
            if (File.Exists(file.FilePath)) File.Delete(file.FilePath);
        }
    }

    [Fact]
    public async Task CheckStatus_And_GetStats_ParseDb000MoeResponses()
    {
        string? seenAuthHeader = null;
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/v1/status/1091500")
            {
                return JsonResp("""{"app_id":1091500,"status":"available","manifest_file_exists":true,"file_size":321}""");
            }
            if (req.RequestUri.AbsolutePath == "/api/v1/user/stats")
            {
                seenAuthHeader = req.Headers.Authorization?.ToString();
                return JsonResp("""{"user_id":"2","username":"TomorrowX6","role":"Admin","github_login":"TomorrowX6","avatar_url":"https://avatars.githubusercontent.com/u/61819285?v=4","daily_usage":3,"daily_limit":2233,"can_make_requests":true,"api_key_expires_at":"9999-12-31T23:59:59+08:00","api_key_permanent":true}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri(AppConfig.AzusaDbBaseUrl) };
        var svc = new AzusaDbService(http);

        var status = await svc.CheckStatusAsync("1091500");
        Assert.NotNull(status);
        Assert.True(status!.ManifestFileExists);
        Assert.Equal("available", status.Status);

        var stats = await svc.GetStatsAsync(ValidKey);
        Assert.NotNull(stats);
        Assert.Equal($"Bearer {ValidKey}", seenAuthHeader);
        Assert.Equal("TomorrowX6", stats!.GithubLogin);
        Assert.Equal("Admin", stats.Role);
        Assert.Equal(3, stats.DailyUsage);
        Assert.Equal(2233, stats.DailyLimit);
        Assert.True(stats.CanMakeRequests);
        Assert.True(stats.ApiKeyPermanent);
    }

    [Fact]
    public async Task DownloadLua_SendsBearerHeader_And_SavesRawLua()
    {
        string? seenAuth = null;
        string? seenPath = null;
        var handler = new StubHandler(req =>
        {
            seenPath = req.RequestUri!.AbsolutePath;
            seenAuth = req.Headers.Authorization?.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("addappid(1091500)\naddappid(1091501, 1, \"aa\")\n", Encoding.UTF8, "text/plain"),
            };
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri(AppConfig.AzusaDbBaseUrl) };
        var svc = new AzusaDbService(http);

        var downloaded = await svc.DownloadLuaAsync("1091500", ValidKey, progress: null);
        try
        {
            Assert.Equal("/api/v1/lua/1091500", seenPath);
            Assert.Equal($"Bearer {ValidKey}", seenAuth);
            Assert.True(File.Exists(downloaded.FilePath));
            string content = await File.ReadAllTextAsync(downloaded.FilePath);
            Assert.Contains("addappid(1091500)", content);
        }
        finally
        {
            if (File.Exists(downloaded.FilePath)) File.Delete(downloaded.FilePath);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task DownloadLua_MapsHttpErrorsToApiException(HttpStatusCode code)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(code));
        using var http = new HttpClient(handler) { BaseAddress = new Uri(AppConfig.AzusaDbBaseUrl) };
        var svc = new AzusaDbService(http);

        var ex = await Assert.ThrowsAsync<ApiException>(() => svc.DownloadLuaAsync("1091500", ValidKey, null));
        Assert.Equal(code, ex.Status);
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
    }

    private static HttpResponseMessage JsonResp(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
