using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BrowserSync.Host.WebSocketServer;

public static class BookmarkSyncEndpoint
{
    public static async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // Browsers let any web page open a WebSocket to 127.0.0.1, so without this a site could
        // pose as the extension and delete bookmarks. A page cannot forge its Origin header.
        var origin = context.Request.Headers.Origin.ToString();
        if (origin != HostInstance.Current.AllowedOrigin)
        {
            context.RequestServices.GetRequiredService<ILogger<ClientConnection>>()
                .LogWarning("Refused a connection from origin {Origin}; only {Allowed} may connect", origin, HostInstance.Current.AllowedOrigin);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var scopeFactory = context.RequestServices.GetRequiredService<IServiceScopeFactory>();
        var registry = context.RequestServices.GetRequiredService<ConnectionRegistry>();
        var logger = context.RequestServices.GetRequiredService<ILogger<ClientConnection>>();

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var connection = new ClientConnection(socket, logger);

        try
        {
            await connection.RunAsync(scopeFactory, registry, context.RequestAborted);
        }
        finally
        {
            registry.Remove(connection);
            logger.LogInformation("Client {ClientId} disconnected", connection.ClientId);
        }
    }
}
