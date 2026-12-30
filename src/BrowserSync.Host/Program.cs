using System.Windows.Forms;
using BrowserSync.Host;
using BrowserSync.Host.Duplicates;
using BrowserSync.Host.Hosting;
using BrowserSync.Host.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

internal static class Program
{
    [STAThread]
    private static async Task Main(string[] args)
    {
        var instance = HostInstance.Current = HostInstance.FromArgs(args);
        LoggingSetup.Configure();

        var app = HostApp.Build(args, instance);

        await app.StartAsync();
        Log.Information("BrowserSync host listening on ws://127.0.0.1:{Port}/ws (test mode: {IsTest})", instance.Port, instance.IsTest);

        ApplicationConfiguration.Initialize();

        var reconciliation = app.Services.GetRequiredService<ReconciliationHostedService>();
        var duplicateCleanup = app.Services.GetRequiredService<DuplicateCleanup>();
        var clientStats = app.Services.GetRequiredService<ClientStatsStore>();
        using var trayContext = new TrayApplicationContext(app, reconciliation, duplicateCleanup, clientStats);
        Application.Run(trayContext);

        await app.StopAsync();
        Log.CloseAndFlush();
    }
}
