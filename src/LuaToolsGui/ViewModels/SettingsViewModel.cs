using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LuaToolsGui.Models;
using LuaToolsGui.Services;
using Microsoft.Win32;

namespace LuaToolsGui.ViewModels;

/// <summary>A selectable UI language. <see cref="Tag"/> is the BCP-47 tag ("en", "zh-Hans") or null for
/// "follow the system display language".</summary>
public record LanguageOption(string Display, string? Tag);

/// <summary>A DNS resolution mode. <see cref="Tag"/> is the stored value and stays English ("Auto",
/// "Always", "Never") because it is matched in code; only <see cref="Display"/> is localized.</summary>
public record DnsModeOption(string Display, string Tag);

public partial class SettingsViewModel : ObservableObject
{
    private readonly SettingsService _settings;
    private readonly AuthService _auth;
    private readonly SteamService _steam;
    private readonly HubcapService _hubcap;
    private readonly UpdateService _updates;

    [ObservableProperty] private string? _displayName;
    [ObservableProperty] private string? _email;
    [ObservableProperty] private string? _avatarUrl;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRealUser))]
    [NotifyPropertyChangedFor(nameof(AccountStatsPending))]
    [NotifyPropertyChangedFor(nameof(AccountStatsText))]
    private bool _isGuest = true;

    public bool IsRealUser => !IsGuest;

    [ObservableProperty] private bool _isSigningIn;
    [ObservableProperty] private string? _signInError;

    // ── Login-required redirect banner ─────────────────────────────
    /// <summary>Set by App when navigating here from a protected action. Null = banner hidden.</summary>
    [ObservableProperty] private string? _loginRequiredMessage;

    [RelayCommand]
    private void DismissLoginRequired() => LoginRequiredMessage = null;

    // ── Account quota stats (GitHub OAuth via db.000.moe) ──────────
    [ObservableProperty] private bool _isRefreshingQuota;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccountStatsDisplay))]
    [NotifyPropertyChangedFor(nameof(AccountStatsText))]
    [NotifyPropertyChangedFor(nameof(AccountStatsPending))]
    [NotifyPropertyChangedFor(nameof(AccountUsagePercent))]
    private HubcapStats? _accountStats;

    public string? AccountStatsDisplay =>
        AccountStats is not null ? FormatAccountStats(AccountStats) : null;

    public double AccountUsagePercent =>
        AccountStats is { DailyLimit: > 0 } ? (double)AccountStats.DailyUsage / AccountStats.DailyLimit : 0;

    public bool AccountStatsPending => IsRealUser && AccountStats is null;
    public string AccountStatsText => AccountStatsDisplay ?? Resources.Strings.Common_Loading;

    // ── Hubcap API key ──────────────────────────────────────────────
    [ObservableProperty] private string _hubcapKeyInput = "";
    [ObservableProperty] private string? _hubcapKeyStatus;
    [ObservableProperty] private string _hubcapKeyStatusColor = "#22c55e";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowHubcapStats))]
    [NotifyPropertyChangedFor(nameof(HubcapStatsPending))]
    [NotifyPropertyChangedFor(nameof(HubcapStatsText))]
    private bool _hubcapIsKeyConfigured;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditHubcapKey))]
    private bool _isValidatingHubcapKey;

    public bool CanEditHubcapKey => !IsValidatingHubcapKey;

    [ObservableProperty] private bool _isRefreshingHubcapStats;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HubcapStatsDisplay))]
    [NotifyPropertyChangedFor(nameof(HubcapStatsText))]
    [NotifyPropertyChangedFor(nameof(HubcapStatsPending))]
    [NotifyPropertyChangedFor(nameof(HubcapUsagePercent))]
    [NotifyPropertyChangedFor(nameof(ShowHubcapStats))]
    private HubcapStats? _hubcapStats;

    public string? HubcapStatsDisplay =>
        HubcapStats is not null ? FormatAccountStats(HubcapStats) : null;

    public double HubcapUsagePercent =>
        HubcapStats is { DailyLimit: > 0 } ? (double)HubcapStats.DailyUsage / HubcapStats.DailyLimit : 0;

    public bool ShowHubcapStats => HubcapIsKeyConfigured;
    public bool HubcapStatsPending => HubcapIsKeyConfigured && HubcapStats is null;
    public string HubcapStatsText => HubcapStatsDisplay ?? Resources.Strings.Common_Loading;

    // ── Steam location ──────────────────────────────────────────────
    [ObservableProperty] private string _steamPath = "";
    [ObservableProperty] private bool _isSteamOverridden;
    [ObservableProperty] private string _steamSource = "";
    [ObservableProperty] private string? _steamWarning;

    // ── Install behavior ────────────────────────────────────────────
    [ObservableProperty] private bool _autoUpdateApps;
    partial void OnAutoUpdateAppsChanged(bool value) => _settings.AutoUpdateApps = value;

    [ObservableProperty] private bool _fastFetch;
    partial void OnFastFetchChanged(bool value) => _settings.FastFetch = value;

    // ── Startup behavior ────────────────────────────────────────────
    private const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "LuaTools";

    [ObservableProperty] private bool _startWithWindows;

    partial void OnStartWithWindowsChanged(bool value)
    {
        _settings.StartWithWindows = value;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null) return;
            if (value)
                key.SetValue(RunValueName, $"\"{Environment.ProcessPath}\" --minimized");
            else
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
        catch { }
    }

    [ObservableProperty] private bool _minimizeToTray;

    partial void OnMinimizeToTrayChanged(bool value)
    {
        _settings.MinimizeToTray = value;
        if (!value) RequestShowWindow?.Invoke();
    }

    public Action? RequestShowWindow { get; set; }

    // ── Language ────────────────────────────────────────────────────
    public ObservableCollection<LanguageOption> LanguageOptions { get; } =
    [
        new(Resources.Strings.Settings_Language_SystemDefault, null),
        new("English", "en"),
        new("简体中文", "zh-Hans"),
        new("繁體中文", "zh-Hant"),
        new("日本語", "ja"),
        new("한국어", "ko"),
        new("Español (España)", "es"),
        new("Español (Latinoamérica)", "es-419"),
        new("Português (Brasil)", "pt-BR"),
        new("Português (Portugal)", "pt-PT"),
        new("Français", "fr"),
        new("Deutsch", "de"),
        new("Italiano", "it"),
        new("Nederlands", "nl"),
        new("Polski", "pl"),
        new("Русский", "ru"),
        new("Українська", "uk"),
        new("العربية", "ar"),
        new("Čeština", "cs"),
        new("Magyar", "hu"),
        new("Română", "ro"),
        new("Türkçe", "tr"),
        new("Ελληνικά", "el"),
        new("Български", "bg"),
        new("ไทย", "th"),
        new("Tiếng Việt", "vi"),
        new("Bahasa Indonesia", "id"),
        new("Dansk", "da"),
        new("Suomi", "fi"),
        new("Norsk", "nb"),
        new("Svenska", "sv"),
    ];

    [ObservableProperty] private LanguageOption _selectedLanguage = null!;

    // ── DNS ─────────────────────────────────────────────────────────
    public ObservableCollection<DnsModeOption> DnsModeOptions { get; } =
    [
        new(Resources.Strings.Settings_Dns_Auto, "Auto"),
        new(Resources.Strings.Settings_Dns_Always, "Always"),
        new(Resources.Strings.Settings_Dns_Never, "Never"),
    ];

    [ObservableProperty] private DnsModeOption _selectedDnsMode = null!;

    partial void OnSelectedDnsModeChanged(DnsModeOption value)
    {
        if (value is not null) _settings.DnsMode = value.Tag;
    }

    private bool _suppressLanguagePrompt;

    partial void OnSelectedLanguageChanged(LanguageOption value)
    {
        if (value is null || _suppressLanguagePrompt) return;
        _settings.Language = value.Tag;
        RequestRestartPrompt?.Invoke();
    }

    public Func<Task>? RequestSignIn { get; set; }
    public Action? RequestRestart { get; set; }
    public Action? RequestRestartPrompt { get; set; }
    public Action? RequestUpdateRestartPrompt { get; set; }

    // ── About / updates ──────────────────────────────────────────────

    public string AppVersion => string.Format(Resources.Strings.Settings_Version,
        _updates.CurrentVersion
        ?? (typeof(SettingsViewModel).Assembly
                .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .FirstOrDefault() as System.Reflection.AssemblyInformationalVersionAttribute)
            ?.InformationalVersion.Split('+')[0]
        ?? "?");

    [ObservableProperty][NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    private bool _isCheckingForUpdates;

    [ObservableProperty] private string? _updateStatus;

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private async Task CheckForUpdatesAsync()
    {
        IsCheckingForUpdates = true;
        UpdateStatus = Resources.Strings.Settings_Update_Checking;
        try
        {
            var result = await _updates.CheckAndStageAsync();
            UpdateStatus = result switch
            {
                UpdateCheckResult.Ready => string.Format(Resources.Strings.Settings_Update_Ready, _updates.StagedVersion),
                UpdateCheckResult.UpToDate => Resources.Strings.Plugin_Toast_UpToDate,
                UpdateCheckResult.NotInstalled => Resources.Strings.Settings_Update_DevBuild,
                _ => Resources.Strings.Err_UpdateServerUnreachable,
            };
            if (result == UpdateCheckResult.Ready) RequestUpdateRestartPrompt?.Invoke();
        }
        finally { IsCheckingForUpdates = false; }
    }

    private bool CanCheckForUpdates() => !IsCheckingForUpdates;

    public SettingsViewModel(SettingsService settings, AuthService auth, SteamService steam, HubcapService hubcap, UpdateService updates)
    {
        _settings = settings;
        _auth = auth;
        _steam = steam;
        _hubcap = hubcap;
        _updates = updates;
        _auth.AuthStateChanged += RefreshAccount;
        RefreshAccount();
        RefreshSteam();
        _autoUpdateApps = settings.AutoUpdateApps;
        _fastFetch = settings.FastFetch;
        _startWithWindows = settings.StartWithWindows;
        _minimizeToTray = settings.MinimizeToTray;
        _hubcapIsKeyConfigured = !string.IsNullOrEmpty(settings.HubcapApiKey);

        _suppressLanguagePrompt = true;
        _selectedLanguage = LanguageOptions.FirstOrDefault(o => o.Tag == settings.Language) ?? LanguageOptions[0];
        _suppressLanguagePrompt = false;

        _selectedDnsMode = DnsModeOptions.FirstOrDefault(o => o.Tag == settings.DnsMode) ?? DnsModeOptions[0];
    }

    private void RefreshSteam()
    {
        string? path = _steam.EffectivePath;
        IsSteamOverridden = _steam.IsOverridden;
        SteamPath = path ?? Resources.Strings.Settings_SteamNotFound;
        SteamSource = IsSteamOverridden ? Resources.Strings.Settings_SteamSource_Custom
            : path is null ? Resources.Strings.Settings_SteamSource_NotFound
            : Resources.Strings.Settings_SteamSource_Auto;
        SteamWarning = path is not null && !_steam.IsValid ? Resources.Strings.Settings_SteamWarning_NoExe : null;
    }

    public void RefreshAccount()
    {
        IsGuest = _auth.IsGuest;
        DisplayName = _auth.DisplayName;
        Email = _auth.Email;
        AvatarUrl = _auth.AvatarUrl;
        AccountStats = _auth.CurrentStats;
        if (!IsGuest)
        {
            LoginRequiredMessage = null;
            SignInError = null;
        }
    }

    [RelayCommand]
    private async Task SignInAsync()
    {
        if (IsSigningIn) return;
        IsSigningIn = true;
        SignInError = null;
        try
        {
            if (RequestSignIn is not null) await RequestSignIn();
            else await _auth.SignInAsync();
        }
        catch (Exception ex)
        {
            SignInError = ex.Message;
        }
        finally
        {
            IsSigningIn = false;
        }
    }

    [RelayCommand]
    private async Task RefreshQuotaAsync()
    {
        if (_auth.IsGuest) return;
        IsRefreshingQuota = true;
        try
        {
            AccountStats = await _auth.RefreshStatsAsync();
        }
        finally
        {
            IsRefreshingQuota = false;
        }
    }

    [RelayCommand]
    private void OverrideSteamFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = Resources.Strings.Settings_ChooseSteamFolder,
            InitialDirectory = _steam.EffectivePath ?? "",
        };
        if (dialog.ShowDialog() == true)
        {
            _settings.SteamPathOverride = dialog.FolderName;
            RefreshSteam();
        }
    }

    [RelayCommand]
    private void ClearSteamOverride()
    {
        _settings.SteamPathOverride = null;
        RefreshSteam();
    }

    [RelayCommand]
    private void OpenSteamFolder()
    {
        string? path = _steam.EffectivePath;
        if (path is not null && System.IO.Directory.Exists(path))
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    [RelayCommand]
    private void OpenAzusaDb() =>
        Process.Start(new ProcessStartInfo(AppConfig.AzusaDbBaseUrl) { UseShellExecute = true });

    [RelayCommand]
    private void OpenHubcap() =>
        Process.Start(new ProcessStartInfo(AppConfig.HubcapBaseUrl) { UseShellExecute = true });

    [RelayCommand]
    private void SignOut() => _auth.SignOut();

    public void OnViewLoaded()
    {
        if (IsRealUser)
            RefreshQuotaCommand.Execute(null);
        if (HubcapIsKeyConfigured)
            RefreshHubcapStatsCommand.Execute(null);
        FastFetch = _settings.FastFetch;
    }

    [RelayCommand]
    private async Task RefreshHubcapStatsAsync()
    {
        string? key = _settings.HubcapApiKey;
        if (string.IsNullOrEmpty(key)) return;

        IsRefreshingHubcapStats = true;
        try
        {
            HubcapStats = await _hubcap.GetStatsAsync(key);
        }
        catch
        {
            HubcapStats = null;
        }
        finally
        {
            IsRefreshingHubcapStats = false;
        }
    }

    [RelayCommand]
    private async Task ValidateAndSaveHubcapKeyAsync()
    {
        string key = HubcapKeyInput.Trim();

        if (!HubcapService.IsValidKeyFormat(key))
        {
            ShowHubcapStatus(Resources.Strings.Settings_HubcapKeyBad, isError: true);
            return;
        }

        IsValidatingHubcapKey = true;
        try
        {
            var stats = await _hubcap.GetStatsAsync(key);
            if (stats is null)
            {
                ShowHubcapStatus(Resources.Strings.Settings_HubcapKeyError, isError: true);
                return;
            }

            _settings.HubcapApiKey = key;
            HubcapIsKeyConfigured = true;
            HubcapKeyInput = "";
            HubcapKeyStatus = null;
            HubcapStats = stats;
        }
        finally
        {
            IsValidatingHubcapKey = false;
        }
    }

    [RelayCommand]
    private void ClearHubcapKey()
    {
        _settings.HubcapApiKey = null;
        HubcapIsKeyConfigured = false;
        HubcapKeyInput = "";
        HubcapKeyStatus = null;
        HubcapStats = null;
    }

    private void ShowHubcapStatus(string text, bool isError)
    {
        HubcapKeyStatus = text;
        HubcapKeyStatusColor = isError ? "#f87171" : "#22c55e";
    }

    private static string FormatAccountStats(HubcapStats stats)
    {
        string usage = string.Format(Resources.Strings.Settings_HubcapKeyOk, stats.DailyUsage, stats.DailyLimit);
        if (!stats.ApiKeyPermanent
            && DateTimeOffset.TryParse(stats.ApiKeyExpiresAt, out var expiry)
            && expiry.Year < 9000)
            return string.Format(Resources.Strings.Settings_HubcapKeyOkExpiry, stats.DailyUsage, stats.DailyLimit,
                expiry.ToString("yyyy-MM-dd"));
        return usage;
    }
}
