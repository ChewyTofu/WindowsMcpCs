namespace WindowsMcpConfigGui;

/// <summary>
/// Per-user GUI settings stored under %APPDATA%\WindowsMcpConfigGui.
/// Only the last opened/saved config path is remembered.
/// </summary>
internal static class AppSettings
{
    public static string DefaultSettingsPath()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "WindowsMcpConfigGui", "settings.txt");
    }

    public static string? LoadLastConfigPath() => LoadLastConfigPath(DefaultSettingsPath());

    public static string? LoadLastConfigPath(string settingsPath)
    {
        try
        {
            if (!File.Exists(settingsPath)) return null;
            foreach (string line in File.ReadAllLines(settingsPath))
            {
                int equals = line.IndexOf('=');
                if (equals <= 0) continue;
                string key = line[..equals].Trim();
                if (!string.Equals(key, "last_config_path", StringComparison.OrdinalIgnoreCase))
                    continue;
                string value = line[(equals + 1)..].Trim();
                return value.Length > 0 ? value : null;
            }
        }
        catch
        {
            // Remembered-path settings are best effort; startup falls back.
        }
        return null;
    }

    public static bool TrySaveLastConfigPath(string configPath) =>
        TrySaveLastConfigPath(DefaultSettingsPath(), configPath);

    public static bool TrySaveLastConfigPath(string settingsPath, string configPath)
    {
        try
        {
            string? directory = Path.GetDirectoryName(settingsPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            File.WriteAllText(settingsPath,
                "last_config_path=" + configPath + Environment.NewLine);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string ChooseStartupConfigPath(
        string? rememberedPath, string fallbackPath, Func<string, bool> exists)
    {
        if (!string.IsNullOrWhiteSpace(rememberedPath) && exists(rememberedPath))
            return rememberedPath;
        if (exists(fallbackPath))
            return fallbackPath;
        return !string.IsNullOrWhiteSpace(rememberedPath) ? rememberedPath : fallbackPath;
    }
}
