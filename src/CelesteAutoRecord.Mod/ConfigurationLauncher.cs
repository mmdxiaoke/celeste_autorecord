using System.Diagnostics;
using System.Text.RegularExpressions;
using CelesteAutoRecord.Core;

namespace CelesteAutoRecord.Mod;

internal static class ConfigurationLauncher
{
    internal static ProcessStartInfo CreateStartInfo(string tools, string config, bool library = false)
    {
        foreach (var file in new[] { library ? "Library.ps1" : "Configure.ps1", "Setup.ps1" })
            if (!File.Exists(Path.Combine(tools, file))) throw new FileNotFoundException("Configuration tool is missing. Reinstall the AutoRecord package.", file);
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(executable) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            WorkingDirectory = Path.GetFullPath(tools)
        };
        foreach (var value in new[] { "-NoProfile", "-STA", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(tools, library ? "Library.ps1" : "Configure.ps1"), "-ConfigPath", config, "-MediaDirectory", tools }) start.ArgumentList.Add(value);
        return start;
    }
    internal static async Task OpenAsync(string tools, string config, Action<Notice> notify, bool library = false)
    {
        try {
            using var process = Process.Start(CreateStartInfo(tools, config, library)) ?? throw new IOException("Unable to open the configuration window.");
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            await output;
            var message = await error;
            if (process.ExitCode != 0) {
                var detail = Redact(message, config).Trim();
                if (detail.Length > 800) detail = detail[..800];
                notify(new Notice("error", Detail: $"Configuration window failed ({process.ExitCode}): {detail}", Error: true));
            }
        } catch (Exception ex) { notify(new Notice("error", Detail: ex.Message, Error: true)); }
    }
    private static string Redact(string message, string config)
    {
        try {
            var password = RecorderConfig.Load(config).ObsPassword;
            if (password.Length > 0) message = message.Replace(password, "[hidden]", StringComparison.Ordinal);
        } catch { }
        return Regex.Replace(message, "(?i)(\"?(?:ObsPassword|server_password)\"?\\s*:\\s*)(\"[^\"]*\"|[^\\r\\n,}]+)", "$1[hidden]");
    }
}
