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
    public void SourceMeta_DefaultsToAzusaDbFirst()
    {
        Assert.Equal("https://db.000.moe", AppConfig.AzusaDbBaseUrl);
        Assert.True(SourceMeta.IsAzusaDb(AzusaDbService.SourceName));
        Assert.True(SourceMeta.Get(AzusaDbService.SourceName).RequiresUserKey);

        string[] sources = ["Ryuu", "Sushi", "Sadie (Morrenus)", "AzusaDB"];
        var defaultOrder = sources
            .OrderByDescending(s => SourceMeta.GetSortOrder(s, AzusaDbService.SourceName))
            .ToArray();
        Assert.Equal("AzusaDB", defaultOrder[0]);
        Assert.Equal("Sadie (Morrenus)", defaultOrder[1]);

        var hubcapDefault = sources
            .OrderByDescending(s => SourceMeta.GetSortOrder(s, "Sadie (Morrenus)"))
            .ToArray();
        Assert.Equal("Sadie (Morrenus)", hubcapDefault[0]);
        Assert.Equal("AzusaDB", hubcapDefault[1]);

        var autoDefault = sources
            .OrderByDescending(s => SourceMeta.GetSortOrder(s, "Auto"))
            .ToArray();
        Assert.Equal("Ryuu", autoDefault[0]);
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
                return JsonResp("""{"user_id":"2","daily_usage":3,"daily_limit":233,"can_make_requests":true,"api_key_expires_at":"9999-12-31T23:59:59+08:00","api_key_permanent":true}""");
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
        Assert.Equal(3, stats!.DailyUsage);
        Assert.Equal(233, stats.DailyLimit);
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
