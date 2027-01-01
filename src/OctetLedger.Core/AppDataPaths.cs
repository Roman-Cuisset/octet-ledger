namespace OctetLedger.Core;

public static class AppDataPaths
{
    private static string? configuredDataDirectory;

    public static string DataDirectory => configuredDataDirectory ?? Path.Combine(
        DefaultLocalApplicationDataDirectory,
        "OctetLedger");

    public static string ConfigDirectory
    {
        get
        {
            if (configuredDataDirectory is not null || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
                return DataDirectory;

            var xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            var baseDir = !string.IsNullOrWhiteSpace(xdgConfig) && Path.IsPathRooted(xdgConfig)
                ? xdgConfig
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return Path.Combine(baseDir, "OctetLedger");
        }
    }

    private static string DefaultLocalApplicationDataDirectory
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                var configured = Environment.GetEnvironmentVariable("LOCALAPPDATA");
                return !string.IsNullOrWhiteSpace(configured)
                    ? configured
                    : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            }

            if (OperatingSystem.IsMacOS())
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return !string.IsNullOrWhiteSpace(home)
                    ? Path.Combine(home, "Library", "Application Support")
                    : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            }

            var xdgData = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (!string.IsNullOrWhiteSpace(xdgData) && Path.IsPathRooted(xdgData))
                return xdgData;

            var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localData))
                return localData;

            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        }
    }

    public static string DatabasePath => Path.Combine(DataDirectory, "octetledger.db");
    public static string ApplicationTrafficDatabasePath => Path.Combine(DataDirectory, "octetledger-apps.db");

    public static string SettingsPath => Path.Combine(DataDirectory, "settings.json");
    public static string BudgetConfigurationPath => Path.Combine(DataDirectory, "budgets.json");

    public static bool IsPortable => configuredDataDirectory is not null;

    public static void ConfigureDataDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Data directory cannot be empty.", nameof(path));
        configuredDataDirectory = Path.GetFullPath(path);
    }

    internal static void ResetDataDirectoryForTest() => configuredDataDirectory = null;
}
