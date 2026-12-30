using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using BrowserSync.Core.Protocol;
using BrowserSync.Host.Duplicates;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BrowserSync.Host.Tests;

internal static class IsolateFromRealData
{
    /// <summary>Runs before any test: nothing in this assembly may reach the real database or logs.</summary>
    [ModuleInitializer]
    internal static void Init() => HostInstance.Current = HostInstance.Test with
    {
        Port = 0, // any free port
        DataDirectory = Path.Combine(Path.GetTempPath(), "BrowserSync.Host.Tests", Guid.NewGuid().ToString("N")),
    };
}

/// <summary>Drives the real server over real sockets, playing the part of the two extensions.</summary>
public sealed class HostEndToEndTests : IAsyncLifetime
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid ChromeId = Guid.NewGuid();
    private static readonly Guid EdgeId = Guid.NewGuid();
    private WebApplication _app = null!;

    public async Task InitializeAsync()
    {
        SqliteConnection.ClearAllPools();
        AppPaths.EnsureCreated();
        File.Delete(AppPaths.DatabasePath);
        _app = HostApp.Build([], HostInstance.Current);
        await _app.StartAsync();
    }

    public async Task DisposeAsync()
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await _app.StopAsync(ct.Token);
        await _app.DisposeAsync();
    }

    private sealed class Browser(Guid id, string kind) : IAsyncDisposable
    {
        private readonly ClientWebSocket _socket = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly List<BsMessage> _received = [];
        private Task _pump = Task.CompletedTask;

        public List<BookmarkSnapshotNode> Tree { get; init; } = [];

        /// <summary>Off to play a browser whose answers are sent by hand.</summary>
        public bool AnswersSnapshotRequests { get; init; } = true;

        public List<SyncCommandOp> Ops
        {
            get { lock (_received) return _received.OfType<SyncCommandMessage>().SelectMany(m => m.Ops).ToList(); }
        }

        public List<string> AckedRemovals
        {
            get { lock (_received) return _received.OfType<RemovedAckMessage>().SelectMany(m => m.NativeIds).ToList(); }
        }

        public async Task ConnectAsync(WebApplication app, string? origin = null)
        {
            _socket.Options.SetRequestHeader("Origin", origin ?? HostInstance.Current.AllowedOrigin);
            await _socket.ConnectAsync(new Uri(app.Urls.Single().Replace("http", "ws") + "/ws"), _cts.Token);
            _pump = PumpAsync();
            await SendAsync(new HelloMessage { Browser = kind });
        }

        public async Task SendAsync(BsMessage message)
        {
            message.ClientId = id;
            await _socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, ProtocolJson.Options), WebSocketMessageType.Text, true, _cts.Token);
        }

        public Task SendSnapshotAsync() => SendAsync(new SnapshotMessage
        {
            GeneratedAt = T0,
            Nodes = [new() { NativeId = "1", Kind = SnapshotNodeKind.Folder, Title = "Bar", Role = "bookmarksBar", LastLocalModified = T0 }, .. Tree],
        });

        public Task RemoveAsync(string nativeId) =>
            SendAsync(new BookmarkEventMessage { Op = BookmarkEventOp.Removed, NativeId = nativeId, Timestamp = T0.AddDays(1) });

        private async Task PumpAsync()
        {
            var buffer = new byte[1 << 20];
            try
            {
                while (true)
                {
                    var length = 0;
                    WebSocketReceiveResult part;
                    do
                    {
                        part = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), _cts.Token);
                        length += part.Count;
                    } while (!part.EndOfMessage);
                    if (part.MessageType == WebSocketMessageType.Close)
                        return;

                    var message = JsonSerializer.Deserialize<BsMessage>(buffer.AsSpan(0, length), ProtocolJson.Options)!;
                    lock (_received) _received.Add(message);
                    if (AnswersSnapshotRequests && message is HelloAckMessage or SnapshotRequestMessage)
                        await SendSnapshotAsync();
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            _socket.Abort();
            _cts.Cancel();
            await _pump;
            _socket.Dispose();
        }
    }

    private static List<BookmarkSnapshotNode> Bookmarks(int firstId, int count, string name = "b") =>
        Enumerable.Range(0, count).Select(i => new BookmarkSnapshotNode
        {
            NativeId = $"{firstId + i}",
            ParentNativeId = "1",
            Kind = SnapshotNodeKind.Bookmark,
            Title = $"{name}{i}",
            Url = $"https://{name}.test/{i}",
            Index = i,
            LastLocalModified = T0,
        }).ToList();

    private async Task UntilAsync(Func<bool> condition, string what)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(50);
        Assert.True(condition(), $"Timed out waiting for: {what}");
    }

    private int Reported(Guid id) => _app.Services.GetRequiredService<DuplicateReportStore>().Version(id);

    private async Task<Browser> JoinAsync(Guid id, string kind, List<BookmarkSnapshotNode> tree)
    {
        var browser = new Browser(id, kind) { Tree = tree };
        var before = Reported(id);
        await browser.ConnectAsync(_app);
        await UntilAsync(() => Reported(id) > before, $"{kind}'s snapshot to be processed");
        return browser;
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("chrome-extension://" + HostInstance.RealExtensionId)] // the real extension must not reach the test host
    public async Task ConnectionFromAnyOtherOrigin_IsRefused(string origin)
    {
        await using var page = new Browser(ChromeId, "chrome");
        await Assert.ThrowsAsync<WebSocketException>(() => page.ConnectAsync(_app, origin));
    }

    [Fact]
    public async Task BothBrowsersConnectingAtOnce_WithTheSameBookmarks_CreatesNothing()
    {
        await using var chrome = new Browser(ChromeId, "chrome") { Tree = Bookmarks(1000, 60) };
        await using var edge = new Browser(EdgeId, "edge") { Tree = Bookmarks(5000, 60) };
        await Task.WhenAll(chrome.ConnectAsync(_app), edge.ConnectAsync(_app));
        await UntilAsync(() => Reported(ChromeId) > 0 && Reported(EdgeId) > 0, "both snapshots");
        await Task.Delay(300);

        Assert.DoesNotContain(chrome.Ops.Concat(edge.Ops), o => o.Op == SyncCommandOpKind.Create);
    }

    [Fact]
    public async Task AnotherProfileUsingTheSameClientId_ChangesNothing()
    {
        await using var edge = await JoinAsync(EdgeId, "edge", Bookmarks(5000, 5));
        await (await JoinAsync(ChromeId, "chrome", Bookmarks(10, 5))).DisposeAsync();
        var before = edge.Ops.Count;

        // Same native IDs, unrelated bookmarks, newer timestamps, and a deletion queued up.
        var junk = Bookmarks(10, 4, "junk");
        junk.ForEach(n => n.LastLocalModified = T0.AddYears(1));
        await using var stranger = new Browser(ChromeId, "chrome") { Tree = junk, AnswersSnapshotRequests = false };
        await stranger.ConnectAsync(_app);
        await stranger.RemoveAsync("14");
        await stranger.SendSnapshotAsync();
        await UntilAsync(() => _app.Services.GetRequiredService<ClientStatsStore>().All.Any(s => s.ProfileRejected), "the profile to be rejected");
        await stranger.RemoveAsync("10");
        await Task.Delay(300);

        Assert.Equal(before, edge.Ops.Count);
        Assert.Empty(stranger.Ops);
        Assert.Empty(stranger.AckedRemovals);
    }

    [Fact]
    public async Task DeletionQueuedWhileDisconnected_IsAppliedAndAcknowledged()
    {
        await using var edge = await JoinAsync(EdgeId, "edge", Bookmarks(5000, 3));
        await (await JoinAsync(ChromeId, "chrome", Bookmarks(10, 3))).DisposeAsync();

        await using var chrome = new Browser(ChromeId, "chrome") { Tree = Bookmarks(10, 3)[1..], AnswersSnapshotRequests = false };
        await chrome.ConnectAsync(_app);
        await chrome.RemoveAsync("10");
        await chrome.SendSnapshotAsync();

        await UntilAsync(() => chrome.AckedRemovals.Contains("10"), "the deletion to be acknowledged");
        await UntilAsync(() => edge.Ops.Any(o => o.Op == SyncCommandOpKind.Remove && o.NativeId == "5000"), "Edge to be told");
    }

    [Fact]
    public async Task DuplicateCleanup_SkipsAnythingThatStoppedBeingADuplicateSinceConfirming()
    {
        var tree = Bookmarks(10, 3);
        tree.AddRange(Bookmarks(20, 2)); // copies of the first two
        await using var chrome = await JoinAsync(ChromeId, "chrome", tree);
        var cleanup = _app.Services.GetRequiredService<DuplicateCleanup>();

        var confirmed = await cleanup.ScanAsync();
        Assert.Equal(2, confirmed[ChromeId].Count);
        tree.Single(n => n.NativeId == "21").Title = "edited after the prompt appeared";
        var removed = await cleanup.RemoveAsync(confirmed);

        Assert.Equal(1, removed);
        await UntilAsync(() => chrome.Ops.Any(o => o.Op == SyncCommandOpKind.Remove), "the removal");
        Assert.Equal("20", Assert.Single(chrome.Ops, o => o.Op == SyncCommandOpKind.Remove).NativeId);
    }
}

public class HostInstanceTests
{
    [Fact]
    public void TestInstance_SharesNothingWithTheRealOne()
    {
        Assert.NotEqual(HostInstance.Real.Port, HostInstance.Test.Port);
        Assert.NotEqual(HostInstance.Real.DataDirectory, HostInstance.Test.DataDirectory);
        Assert.NotEqual(HostInstance.Real.AllowedOrigin, HostInstance.Test.AllowedOrigin);
    }

    [Fact]
    public void Arguments_SelectTheInstance()
    {
        Assert.Same(HostInstance.Real, HostInstance.FromArgs([]));
        Assert.Same(HostInstance.Test, HostInstance.FromArgs(["--test-mode"]));
    }

    [Theory]
    [InlineData("--testmode")]
    [InlineData("--Test-Mode")]
    [InlineData("--test-data-dir")]
    [InlineData("--test-data-dir", "x")]
    public void AlmostTestMode_IsAnErrorRatherThanTheRealHost(params string[] args) =>
        Assert.Throws<ArgumentException>(() => HostInstance.FromArgs(args));
}
