using BrowserSync.Core.Data.Entities;
using BrowserSync.Core.Protocol;
using BrowserSync.Core.Sync;
using Xunit;

namespace BrowserSync.Core.Tests;

/// <summary>Regressions where sync deleted, revived, overwrote or duplicated real bookmarks.</summary>
public class SyncSafetyTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Chrome = Guid.NewGuid();
    private static readonly Guid Edge = Guid.NewGuid();
    private static readonly HashSet<string> NoRemovals = [];

    private static BookmarkSnapshotNode Node(string id, string title, int index = 0, string parent = "1", bool folder = false) => new()
    {
        NativeId = id,
        ParentNativeId = parent,
        Kind = folder ? SnapshotNodeKind.Folder : SnapshotNodeKind.Bookmark,
        Title = title,
        Url = folder ? null : $"https://{title}.test/",
        Index = index,
        LastLocalModified = T0,
    };

    private static SnapshotMessage Snapshot(params BookmarkSnapshotNode[] nodes) => new()
    {
        GeneratedAt = T0,
        Nodes = [new() { NativeId = "1", Kind = SnapshotNodeKind.Folder, Title = "Bar", Role = WellKnownRoots.BookmarksBarRole, LastLocalModified = T0 }, .. nodes],
    };

    // A new engine per message, as in production.
    private static SyncEngine Engine(TestDb db, PendingCreateTracker? creates = null) =>
        new(db.NewContext(), TimeProvider.System, pendingCreatesOverride: creates);

    private static async Task ShareAsync(TestDb db)
    {
        await Engine(db).ReconcileAsync(Chrome, BrowserKind.Chrome, Snapshot(Node("5", "bank"), Node("6", "mail", 1)));
        await Engine(db).ReconcileAsync(Edge, BrowserKind.Edge, Snapshot(Node("50", "bank"), Node("60", "mail", 1)));
    }

    [Fact]
    public async Task DeleteThatNeverReachedTheOtherBrowser_IsSentAgain_NotUndone()
    {
        using var db = new TestDb();
        await ShareAsync(db);
        var engine = Engine(db);
        var deleted = await engine.ApplyEventAsync(Chrome, new BookmarkEventMessage { Op = BookmarkEventOp.Removed, NativeId = "5", Timestamp = T0 });
        await engine.BuildCommandForClientAsync(Edge, deleted.ForOthers); // built, then lost with the socket

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await Engine(db).ReconcileAsync(Edge, BrowserKind.Edge, Snapshot(Node("50", "bank"), Node("60", "mail", 1)));

            var op = Assert.Single(result.ForRequester.Ops);
            Assert.Equal((SyncCommandOpKind.Remove, "50"), (op.Op, op.NativeId));
            Assert.DoesNotContain(result.ForOthers, c => c.Kind == PendingChangeKind.Created);
        }
    }

    // Edge moved a bookmark out of a folder and deleted the folder while Chrome was disconnected.
    private static async Task MoveOutThenDeleteFolderAsync(TestDb db, string destination)
    {
        await Engine(db).ApplyEventAsync(Edge, new BookmarkEventMessage { Op = BookmarkEventOp.Moved, NativeId = "60", ParentNativeId = destination, Index = 0, Timestamp = T0.AddMinutes(1) });
        await Engine(db).ApplyEventAsync(Edge, new BookmarkEventMessage { Op = BookmarkEventOp.Removed, NativeId = "50", Timestamp = T0.AddMinutes(2) });
    }

    [Theory]
    [InlineData(0)] // Edge's move is the newest change
    [InlineData(5)] // Chrome touched the bookmark later
    public async Task BookmarkMovedOutOfAFolderBeforeItWasDeleted_IsMovedBeforeTheFolderIsRemoved(int chromeTouchedMinutes)
    {
        using var db = new TestDb();
        var kept = Node("6", "kept", parent: "5");
        await Engine(db).ReconcileAsync(Chrome, BrowserKind.Chrome, Snapshot(Node("5", "old", folder: true), kept, Node("7", "new", 1, folder: true)));
        await Engine(db).ReconcileAsync(Edge, BrowserKind.Edge, Snapshot(Node("50", "old", folder: true), Node("60", "kept", parent: "50"), Node("70", "new", 1, folder: true)));
        await MoveOutThenDeleteFolderAsync(db, "70");

        kept.LastLocalModified = T0.AddMinutes(chromeTouchedMinutes);
        var result = await Engine(db).ReconcileAsync(Chrome, BrowserKind.Chrome, Snapshot(Node("5", "old", folder: true), kept, Node("7", "new", 1, folder: true)));

        Assert.Equal(
            [(SyncCommandOpKind.Move, "6", "7"), (SyncCommandOpKind.Remove, "5", null)],
            result.ForRequester.Ops.Select(o => (o.Op, o.NativeId, o.ParentNativeId)));
    }

    [Fact]
    public async Task DeletedFolderIsKept_UntilItsBookmarkCanBeMovedToAFolderThisBrowserLacks()
    {
        using var db = new TestDb();
        BookmarkSnapshotNode[] before = [Node("5", "old", folder: true), Node("6", "kept", parent: "5")];
        await Engine(db).ReconcileAsync(Chrome, BrowserKind.Chrome, Snapshot(before));
        await Engine(db).ReconcileAsync(Edge, BrowserKind.Edge, Snapshot(Node("50", "old", folder: true), Node("60", "kept", parent: "50")));
        await Engine(db).ApplyEventAsync(Edge, new BookmarkEventMessage { Op = BookmarkEventOp.Created, NativeId = "70", ParentNativeId = "1", Index = 1, Title = "new", Timestamp = T0 });
        await MoveOutThenDeleteFolderAsync(db, "70");

        var first = await Engine(db).ReconcileAsync(Chrome, BrowserKind.Chrome, Snapshot(before));
        var create = Assert.Single(first.ForRequester.Ops);
        Assert.Equal(SyncCommandOpKind.Create, create.Op);

        await Engine(db).ApplyAckAsync(Chrome, new AckMessage { ClientId = Chrome, BatchId = Guid.NewGuid(), Created = [new() { CanonicalId = create.CanonicalId, NativeId = "7" }] });
        var second = await Engine(db).ReconcileAsync(Chrome, BrowserKind.Chrome, Snapshot([.. before, Node("7", "new", 1, folder: true)]));
        Assert.Equal(
            [(SyncCommandOpKind.Move, "6"), (SyncCommandOpKind.Remove, "5")],
            second.ForRequester.Ops.Select(o => (o.Op, o.NativeId)));
    }

    [Fact]
    public async Task BookmarkSavedIntoAFolderDeletedElsewhere_DoesNotFail()
    {
        using var db = new TestDb();
        await Engine(db).ReconcileAsync(Chrome, BrowserKind.Chrome, Snapshot(Node("5", "work", folder: true)));
        await Engine(db).ReconcileAsync(Edge, BrowserKind.Edge, Snapshot(Node("50", "work", folder: true)));
        await Engine(db).ApplyEventAsync(Chrome, new BookmarkEventMessage { Op = BookmarkEventOp.Removed, NativeId = "5", Timestamp = T0 });

        var result = await Engine(db).ApplyEventAsync(Edge, new BookmarkEventMessage
        {
            Op = BookmarkEventOp.Created,
            NativeId = "51",
            ParentNativeId = "50",
            Title = "x",
            Url = "https://x.test/",
            Timestamp = T0,
        });

        Assert.Empty(result.ForOthers);
    }

    [Fact]
    public async Task NewItemUnderAnAlreadyKnownNativeId_DoesNotOverwriteTheKnownBookmark()
    {
        using var db = new TestDb();
        await ShareAsync(db);

        await Engine(db).ApplyEventAsync(Chrome, new BookmarkEventMessage
        {
            Op = BookmarkEventOp.Created,
            NativeId = "5",
            ParentNativeId = "1",
            Title = "junk",
            Url = "https://junk.test/",
            Timestamp = T0.AddDays(1),
        });

        await using var check = db.NewContext();
        Assert.Contains(check.CanonicalBookmarks, b => b.Title == "bank");
        Assert.Contains(check.CanonicalBookmarks, b => b.Title == "junk");
    }

    [Fact]
    public async Task ProfileCheck_TellsAnotherProfileFromAnEditedOne()
    {
        using var db = new TestDb();
        await ShareAsync(db);
        var engine = Engine(db);

        Assert.True(await engine.LooksLikeDifferentProfileAsync(Chrome, Snapshot(Node("5", "junk")), NoRemovals));
        Assert.False(await engine.LooksLikeDifferentProfileAsync(Chrome, Snapshot(Node("5", "bank"), Node("6", "mail", 1)), NoRemovals));
        // One bookmark completely rewritten while the host was off is an edit, not a new profile.
        Assert.False(await engine.LooksLikeDifferentProfileAsync(Chrome, Snapshot(Node("5", "bank"), Node("6", "rewritten", 1)), NoRemovals));
        // First run: nothing known yet, so nothing to contradict.
        Assert.False(await engine.LooksLikeDifferentProfileAsync(Guid.NewGuid(), Snapshot(Node("5", "junk")), NoRemovals));
    }

    [Fact]
    public async Task ProfileCheck_EmptyTreeWhereManyWereKnown_IsSuspect_UnlessTheyWereDeleted()
    {
        using var db = new TestDb();
        var nodes = Enumerable.Range(0, 30).Select(i => Node($"{100 + i}", $"b{i}", i)).ToArray();
        await Engine(db).ReconcileAsync(Chrome, BrowserKind.Chrome, Snapshot(nodes));

        Assert.True(await Engine(db).LooksLikeDifferentProfileAsync(Chrome, Snapshot(), NoRemovals));
        Assert.False(await Engine(db).LooksLikeDifferentProfileAsync(Chrome, Snapshot(), nodes.Select(n => n.NativeId).ToHashSet()));
    }

    [Fact]
    public async Task SnapshotArrivingBeforeACreateIsAcknowledged_DoesNotCreateItTwice()
    {
        using var db = new TestDb();
        var creates = new PendingCreateTracker();
        await Engine(db).ReconcileAsync(Edge, BrowserKind.Edge, Snapshot());
        await Engine(db).ReconcileAsync(Chrome, BrowserKind.Chrome, Snapshot(Node("5", "bank")));

        var first = await Engine(db, creates).ReconcileAsync(Edge, BrowserKind.Edge, Snapshot());
        var second = await Engine(db, creates).ReconcileAsync(Edge, BrowserKind.Edge, Snapshot());

        var create = Assert.Single(first.ForRequester.Ops);
        Assert.Empty(second.ForRequester.Ops);

        // Renamed in the meantime: held back, then sent once the ack says which node it is.
        var engine = Engine(db, creates);
        var renamed = await engine.ApplyEventAsync(Chrome, new BookmarkEventMessage
        {
            Op = BookmarkEventOp.Changed,
            NativeId = "5",
            Title = "my bank",
            Url = "https://bank.test/",
            Timestamp = T0.AddDays(1),
        });
        Assert.Empty((await engine.BuildCommandForClientAsync(Edge, renamed.ForOthers)).Ops);

        engine = Engine(db, creates);
        var changed = await engine.ApplyAckAsync(Edge, new AckMessage { Created = [new() { CanonicalId = create.CanonicalId, NativeId = "50" }] });
        var followUp = await engine.BuildCommandForClientAsync(Edge, changed);
        Assert.Contains(followUp.Ops, o => o is { Op: SyncCommandOpKind.Update, NativeId: "50", Title: "my bank" });
    }

    [Fact]
    public void FoldersWithTheSameNameButDifferentContents_AreNotDuplicates()
    {
        var folders = new[] { Node("10", "Recipes", 0, folder: true), Node("11", "Recipes", 1, folder: true) };

        Assert.Empty(DuplicateBookmarkFinder.FindDuplicates([.. folders, Node("20", "soup", 0, "10"), Node("21", "cake", 0, "11")]));
        Assert.Single(DuplicateBookmarkFinder.FindDuplicates([.. folders, Node("20", "soup", 0, "10"), Node("21", "soup", 0, "11")]));
    }
}
