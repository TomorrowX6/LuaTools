using System.Text.Json;
using LuaToolsGui.Services;
using Xunit;

namespace LuaToolsGui.Tests;

public class LoadedAppsPopupDisabledTests
{
    [Fact]
    public void ReadLoadedApps_AlwaysReturnsEmptyList()
    {
        var (status, body) = HttpServerService.HandleReadLoadedApps();
        Assert.Equal(200, status);

        using var doc = JsonDocument.Parse(body);
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        var apps = doc.RootElement.GetProperty("apps");
        Assert.Equal(JsonValueKind.Array, apps.ValueKind);
        Assert.Equal(0, apps.GetArrayLength());
    }

    [Fact]
    public void DismissLoadedApps_ReturnsSuccessNoOp()
    {
        var (status, body) = HttpServerService.HandleDismissLoadedApps();
        Assert.Equal(200, status);

        using var doc = JsonDocument.Parse(body);
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
    }

    [Fact]
    public void CacheData_IgnoresLegacyLoadedAppIdsOnDeserialize()
    {
        const string legacyJson = """
        {
          "LoadedAppIds": [1165870, 3804370],
          "OnboardingComplete": true
        }
        """;

        var data = JsonSerializer.Deserialize<CacheData>(legacyJson);
        Assert.NotNull(data);
        Assert.True(data!.OnboardingComplete);

        string reserialized = JsonSerializer.Serialize(data);
        Assert.DoesNotContain("LoadedAppIds", reserialized);
    }
}
