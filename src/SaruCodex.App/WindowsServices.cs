using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using SaruCodex.Core;

namespace SaruCodex.App;

public sealed class WindowsChatLauncher : IChatLauncher
{
    public void Open(ChatRecord chat)
    {
        var uri = ChatLink.Create(chat);
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new IntegrationException(chat.Source == ChatSource.ChatGpt
                ? "ChatGPTを開けません。Windowsの既定ブラウザーを確認してください。リンク先では対応するChatGPTアカウントへのログインが必要です。"
                : "CodexのURLを開けません。Windows版Codexがインストールされ、codex:// の既定アプリとして登録されていることを確認してください。");
        }
    }
}

public sealed class AppSettings
{
    public string? HistoryDirectory { get; set; }
    public bool AutoRefresh { get; set; } = true;
    public bool GlobalShortcut { get; set; }
    public double Width { get; set; } = 1400;
    public double Height { get; set; } = 850;
    public double[]? ColumnWidths { get; set; }
    public Dictionary<string, double>? ColumnWidthsById { get; set; }
    public HashSet<string> PinnedThreadIds { get; set; } = new(StringComparer.Ordinal);
    // Keep legacy Codex IDs in their original field; Web pins include source and account scope.
    public HashSet<string> PinnedChatGptKeys { get; set; } = new(StringComparer.Ordinal);
    public string? ChatGptAccountScope { get; set; }
    public bool IsPinned(ChatRecord chat) => chat.Source == ChatSource.Codex
        ? PinnedThreadIds.Contains(chat.Id) : PinnedChatGptKeys.Contains(chat.Key);
    public void SetPinned(ChatRecord chat, bool pinned)
    {
        var set = chat.Source == ChatSource.Codex ? PinnedThreadIds : PinnedChatGptKeys;
        var key = chat.Source == ChatSource.Codex ? chat.Id : chat.Key;
        if (pinned) set.Add(key); else set.Remove(key);
    }
    public IReadOnlyCollection<string> GetPinnedIds(ChatSource source, string? scope = null)
    {
        if (source == ChatSource.Codex) return PinnedThreadIds;
        var prefix = ChatIdentity.Prefix(source, scope);
        return PinnedChatGptKeys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(key => key[prefix.Length..]).ToArray();
    }
    public string CodexHome => string.IsNullOrWhiteSpace(HistoryDirectory)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex") : HistoryDirectory;
    private static string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SaruCodex", "settings.json");

    public static AppSettings Load(string? settingsPath = null)
    {
        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(settingsPath ?? SettingsPath)) ?? new();
            settings.PinnedThreadIds = (settings.PinnedThreadIds ?? new())
                .Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).ToHashSet(StringComparer.Ordinal);
            settings.PinnedChatGptKeys = (settings.PinnedChatGptKeys ?? new())
                .Where(key => !string.IsNullOrWhiteSpace(key) && key.StartsWith("chatgpt:", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
            return settings;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }
    public bool Save(string? settingsPath = null)
    {
        try
        {
            var path = settingsPath ?? SettingsPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var options = new JsonSerializerOptions { WriteIndented = true, IgnoreReadOnlyProperties = true };
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, options));
            File.Move(path + ".tmp", path, true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

public static class LoginStartup
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public static bool IsEnabled()
    {
        using var registry = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Key);
        return registry?.GetValue("SaruCodex") is string;
    }
    public static void SetEnabled(bool enabled)
    {
        var executable = Environment.ProcessPath;
        if (enabled && (string.IsNullOrEmpty(executable) || !string.Equals(Path.GetFileName(executable), "SaruCodex.exe", StringComparison.OrdinalIgnoreCase)))
            throw new IntegrationException("自動起動はSaruCodex.exeから起動したときに設定できます。");
        using var registry = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Key);
        if (enabled) registry.SetValue("SaruCodex", $"\"{executable}\" --background");
        else registry.DeleteValue("SaruCodex", false);
    }
}
