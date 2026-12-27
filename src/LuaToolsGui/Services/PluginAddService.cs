using System.Collections.Concurrent;
using System.IO;
using LuaToolsGui.Models;
using LuaToolsGui.Services.Downloads;

namespace LuaToolsGui.Services;

/// <summary>
/// Headless add pipeline for the Steam store plugin. Mirrors the logic of
/// <c>DownloadViewModel.FetchAsync</c>/<c>DownloadFromSourceAsync</c>. Dynamic sources, synthesized
/// Hubcap/Sadie source, key-gating, usage badges, FastFetch auto-download, but uses only the underlying
/// SERVICES (never the UI view model), so the app window stays silent. The plugin polls state via the
/// HTTP server; when FastFetch is off it picks a source with <see cref="Pick"/>.
/// </summary>
public class PluginAddService(
    LuaToolsApiClient api,
    AzusaDbService azusaDb,
    HubcapService hubcap,
    SettingsService settings,
    AuthService auth,
    DownloadQueue queue,
    ManifestJobFactory jobs)
{
    public class SourceRow
    {
        public string Name { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string Status { get; set; } = "";
        public bool NeedsKey { get; set; }
        public bool Locked { get; set; }
        public string? Stats { get; set; }
        public bool Downloading { get; set; }
        public double Progress { get; set; }
        public bool Indeterminate { get; set; }
        public bool Available => Status == "available";
        public bool CanDownload => Available && !Locked;
    }

    public class AddState
    {
        public long AppId;
        public string? GameName;
        public bool Checking;
        public bool FastFetch;
        public bool SourcesLoaded;
        public List<SourceRow> Sources = [];
        public string? InstallStatus;
        public bool InstallFailed;
        public string? Error;
        public bool Busy; // a download+install is running
    }

    private readonly ConcurrentDictionary<long, AddState> _states = new();

    public AddState? GetState(long appId) => _states.TryGetValue(appId, out var s) ? s : null;

    /// <summary>Begin a headless add: check sources (+ Hubcap synth + gating + usage) and, if FastFetch
    /// is on, auto-download the best source. FastFetch off leaves the sources for the plugin to pick.</summary>
    public void Start(long appId, string? gameName = null)
    {
        var state = new AddState
        {
            AppId = appId,
            Checking = true,
            FastFetch = settings.FastFetch,
            // The store page usually passes the name it already shows, letting CheckAsync skip a
            // lua.tools /details round-trip. Null/blank → CheckAsync fetches it as a fallback.
            GameName = string.IsNullOrWhiteSpace(gameName) ? null : gameName.Trim(),
        };
        _states[appId] = state;
        PluginLog.Log($"PluginAdd.Start appid={appId} fastFetch={state.FastFetch} azusa={auth.IsAzusaSignedIn} luatools={auth.IsLuaToolsSignedIn}");
        _ = Task.Run(() => CheckAsync(appId, state));
    }

    /// <summary>Plugin picked a source (FastFetch-off path) → download+install it.</summary>
    public void Pick(long appId, string sourceName)
    {
        if (!_states.TryGetValue(appId, out var state))
        {
            PluginLog.Log($"PluginAdd.Pick appid={appId} source='{sourceName}' -> NO STATE (Start not called?)");
            return;
        }
        if (state.Busy)
        {
            PluginLog.Log($"PluginAdd.Pick appid={appId} source='{sourceName}' -> BUSY, ignored");
            return;
        }
        var row = state.Sources.FirstOrDefault(r =>
            string.Equals(r.Name, sourceName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(r.DisplayName, sourceName, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            PluginLog.Log($"PluginAdd.Pick appid={appId} source='{sourceName}' -> ROW NOT FOUND. have=[{string.Join(", ", state.Sources.Select(s => s.Name))}]");
            return;
        }
        PluginLog.Log($"PluginAdd.Pick appid={appId} source='{row.Name}' canDownload={row.CanDownload} needsKey={row.NeedsKey} -> downloading");
        _ = Task.Run(() => DownloadAsync(appId, state, row));
    }

    private async Task CheckAsync(long appId, AddState state)
    {
        try
        {
            // The game name is only needed later for the "Added {name}" status. If the store page already
            // supplied it (via Start), skip the lua.tools /details call entirely; otherwise fetch it in
            // parallel so it never gates the picker behind its own serial round-trip.
            var nameTask = string.IsNullOrEmpty(state.GameName) ? SafeGetGameNameAsync(appId) : null;
            string? azusaKey = auth.ApiKey;
            string? hubcapKey = settings.HubcapApiKey;

            // AzusaDB (db.000.moe) is always prioritized first. Check its public availability, and in
            // FastFetch when signed in with GitHub download straight from AzusaDB without waiting on lua.tools.
            var azStatus = await azusaDb.CheckStatusAsync(appId.ToString());
            bool azusaAvailable = azStatus?.ManifestFileExists == true;

            if (state.FastFetch && azusaAvailable && !string.IsNullOrEmpty(azusaKey))
            {
                var stats = await auth.RefreshStatsAsync() ?? auth.CurrentStats;
                if (stats?.CanMakeRequests == true)
                {
                    var azMeta = SourceMeta.Get(AzusaDbService.SourceName);
                    var azRow = new SourceRow
                    {
                        Name = AzusaDbService.SourceName,
                        DisplayName = azMeta.DisplayName ?? AzusaDbService.SourceName,
                        Status = "available",
                        NeedsKey = true,
                        Stats = $"{stats.DailyUsage}/{stats.DailyLimit}",
                    };
                    if (nameTask is not null) state.GameName = await nameTask;
                    PublishSources(state, new List<SourceRow> { azRow }, appId);
                    await DownloadAsync(appId, state, azRow);
                    return;
                }
            }

            // Hubcap fast-path (when AzusaDB couldn't serve this game and a Hubcap key is configured).
            bool hubcapAvailable = false;
            if (!string.IsNullOrEmpty(hubcapKey))
            {
                var hs = await hubcap.CheckStatusAsync(hubcapKey, appId.ToString());
                hubcapAvailable = hs?.ManifestFileExists == true;
            }

            if (state.FastFetch && hubcapAvailable)
            {
                var stats = await hubcap.GetStatsAsync(hubcapKey!);
                if (stats?.CanMakeRequests == true)
                {
                    var hubMeta = SourceMeta.Get(SourceMeta.HubcapSourceName);
                    var hubRow = new SourceRow
                    {
                        Name = SourceMeta.HubcapSourceName,
                        DisplayName = hubMeta.DisplayName ?? SourceMeta.HubcapSourceName,
                        Status = "available",
                        NeedsKey = true,
                        Stats = $"{stats.DailyUsage}/{stats.DailyLimit}",
                    };
                    if (nameTask is not null) state.GameName = await nameTask;
                    PublishSources(state, new List<SourceRow> { hubRow }, appId);
                    await DownloadAsync(appId, state, hubRow);
                    return;
                }
            }

            Dictionary<string, string> statuses;
            try { statuses = await api.CheckSourcesAsync(appId.ToString()); }
            catch { statuses = []; }

            statuses[AzusaDbService.SourceName] = azusaAvailable ? "available" : "unavailable";
            statuses[SourceMeta.HubcapSourceName] = string.IsNullOrEmpty(hubcapKey)
                ? "unknown"
                : (hubcapAvailable ? "available" : "unavailable");

            var rows = statuses
                .OrderByDescending(kv => SourceMeta.Get(kv.Key).Priority)
                .Select(kv =>
                {
                    var meta = SourceMeta.Get(kv.Key);
                    return new SourceRow
                    {
                        Name = kv.Key,
                        DisplayName = meta.DisplayName ?? kv.Key,
                        Status = kv.Value,
                        NeedsKey = meta.RequiresUserKey,
                    };
                }).ToList();

            var azusaRows = rows.Where(r => SourceMeta.IsAzusaDb(r.Name)).ToList();
            var hubcapRows = rows.Where(r => r.NeedsKey && !SourceMeta.IsAzusaDb(r.Name)).ToList();
            if (string.IsNullOrEmpty(azusaKey))
                foreach (var r in azusaRows) r.Locked = true;
            if (string.IsNullOrEmpty(hubcapKey))
                foreach (var r in hubcapRows) r.Locked = true;
            if (!auth.IsLuaToolsSignedIn)
                foreach (var r in rows.Where(r => !r.NeedsKey)) r.Locked = true;

            if (nameTask is not null) state.GameName = await nameTask;

            if (state.FastFetch)
            {
                await FillKeyBadgesAsync(azusaRows, azusaKey, hubcapRows, hubcapKey);
                PublishSources(state, rows, appId);

                var best = rows.FirstOrDefault(r => r.CanDownload);
                if (best is null) { state.Error = Resources.Strings.Err_NoSourceAvailable; PluginLog.Log($"PluginAdd.Check appid={appId} FastFetch: no downloadable source"); return; }
                await DownloadAsync(appId, state, best);
                return;
            }

            PublishSources(state, rows, appId);
            await FillBadgesAsync(rows, azusaRows, azusaKey, hubcapRows, hubcapKey);
        }
        catch (Exception ex)
        {
            state.Error = ex.Message;
            state.Checking = false;
            PluginLog.Log($"PluginAdd.Check appid={appId} EXCEPTION: {ex}");
        }
    }

    private void PublishSources(AddState state, List<SourceRow> rows, long appId)
    {
        state.Sources = rows;
        state.SourcesLoaded = true;
        state.Checking = false;
        PluginLog.Log($"PluginAdd.Check appid={appId} sources=[{string.Join(", ", rows.Select(r => $"{r.Name}({r.Status},lock={r.Locked})"))}] fastFetch={state.FastFetch}");
    }

    private async Task<string?> SafeGetGameNameAsync(long appId)
    {
        try { return (await api.GetDetailsAsync(appId.ToString()))?.Name; } catch { return null; }
    }

    private async Task FillBadgesAsync(
        List<SourceRow> rows,
        List<SourceRow> azusaRows, string? azusaKey,
        List<SourceRow> hubcapRows, string? hubcapKey)
    {
        var keyTask = FillKeyBadgesAsync(azusaRows, azusaKey, hubcapRows, hubcapKey);
        var standardTask = auth.IsLuaToolsSignedIn ? FillStandardBadgeAsync(rows) : Task.CompletedTask;
        await Task.WhenAll(keyTask, standardTask);
    }

    private async Task FillKeyBadgesAsync(
        List<SourceRow> azusaRows, string? azusaKey,
        List<SourceRow> hubcapRows, string? hubcapKey)
    {
        var azTask = FillAzusaBadgeAsync(azusaRows, azusaKey);
        var hcTask = FillHubcapBadgeAsync(hubcapRows, hubcapKey);
        await Task.WhenAll(azTask, hcTask);
    }

    private async Task FillAzusaBadgeAsync(List<SourceRow> azusaRows, string? azusaKey)
    {
        if (azusaRows.Count == 0 || string.IsNullOrEmpty(azusaKey)) return;
        try
        {
            var stats = await auth.RefreshStatsAsync() ?? auth.CurrentStats;
            foreach (var r in azusaRows)
            {
                r.Locked = stats?.CanMakeRequests != true;
                if (stats is not null) r.Stats = $"{stats.DailyUsage}/{stats.DailyLimit}";
            }
        }
        catch { }
    }

    private async Task FillHubcapBadgeAsync(List<SourceRow> hubcapRows, string? hubcapKey)
    {
        if (hubcapRows.Count == 0 || string.IsNullOrEmpty(hubcapKey)) return;
        try
        {
            var stats = await hubcap.GetStatsAsync(hubcapKey);
            foreach (var r in hubcapRows)
            {
                r.Locked = stats?.CanMakeRequests != true;
                if (stats is not null) r.Stats = $"{stats.DailyUsage}/{stats.DailyLimit}";
            }
        }
        catch { }
    }

    /// <summary>Standard "X/25" (or "X/Unlimited" for supporters) usage badge on the non-key rows.</summary>
    private async Task FillStandardBadgeAsync(List<SourceRow> rows)
    {
        try
        {
            var usageTask = api.GetStandardUsageAsync();
            var supporterTask = api.GetSupporterStatusAsync();
            await Task.WhenAll(usageTask, supporterTask);
            var usage = usageTask.Result;
            bool isSupporter = supporterTask.Result?.IsSupporter == true;
            foreach (var r in rows.Where(r => !r.NeedsKey))
                if (usage is not null)
                    r.Stats = isSupporter ? $"{usage.Used} / Unlimited" : $"{usage.Used}/{usage.Limit}";
        }
        catch { }
    }

    /// <summary>
    /// Queue the pick through the shared <see cref="DownloadQueue"/> and mirror its progress into this
    /// service's plain-POCO state, which the store-page popup polls over HTTP.
    /// </summary>
    /// <remarks>
    /// The download and install themselves live in <c>ManifestJobFactory</c>, the same code path the Add
    /// page uses. Mirroring (rather than data binding) is correct here: <see cref="SourceRow"/> is
    /// serialized to JSON on each poll, so it only needs to hold the latest values.
    ///
    /// Routing through the queue also makes the popup's Cancel button work for the first time: it posts
    /// to /cancel/{appid}, which now resolves the same queue item this method enqueued.
    /// </remarks>
    private async Task DownloadAsync(long appId, AddState state, SourceRow row)
    {
        if (state.Busy) return;
        state.Busy = true;
        state.Error = null;
        state.InstallStatus = null;
        state.InstallFailed = false;
        row.Downloading = true;
        row.Indeterminate = true;
        row.Progress = 0;

        try
        {
            var job = jobs.CreateManifestJob(appId, state.GameName, row.Name, row.NeedsKey);
            var item = queue.Enqueue(job);

            void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
            {
                row.Indeterminate = item.IsIndeterminate;
                row.Progress = item.Percent;
                row.Downloading = item.IsActive;
            }
            item.PropertyChanged += OnChanged;

            try
            {
                var result = await item.Completion;

                if (result is null || !result.Ok)
                {
                    state.Error = result?.Message ?? item.Message;
                    state.InstallFailed = true;
                    PluginLog.Log($"PluginAdd.Download appid={appId} source='{row.Name}' FAILED: {state.Error}");
                }
                else
                {
                    // "· via {source}" mirrors the GUI's FastFetch suffix, naming the source this add used.
                    state.InstallStatus = result.Message
                        + " " + string.Format(Resources.Strings.Add_FastFetch_Via, row.Name);
                    PluginLog.Log($"PluginAdd.Download appid={appId} source='{row.Name}' OK: {state.InstallStatus}");
                }
            }
            finally { item.PropertyChanged -= OnChanged; }
        }
        catch (Exception ex)
        {
            state.Error = ex.Message;
            state.InstallFailed = true;
            PluginLog.Log($"PluginAdd.Download appid={appId} source='{row.Name}' EXCEPTION: {ex}");
        }
        finally
        {
            row.Downloading = false;
            row.Indeterminate = false;
            state.Busy = false;
        }
    }
}
