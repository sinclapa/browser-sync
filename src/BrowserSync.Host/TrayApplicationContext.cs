using System.Diagnostics;
using System.Windows.Forms;
using BrowserSync.Core.Protocol;
using BrowserSync.Host.Duplicates;
using BrowserSync.Host.Hosting;
using BrowserSync.Host.Startup;
using Microsoft.AspNetCore.Builder;

namespace BrowserSync.Host;

public sealed class TrayApplicationContext : ApplicationContext
{
    private readonly WebApplication _app;
    private readonly ReconciliationHostedService _reconciliation;
    private readonly DuplicateCleanup _duplicateCleanup;
    private readonly ClientStatsStore _clientStats;
    private readonly NotifyIconManager _tray;
    private readonly System.Windows.Forms.Timer _statusTimer;
    private DateTime? _lastSyncedUtc;

    public TrayApplicationContext(
        WebApplication app,
        ReconciliationHostedService reconciliation,
        DuplicateCleanup duplicateCleanup,
        ClientStatsStore clientStats)
    {
        _app = app;
        _reconciliation = reconciliation;
        _duplicateCleanup = duplicateCleanup;
        _clientStats = clientStats;

        _tray = new NotifyIconManager(HostInstance.Current.IsTest);
        _tray.SyncNowRequested += async (_, _) => await SyncNowAsync();
        _tray.OpenLogsRequested += (_, _) => OpenLogs();
        _tray.RemoveDuplicatesRequested += async (_, _) => await RemoveDuplicatesAsync();
        _tray.QuitRequested += (_, _) => Quit();
        _tray.ToggleStartupRequested += (_, enabled) =>
        {
            if (enabled) RunKeyManager.Enable();
            else RunKeyManager.Disable();
        };
        _tray.SetStartupChecked(RunKeyManager.IsEnabled());
        _tray.UpdateStatus(null);
        _tray.UpdateCounts(_clientStats.All);
        _tray.Show();

        // Browsers reconnect and re-snapshot every ~30s under MV3, so this cadence keeps the
        // counts roughly current without polling anything.
        _statusTimer = new System.Windows.Forms.Timer { Interval = 5_000 };
        _statusTimer.Tick += (_, _) =>
        {
            _tray.UpdateStatus(_lastSyncedUtc);
            _tray.UpdateCounts(_clientStats.All);
        };
        _statusTimer.Start();
    }

    private async Task SyncNowAsync()
    {
        await _reconciliation.TriggerNowAsync();
        _lastSyncedUtc = DateTime.UtcNow;
        _tray.UpdateStatus(_lastSyncedUtc);
    }

    private static void OpenLogs()
    {
        Process.Start(new ProcessStartInfo { FileName = AppPaths.LogsDirectory, UseShellExecute = true });
    }

    /// <summary>Scans now, shows exactly what would go, and removes it only on an explicit Yes.</summary>
    private async Task RemoveDuplicatesAsync()
    {
        try
        {
            var found = await _duplicateCleanup.ScanAsync();
            var groups = found.Values.SelectMany(g => g).ToList();
            var total = groups.Sum(g => g.NativeIdsToRemove.Count);
            if (total == 0)
            {
                ShowInfo("No duplicates found on any connected browser.");
                return;
            }

            const int maxListed = 15;
            var lines = groups.Take(maxListed)
                .Select(g => $"  {g.NativeIdsToRemove.Count} x {(g.Kind == SnapshotNodeKind.Folder ? "folder and its contents: " : "")}{g.Title}");
            var more = groups.Count > maxListed ? $"\n  ...and {groups.Count - maxListed} more (see the logs folder)" : "";
            var answer = MessageBox.Show(
                $"Delete {total} duplicate(s), counted across both browsers? One copy of each is kept.\n\n{string.Join("\n", lines)}{more}",
                "BrowserSync", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes)
                return;

            var removed = await _duplicateCleanup.RemoveAsync(found);
            ShowInfo($"Asked the browsers to remove {removed} duplicate(s).");
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Removing duplicates failed");
            ShowInfo("Removing duplicates failed; see the logs folder.");
        }
    }

    private static void ShowInfo(string text) =>
        MessageBox.Show(text, "BrowserSync", MessageBoxButtons.OK, MessageBoxIcon.Information);

    private void Quit()
    {
        _statusTimer.Stop();
        _tray.Dispose();
        _app.StopAsync().GetAwaiter().GetResult();
        ExitThread();
    }
}
