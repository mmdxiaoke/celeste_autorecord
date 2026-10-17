using System.Diagnostics;
using System.Text.Json;

namespace CelesteAutoRecord.Core;

public static class ObsDiscovery
{
    public static IEnumerable<string> ConfigCandidates()
    {
        if (OperatingSystem.IsWindows()) {
            foreach (var process in Process.GetProcessesByName("obs64")) {
                string? executable = null;
                try { executable = process.MainModule?.FileName; } catch (System.ComponentModel.Win32Exception) { } catch (InvalidOperationException) { }
                finally { process.Dispose(); }
                if (executable != null)
                    yield return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(executable)!, "..", "..", "config", "obs-studio", "plugin_config", "obs-websocket", "config.json"));
            }
        }
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "obs-studio", "plugin_config", "obs-websocket", "config.json");
        if (!OperatingSystem.IsWindows()) {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (OperatingSystem.IsMacOS()) yield return Path.Combine(home, "Library", "Application Support", "obs-studio", "plugin_config", "obs-websocket", "config.json");
            yield return Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ?? Path.Combine(home, ".config"), "obs-studio", "plugin_config", "obs-websocket", "config.json");
            yield return Path.Combine(home, ".var", "app", "com.obsproject.Studio", "config", "obs-studio", "plugin_config", "obs-websocket", "config.json");
        }
    }
    public static bool TryImport(RecorderConfig config, IEnumerable<string>? candidates = null)
    {
        foreach (var path in candidates ?? ConfigCandidates()) {
            if (!File.Exists(path)) continue;
            try {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var root = doc.RootElement;
                if (!root.TryGetProperty("server_enabled", out var enabled) || !enabled.GetBoolean()) continue;
                var port = root.TryGetProperty("server_port", out var number) ? number.GetInt32() : 4455;
                if (port is < 1 or > 65535) continue;
                var authenticated = !root.TryGetProperty("auth_required", out var auth) || auth.GetBoolean();
                var password = root.TryGetProperty("server_password", out var text) ? text.GetString() ?? "" : "";
                if (authenticated && password.Length == 0) continue;
                config.ObsHost = "127.0.0.1";
                config.ObsPort = port;
                config.ObsPassword = authenticated ? password : "";
                return true;
            } catch (JsonException) { } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return false;
    }
}
