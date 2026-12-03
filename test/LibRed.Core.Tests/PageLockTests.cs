using System.Buffers.Binary;
using System.Diagnostics;
using LibRed.Catalog;
using LibRed.Formats;
using LibRed.IO;
using LibRed.Storage;
using Xunit;

namespace LibRed.Core.Tests;

// A registered user takes ACE's exclusive page lock on every page it writes (docs/format/locking.md §2, §4, §5): from
// byte 1 of the page's region-2 window, 256 + its user number long, taken when the page is first written and released
// after the batch that writes it. A refused lock is retried as ACE retries it. "The other user" is a second JetLockFile
// handle as user 2, which conflicts with LibRed's own exactly as another process's would.
public class PageLockTests
{
    private const string WindowsOnly = "Lock-file locking is Windows-only for now.";
    private const string CurrentlyLocked = "Could not update; currently locked.";
    private const string CouldNotRead = "Could not read the record; currently locked by another user.";
    private const int OtherUser = 2;

    private static readonly JetFormatBase Format = TestDatabases.FormatOf(TestDatabases.NorthwindAccdb);

    [Fact]
    public void A_transaction_holds_each_page_it_changed_until_commit_against_both_lock_shapes()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, readOnly: false);
        using JetLockFile other = OtherUserOf(copy.Path);
        Assert.Equal(1, channel.UserNumber);

        channel.BeginTransaction();
        WriteMarker(channel, 5, 0x51);
        WriteMarker(channel, 6, 0x61);

        Assert.False(ExclusiveIsFree(other, 5));
        Assert.False(SharedIsFree(other, 5));
        Assert.False(ExclusiveIsFree(other, 6));
        Assert.False(SharedIsFree(other, 6));
        Assert.True(ExclusiveIsFree(other, 7));

        // The range is ACE's for user 1: byte 1 of the window, 257 bytes.
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.WriteRead, 5, 1);
        Assert.False(other.TryLock(offset + length - 1, 1));
        Assert.True(other.TryLock(offset + length, 1));
        other.Unlock(offset + length, 1);
        Assert.True(other.TryLock(offset - 1, 1));
        other.Unlock(offset - 1, 1);

        channel.CommitTransaction();
        Assert.True(ExclusiveIsFree(other, 5));
        Assert.True(SharedIsFree(other, 5));
        Assert.True(ExclusiveIsFree(other, 6));
    }

    [Fact]
    public void A_rollback_lets_go_of_every_page()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, readOnly: false);
        using JetLockFile other = OtherUserOf(copy.Path);

        channel.BeginTransaction();
        WriteMarker(channel, 5, 0x51);
        Assert.False(ExclusiveIsFree(other, 5));

        channel.RollbackTransaction();
        Assert.True(ExclusiveIsFree(other, 5));
        Assert.True(SharedIsFree(other, 5));
    }

    [Fact]
    public void A_savepoint_rollback_lets_go_of_the_pages_first_written_after_it_and_keeps_the_rest()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, readOnly: false);
        using JetLockFile other = OtherUserOf(copy.Path);

        channel.BeginTransaction();
        WriteMarker(channel, 5, 0x51);
        Savepoint savepoint = channel.CreateSavepoint();
        WriteMarker(channel, 5, 0x52);   // first written before the savepoint
        WriteMarker(channel, 6, 0x61);   // first written after it

        channel.RollbackToSavepoint(savepoint);
        channel.ReleaseSavepoint(savepoint);
        Assert.False(ExclusiveIsFree(other, 5));
        Assert.True(ExclusiveIsFree(other, 6));

        channel.CommitTransaction();
        Assert.True(ExclusiveIsFree(other, 5));
    }

    [Fact]
    public void A_write_outside_a_transaction_leaves_no_lock_behind()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, readOnly: false);
        using JetLockFile other = OtherUserOf(copy.Path);

        WriteMarker(channel, 5, 0x51);
        Assert.True(ExclusiveIsFree(other, 5));
        Assert.Equal(0x51, channel.ReadPage(5).Span[100]);
    }

    // A row rewritten through the Core API is written by the columns set, not by the bytes that change, as ACE's UPDATE
    // writes it (measured, ACE 16: UPDATE … SET V = V of a column with no index locked and wrote the row's data page, its
    // slot one higher; SET Id = Id the data page and the primary key's leaf, held to COMMIT in a transaction).
    [Fact]
    public void A_row_set_to_the_values_it_holds_through_the_Core_API_writes_its_page_and_the_leaves_of_the_columns_set()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        CreateCountedTables(database);
        Table y = database.OpenTable("Y");
        (RowId id, object?[] values) = y.Rows().WithIds().Single();
        int key = y.Definition.Indexes.Single(i => i.IsPrimaryKey).RootPage;
        using JetLockFile other = OtherUserOf(copy.Path);

        int slot = Slot(copy.Path, 1);
        database.BeginTransaction();
        y.Update(id, values, new HashSet<int>());
        Assert.False(ExclusiveIsFree(other, id.Page));
        Assert.True(ExclusiveIsFree(other, key));
        database.Commit();
        Assert.Equal(slot + 1, Slot(copy.Path, 1));
        Assert.True(ExclusiveIsFree(other, id.Page));

        database.BeginTransaction();
        y.Update(id, values, new HashSet<int> { 0 });
        Assert.False(ExclusiveIsFree(other, id.Page));
        Assert.False(ExclusiveIsFree(other, key));
        database.Commit();
        Assert.Equal(slot + 2, Slot(copy.Path, 1));
        Assert.True(ExclusiveIsFree(other, key));

        // With no transaction of the caller's, each is a batch of its own, written about 500 ms after it.
        y.Update(id, values, new HashSet<int> { 0 });
        TestDatabases.AwaitDeferredWrite(database);
        Assert.Equal(slot + 3, Slot(copy.Path, 1));
        Assert.Equal("y", y.Rows().Single()[1]);
    }

    [Fact]
    public void A_page_appended_by_the_transaction_is_not_locked()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, readOnly: false);
        using JetLockFile other = OtherUserOf(copy.Path);

        channel.BeginTransaction();
        int appended = channel.Allocator.Append();
        WriteMarker(channel, appended, 0x71);
        Assert.True(ExclusiveIsFree(other, appended));
        channel.CommitTransaction();
    }

    // Two channels of one process are two users, as two ACE connections in one process are (measured: each its own
    // lock-file handle and user number; two of them in transactions updating different rows of one data page, the
    // second's UPDATE is refused with 3218 after about 2.2 s, and goes ahead once the first has committed).
    [Fact]
    public void A_page_another_channel_of_the_process_holds_is_refused_after_ACEs_retries_until_it_commits()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var first = PageChannel.Open(copy.Path, readOnly: false);
        using var second = PageChannel.Open(copy.Path, readOnly: false);
        Assert.Equal(1, first.UserNumber);
        Assert.Equal(2, second.UserNumber);

        first.BeginTransaction();
        second.BeginTransaction();
        WriteMarker(first, 5, 0x51);
        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(() => WriteMarker(second, 5, 0x52));
        wait.Stop();
        Assert.Equal(CurrentlyLocked, refused.Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
        WriteMarker(second, 6, 0x62);   // another page is the second's to take

        first.CommitTransaction();
        WriteMarker(second, 5, 0x52);   // on top of the first's commit, which it reads
        second.CommitTransaction();

        byte[] page = TestDatabases.ReadPage(copy.Path, 5);
        Assert.Equal(0x52, page[100]);
        Assert.Equal(0x62, TestDatabases.ReadPage(copy.Path, 6)[100]);
        using JetLockFile other = OtherUserOf(copy.Path);
        Assert.True(other.TryLock(JetLockLayout.PageWindow(JetLockRegion.WriteRead, 5) + 1, JetLockLayout.PageWindowSize - 1));
    }

    [Fact]
    public void A_page_another_user_holds_is_refused_after_ACEs_retries_and_nothing_is_left_locked()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, readOnly: false);
        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, 5);

        channel.BeginTransaction();
        WriteMarker(channel, 6, 0x61);
        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(() => WriteMarker(channel, 5, 0x51));
        wait.Stop();
        Assert.Equal(CurrentlyLocked, refused.Message);
        // 21 attempts, 100 ms apart: 20 waits.
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);

        channel.RollbackTransaction();
        ReleaseExclusive(other, 5);
        Assert.True(ExclusiveIsFree(other, 6));
        Assert.Equal(TestDatabases.ReadPage(copy.Path, 5)[100], channel.ReadPage(5).Span[100]);
    }

    [Fact]
    public void A_page_another_user_holds_only_its_shared_byte_on_is_refused_the_same_way()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, readOnly: false);
        using JetLockFile other = OtherUserOf(copy.Path);
        long shared = JetLockLayout.SharedByte(JetLockRegion.WriteRead, 5, OtherUser);
        Assert.True(other.TryLock(shared, 1));

        var refused = Assert.Throws<InvalidOperationException>(() => WriteMarker(channel, 5, 0x51));
        Assert.Equal(CurrentlyLocked, refused.Message);
        other.Unlock(shared, 1);
    }

    [Fact]
    public void A_page_the_other_user_lets_go_of_during_the_retries_is_written()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, readOnly: false);
        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, 5);

        Thread release = OnOwnThread(() =>
        {
            Thread.Sleep(500);
            ReleaseExclusive(other, 5);
        });

        var wait = Stopwatch.StartNew();
        WriteMarker(channel, 5, 0x51);   // outside a transaction: lock, write, slot, unlock
        Assert.InRange(wait.ElapsedMilliseconds, 400, 1900);
        release.Join();

        Assert.Equal(0x51, TestDatabases.ReadPage(copy.Path, 5)[100]);
        Assert.True(ExclusiveIsFree(other, 5));
    }

    [Fact]
    public void A_lock_taken_after_another_users_commit_refuses_the_write_made_on_what_was_read_before()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, readOnly: false);
        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, 5);

        channel.BeginTransaction();
        byte[] read = channel.ReadPage(5).Span.ToArray();   // read while the other user holds the page

        // The other user writes the page, ends its batch with its slot, and lets go — while LibRed waits.
        Thread otherWrites = OnOwnThread(() =>
        {
            Thread.Sleep(300);
            using (var stream = new FileStream(copy.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                stream.Seek(5L * Format.PageSize + 200, SeekOrigin.Begin);
                stream.WriteByte(0x77);
            }
            WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
            ReleaseExclusive(other, 5);
        });

        read[100] = 0x51;
        // Through the Core API nothing can run the caller again: the write made on the stale image is refused.
        var stale = Assert.Throws<StaleReadException>(() => channel.WritePage(5, read));
        Assert.Equal(CurrentlyLocked, stale.Message);
        otherWrites.Join();
        Assert.True(ExclusiveIsFree(other, 5));

        // The cache was dropped with it: the page now reads as the other user left it, and writing on that goes.
        WriteMarker(channel, 5, 0x51);
        channel.CommitTransaction();
        byte[] page = TestDatabases.ReadPage(copy.Path, 5);
        Assert.Equal(0x77, page[200]);
        Assert.Equal(0x51, page[100]);
    }

    // A statement — a scope the database's caller opens — that meets another user's commit is run again; a scope Core
    // opens for itself, as a close does for its writes, is not, and the stale write's exception is its caller's.
    [Fact]
    public void A_statement_meeting_another_users_commit_runs_again_and_a_scope_Core_opens_for_itself_does_not()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        using JetLockFile other = OtherUserOf(copy.Path);

        int runs = 0;
        Func<int> work = WritesPageFiveStaleTheFirstTime(database.Channel, copy.Path, other);
        Assert.Throws<StaleReadException>(() => database.Channel.WriteExclusive(() => { runs++; return work(); }));
        Assert.Equal(1, runs);
        Assert.NotEqual(0x51, TestDatabases.ReadPage(copy.Path, 5)[100]);

        runs = 0;
        work = WritesPageFiveStaleTheFirstTime(database.Channel, copy.Path, other);
        database.WriteExclusive(() => { runs++; return work(); });
        Assert.Equal(2, runs);
        TestDatabases.AwaitDeferredWrite(database);   // an implicit commit is in the file about 500 ms after it
        Assert.Equal(0x51, TestDatabases.ReadPage(copy.Path, 5)[100]);
        Assert.True(ExclusiveIsFree(other, 5));
    }

    // A stale read is the statement's whether or not its exception reaches the scope: a statement that catches it and
    // carries on — as the SQL engine's trial of a subquery does — writes page 6 before it and page 7 after it, on its
    // own and inside the caller's transaction. Its commit, or its savepoint's release, is refused; rolled back, it is
    // run again, and only the second run's writes are in the file.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_writing_statement_that_catches_the_stale_read_and_goes_on_leaves_nothing_and_runs_again(bool inTransaction)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        PageChannel channel = database.Channel;

        if (inTransaction) database.BeginTransaction();
        int runs = 0;
        database.WriteExclusive(() =>
        {
            runs++;
            Savepoint? savepoint = inTransaction ? database.CreateSavepoint() : null;
            if (savepoint is null) database.BeginTransaction();
            try
            {
                WriteMarker(channel, 6, (byte)(0x60 + runs));
                if (runs == 1)
                {
                    byte[] read = channel.ReadPage(5).Span.ToArray();
                    using (var stream = new FileStream(copy.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                    {
                        stream.Seek(5L * Format.PageSize + 200, SeekOrigin.Begin);
                        int changed = stream.ReadByte() ^ 0x5A;
                        stream.Seek(-1, SeekOrigin.Current);
                        stream.WriteByte((byte)changed);
                    }
                    WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
                    read[100] = 0x51;
                    Assert.Throws<StaleReadException>(() => channel.WritePage(5, read));
                }
                WriteMarker(channel, 7, (byte)(0x70 + runs));
                if (savepoint is { } release) database.ReleaseSavepoint(release);
                else database.Commit(flush: false);
            }
            catch
            {
                if (savepoint is { } undo)
                {
                    database.RollbackToSavepoint(undo, failed: true);
                    database.ReleaseSavepoint(undo);
                }
                else database.Rollback(failed: true);
                throw;
            }
            return 0;
        });
        Assert.Equal(2, runs);
        if (inTransaction) database.Commit();
        else TestDatabases.AwaitDeferredWrite(database);   // an implicit commit is in the file about 500 ms after it
        Assert.Equal(0x62, TestDatabases.ReadPage(copy.Path, 6)[100]);
        Assert.Equal(0x72, TestDatabases.ReadPage(copy.Path, 7)[100]);
        Assert.NotEqual(0x51, TestDatabases.ReadPage(copy.Path, 5)[100]);
    }

    // And so for a statement that only reads: one that catches the stale read a table's lock meets and returns a
    // result is run again, and its second run's result is the one returned.
    [Fact]
    public void A_reading_statement_that_catches_the_stale_read_and_returns_a_result_runs_again()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);

        int runs = 0;
        int result = database.ReadConsistent(() =>
        {
            if (++runs == 1)
            {
                WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
                Assert.Throws<StaleReadException>(() => database.OpenTable("Customers"));
            }
            return runs;
        });
        Assert.Equal((2, 2), (runs, result));
    }

    // A write made with no transaction open is refused once the statement has met a stale read, though the statement
    // caught the exception and carried on: it would have gone straight to the file. The statement is run again, and
    // only that run's write is in the file.
    [Fact]
    public void A_write_outside_a_transaction_after_a_stale_read_the_statement_caught_is_refused()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        PageChannel channel = database.Channel;

        int runs = 0;
        bool refused = false;
        byte afterTheFirstRun = 0;
        database.WriteExclusive(() =>
        {
            if (++runs == 1)
            {
                byte[] read = channel.ReadPage(5).Span.ToArray();
                using (var stream = new FileStream(copy.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    stream.Seek(5L * Format.PageSize + 200, SeekOrigin.Begin);
                    int changed = stream.ReadByte() ^ 0x5A;
                    stream.Seek(-1, SeekOrigin.Current);
                    stream.WriteByte((byte)changed);
                }
                WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
                read[100] = 0x51;
                try { channel.WritePage(5, read); }
                catch (StaleReadException) { }
                try { WriteMarker(channel, 7, 0x71); }
                catch (StaleReadException) { refused = true; }
                afterTheFirstRun = TestDatabases.ReadPage(copy.Path, 7)[100];
                return 0;
            }
            WriteMarker(channel, 7, 0x72);
            return 0;
        });
        Assert.True(refused);
        Assert.NotEqual(0x71, afterTheFirstRun);
        Assert.Equal(2, runs);
        Assert.Equal(0x72, TestDatabases.ReadPage(copy.Path, 7)[100]);
        Assert.NotEqual(0x51, TestDatabases.ReadPage(copy.Path, 5)[100]);
    }

    // A statement inside another that has already asked the database for something — here the catalog, as an EXEC
    // looks its stored query up before running it — is part of that statement: what the enclosing one read before it
    // began is as old as what it read itself, so it is the enclosing statement that is run again, and the inner one
    // with it.
    [Fact]
    public void A_statement_inside_another_that_has_consulted_the_catalog_is_run_again_with_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        using JetLockFile other = OtherUserOf(copy.Path);

        int outer = 0, inner = 0;
        Func<int> work = WritesPageFiveStaleTheFirstTime(database.Channel, copy.Path, other);
        database.WriteExclusive(() =>
        {
            outer++;
            Assert.NotNull(database.Catalog.FindTable("Customers"));
            return database.WriteExclusive(() => { inner++; return work(); });
        });
        Assert.Equal((2, 2), (outer, inner));
        TestDatabases.AwaitDeferredWrite(database);   // an implicit commit is in the file about 500 ms after it
        Assert.Equal(0x51, TestDatabases.ReadPage(copy.Path, 5)[100]);
        Assert.True(ExclusiveIsFree(other, 5));
    }

    // A statement inside another that has asked the database for nothing before it began is run again on its own, the
    // enclosing statement's scope held meanwhile; the enclosing one runs once. (An EXEC is not this case: it has looked
    // its stored query up before running it, so the query is part of it — the test above.)
    [Fact]
    public void A_statement_inside_another_meeting_another_users_commit_is_run_again_on_its_own()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        using JetLockFile other = OtherUserOf(copy.Path);

        int outer = 0, inner = 0;
        Func<int> work = WritesPageFiveStaleTheFirstTime(database.Channel, copy.Path, other);
        database.WriteExclusive(() =>
        {
            outer++;
            return database.WriteExclusive(() => { inner++; return work(); });
        });
        Assert.Equal((1, 2), (outer, inner));
        TestDatabases.AwaitDeferredWrite(database);   // an implicit commit is in the file about 500 ms after it
        Assert.Equal(0x51, TestDatabases.ReadPage(copy.Path, 5)[100]);
        Assert.True(ExclusiveIsFree(other, 5));
    }

    // A write into another database file, which a statement reaches through IN externaldatabase, is part of that
    // statement: meeting another user's commit there, it is not run again on its own — the statement is, and the write
    // with it.
    [Fact]
    public void A_write_into_an_external_database_meeting_another_users_commit_runs_again_with_its_statement()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using var externalCopy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        JetDatabase external = database.External(externalCopy.Path, password: null, writable: true);
        using JetLockFile other = OtherUserOf(externalCopy.Path);

        int statement = 0, write = 0;
        Func<int> work = WritesPageFiveStaleTheFirstTime(external.Channel, externalCopy.Path, other);
        database.WriteExclusive(() =>
        {
            statement++;
            return external.WriteExclusive(() => { write++; return work(); });
        });
        Assert.Equal((2, 2), (statement, write));
        TestDatabases.AwaitDeferredWrite(external);   // an implicit commit is in the file about 500 ms after it
        Assert.Equal(0x51, TestDatabases.ReadPage(externalCopy.Path, 5)[100]);
        Assert.True(ExclusiveIsFree(other, 5));
    }

    // A statement that has committed its write into an external database and then meets another user's commit in its
    // own file is not run again: the external commit cannot be undone, and a second run would write its row twice. The
    // stale read is its caller's, with ACE's message, and the external file holds the row once.
    [Fact]
    public void A_statement_that_has_committed_in_an_external_database_is_not_run_again_and_its_row_is_there_once()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using var externalCopy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        JetDatabase external = database.External(externalCopy.Path, password: null, writable: true);
        CreateCountedTables(external);
        PageChannel channel = database.Channel;

        int runs = 0;
        var stale = Assert.Throws<StaleReadException>(() => AsStatement(database, () =>
        {
            runs++;
            AsStatement(external, () => external.OpenTable("X").Insert([null, "x"]));
            if (runs > 1)
            {
                WriteMarker(channel, 5, 0x51);
                return;
            }
            byte[] read = channel.ReadPage(5).Span.ToArray();
            using (var stream = new FileStream(copy.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                stream.Seek(5L * Format.PageSize + 200, SeekOrigin.Begin);
                int changed = stream.ReadByte() ^ 0x5A;
                stream.Seek(-1, SeekOrigin.Current);
                stream.WriteByte((byte)changed);
            }
            WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
            read[100] = 0x51;
            channel.WritePage(5, read);
        }));
        Assert.Equal(CurrentlyLocked, stale.Message);
        Assert.Equal(1, runs);
        Assert.Equal(1, Counts(external, "X").Rows);
        Assert.NotEqual(0x51, TestDatabases.ReadPage(copy.Path, 5)[100]);
    }

    // Only a commit that wrote something stops the scope being run again: one that published no page — here a
    // transaction with nothing in it — left nothing a second run would do twice, and the statement that then meets
    // another user's commit is run again as any other.
    [Fact]
    public void A_commit_that_wrote_nothing_does_not_stop_its_scope_being_run_again()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        using JetLockFile other = OtherUserOf(copy.Path);

        int runs = 0;
        Func<int> work = WritesPageFiveStaleTheFirstTime(database.Channel, copy.Path, other);
        database.WriteExclusive(() =>
        {
            runs++;
            database.BeginTransaction();
            database.Commit(flush: false);
            return work();
        });
        Assert.Equal(2, runs);
        TestDatabases.AwaitDeferredWrite(database);   // an implicit commit is in the file about 500 ms after it
        Assert.Equal(0x51, TestDatabases.ReadPage(copy.Path, 5)[100]);
        Assert.True(ExclusiveIsFree(other, 5));
    }

    // A statement that is run again after another user's commit keeps nothing of the abandoned run's counting — the row
    // and index counts a failed statement keeps — in any file it wrote, an external database's as its own: its rows are
    // counted again by the run that succeeds. The statement inserts a row into X, an AutoNumber table, then one into Y,
    // whose data page another user has changed and committed in between, so the first run is refused as stale once X's
    // row has been counted. Run on the database itself, in an external database it reaches, and with the external
    // database written and the stale page in the database itself (as an INSERT … SELECT reading it does), X ends with
    // the counts of its one live row each time, and the AutoNumber the abandoned run drew stays drawn, as every rollback
    // keeps it.
    [Fact]
    public void A_statement_run_again_keeps_none_of_the_abandoned_runs_counts_in_any_file_it_wrote()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using var externalCopy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using var secondExternalCopy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        JetDatabase external = database.External(externalCopy.Path, password: null, writable: true);
        JetDatabase secondExternal = database.External(secondExternalCopy.Path, password: null, writable: true);
        foreach (JetDatabase db in (JetDatabase[])[database, external, secondExternal]) CreateCountedTables(db);

        // On the database itself, an ordinary statement.
        bool first = true;
        AsStatement(database, () => InsertIntoXThenY(database, database, copy.Path, ref first, y: 2));
        // Into an external database, the stale page there.
        first = true;
        AsStatement(database, () => AsStatement(external, () => InsertIntoXThenY(external, external, externalCopy.Path, ref first, y: 2)));
        // Into an external database, the stale page in the database itself.
        first = true;
        AsStatement(database, () => AsStatement(secondExternal, () => InsertIntoXThenY(secondExternal, database, copy.Path, ref first, y: 3)));

        // One live row, id 2: the abandoned run drew 1. Its counts are that row's alone.
        var ordinary = Counts(database, "X");
        Assert.Equal((1, "2", 1, 2), (ordinary.Rows, ordinary.Ids, ordinary.RowCount, ordinary.LastAutoNumber));
        Assert.Equal(ordinary, Counts(external, "X"));
        Assert.Equal(ordinary, Counts(secondExternal, "X"));
    }

    // X, an AutoNumber table with a primary key, empty; Y, with a primary key and one row.
    private static void CreateCountedTables(JetDatabase database)
    {
        database.CreateTable("X",
            [new("Id", JetDataType.Int32, 4, IsFixedLength: true, IsAutoNumber: true), new("A", JetDataType.Text, 100, IsFixedLength: false)],
            primaryKey: ["Id"]);
        database.CreateTable("Y",
            [new("Id", JetDataType.Int32, 4, IsFixedLength: true), new("A", JetDataType.Text, 100, IsFixedLength: false)],
            primaryKey: ["Id"]);
        database.OpenTable("Y").Insert([1, "y"]);
    }

    // A writing statement on `database`, as the SQL engine runs one, and as it runs its write into an external database:
    // in a transaction of its own, rolled back as a failed statement's is.
    private static int AsStatement(JetDatabase database, Action write) => database.WriteExclusive(() =>
    {
        database.BeginTransaction();
        try
        {
            write();
            database.Commit(flush: false);
        }
        catch
        {
            database.Rollback(failed: true);
            throw;
        }
        return 0;
    });

    // A row into X of `into`, counted, then one into Y of `staleIn` — the first time after another user has changed and
    // committed Y's data page in the file at `path`.
    private static void InsertIntoXThenY(JetDatabase into, JetDatabase staleIn, string path, ref bool first, int y)
    {
        into.OpenTable("X").Insert([null, "x"]);
        into.AcceptCounters();
        if (first)
        {
            first = false;
            int page = staleIn.OpenTable("Y").Rows().WithIds().First().Id.Page;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                stream.Seek((long)page * Format.PageSize + Format.PageSize / 2, SeekOrigin.Begin);
                int changed = stream.ReadByte() ^ 0x5A;
                stream.Seek(-1, SeekOrigin.Current);
                stream.WriteByte((byte)changed);
            }
            WriteSlot(path, OtherUser, (ushort)(Slot(path, OtherUser) + 1));
        }
        staleIn.OpenTable("Y").Insert([y, "y"]);
        staleIn.AcceptCounters();
    }

    // Table `name`'s live rows and AutoNumbers, and its definition page's row count, AutoNumber high-water and each real
    // index's two counts.
    private static (int Rows, string Ids, int RowCount, int LastAutoNumber, string Indexes) Counts(JetDatabase database, string name)
    {
        Table table = database.OpenTable(name);
        byte[] tdef = database.Channel.ReadPage(table.Definition.DefinitionPage).Span.ToArray();
        JetFormatBase format = database.Channel.Format;
        return (table.Rows().Count(),
            string.Join(",", table.Rows().Select(r => r[0])),
            Catalog.TableDefinition.ReadRowCount(tdef, format),
            Catalog.TableDefinition.ReadLastAutoNumber(tdef, format),
            string.Join(";", table.Definition.Indexes.Select(i => i.RealIndexOrdinal).Distinct()
                .Select(o => Catalog.TableDefinition.ReadIndexCounts(tdef, format, o))));
    }

    // How many times each kind of scope runs when every run meets another user's commit: a statement three times; one
    // inside another three times for each of the enclosing one's three; a write into an external database once for
    // each of its statement's three; a scope Core opens for itself once.
    [Fact]
    public void A_scope_meeting_another_users_commit_every_time_runs_as_often_as_its_kind_is_run_again()
    {
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using var externalCopy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        JetDatabase external = database.External(externalCopy.Path, password: null, writable: true);
        int outer = 0, inner = 0;
        int Stale(ref int runs)
        {
            runs++;
            throw new StaleReadException();
        }

        Assert.Throws<StaleReadException>(() => database.ReadConsistent(() => Stale(ref outer)));
        Assert.Equal(3, outer);

        (outer, inner) = (0, 0);
        Assert.Throws<StaleReadException>(() => database.WriteExclusive(() =>
        {
            outer++;
            return database.ReadConsistent(() => Stale(ref inner));
        }));
        Assert.Equal((3, 9), (outer, inner));

        (outer, inner) = (0, 0);
        Assert.Throws<StaleReadException>(() => database.WriteExclusive(() =>
        {
            outer++;
            return external.WriteExclusive(() => Stale(ref inner));
        }));
        Assert.Equal((3, 3), (outer, inner));

        outer = 0;
        Assert.Throws<StaleReadException>(() => database.Channel.WriteExclusive(() => Stale(ref outer)));
        Assert.Equal(1, outer);
    }

    // The work of a writing statement on `channel`, in a transaction of its own: it writes page 5. The first time, from
    // the page as read while the other user holds it, which that user changes, commits and lets go of while LibRed
    // waits for its lock — the write is refused as stale, and the transaction rolled back as a failed statement's is;
    // every later time, from the page as the file then has it.
    private static Func<int> WritesPageFiveStaleTheFirstTime(PageChannel channel, string path, JetLockFile other)
    {
        bool first = true;
        return () =>
        {
            channel.BeginTransaction();
            try
            {
                if (first)
                {
                    first = false;
                    HoldExclusive(other, 5);
                    byte[] read = channel.ReadPage(5).Span.ToArray();
                    Thread otherWrites = OnOwnThread(() =>
                    {
                        Thread.Sleep(300);
                        using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                        {
                            stream.Seek(5L * Format.PageSize + 200, SeekOrigin.Begin);
                            int changed = stream.ReadByte() ^ 0x5A;
                            stream.Seek(-1, SeekOrigin.Current);
                            stream.WriteByte((byte)changed);
                        }
                        WriteSlot(path, OtherUser, (ushort)(Slot(path, OtherUser) + 1));
                        ReleaseExclusive(other, 5);
                    });
                    read[100] = 0x51;
                    try { channel.WritePage(5, read); }
                    finally { otherWrites.Join(); }
                }
                else WriteMarker(channel, 5, 0x51);
                channel.CommitTransaction(flush: false);
            }
            catch
            {
                channel.RollbackTransaction(failed: true);
                throw;
            }
            return 0;
        };
    }

    [Fact]
    public void An_appended_zero_page_another_user_has_since_written_is_left_as_that_user_wrote_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, readOnly: false);
        channel.BeginTransaction();
        int filler = channel.Allocator.Append();   // zeros, to keep the file contiguous below the page this user takes
        int mine = channel.Allocator.Append();
        WriteMarker(channel, mine, 0x71);

        // Meanwhile another user writes the filler's page — one of a run it reserved — and one past this user's.
        WriteAsOtherUser(copy.Path, filler, Filled(0xAB));
        WriteAsOtherUser(copy.Path, mine + 1, Filled(0xCD));
        channel.CommitTransaction();

        Assert.Equal(Filled(0xAB), TestDatabases.ReadPage(copy.Path, filler));
        Assert.Equal(0x71, TestDatabases.ReadPage(copy.Path, mine)[100]);
        Assert.Equal(Filled(0xCD), TestDatabases.ReadPage(copy.Path, mine + 1));
        Assert.Equal((long)(mine + 2) * Format.PageSize, new FileInfo(copy.Path).Length);
    }

    [Fact]
    public void Growing_the_file_to_a_page_never_cuts_off_pages_another_user_appended_past_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, readOnly: false);
        int end = channel.PageCount;
        channel.BeginTransaction();
        byte[] mine = new byte[Format.PageSize];
        mine[100] = 0x71;
        channel.WritePage(end + 3, mine);

        WriteAsOtherUser(copy.Path, end + 6, Filled(0xCD));   // another user's append, past this user's page
        channel.CommitTransaction();

        Assert.Equal((long)(end + 7) * Format.PageSize, new FileInfo(copy.Path).Length);
        Assert.Equal(Filled(0xCD), TestDatabases.ReadPage(copy.Path, end + 6));
        Assert.Equal(0x71, TestDatabases.ReadPage(copy.Path, end + 3)[100]);
        Assert.True(channel.PageCount >= end + 7);
    }

    [Fact]
    public void An_exclusive_open_takes_no_lock()
    {
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, readOnly: false, exclusive: true);
        Assert.Null(channel.UserNumber);
        channel.BeginTransaction();
        WriteMarker(channel, 5, 0x51);
        Assert.False(File.Exists(JetLockFile.PathFor(copy.Path)));
        channel.CommitTransaction();
    }

    [Fact]
    public void An_unregistered_channel_takes_no_lock_and_waits_for_nobody()
    {
        // Only off Windows is a shared, writable channel no Jet user. On Windows every such open registers or opens the
        // file as ACE does when it cannot (measured): a directory where the lock file goes — ACE is denied the lock file
        // and opens the database read-only — and a file of any other extension, which ACE locks like any database.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "On Windows a shared writable open always registers as a Jet user.");
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");
        using var channel = PageChannel.Open(copy.Path, readOnly: false);
        Assert.Null(channel.UserNumber);
        var wait = Stopwatch.StartNew();
        channel.BeginTransaction();
        WriteMarker(channel, 5, 0x51);
        channel.CommitTransaction();
        WriteMarker(channel, 6, 0x61);
        Assert.True(wait.ElapsedMilliseconds < 1000, $"The writes took {wait.ElapsedMilliseconds} ms.");
    }

    // ACE reads a chained long value under its shared byte on the chain's first page, and no other page of it, held for
    // the statement (locking.md §4, §5).
    [Fact]
    public void A_chained_long_value_is_read_under_the_shared_byte_on_its_first_page_for_the_scope_alone()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, readOnly: false);
        using JetLockFile other = OtherUserOf(copy.Path);
        var store = new LongValueStore(channel);
        (byte[] descriptor, IReadOnlyList<int> pages) = WriteLongValue(channel, store, Payload(10_000));
        Assert.Equal(3, pages.Count);

        channel.ReadConsistent(() =>
        {
            Assert.Equal(Payload(10_000), store.Resolve(descriptor));
            Assert.False(ExclusiveIsFree(other, pages[0]));
            Assert.True(SharedIsFree(other, pages[0]));   // another reader beside it
            Assert.True(ExclusiveIsFree(other, pages[1]));
            Assert.True(ExclusiveIsFree(other, pages[2]));
            return 0;
        });
        // The statement's byte goes with the connection's waiting batch: about 500 ms after it (locking.md §5).
        Assert.False(ExclusiveIsFree(other, pages[0]));
        Assert.InRange(TestDatabases.AwaitDeferredWrite(copy.Path).TotalMilliseconds, 200, TestDatabases.DeferredWriteBound.TotalMilliseconds);
        Assert.True(ExclusiveIsFree(other, pages[0]));

        // Outside every scope it is held for the read alone.
        Assert.Equal(Payload(10_000), store.Resolve(descriptor));
        Assert.True(ExclusiveIsFree(other, pages[0]));
    }

    [Fact]
    public void A_chained_long_value_whose_first_page_another_user_holds_is_refused_with_ACEs_3624()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, readOnly: true);
        using JetLockFile other = OtherUserOf(copy.Path);
        (byte[] descriptor, IReadOnlyList<int> pages) = WriteLongValueAsOtherChannel(copy.Path, Payload(10_000));
        var store = new LongValueStore(channel);

        HoldExclusive(other, pages[0]);
        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(() => store.Resolve(descriptor));
        wait.Stop();
        Assert.Equal(CouldNotRead, refused.Message);
        // One round of ACE's 21 retries: a read of a chained value another user holds fails after about 2.2 s (measured
        // on a 10,000-character chained memo: a DAO recordset's read of the field, 2.17–2.18 s each time it is read; the
        // 6.5 s of an OLE DB ExecuteScalar is three such reads, the provider's one at the open and two at the fetch).
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 6000);

        // Another page of the chain held refuses nothing.
        ReleaseExclusive(other, pages[0]);
        HoldExclusive(other, pages[1]);
        Assert.Equal(Payload(10_000), store.Resolve(descriptor));
        ReleaseExclusive(other, pages[1]);
        Assert.True(ExclusiveIsFree(other, pages[0]));
    }

    [Fact]
    public void A_long_value_on_a_single_page_is_read_without_a_lock()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, readOnly: false);
        using JetLockFile other = OtherUserOf(copy.Path);
        var store = new LongValueStore(channel);
        (byte[] descriptor, IReadOnlyList<int> pages) = WriteLongValue(channel, store, Payload(1_000));
        Assert.Single(pages);

        HoldExclusive(other, pages[0]);
        var wait = Stopwatch.StartNew();
        channel.ReadConsistent(() =>
        {
            Assert.Equal(Payload(1_000), store.Resolve(descriptor));
            return 0;
        });
        Assert.True(wait.ElapsedMilliseconds < 1000, $"The read took {wait.ElapsedMilliseconds} ms.");
        ReleaseExclusive(other, pages[0]);
    }

    [Fact]
    public void A_chained_long_value_read_after_the_other_users_commit_is_read_as_the_file_has_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, readOnly: false);
        using JetLockFile other = OtherUserOf(copy.Path);
        var store = new LongValueStore(channel);
        byte[] payload = Payload(10_000);
        (byte[] descriptor, IReadOnlyList<int> pages) = WriteLongValue(channel, store, payload);
        Assert.Equal(payload, store.Resolve(descriptor));   // every page of the chain is now cached

        // The other user holds the chain, changes its last byte on the second page, commits and lets go — while LibRed
        // waits to read it.
        HoldExclusive(other, pages[0]);
        Thread otherWrites = OnOwnThread(() =>
        {
            Thread.Sleep(300);
            byte[] page = TestDatabases.ReadPage(copy.Path, pages[1]);
            page[^1] ^= 0xFF;
            WriteAsOtherUser(copy.Path, pages[1], page);
            WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
            ReleaseExclusive(other, pages[0]);
        });

        byte[] read = store.Resolve(descriptor);
        otherWrites.Join();
        Assert.Equal(1, payload.Zip(read).Count(pair => pair.First != pair.Second));
        Assert.True(ExclusiveIsFree(other, pages[0]));
    }

    [Fact]
    public void An_exclusive_open_reads_a_chained_long_value_with_no_lock()
    {
        using var copy = TemporaryDatabase.CopyOf(TestDatabases.NorthwindAccdb, "libred-pagelock-");

        using var channel = PageChannel.Open(copy.Path, readOnly: false, exclusive: true);
        var store = new LongValueStore(channel);
        (byte[] descriptor, _) = WriteLongValue(channel, store, Payload(10_000));
        channel.ReadConsistent(() =>
        {
            Assert.Equal(Payload(10_000), store.Resolve(descriptor));
            return 0;
        });
        Assert.False(File.Exists(JetLockFile.PathFor(copy.Path)));
    }

    // A long value written in a transaction of its own; its descriptor and the pages it took, the first page first.
    private static (byte[] Descriptor, IReadOnlyList<int> Pages) WriteLongValue(PageChannel channel, LongValueStore store, byte[] payload)
    {
        channel.BeginTransaction();
        (byte[] descriptor, IReadOnlyList<int> pages, _) = store.Write(payload);
        channel.CommitTransaction();
        return (descriptor, pages);
    }

    // The same, written by a channel of its own — as another user's, before LibRed's read-only channel reads it.
    private static (byte[] Descriptor, IReadOnlyList<int> Pages) WriteLongValueAsOtherChannel(string path, byte[] payload)
    {
        using var writer = PageChannel.Open(path, readOnly: false);
        return WriteLongValue(writer, new LongValueStore(writer), payload);
    }

    private static byte[] Payload(int length)
    {
        byte[] payload = new byte[length];
        for (int i = 0; i < length; i++) payload[i] = (byte)(i * 7 % 251);
        return payload;
    }

    // A thread of its own rather than the pool's: a write waiting for a lock blocks its thread, and under the suite's
    // parallel load a pool work item can wait longer than ACE's retries to be started.
    private static Thread OnOwnThread(Action work)
    {
        var thread = new Thread(() => work()) { IsBackground = true };
        thread.Start();
        return thread;
    }

    private static JetLockFile OtherUserOf(string databasePath) =>
        JetLockFile.Open(JetLockFile.PathFor(databasePath)!, createIfMissing: false);

    private static void HoldExclusive(JetLockFile other, int page)
    {
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.WriteRead, page, OtherUser);
        Assert.True(other.TryLock(offset, length));
    }

    private static void ReleaseExclusive(JetLockFile other, int page)
    {
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.WriteRead, page, OtherUser);
        other.Unlock(offset, length);
    }

    // Whether user 2 could take its exclusive lock on the page now; taken, it is let go at once.
    private static bool ExclusiveIsFree(JetLockFile other, int page)
    {
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.WriteRead, page, OtherUser);
        if (!other.TryLock(offset, length)) return false;
        other.Unlock(offset, length);
        return true;
    }

    // Whether user 2 could take its shared byte on the page now.
    private static bool SharedIsFree(JetLockFile other, int page)
    {
        long shared = JetLockLayout.SharedByte(JetLockRegion.WriteRead, page, OtherUser);
        if (!other.TryLock(shared, 1)) return false;
        other.Unlock(shared, 1);
        return true;
    }

    private static void WriteMarker(PageChannel channel, int page, byte marker)
    {
        byte[] bytes = channel.ReadPage(page).Span.ToArray();
        bytes[100] = marker;
        channel.WritePage(page, bytes);
    }

    // A page written into the file while LibRed has it open, as another process's write lands.
    private static void WriteAsOtherUser(string path, int page, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        stream.Seek((long)page * Format.PageSize, SeekOrigin.Begin);
        stream.Write(bytes);
    }

    private static byte[] Filled(byte value)
    {
        byte[] page = new byte[Format.PageSize];
        page.AsSpan().Fill(value);
        return page;
    }

    private static int Slot(string path, int user) =>
        BinaryPrimitives.ReadUInt16LittleEndian(
            TestDatabases.ReadPage(path, 0).AsSpan(Format.CommitByteTableOffset + user * Format.CommitByteSlotSize));

    private static void WriteSlot(string path, int user, ushort value)
    {
        byte[] bytes = new byte[Format.CommitByteSlotSize];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        stream.Seek(Format.CommitByteTableOffset + user * Format.CommitByteSlotSize, SeekOrigin.Begin);
        stream.Write(bytes);
    }
}
