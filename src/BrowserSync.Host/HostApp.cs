using BrowserSync.Core.Data;
using BrowserSync.Host.WebSocketServer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace BrowserSync.Host;

/// <summary>Builds the web host, separate from the tray so tests can run the real server.</summary>
public static class HostApp
{
    public static WebApplication Build(string[] args, HostInstance instance)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Host.UseSerilog();
        // Loopback only — this traffic never needs to (and must not) leave the machine.
        builder.WebHost.UseUrls($"http://127.0.0.1:{instance.Port}");
        builder.Services.AddBrowserSyncServices(builder.Configuration, $"Data Source={AppPaths.DatabasePath}");

        var app = builder.Build();
        app.UseWebSockets();
        app.Map("/ws", BookmarkSyncEndpoint.HandleAsync);

        using var scope = app.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<BrowserSyncDbContext>().Database.Migrate();
        return app;
    }
}
