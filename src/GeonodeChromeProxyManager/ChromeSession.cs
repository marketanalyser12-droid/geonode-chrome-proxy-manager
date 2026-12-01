using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;

namespace GeonodeChromeProxyManager;

internal sealed class ChromeSession : IAsyncDisposable
{
    private readonly Process process;
    private readonly string profile;

    private ChromeSession(Process process, string profile)
    {
        this.process = process;
        this.profile = profile;
    }

    public bool HasExited => process.HasExited;

    public static ChromeSession Start(int proxyPort)
    {
        var chrome = FindChrome() ?? throw new InvalidOperationException("Install Google Chrome before connecting.");
        var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GeonodeChromeProxyManager", "Sessions", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);
        try
        {
            var start = new ProcessStartInfo(chrome) { UseShellExecute = false };
            foreach (var argument in new[]
            {
                $"--user-data-dir={profile}", $"--proxy-server=http://127.0.0.1:{proxyPort}",
                "--disable-quic", "--no-first-run", "--no-default-browser-check", "about:blank"
            })
                start.ArgumentList.Add(argument);
            var child = Process.Start(start) ?? throw new InvalidOperationException("Chrome did not start.");
            return new ChromeSession(child, profile);
        }
        catch
        {
            DeleteProfile(profile);
            throw;
        }
    }

    private static string? FindChrome()
    {
        const string appPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe";
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = hive.OpenSubKey(appPath);
            if (key?.GetValue(null) is string location && File.Exists(location))
                return location;
        }
        foreach (var location in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        })
        {
            if (location.Length == 0)
                continue;
            var candidate = Path.Combine(location, "Google", "Chrome", "Application", "chrome.exe");
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        using (process)
        {
            if (!process.HasExited)
            {
                try
                {
                    if (process.CloseMainWindow())
                    {
                        using var gracePeriod = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        try { await process.WaitForExitAsync(gracePeriod.Token); }
                        catch (OperationCanceledException) { }
                    }
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited) { }
                catch (Win32Exception) when (process.HasExited) { }
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(deadline.Token);
            }
        }
        await Task.Run(async () =>
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                if (DeleteProfile(profile))
                    return;
                await Task.Delay(250);
            }
        });
    }

    private static bool DeleteProfile(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
            return true;
        }
        catch (DirectoryNotFoundException) { return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
