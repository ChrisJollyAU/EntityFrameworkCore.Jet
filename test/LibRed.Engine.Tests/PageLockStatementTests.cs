using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using LibRed.Core.Tests;
using LibRed.IO;
using Xunit;

namespace LibRed.Engine.Tests;

// Statements and ACE's page locks (docs/format/locking.md §4, §5, §7): a writing statement locks each page it changes,
// waits as ACE waits for a page another user holds, and — when it gets the lock only after that user committed — runs
// again on the fresh pages rather than writing over the other user's change. "The other user" is a second JetLockFile
// handle as user 2, which conflicts with LibRed's own exactly as another process's would.
public class PageLockStatementTests
{
    private const string WindowsOnly = "Lock-file locking is Windows-only for now.";
    private const string CurrentlyLocked = "Could not update; currently locked.";
    private const string CouldNotRead = "Could not read the record; currently locked by another user.";
    private const string CouldNotSave = "Could not save; currently locked by another user.";
    private const int OtherUser = 2;
    private const string RowOne = "AAAAAAAAAAAA";
    private const string RowTwo = "ZQXJZQXJZQXJ";

    private static string Northwind => Path.Combine(AppContext.BaseDirectory, "Data", "Northwind.accdb");

    [Fact]
    public void An_UPDATE_of_a_page_another_user_holds_fails_after_the_retries()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        int page = CreateTwoRows(engine, database);

        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, page);
        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(
            () => engine.ExecuteNonQuery($"UPDATE T SET A = 'BBBBBBBBBBBB' WHERE Id = 1"));
        wait.Stop();
        Assert.Equal(CurrentlyLocked, refused.Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
        ReleaseExclusive(other, page);

        AssertNothingLocked(other, copy.Path);
        Assert.Equal(RowOne, ValueOf(engine, 1));
    }

    // Two connections of one process are two Jet users, as ACE's are. ACE, two OLE DB connections in one process
    // (measured, an AutoNumber table with a unique index): the first's INSERT in a transaction draws 1; the second's
    // draws 2 and is refused with 3218 after the retries, 2.2 s or more; after the first's COMMIT the second's INSERT
    // goes ahead and draws 3.
    [Fact]
    public void Another_connections_INSERT_beside_an_open_transaction_is_refused_at_the_statement_and_goes_ahead_after_COMMIT()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase firstDb = JetDatabase.Open(copy.Path, readOnly: false);
        using JetDatabase secondDb = JetDatabase.Open(copy.Path, readOnly: false);
        var first = new QueryEngine(firstDb);
        var second = new QueryEngine(secondDb);
        first.ExecuteNonQuery("CREATE TABLE N (Id COUNTER PRIMARY KEY, K TEXT(30))");
        first.ExecuteNonQuery("CREATE UNIQUE INDEX UxK ON N (K)");
        Assert.Equal((1, 2), (firstDb.Channel.UserNumber, secondDb.Channel.UserNumber));
        int Identity(QueryEngine engine) => Convert.ToInt32(engine.ExecuteQuery("SELECT @@IDENTITY").Rows.Single()[0]);

        first.ExecuteNonQuery("BEGIN TRANSACTION");
        first.ExecuteNonQuery("INSERT INTO N (K) VALUES ('first')");
        Assert.Equal(1, Identity(first));

        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(() => second.ExecuteNonQuery("INSERT INTO N (K) VALUES ('second')"));
        wait.Stop();
        Assert.Equal(CurrentlyLocked, refused.Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
        // The first's uncommitted row is not the second's to read, and reading waits for nothing.
        Assert.Empty(second.ExecuteQuery("SELECT Id FROM N").Rows.ToList());

        first.ExecuteNonQuery("COMMIT");
        Assert.Equal(1, second.ExecuteNonQuery("INSERT INTO N (K) VALUES ('second')"));
        Assert.Equal(3, Identity(second));
        Assert.Equal([1, 3], first.ExecuteQuery("SELECT Id FROM N ORDER BY Id").Rows.Select(r => Convert.ToInt32(r[0])).ToArray());

        // Each wrote its own commit slot, and nothing is left locked.
        using JetLockFile other = OtherUserOf(copy.Path);
        AssertNothingLocked(other, copy.Path);
    }

    [Fact]
    public void An_UPDATE_waiting_for_a_page_goes_ahead_once_the_other_user_lets_go()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        int page = CreateTwoRows(engine, database);

        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, page);
        Thread release = OnOwnThread(() =>
        {
            Thread.Sleep(500);
            ReleaseExclusive(other, page);
        });

        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T SET A = 'BBBBBBBBBBBB' WHERE Id = 1"));
        release.Join();
        Assert.Equal("BBBBBBBBBBBB", ValueOf(engine, 1));
        AssertNothingLocked(other, copy.Path);
    }

    [Fact]
    public void An_UPDATE_that_gets_the_page_after_the_other_users_commit_runs_again_and_keeps_both_changes()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        int page = CreateTwoRows(engine, database);

        // The other user has changed the page and holds it until its deferred write goes out.
        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, page);
        int affected = -1;
        Thread update = OnOwnThread(() => affected = engine.ExecuteNonQuery("UPDATE T SET A = 'BBBBBBBBBBBB' WHERE Id = 1"));

        // LibRed has read the page and is waiting for it. The other user's write lands: row 2, in place, on the page
        // LibRed read; then its slot; then it lets go.
        Thread.Sleep(400);
        Assert.True(update.IsAlive);
        RewriteInFile(copy.Path, RowTwo, "YQXJZQXJZQXJ");
        WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
        ReleaseExclusive(other, page);

        update.Join();
        Assert.Equal(1, affected);
        Assert.Equal("BBBBBBBBBBBB", ValueOf(engine, 1));
        Assert.Equal("YQXJZQXJZQXJ", ValueOf(engine, 2));
        AssertNothingLocked(other, copy.Path);

        // And so the file says, to a reader that has never seen it. The other user goes first: its handle on the lock
        // file is what stops LibRed's last close deleting it, and nothing else would.
        other.Dispose();
        database.Dispose();
        using JetDatabase fresh = JetDatabase.Open(copy.Path);
        var reader = new QueryEngine(fresh);
        Assert.Equal("BBBBBBBBBBBB", ValueOf(reader, 1));
        Assert.Equal("YQXJZQXJZQXJ", ValueOf(reader, 2));
    }

    // The IN subquery is tried once for the whole statement (QueryExecutor.TryHoist), which takes U's table lock only
    // after the statement has read row 1 of T. The other user changes row 1 meanwhile, so the lock is newly taken after
    // its commit, and the trial's failure is caught there and the subquery run per row instead: the statement must
    // still run again, and copy row 1 as the other user left it.
    [Fact]
    public void A_statement_whose_hoisted_subquery_meets_another_users_commit_runs_again()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        CreateTwoRows(engine, database);
        engine.ExecuteNonQuery("CREATE TABLE U (Id INTEGER)");
        engine.ExecuteNonQuery("INSERT INTO U (Id) VALUES (1)");
        engine.ExecuteNonQuery("CREATE TABLE R (A TEXT(20))");

        // The other user is changing U's design, and holds its table-read range until it has written.
        using JetLockFile other = OtherUserOf(copy.Path);
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.TableRead, CatalogDefinition(database, "U"), OtherUser);
        Assert.True(other.TryLock(offset, length));
        int affected = -1;
        Thread insert = OnOwnThread(() =>
            affected = engine.ExecuteNonQuery("INSERT INTO R (A) SELECT A FROM T WHERE Id IN (SELECT Id FROM U)"));

        Thread.Sleep(400);
        Assert.True(insert.IsAlive);
        RewriteInFile(copy.Path, RowOne, "BAAAAAAAAAAA");
        WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
        other.Unlock(offset, length);

        insert.Join();
        Assert.Equal(1, affected);
        Assert.Equal(["BAAAAAAAAAAA"], engine.ExecuteQuery("SELECT A FROM R").Rows.Select(r => (string?)r[0]).ToArray());
        AssertNothingLocked(other, copy.Path);
    }

    // An EXEC is one statement with the stored query it runs: its argument is read from S before the stored UPDATE
    // begins, which then waits for T's page and gets it only after the other user has changed both T's row 2 and S's
    // row. The whole EXEC is run again — the argument read again, as the other user left it — and not the stored
    // query alone on the argument read before.
    [Fact]
    public void An_EXEC_whose_stored_query_meets_another_users_commit_runs_again_from_its_arguments()
    {
        const string before = "SQSQSQSQSQSQ", after = "TQSQSQSQSQSQ";
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        int page = CreateTwoRows(engine, database);
        engine.ExecuteNonQuery("CREATE TABLE S (Id INTEGER, A TEXT(20))");
        engine.ExecuteNonQuery($"INSERT INTO S (Id, A) VALUES (1, '{before}')");
        engine.ExecuteNonQuery("CREATE PROCEDURE SetA p TEXT AS UPDATE T SET A = p WHERE Id = 1");

        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, page);
        int affected = -1;
        Thread exec = OnOwnThread(() => affected = engine.ExecuteNonQuery("EXEC SetA (SELECT A FROM S WHERE Id = 1)"));

        Thread.Sleep(400);
        Assert.True(exec.IsAlive);
        RewriteInFile(copy.Path, RowTwo, "YQXJZQXJZQXJ");
        RewriteInFile(copy.Path, before, after);
        WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
        ReleaseExclusive(other, page);

        exec.Join();
        Assert.Equal(1, affected);
        Assert.Equal(after, ValueOf(engine, 1));
        Assert.Equal("YQXJZQXJZQXJ", ValueOf(engine, 2));
        AssertNothingLocked(other, copy.Path);
    }

    // A stored action query run by name is one statement with the lookup of its text: the UPDATE it holds waits for
    // T's page and gets it only after the other user has changed T's row 2 and the stored query itself — the value it
    // sets, where the catalog keeps it. The whole is run again, the stored query read again as the other user left it,
    // and not the UPDATE alone as it was read before.
    [Fact]
    public void A_stored_action_query_that_meets_another_users_commit_is_looked_up_again()
    {
        const string before = "BQBQBQBQBQBQ", after = "CQBQBQBQBQBQ";
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        int page = CreateTwoRows(engine, database);
        engine.ExecuteNonQuery($"CREATE PROCEDURE SetB AS UPDATE T SET A = '{before}' WHERE Id = 1");

        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, page);
        int affected = -1;
        Thread run = OnOwnThread(() => affected = engine.ExecuteStoredActionQuery("SetB"));

        Thread.Sleep(400);
        Assert.True(run.IsAlive);
        RewriteInFile(copy.Path, RowTwo, "YQXJZQXJZQXJ");
        RewriteInFile(copy.Path, before, after);
        WriteSlot(copy.Path, OtherUser, (ushort)(Slot(copy.Path, OtherUser) + 1));
        ReleaseExclusive(other, page);

        run.Join();
        Assert.Equal(1, affected);
        Assert.Equal(after, ValueOf(engine, 1));
        Assert.Equal("YQXJZQXJZQXJ", ValueOf(engine, 2));
        AssertNothingLocked(other, copy.Path);
    }

    [Fact]
    public void An_autocommit_statement_and_a_failed_one_leave_no_lock_behind()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        CreateTwoRows(engine, database);
        using JetLockFile other = OtherUserOf(copy.Path);

        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T SET A = 'BBBBBBBBBBBB' WHERE Id = 1"));
        AssertNothingLocked(other, copy.Path);

        Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery("UPDATE T SET Id = 2, A = 'CCCCCCCCCCCC' WHERE Id = 1"));
        AssertNothingLocked(other, copy.Path);
        Assert.Equal("BBBBBBBBBBBB", ValueOf(engine, 1));
    }

    [Fact]
    public void A_transaction_holds_its_pages_until_COMMIT_and_a_failed_statement_in_it_keeps_the_earlier_ones()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        int page = CreateTwoRows(engine, database);
        using JetLockFile other = OtherUserOf(copy.Path);

        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("UPDATE T SET A = 'BBBBBBBBBBBB' WHERE Id = 1");
        Assert.False(ExclusiveIsFree(other, page));
        Assert.False(SharedIsFree(other, page));

        Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery("UPDATE T SET Id = 2 WHERE Id = 1"));
        Assert.False(ExclusiveIsFree(other, page));

        engine.ExecuteNonQuery("COMMIT");
        AssertNothingLocked(other, copy.Path);
        Assert.Equal("BBBBBBBBBBBB", ValueOf(engine, 1));
    }

    // An UPDATE changing a row locks the row's data page, and not the primary key's leaf when it sets no key column
    // (measured, ACE 16, this table: UPDATE NI SET G = G, V = 101 WHERE Id = 1 refused with 3218 after one round, about
    // 2.2 s, beside another user holding the data page; beside one holding the primary key's leaf it went ahead in about
    // 10 ms). ACE also locks the leaf of the index on G, which the SET names though G is unchanged; LibRed does not
    // (verification-backlog.md).
    [Fact]
    public void An_UPDATE_changing_a_row_locks_its_data_page_and_not_the_leaf_of_an_index_it_does_not_set()
    {
        const string update = "UPDATE NI SET G = G, V = 101 WHERE Id = 1";
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        (int data, int primaryKey, _) = CreateIndexedRows(engine, database);
        using JetLockFile other = OtherUserOf(copy.Path);

        foreach ((int page, bool refused) in ((int, bool)[])[(data, true), (primaryKey, false)])
        {
            HoldExclusive(other, page);
            var wait = Stopwatch.StartNew();
            if (refused)
            {
                var refusal = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery(update));
                wait.Stop();
                Assert.Equal(CurrentlyLocked, refusal.Message);
                Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
            }
            else
            {
                Assert.Equal(1, engine.ExecuteNonQuery(update));
                wait.Stop();
                Assert.True(wait.ElapsedMilliseconds < 1000, $"With page {page} held the UPDATE took {wait.ElapsedMilliseconds} ms.");
            }
            ReleaseExclusive(other, page);
        }
        AssertNothingLocked(other, copy.Path);
    }

    // An UPDATE that matches no row locks nothing and writes nothing (measured, ACE 16: UPDATE LockT SET Grp = Grp WHERE
    // Id = 99999 took its table locks only and wrote nothing; UPDATE T SET A = 5 WHERE Id = 99 beside another user holding
    // the data page went ahead in 1.7 ms, the slot unchanged).
    [Fact]
    public void An_UPDATE_matching_no_row_locks_no_page_and_writes_nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        (int data, _, _) = CreateIndexedRows(engine, database);
        int user = database.Channel.UserNumber!.Value;
        using JetLockFile other = OtherUserOf(copy.Path);

        int slot = Slot(copy.Path, user);
        HoldExclusive(other, data);
        var wait = Stopwatch.StartNew();
        Assert.Equal(0, engine.ExecuteNonQuery("UPDATE NI SET G = G WHERE Id = 99999"));
        wait.Stop();
        Assert.True(wait.ElapsedMilliseconds < 1000, $"The UPDATE took {wait.ElapsedMilliseconds} ms.");
        ReleaseExclusive(other, data);
        Assert.Equal(slot, Slot(copy.Path, user));
        AssertNothingLocked(other, copy.Path);
    }

    // The table ACE's UPDATE of a row to its own values was measured on: NI with an index on G and three rows, which share
    // a data page and one leaf per index; returns the data page and the leaves of the primary key and of the index on G.
    private static (int Data, int PrimaryKey, int OnG) CreateIndexedRows(QueryEngine engine, JetDatabase database)
    {
        engine.ExecuteNonQuery("CREATE TABLE NI (Id LONG CONSTRAINT pkNI PRIMARY KEY, G LONG, V LONG)");
        engine.ExecuteNonQuery("CREATE INDEX ixG ON NI (G)");
        engine.ExecuteNonQuery("INSERT INTO NI (Id, G, V) VALUES (1, 10, 100)");
        engine.ExecuteNonQuery("INSERT INTO NI (Id, G, V) VALUES (2, 20, 200)");
        engine.ExecuteNonQuery("INSERT INTO NI (Id, G, V) VALUES (3, 30, 300)");
        Catalog.TableDefinition table = database.Catalog.FindTable("NI")!;
        int data = database.ReadConsistent(() =>
            database.OpenTable("NI").Rows().WithIds().Select(r => r.Id.Page).Distinct().Single());
        return (data, table.Indexes.Single(i => i.IsPrimaryKey).RootPage, table.Indexes.Single(i => i.Name == "ixG").RootPage);
    }

    // A child row's foreign-key check takes ACE's shared byte on the parent's index page holding the key, and holds it as
    // the statement's page locks are held: to COMMIT or ROLLBACK in a transaction, to the statement's end on its own.
    // Another user's DELETE or INSERT of a parent row there needs the page exclusively, and is refused meanwhile. ACE 16,
    // CapParent/CapChild (measured): the INSERT and the foreign-key UPDATE take the parent's table-read byte, then their
    // shared byte on the parent's primary-key index page, held to COMMIT / ROLLBACK; another user's DELETE of either
    // parent row is refused that page exclusively, 21 attempts, then 3218.
    [Fact]
    public void A_child_rows_foreign_key_check_holds_the_parents_index_page_shared_until_the_transaction_ends()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE P (Id INTEGER PRIMARY KEY)");
        engine.ExecuteNonQuery("CREATE TABLE C (Id INTEGER PRIMARY KEY, P INTEGER REFERENCES P (Id))");
        engine.ExecuteNonQuery("INSERT INTO P (Id) VALUES (1)");
        engine.ExecuteNonQuery("INSERT INTO P (Id) VALUES (2)");
        int leaf = database.Catalog.FindTable("P")!.Indexes.First(i => i.IsPrimaryKey).RootPage;
        long libRedsByte = JetLockLayout.SharedByte(JetLockRegion.WriteRead, leaf, database.Channel.UserNumber!.Value);
        using JetLockFile other = OtherUserOf(copy.Path);

        // On its own, for the statement alone.
        engine.ExecuteNonQuery("INSERT INTO C (Id, P) VALUES (10, 1)");
        AssertNothingLocked(other, copy.Path);

        foreach (string end in (string[])["COMMIT", "ROLLBACK"])
        {
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            engine.ExecuteNonQuery("INSERT INTO C (Id, P) VALUES (11, 2)");
            Assert.False(other.TryLock(libRedsByte, 1));
            Assert.True(SharedIsFree(other, leaf));        // another reader is not in its way
            Assert.False(ExclusiveIsFree(other, leaf));    // another user's write of the page is
            // The connection's own write of the page goes ahead on top of it, and the page is held still.
            engine.ExecuteNonQuery($"INSERT INTO P (Id) VALUES ({(end == "COMMIT" ? 3 : 4)})");
            Assert.False(ExclusiveIsFree(other, leaf));
            engine.ExecuteNonQuery(end);
            AssertNothingLocked(other, copy.Path);
            if (end == "COMMIT") engine.ExecuteNonQuery("DELETE FROM C WHERE Id = 11");
        }

        // A foreign-key UPDATE takes it too.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE C SET P = 2 WHERE Id = 10"));
        Assert.False(other.TryLock(libRedsByte, 1));
        engine.ExecuteNonQuery("ROLLBACK");
        AssertNothingLocked(other, copy.Path);
    }

    // The lock a child row's check takes is on the parent's index page alone. B's primary key is its foreign key to A,
    // and C references B: a row of B checked against A takes A's page, and no page of C; the lookup of a parent row's
    // children, as its key changes or it is deleted, takes none — of C's rows under B's key, or of B's under A's, found
    // or not — and neither does the commit's re-check of the key, which goes ahead beside another user holding every
    // page of B; nor does a query's seek of a key inside the transaction.
    [Fact]
    public void A_reference_check_locks_only_the_parents_index_page_and_a_lookup_of_children_locks_none()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE A (Id INTEGER CONSTRAINT pkA PRIMARY KEY)");
        engine.ExecuteNonQuery("CREATE TABLE B (Id INTEGER CONSTRAINT pkB PRIMARY KEY, CONSTRAINT fkBA FOREIGN KEY (Id) REFERENCES A (Id))");
        engine.ExecuteNonQuery("CREATE TABLE C (Id INTEGER CONSTRAINT pkC PRIMARY KEY, B INTEGER, CONSTRAINT fkCB FOREIGN KEY (B) REFERENCES B (Id))");
        foreach (int id in (int[])[1, 2, 3, 4]) engine.ExecuteNonQuery($"INSERT INTO A (Id) VALUES ({id})");
        engine.ExecuteNonQuery("INSERT INTO B (Id) VALUES (1)");
        engine.ExecuteNonQuery("INSERT INTO B (Id) VALUES (3)");
        engine.ExecuteNonQuery("INSERT INTO C (Id, B) VALUES (10, 1)");
        int[] IndexPages(string table) =>
            [.. database.Catalog.FindTable(table)!.Indexes.Select(i => i.RootPage).Where(p => p > 0).Distinct()];
        int a = Assert.Single(IndexPages("A"));
        int[] b = IndexPages("B");
        int[] c = IndexPages("C");
        long libRedsByte = JetLockLayout.SharedByte(JetLockRegion.WriteRead, a, database.Channel.UserNumber!.Value);
        using JetLockFile other = OtherUserOf(copy.Path);

        // A row of B inserted, and B's key changed: each is checked against A, and B's old key has no row of C.
        foreach (string statement in (string[])["INSERT INTO B (Id) VALUES (2)", "UPDATE B SET Id = 2 WHERE Id = 3"])
        {
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            Assert.Equal(1, engine.ExecuteNonQuery(statement));
            Assert.False(other.TryLock(libRedsByte, 1));
            Assert.All(c, page => Assert.True(ExclusiveIsFree(other, page), $"C's page {page} is locked after {statement}."));
            engine.ExecuteNonQuery("ROLLBACK");
            AssertNothingLocked(other, copy.Path);
        }

        // A parent row whose children are found refuses its DELETE or key change: the lookup that found them on the child
        // table's index page took no lock there, which a failed statement inside a transaction would have kept.
        foreach ((string statement, int[] children) in ((string, int[])[])[
            ("DELETE FROM B WHERE Id = 1", c), ("DELETE FROM A WHERE Id = 1", b), ("UPDATE A SET Id = 9 WHERE Id = 1", b)])
        {
            engine.ExecuteNonQuery("BEGIN TRANSACTION");
            Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery(statement));
            Assert.All(children, page => Assert.True(ExclusiveIsFree(other, page), $"Page {page} is locked after {statement}."));
            engine.ExecuteNonQuery("ROLLBACK");
            AssertNothingLocked(other, copy.Path);
        }

        // A query's seek of A's key inside the transaction is no reference check.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Single(engine.ExecuteQuery("SELECT Id FROM A WHERE Id = 1").Rows.ToList());
        Assert.True(other.TryLock(libRedsByte, 1));
        other.Unlock(libRedsByte, 1);
        engine.ExecuteNonQuery("ROLLBACK");

        // A's key changed and a row of A deleted, neither with a row of B under it: nothing of B is locked, and the
        // COMMIT's re-check that no row of B holds either key goes ahead at once with the other user holding B's pages.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE A SET Id = 5 WHERE Id = 4"));
        Assert.Equal(1, engine.ExecuteNonQuery("DELETE FROM A WHERE Id = 2"));
        Assert.All(b, page => Assert.True(ExclusiveIsFree(other, page), $"B's page {page} is locked."));
        foreach (int page in b) HoldExclusive(other, page);
        var wait = Stopwatch.StartNew();
        engine.ExecuteNonQuery("COMMIT");
        wait.Stop();
        foreach (int page in b) ReleaseExclusive(other, page);
        Assert.True(wait.ElapsedMilliseconds < 1000, $"The COMMIT took {wait.ElapsedMilliseconds} ms.");
        AssertNothingLocked(other, copy.Path);
        Assert.Equal([1, 3, 5], engine.ExecuteQuery("SELECT Id FROM A ORDER BY Id").Rows.Select(r => Convert.ToInt32(r[0])).ToArray());
    }

    // A self-referencing relationship is no different: a row's check finds its parent among the table's own rows under
    // the lock on the primary key's page, and the lookup of a row's children through the index on its foreign key takes
    // none, nor does the COMMIT's re-check of the key it changed.
    [Fact]
    public void A_self_referencing_rows_check_locks_its_parents_index_page_and_a_lookup_of_its_children_locks_none()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE E (Id INTEGER CONSTRAINT pkE PRIMARY KEY, Boss INTEGER, CONSTRAINT fkEE FOREIGN KEY (Boss) REFERENCES E (Id))");
        engine.ExecuteNonQuery("INSERT INTO E (Id) VALUES (1)");
        engine.ExecuteNonQuery("INSERT INTO E (Id, Boss) VALUES (2, 1)");
        engine.ExecuteNonQuery("INSERT INTO E (Id) VALUES (3)");
        Catalog.TableDefinition table = database.Catalog.FindTable("E")!;
        int primaryKey = table.Indexes.Single(i => i.IsPrimaryKey).RootPage;
        int onBoss = table.Indexes.First(i => !i.IsPrimaryKey && i.RootPage > 0 && i.Columns.Any(c => c.Column.Name == "Boss")).RootPage;
        Assert.NotEqual(primaryKey, onBoss);
        long libRedsByte = JetLockLayout.SharedByte(JetLockRegion.WriteRead, primaryKey, database.Channel.UserNumber!.Value);
        using JetLockFile other = OtherUserOf(copy.Path);

        // Its foreign key set: checked against row 1, found on the primary key's page, which the UPDATE does not write.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE E SET Boss = 1 WHERE Id = 3"));
        Assert.False(other.TryLock(libRedsByte, 1));
        Assert.True(SharedIsFree(other, primaryKey));
        engine.ExecuteNonQuery("ROLLBACK");
        AssertNothingLocked(other, copy.Path);

        // Row 1 has a child, row 2, which refuses its DELETE: the lookup that found it took no lock on the index on Boss,
        // which the failed statement would have kept in the transaction.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.ThrowsAny<Exception>(() => engine.ExecuteNonQuery("DELETE FROM E WHERE Id = 1"));
        Assert.True(ExclusiveIsFree(other, onBoss));
        engine.ExecuteNonQuery("ROLLBACK");
        AssertNothingLocked(other, copy.Path);

        // Its key changed: no row has it as its Boss, and the index on Boss is neither locked nor needed by the COMMIT.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE E SET Id = 5 WHERE Id = 3"));
        Assert.True(ExclusiveIsFree(other, onBoss));
        HoldExclusive(other, onBoss);
        var wait = Stopwatch.StartNew();
        engine.ExecuteNonQuery("COMMIT");
        wait.Stop();
        ReleaseExclusive(other, onBoss);
        Assert.True(wait.ElapsedMilliseconds < 1000, $"The COMMIT took {wait.ElapsedMilliseconds} ms.");
        AssertNothingLocked(other, copy.Path);
    }

    // A chained memo is read under the reader's shared byte on the chain's first page, held for the statement and let go
    // when it returns — inside an explicit transaction too (locking.md §4, §5).
    [Fact]
    public void A_statement_reading_a_chained_memo_holds_its_first_pages_shared_byte_until_it_returns()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        (int first, int[] rest, _) = CreateMemos(engine, copy.Path);
        using JetLockFile other = OtherUserOf(copy.Path);

        database.ReadConsistent(() =>
        {
            Assert.Equal(Chained, (string?)engine.ExecuteQuery("SELECT Notes FROM M WHERE Id = 2").Rows.Single()[0]);
            Assert.False(ExclusiveIsFree(other, first));
            Assert.True(SharedIsFree(other, first));
            foreach (int page in rest) Assert.True(ExclusiveIsFree(other, page));
            return 0;
        });
        AssertNothingLocked(other, copy.Path);

        // A query's rows read after it returned hold it for the read alone.
        Assert.Equal(Chained, (string?)engine.ExecuteQuery("SELECT Notes FROM M WHERE Id = 2").Rows.Single()[0]);
        AssertNothingLocked(other, copy.Path);

        // Inside a transaction it goes when the statement returns, where the page the statement wrote is held to COMMIT.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE M SET Tag = 1 WHERE Notes = @p",
            new Dictionary<string, object?> { ["@p"] = Chained }));
        Assert.True(ExclusiveIsFree(other, first));
        Assert.False(AllFree(other, copy.Path));
        engine.ExecuteNonQuery("COMMIT");
        AssertNothingLocked(other, copy.Path);
    }

    [Fact]
    public void A_chained_memo_whose_first_page_another_user_holds_is_refused_with_3624_after_the_retries()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        (int first, int[] rest, int single) = CreateMemos(engine, copy.Path);
        using JetLockFile other = OtherUserOf(copy.Path);

        HoldExclusive(other, first);
        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(
            () => engine.ExecuteQuery("SELECT Notes FROM M WHERE Id = 2").Rows.Single());
        wait.Stop();
        Assert.Equal(CouldNotRead, refused.Message);
        // ACE retries a refused long-value read three rounds of 21, back to back, and fails after about 6.5 s (measured
        // on this table and value).
        Assert.InRange(wait.ElapsedMilliseconds, 6000, 15_000);
        ReleaseExclusive(other, first);

        // The chain's other pages, a value on a single page and the data page holding the rows are read with no lock.
        int dataPage = database.ReadConsistent(() => database.OpenTable("M").Rows().WithIds().Select(r => r.Id.Page).Distinct().Single());
        foreach (int page in (int[])[.. rest, single, dataPage])
        {
            HoldExclusive(other, page);
            var quick = Stopwatch.StartNew();
            Assert.Equal([OnePage, Chained], engine.ExecuteQuery("SELECT Notes FROM M ORDER BY Id").Rows.Select(r => (string?)r[0]));
            Assert.True(quick.ElapsedMilliseconds < 1000, $"Reading with page {page} held took {quick.ElapsedMilliseconds} ms.");
            ReleaseExclusive(other, page);
        }
        AssertNothingLocked(other, copy.Path);
    }

    [Fact]
    public void A_chained_memo_the_other_user_lets_go_of_during_the_retries_is_read()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        (int first, _, _) = CreateMemos(engine, copy.Path);
        using JetLockFile other = OtherUserOf(copy.Path);

        HoldExclusive(other, first);
        Thread release = OnOwnThread(() =>
        {
            Thread.Sleep(500);
            ReleaseExclusive(other, first);
        });
        var wait = Stopwatch.StartNew();
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE M SET Tag = 1 WHERE Notes = @p",
            new Dictionary<string, object?> { ["@p"] = Chained }));
        Assert.InRange(wait.ElapsedMilliseconds, 400, 1900);
        release.Join();
        AssertNothingLocked(other, copy.Path);
    }

    // An UPDATE replacing a chained memo locks the old chain's first page exclusively, and another user reading the
    // value — its shared byte on that page — refuses it with ACE's 3202 once the retries are spent (measured).
    [Fact]
    public void An_UPDATE_replacing_a_chained_memo_another_user_is_reading_fails_with_3202_after_the_retries()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        (int first, _, _) = CreateMemos(engine, copy.Path);
        using JetLockFile other = OtherUserOf(copy.Path);

        long reading = JetLockLayout.SharedByte(JetLockRegion.WriteRead, first, OtherUser);
        Assert.True(other.TryLock(reading, 1));
        var wait = Stopwatch.StartNew();
        var refused = Assert.Throws<InvalidOperationException>(() => engine.ExecuteNonQuery(
            "UPDATE M SET Notes = @p WHERE Id = 2", new Dictionary<string, object?> { ["@p"] = OnePage + "x" }));
        wait.Stop();
        Assert.Equal(CouldNotSave, refused.Message);
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);

        // Another of the row's columns is no reason to stop.
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE M SET Tag = 2 WHERE Id = 2"));
        other.Unlock(reading, 1);
        Assert.Equal(Chained, (string?)engine.ExecuteQuery("SELECT Notes FROM M WHERE Id = 2").Rows.Single()[0]);

        // Let go, it goes ahead; the lock goes when the statement returns, inside a transaction too.
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE M SET Notes = @p WHERE Id = 2",
            new Dictionary<string, object?> { ["@p"] = OnePage + "x" }));
        Assert.True(ExclusiveIsFree(other, first));
        engine.ExecuteNonQuery("COMMIT");
        AssertNothingLocked(other, copy.Path);
        Assert.Equal(OnePage + "x", (string?)engine.ExecuteQuery("SELECT Notes FROM M WHERE Id = 2").Rows.Single()[0]);
    }

    // An INSERT never waits for a data page another user holds: ACE puts the row on the next page of the table's free map
    // that has room, in page order, and with all of those held on a page it appends — the full tail's bit cleared as
    // usual, each held page's bit left set — and once they are let go the next INSERT goes back to the first. No error,
    // no wait (9–10 ms, as with nothing held), the slot one higher and the AutoNumbers contiguous (measured, ACE 16, this
    // table: 204 rows of 50 characters on six data pages, five rows deleted from each of the first three).
    [Fact]
    public void An_INSERT_puts_its_row_beside_data_pages_another_user_holds_without_waiting()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false))
        {
            var engine = new QueryEngine(database);
            int[] pages = CreateRoomOnThreePages(engine, database);
            Assert.Equal([pages[0], pages[1], pages[2], pages[5]], FreePages(database));
            using JetLockFile other = OtherUserOf(copy.Path);
            int id = 204;
            int Insert()
            {
                var wait = Stopwatch.StartNew();
                Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO BT (Kv, Wide) VALUES (1000, String(50, 'z'))"));
                wait.Stop();
                Assert.True(wait.ElapsedMilliseconds < 1000, $"The INSERT took {wait.ElapsedMilliseconds} ms.");
                Assert.Equal(++id, Convert.ToInt32(engine.ExecuteQuery("SELECT @@IDENTITY").Rows.Single()[0]));
                return PageOf(database, id);
            }

            HoldExclusive(other, pages[0]);
            Assert.Equal(pages[1], Insert());
            Assert.Equal(pages[1], Insert());
            HoldExclusive(other, pages[1]);
            Assert.Equal(pages[2], Insert());
            HoldExclusive(other, pages[2]);
            int appended = Insert();
            Assert.DoesNotContain(appended, pages);
            Assert.Equal(appended, Insert());
            Assert.Equal([pages[0], pages[1], pages[2], appended], FreePages(database));
            TestDatabases.AssertPageOwnership(database);

            foreach (int page in pages[..3]) ReleaseExclusive(other, page);
            Assert.Equal(pages[0], Insert());
            AssertNothingLocked(other, copy.Path);
            other.Dispose();
        }

        using JetDatabase reopened = JetDatabase.Open(copy.Path);
        TestDatabases.AssertPageOwnership(reopened);
        Assert.Equal(195, Convert.ToInt32(new QueryEngine(reopened).ExecuteQuery("SELECT COUNT(*) FROM BT").Rows.Single()[0]));
    }

    // An UPDATE that grows a row out of its page moves it as an INSERT places a row: past a held page to the next in the
    // free map with room, and with those held to a page it appends. No error, no wait (about 9 ms, as with nothing held)
    // (measured, ACE 16, this table: the row of Id 103, on a full page, set to 250 characters).
    [Fact]
    public void An_UPDATE_moving_a_row_puts_it_beside_data_pages_another_user_holds_without_waiting()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false))
        {
            var engine = new QueryEngine(database);
            int[] pages = CreateRoomOnThreePages(engine, database);
            using JetLockFile other = OtherUserOf(copy.Path);
            int MovedTo(int id)
            {
                var wait = Stopwatch.StartNew();
                Assert.Equal(1, engine.ExecuteNonQuery($"UPDATE BT SET Wide = String(250, 'y') WHERE Id = {id}"));
                wait.Stop();
                Assert.True(wait.ElapsedMilliseconds < 1000, $"The UPDATE took {wait.ElapsedMilliseconds} ms.");
                Assert.Equal(new string('y', 250), engine.ExecuteQuery($"SELECT Wide FROM BT WHERE Id = {id}").Rows.Single()[0]);
                return database.ReadConsistent(() =>
                {
                    Storage.Table table = database.OpenTable("BT");
                    var at = table.Rows().WithIds().Single(r => Convert.ToInt32(r.Values[0]) == id).Id;
                    Assert.True(Pages.DataPage.TryReadRow(database.Channel.ReadPageShared(at.Page), database.Channel.Format, at.Row,
                        out Pages.DataPage.RowSlot slot, out ReadOnlySpan<byte> bytes) && slot.HasOverflow);
                    return Pages.DataPage.ResolveRelocation(database.Channel, table.Definition.DefinitionPage, slot, bytes)
                        .Buffer.PageNumber;
                });
            }

            HoldExclusive(other, pages[0]);
            Assert.Equal(pages[1], MovedTo(103));
            HoldExclusive(other, pages[1]);
            HoldExclusive(other, pages[2]);
            int appended = MovedTo(104);
            Assert.DoesNotContain(appended, pages);
            TestDatabases.AssertPageOwnership(database);
            foreach (int page in pages[..3]) ReleaseExclusive(other, page);
            AssertNothingLocked(other, copy.Path);
            other.Dispose();
        }

        using JetDatabase reopened = JetDatabase.Open(copy.Path);
        TestDatabases.AssertPageOwnership(reopened);
    }

    // The table ACE's INSERT and UPDATE beside a held data page were measured on: BT, 204 rows of 50 characters filling six
    // data pages, five rows then deleted from each of the first three, so those three and the tail are in its free map;
    // returns the six data pages in page order.
    private static int[] CreateRoomOnThreePages(QueryEngine engine, JetDatabase database)
    {
        engine.ExecuteNonQuery("CREATE TABLE BT (Id AUTOINCREMENT PRIMARY KEY, Kv LONG, Wide TEXT(250))");
        for (int i = 1; i <= 204; i++) engine.ExecuteNonQuery($"INSERT INTO BT (Kv, Wide) VALUES ({i}, String(50, 'x'))");
        int[] onPage = [.. Enumerable.Range(1, 204).Select(id => PageOf(database, id))];
        int[] pages = [.. onPage.Distinct().Order()];
        Assert.Equal(6, pages.Length);
        foreach (int page in pages[..3])
        {
            int[] ids = [.. Enumerable.Range(1, 204).Where(id => onPage[id - 1] == page).Take(5)];
            Assert.Equal(5, engine.ExecuteNonQuery($"DELETE FROM BT WHERE Id IN ({string.Join(", ", ids)})"));
        }
        return pages;
    }

    private static int PageOf(JetDatabase database, int id) => database.ReadConsistent(() =>
        database.OpenTable("BT").Rows().WithIds().Single(r => Convert.ToInt32(r.Values[0]) == id).Id.Page);

    private static int[] FreePages(JetDatabase database) => database.ReadConsistent(() =>
        new Storage.UsageMap(database.Channel, database.Catalog.FindTable("BT")!).FreeDataPages().Order().ToArray());

    // A DELETE whose chained memo another user is reading waits out the retries and deletes the row anyway, leaving the
    // chain where it is: still allocated, still the column's — as ACE's DELETE does (measured, byte for byte, in
    // PageLockAccessTests).
    [Fact]
    public void A_DELETE_of_a_row_whose_chained_memo_another_user_is_reading_waits_and_deletes_it_leaving_the_chain()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        (int first, int[] rest, _) = CreateMemos(engine, copy.Path);
        using JetLockFile other = OtherUserOf(copy.Path);

        long reading = JetLockLayout.SharedByte(JetLockRegion.WriteRead, first, OtherUser);
        Assert.True(other.TryLock(reading, 1));
        var wait = Stopwatch.StartNew();
        Assert.Equal(1, engine.ExecuteNonQuery("DELETE FROM M WHERE Id = 2"));
        wait.Stop();
        Assert.InRange(wait.ElapsedMilliseconds, 1900, 10_000);
        other.Unlock(reading, 1);
        AssertNothingLocked(other, copy.Path);
        Assert.Empty(engine.ExecuteQuery("SELECT Id FROM M WHERE Id = 2").Rows.ToList());

        // The chain's pages are still the column's, and none of them is free.
        other.Dispose();
        database.Dispose();
        using JetDatabase reopened = JetDatabase.Open(copy.Path);
        TestDatabases.AssertPageOwnership(reopened);
        Catalog.TableDefinition table = reopened.Catalog.FindTable("M")!;
        PageChannel channel = reopened.Channel;
        var maps = new Storage.UsageMap(channel, table);
        (int Row, int Page) owned = table.LongValueOwnedMaps.Single().Value;
        HashSet<int> ownedPages = [.. maps.PagesInMap(owned.Row, owned.Page)];
        (_, _, byte[] holder, Pages.DataPage.RowSlot slot) = TestDatabases.GlobalMap(channel, channel.Format.FreePagesMapPointerOffset);
        HashSet<int> free = [.. Storage.UsageMap.PagesInRecord(channel, holder.AsSpan(slot.Offset, slot.Length), null, "free")];
        foreach (int page in (int[])[first, .. rest])
        {
            Assert.Contains(page, ownedPages);
            Assert.DoesNotContain(page, free);
        }
    }

    // MSysObjects' definition page as ACE's session treats it (docs/format/locking.md §4, measured against ACE 16): a session
    // that has added or removed no row of a system table never locks or writes it for a row of an ordinary table. Here the
    // tables were made by an earlier connection; this one inserts, deletes and closes, and the page is not written — the
    // byte the other user changed behind the cache is still there.
    [Fact]
    public void A_session_that_has_written_no_system_table_row_does_not_rewrite_the_catalog_definition_page()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase earlier = JetDatabase.Open(copy.Path, readOnly: false))
            CreateTwoRows(new QueryEngine(earlier), earlier);

        JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        Assert.Equal(RowOne, ValueOf(engine, 1));
        int objects = CatalogDefinition(database, "MSysObjects");
        byte marked = MarkLastByte(copy.Path, objects);
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (Id, A) VALUES (3, 'three')"));
        Assert.Equal(1, engine.ExecuteNonQuery("DELETE FROM T WHERE Id = 3"));
        Assert.Equal(marked, LastByte(copy.Path, objects));
        int user = database.Channel.UserNumber!.Value;
        int slot = Slot(copy.Path, user);
        database.Dispose();
        Assert.Equal(marked, LastByte(copy.Path, objects));
        Assert.Equal(slot, Slot(copy.Path, user));
    }

    // After the session's CREATE TABLE — committed, or rolled back — an INSERT and a DELETE going row by row lock MSysObjects'
    // definition page and write it with their batch, its bytes as the file had them; an UPDATE in place, a DELETE with
    // no WHERE of a table with no relationship or CHECK and an ADD COLUMN storing no property do not (measured).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void After_a_CREATE_TABLE_rows_added_or_removed_rewrite_the_catalog_definition_page(bool rolledBack)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using (JetDatabase earlier = JetDatabase.Open(copy.Path, readOnly: false))
            CreateTwoRows(new QueryEngine(earlier), earlier);

        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        if (rolledBack) engine.ExecuteNonQuery("BEGIN TRANSACTION");
        engine.ExecuteNonQuery("CREATE TABLE S (Id INTEGER)");
        if (rolledBack) engine.ExecuteNonQuery("ROLLBACK");
        int objects = CatalogDefinition(database, "MSysObjects");
        Assert.Equal(RowOne, ValueOf(engine, 1));

        byte marked = MarkLastByte(copy.Path, objects);
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T SET A = 'BBBBBBBBBBBB' WHERE Id = 1"));
        engine.ExecuteNonQuery("ALTER TABLE T ADD COLUMN B TEXT(10)");
        Assert.Equal(marked, LastByte(copy.Path, objects));

        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (Id, A) VALUES (3, 'three')"));
        Assert.NotEqual(marked, LastByte(copy.Path, objects));

        marked = MarkLastByte(copy.Path, objects);
        Assert.Equal(1, engine.ExecuteNonQuery("DELETE FROM T WHERE Id = 3"));
        Assert.NotEqual(marked, LastByte(copy.Path, objects));

        // A design change other than that ADD COLUMN, and an UPDATE through a join, rewrite it too (measured).
        marked = MarkLastByte(copy.Path, objects);
        engine.ExecuteNonQuery("CREATE INDEX ixA ON T (A)");
        Assert.NotEqual(marked, LastByte(copy.Path, objects));
        marked = MarkLastByte(copy.Path, objects);
        engine.ExecuteNonQuery("ALTER TABLE T ADD COLUMN D LONG DEFAULT 7");
        Assert.NotEqual(marked, LastByte(copy.Path, objects));
        engine.ExecuteNonQuery("CREATE TABLE J (Id INTEGER, V INTEGER)");
        engine.ExecuteNonQuery("INSERT INTO J (Id, V) VALUES (1, 0)");
        marked = MarkLastByte(copy.Path, objects);
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE T INNER JOIN J ON T.Id = J.Id SET T.A = 'joined'"));
        Assert.NotEqual(marked, LastByte(copy.Path, objects));

        marked = MarkLastByte(copy.Path, objects);
        Assert.Equal(2, engine.ExecuteNonQuery("DELETE FROM T"));
        Assert.Equal(marked, LastByte(copy.Path, objects));
        using JetLockFile other = OtherUserOf(copy.Path);
        AssertNothingLocked(other, copy.Path);
    }

    // Once switched on, an ADD COLUMN rewrites MSysObjects' definition page exactly when the table already has a Memo
    // column, whatever column it adds (measured, ACE 16: BIT, LONG and a second MEMO on a Memo table all did; BIT and LONG on
    // an OLE table and on a table with no long-value column did not, nor did adding the first MEMO, and the next ADD COLUMN
    // after it did).
    [Fact]
    public void Once_switched_on_an_ADD_COLUMN_rewrites_the_catalog_definition_page_only_to_a_table_with_a_Memo_column()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE S (Id LONG)");
        engine.ExecuteNonQuery("CREATE TABLE M (Id LONG, N MEMO)");
        engine.ExecuteNonQuery("CREATE TABLE O (Id LONG, B LONGBINARY)");
        engine.ExecuteNonQuery("CREATE TABLE P (Id LONG)");
        int objects = CatalogDefinition(database, "MSysObjects");

        byte marked = MarkLastByte(copy.Path, objects);
        foreach (string table in (string[])["O", "P"])
        {
            engine.ExecuteNonQuery($"ALTER TABLE {table} ADD COLUMN Flag BIT");
            engine.ExecuteNonQuery($"ALTER TABLE {table} ADD COLUMN Count LONG");
        }
        engine.ExecuteNonQuery("ALTER TABLE P ADD COLUMN Note MEMO");
        Assert.Equal(marked, LastByte(copy.Path, objects));

        engine.ExecuteNonQuery("ALTER TABLE M ADD COLUMN Flag BIT");
        Assert.NotEqual(marked, LastByte(copy.Path, objects));
        marked = MarkLastByte(copy.Path, objects);
        engine.ExecuteNonQuery("ALTER TABLE M ADD COLUMN Count LONG");
        Assert.NotEqual(marked, LastByte(copy.Path, objects));

        // P gained its first Memo column above; from now on it is a Memo table.
        marked = MarkLastByte(copy.Path, objects);
        engine.ExecuteNonQuery("ALTER TABLE P ADD COLUMN Count2 LONG");
        Assert.NotEqual(marked, LastByte(copy.Path, objects));
        using JetLockFile other = OtherUserOf(copy.Path);
        AssertNothingLocked(other, copy.Path);
    }

    // The format version decides it (measured, ACE 16): in a Jet 4 file (version byte 1) an ADD COLUMN rewrites the page for no
    // table, a Memo table's included; from version 3 (ACE 14) up it rewrites it for every table, a plain one and an OLE one too.
    // It is the version the file has once the statement has raised it: an ADD COLUMN … BIGINT of a plain table in an ACE 12
    // file raises the version byte to 5 and rewrites the page, last (measured: ALTER TABLE T12 ADD COLUMN B BIGINT).
    [Theory]
    [InlineData((byte)0x01, ".mdb", "LONG", false)]
    [InlineData((byte)0x02, ".accdb", "BIGINT", true)]
    [InlineData((byte)0x03, ".accdb", "LONG", true)]
    [InlineData((byte)0x05, ".accdb", "LONG", true)]
    [InlineData((byte)0x06, ".accdb", "LONG", true)]
    public void Once_switched_on_the_file_format_version_decides_whether_an_ADD_COLUMN_rewrites_the_catalog_definition_page(
        byte version, string extension, string type, bool rewrites)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        string path = TemporaryDatabase.CreatePath("libred-stmtlock-", extension);
        JetDatabase.Create(path, version);
        using JetDatabase database = TemporaryDatabase.OpenTracked(path, readOnly: false);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE S (Id LONG)");
        engine.ExecuteNonQuery("CREATE TABLE M (Id LONG, N MEMO)");
        engine.ExecuteNonQuery("CREATE TABLE O (Id LONG, B LONGBINARY)");
        engine.ExecuteNonQuery("CREATE TABLE P (Id LONG)");
        int objects = CatalogDefinition(database, "MSysObjects");

        // The plain table first: in the raising case its ADD COLUMN is the one that raises the file.
        foreach (string table in (string[])["P", "O", "M"])
        {
            byte marked = MarkLastByte(path, objects);
            engine.ExecuteNonQuery($"ALTER TABLE {table} ADD COLUMN Count {type}");
            Assert.Equal(rewrites, marked != LastByte(path, objects));
        }
        Assert.Equal(type == "BIGINT" ? (byte)0x05 : version, (byte)database.Format.Version);
    }

    // Once switched on, an UPDATE that only reads another table — in a subquery, or a foreign key's parent it checks — does
    // not rewrite MSysObjects' definition page; one through a join does, writing one of the tables or both (measured, ACE
    // 16: UPDATE … WHERE Id IN (SELECT Id FROM U15) and UPDATE C15 SET P = 2 left page 2 alone; UPDATE … INNER JOIN U15
    // … SET LockT.Txt locked and wrote it).
    [Fact]
    public void Once_switched_on_an_UPDATE_reading_another_table_leaves_the_catalog_definition_page_and_one_through_a_join_rewrites_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        CreateTwoRows(engine, database);
        engine.ExecuteNonQuery("CREATE TABLE U (Id INTEGER CONSTRAINT pkU PRIMARY KEY, V INTEGER)");
        engine.ExecuteNonQuery("INSERT INTO U (Id, V) VALUES (1, 0)");
        engine.ExecuteNonQuery("INSERT INTO U (Id, V) VALUES (2, 0)");
        engine.ExecuteNonQuery("CREATE TABLE C (Id INTEGER, P INTEGER, CONSTRAINT fkC FOREIGN KEY (P) REFERENCES U (Id))");
        engine.ExecuteNonQuery("INSERT INTO C (Id, P) VALUES (1, 1)");
        int objects = CatalogDefinition(database, "MSysObjects");

        byte marked = MarkLastByte(copy.Path, objects);
        Assert.Equal(2, engine.ExecuteNonQuery("UPDATE T SET A = 'sub' WHERE Id IN (SELECT Id FROM U)"));
        Assert.Equal(1, engine.ExecuteNonQuery("UPDATE C SET P = 2 WHERE Id = 1"));
        Assert.Equal(marked, LastByte(copy.Path, objects));

        Assert.Equal(2, engine.ExecuteNonQuery("UPDATE T INNER JOIN U ON T.Id = U.Id SET T.A = 'join'"));
        Assert.NotEqual(marked, LastByte(copy.Path, objects));
        marked = MarkLastByte(copy.Path, objects);
        Assert.Equal(2, engine.ExecuteNonQuery("UPDATE T INNER JOIN U ON T.Id = U.Id SET T.A = 'both', U.V = 1"));
        Assert.NotEqual(marked, LastByte(copy.Path, objects));
        using JetLockFile other = OtherUserOf(copy.Path);
        AssertNothingLocked(other, copy.Path);
    }

    // A row-by-row DELETE of several rows locks MSysObjects' definition page, and then the table's definition page for its
    // counts, once, after every row's pages, as ACE's does (measured, ACE 16: DELETE FROM Bulk WHERE Id MOD 7 = 0 locked
    // page 2 and then the table's TDEF page after the last row's data and index pages): waiting on its second row (a
    // chained memo another user is reading) it holds neither. Its batch writes MSysObjects' definition page once the session
    // has created a table, and not before.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_row_by_row_DELETE_of_several_rows_locks_the_catalog_and_table_definition_pages_after_its_rows(bool created)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        int first;
        using (JetDatabase earlier = JetDatabase.Open(copy.Path, readOnly: false))
            (first, _, _) = CreateMemos(new QueryEngine(earlier), copy.Path);

        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        if (created) engine.ExecuteNonQuery("CREATE TABLE S (Id INTEGER)");
        int objects = CatalogDefinition(database, "MSysObjects");
        int definition = CatalogDefinition(database, "M");
        byte marked = MarkLastByte(copy.Path, objects);
        using JetLockFile other = OtherUserOf(copy.Path);
        long reading = JetLockLayout.SharedByte(JetLockRegion.WriteRead, first, OtherUser);
        Assert.True(other.TryLock(reading, 1));

        int affected = -1;
        Thread delete = OnOwnThread(() => affected = engine.ExecuteNonQuery("DELETE FROM M WHERE Id > 0"));
        Thread.Sleep(600);
        Assert.True(delete.IsAlive);
        Assert.True(ExclusiveIsFree(other, objects));
        Assert.True(ExclusiveIsFree(other, definition));
        other.Unlock(reading, 1);
        delete.Join();
        Assert.Equal(2, affected);
        Assert.Equal(created, marked != LastByte(copy.Path, objects));
        Assert.Equal(0, database.ReadConsistent(() => database.OpenTable("M").RowCount));
        AssertNothingLocked(other, copy.Path);
    }

    // A cascading UPDATE and one through a join setting columns of both tables lock MSysObjects' definition page after both
    // tables' data and index pages, as ACE's do (measured): waiting on the second table's data page, the statement holds
    // no lock on it yet.
    [Theory]
    [InlineData("UPDATE CP SET Id = 9 WHERE Id = 1")]
    [InlineData("UPDATE CP INNER JOIN CC ON CP.Id = CC.P SET CP.V = 5, CC.W = 6")]
    public void A_statement_writing_two_tables_locks_the_catalog_definition_page_after_both_tables_rows(string update)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE CP (Id INTEGER CONSTRAINT pkCP PRIMARY KEY, V INTEGER)");
        engine.ExecuteNonQuery("CREATE TABLE CC (Id INTEGER, P INTEGER, W INTEGER, "
            + "CONSTRAINT fkCC FOREIGN KEY (P) REFERENCES CP (Id) ON UPDATE CASCADE)");
        engine.ExecuteNonQuery("INSERT INTO CP (Id, V) VALUES (1, 0)");
        engine.ExecuteNonQuery("INSERT INTO CC (Id, P, W) VALUES (1, 1, 0)");
        int objects = CatalogDefinition(database, "MSysObjects");
        int child = database.ReadConsistent(() =>
            database.OpenTable("CC").Rows().WithIds().Select(r => r.Id.Page).Distinct().Single());
        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, child);

        int affected = -1;
        Thread statement = OnOwnThread(() => affected = engine.ExecuteNonQuery(update));
        Thread.Sleep(600);
        Assert.True(statement.IsAlive);
        Assert.True(ExclusiveIsFree(other, objects));
        ReleaseExclusive(other, child);
        statement.Join();
        Assert.Equal(1, affected);
        AssertNothingLocked(other, copy.Path);
    }

    // A design change locks its table's catalog row's page before the table's definition page, as ACE's do (measured); an
    // ADD COLUMN or an ALTER COLUMN of a table with a Memo column in an ACE 12 file locks MSysObjects' definition page
    // between the two, one storing a property to a table with none, and an ALTER COLUMN of one, only as the statement ends
    // (measured, ACE 16: ALTER TABLE Audit ALTER COLUMN LoggedOn DOUBLE once Audit had a Memo, ALTER TABLE Audit ALTER
    // COLUMN Detail MEMO before): waiting on the definition page, the statement holds the catalog row's page, and
    // MSysObjects' definition page only in the first cases.
    [Theory]
    [InlineData("CREATE TABLE M (Id LONG, N MEMO)", "ALTER TABLE M ADD COLUMN Q LONG", true)]
    [InlineData("CREATE TABLE M (Id LONG, N MEMO)", "ALTER TABLE M ALTER COLUMN Id DOUBLE", true)]
    [InlineData("CREATE TABLE S (Id LONG)", "ALTER TABLE S ADD COLUMN N TEXT(5) NOT NULL", false)]
    [InlineData("CREATE TABLE S (Id LONG)", "ALTER TABLE S ALTER COLUMN Id DOUBLE", false)]
    public void A_column_change_locks_the_catalog_row_before_the_definition_page_and_the_catalog_definition_page_where_ACE_does(
        string create, string alter, bool beforeDefinition)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery(create);
        string name = create.Split(' ')[2];
        int objects = CatalogDefinition(database, "MSysObjects");
        int definition = CatalogDefinition(database, name);
        int row = database.ReadConsistent(() =>
        {
            var catalog = database.OpenTable("MSysObjects");
            int id = catalog.Definition.RequireColumn("Id").Index;
            return catalog.Rows().WithIds()
                .First(r => Convert.ToInt32(r.Values[id], System.Globalization.CultureInfo.InvariantCulture) == definition).Id.Page;
        });
        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, definition);

        Thread statement = OnOwnThread(() => engine.ExecuteNonQuery(alter));
        Thread.Sleep(600);
        Assert.True(statement.IsAlive);
        Assert.False(ExclusiveIsFree(other, row));
        Assert.Equal(beforeDefinition, !ExclusiveIsFree(other, objects));
        ReleaseExclusive(other, definition);
        statement.Join();
        Assert.NotNull(database.Catalog.FindTable(name)!.FindColumn(alter.Split(' ')[5]));
        AssertNothingLocked(other, copy.Path);
    }

    // An ADD COLUMN of a Memo or OLE column locks the table's usage-map page, where the column's two map records go, before
    // the catalog row's page and the table's definition page, as ACE's does (measured, ACE 16: the first Memo of a table,
    // its first OLE column, and a second Memo): waiting on the definition page, the statement holds the usage-map page.
    [Theory]
    [InlineData("CREATE TABLE P (Id LONG)", "ALTER TABLE P ADD COLUMN N MEMO")]
    [InlineData("CREATE TABLE P (Id LONG)", "ALTER TABLE P ADD COLUMN B LONGBINARY")]
    [InlineData("CREATE TABLE P (Id LONG, N MEMO)", "ALTER TABLE P ADD COLUMN N2 MEMO")]
    public void An_ADD_COLUMN_of_a_long_value_column_locks_the_usage_map_page_before_the_definition_page(string create, string alter)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery(create);
        int definition = CatalogDefinition(database, "P");
        int map = database.ReadConsistent(() => PageBuffer.ReadRecordPointer(
            database.Channel.ReadPage(definition).Span, database.Channel.Format.TdefOwnedPagesOffset).Page);
        using JetLockFile other = OtherUserOf(copy.Path);
        HoldExclusive(other, definition);

        Thread statement = OnOwnThread(() => engine.ExecuteNonQuery(alter));
        Thread.Sleep(600);
        Assert.True(statement.IsAlive);
        Assert.False(ExclusiveIsFree(other, map));
        ReleaseExclusive(other, definition);
        statement.Join();
        Assert.NotNull(database.Catalog.FindTable("P")!.FindColumn(alter.Split(' ')[5]));
        AssertNothingLocked(other, copy.Path);
    }

    // Inside an explicit transaction the INSERT takes no lock on MSysObjects' definition page and writes nothing; its
    // COMMIT locks it and writes it with the transaction's other pages, as ACE's does (measured).
    [Fact]
    public void Inside_a_transaction_the_catalog_definition_page_is_locked_and_written_at_COMMIT()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        CreateTwoRows(engine, database);
        int objects = CatalogDefinition(database, "MSysObjects");
        using JetLockFile other = OtherUserOf(copy.Path);

        byte marked = MarkLastByte(copy.Path, objects);
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (Id, A) VALUES (3, 'three')"));
        Assert.True(ExclusiveIsFree(other, objects));
        Assert.Equal(marked, LastByte(copy.Path, objects));
        engine.ExecuteNonQuery("COMMIT");
        Assert.NotEqual(marked, LastByte(copy.Path, objects));
        AssertNothingLocked(other, copy.Path);

        // A transaction rolled back writes it not at all.
        marked = MarkLastByte(copy.Path, objects);
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (Id, A) VALUES (4, 'four')"));
        engine.ExecuteNonQuery("ROLLBACK");
        Assert.Equal(marked, LastByte(copy.Path, objects));
    }

    // Held by another user, the page is left out and the statement goes on at once, with no error — ACE's INSERT, COMMIT
    // and close do the same beside another user's byte on it (measured: none waited, none failed).
    [Fact]
    public void The_catalog_definition_page_another_user_holds_is_left_out_without_a_wait()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        using JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        CreateTwoRows(engine, database);
        int objects = CatalogDefinition(database, "MSysObjects");
        using JetLockFile other = OtherUserOf(copy.Path);

        byte marked = MarkLastByte(copy.Path, objects);
        HoldExclusive(other, objects);
        var wait = Stopwatch.StartNew();
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (Id, A) VALUES (3, 'three')"));
        engine.ExecuteNonQuery("BEGIN TRANSACTION");
        Assert.Equal(1, engine.ExecuteNonQuery("INSERT INTO T (Id, A) VALUES (4, 'four')"));
        engine.ExecuteNonQuery("COMMIT");
        wait.Stop();
        Assert.InRange(wait.ElapsedMilliseconds, 0, 1000);
        Assert.Equal(marked, LastByte(copy.Path, objects));
        ReleaseExclusive(other, objects);
        Assert.Equal(4, Convert.ToInt32(engine.ExecuteQuery("SELECT COUNT(*) FROM T").Rows.Single()[0], System.Globalization.CultureInfo.InvariantCulture));
    }

    // At close the session locks MSysACEs' and then MSysObjects' definition pages and writes them, its slot moved, as
    // ACE's close of such a session does (measured: pages 3, 2 and 1 locked in that order, the slot moved with nothing
    // else to write).
    [Fact]
    public void A_switched_on_sessions_close_rewrites_the_catalog_definition_pages()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = TemporaryDatabase.CopyOf(Northwind, "libred-stmtlock-");
        JetDatabase database = JetDatabase.Open(copy.Path, readOnly: false);
        var engine = new QueryEngine(database);
        engine.ExecuteNonQuery("CREATE TABLE S (Id INTEGER)");
        int objects = CatalogDefinition(database, "MSysObjects"), aces = CatalogDefinition(database, "MSysACEs");
        int user = database.Channel.UserNumber!.Value;
        int slot = Slot(copy.Path, user);
        byte objectsMarked = MarkLastByte(copy.Path, objects), acesMarked = MarkLastByte(copy.Path, aces);

        database.Dispose();
        Assert.NotEqual(objectsMarked, LastByte(copy.Path, objects));
        Assert.NotEqual(acesMarked, LastByte(copy.Path, aces));
        Assert.Equal(slot + 1, Slot(copy.Path, user));
    }

    private static int CatalogDefinition(JetDatabase database, string table) => database.Catalog.FindTable(table)!.DefinitionPage;

    // Changes the last byte of a page in the file behind the page cache, as another user's write that moved no slot
    // would, and returns it: a write of the page from LibRed's image puts it back.
    private static byte MarkLastByte(string path, int page)
    {
        int at = (page + 1) * PageSize(path) - 1;
        byte marked;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        stream.Seek(at, SeekOrigin.Begin);
        marked = (byte)(stream.ReadByte() ^ 0x5A);
        stream.Seek(at, SeekOrigin.Begin);
        stream.WriteByte(marked);
        return marked;
    }

    private static byte LastByte(string path, int page)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        stream.Seek((page + 1) * (long)PageSize(path) - 1, SeekOrigin.Begin);
        return (byte)stream.ReadByte();
    }

    // A memo stored on a single page and one chained over three; text no compression shortens, so the chain's first page
    // is the one holding its first character.
    private static readonly string OnePage = new('丁', 500);
    private static readonly string Chained = new string('币', 1000) + new string('市', 4000);

    // CREATE TABLE M with the two memos as rows 1 and 2; returns the chain's first page, its other pages and the single page.
    private static (int First, int[] Others, int Single) CreateMemos(QueryEngine engine, string path)
    {
        engine.ExecuteNonQuery("CREATE TABLE M (Id INTEGER PRIMARY KEY, Tag INTEGER, Notes MEMO)");
        engine.ExecuteNonQuery("INSERT INTO M (Id, Notes) VALUES (1, @p)", new Dictionary<string, object?> { ["@p"] = OnePage });
        engine.ExecuteNonQuery("INSERT INTO M (Id, Notes) VALUES (2, @p)", new Dictionary<string, object?> { ["@p"] = Chained });

        int pageSize = PageSize(path);
        byte[] file;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            file = new byte[stream.Length];
            stream.ReadExactly(file);
        }
        int[] Holding(char c) => [.. Enumerable.Range(1, file.Length / pageSize - 1).Where(p =>
            file.AsSpan(p * pageSize, pageSize).IndexOf(Encoding.Unicode.GetBytes(new string(c, 2))) >= 0)];
        int first = Assert.Single(Holding('币'));
        int[] rest = [.. Holding('市').Where(p => p != first)];
        Assert.Equal(2, rest.Length);
        return (first, rest, Assert.Single(Holding('丁')));
    }

    // CREATE TABLE T and two rows, which share a data page; returns that page.
    private static int CreateTwoRows(QueryEngine engine, JetDatabase database)
    {
        engine.ExecuteNonQuery("CREATE TABLE T (Id INTEGER PRIMARY KEY, A TEXT(20))");
        engine.ExecuteNonQuery($"INSERT INTO T (Id, A) VALUES (1, '{RowOne}')");
        engine.ExecuteNonQuery($"INSERT INTO T (Id, A) VALUES (2, '{RowTwo}')");
        return database.ReadConsistent(() =>
            database.OpenTable("T").Rows().WithIds().Select(r => r.Id.Page).Distinct().Single());
    }

    // A thread of its own rather than the pool's: a statement waiting for a lock blocks its thread, and under the
    // suite's parallel load a pool work item can wait longer than ACE's retries to be started.
    private static Thread OnOwnThread(Action work)
    {
        var thread = new Thread(() => work()) { IsBackground = true };
        thread.Start();
        return thread;
    }

    private static string? ValueOf(QueryEngine engine, int id) =>
        (string?)engine.ExecuteQuery($"SELECT A FROM T WHERE Id = {id}").Rows.Single()[0];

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

    private static bool ExclusiveIsFree(JetLockFile other, int page)
    {
        (long offset, long length) = JetLockLayout.ExclusiveRange(JetLockRegion.WriteRead, page, OtherUser);
        if (!other.TryLock(offset, length)) return false;
        other.Unlock(offset, length);
        return true;
    }

    private static bool SharedIsFree(JetLockFile other, int page)
    {
        long shared = JetLockLayout.SharedByte(JetLockRegion.WriteRead, page, OtherUser);
        if (!other.TryLock(shared, 1)) return false;
        other.Unlock(shared, 1);
        return true;
    }

    // No page of the file is locked by LibRed: user 2 can take its exclusive lock on every one.
    private static void AssertNothingLocked(JetLockFile other, string path)
    {
        int pageSize = PageSize(path);
        long pages = new FileInfo(path).Length / pageSize;
        for (int page = 0; page < pages; page++)
            Assert.True(ExclusiveIsFree(other, page), $"Page {page} is still locked.");
    }

    private static bool AllFree(JetLockFile other, string path)
    {
        long pages = new FileInfo(path).Length / PageSize(path);
        for (int page = 0; page < pages; page++)
            if (!ExclusiveIsFree(other, page)) return false;
        return true;
    }

    private static int PageSize(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Formats.JetFormatBase.Detect(stream).PageSize;
    }

    private static int SlotOffset(string path, int user)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Formats.JetFormatBase format = Formats.JetFormatBase.Detect(stream);
        return format.CommitByteTableOffset + user * format.CommitByteSlotSize;
    }

    private static int Slot(string path, int user)
    {
        byte[] slot = new byte[sizeof(ushort)];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        stream.Seek(SlotOffset(path, user), SeekOrigin.Begin);
        stream.ReadExactly(slot);
        return BinaryPrimitives.ReadUInt16LittleEndian(slot);
    }

    private static void WriteSlot(string path, int user, ushort value)
    {
        byte[] bytes = new byte[sizeof(ushort)];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
        int offset = SlotOffset(path, user);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        stream.Seek(offset, SeekOrigin.Begin);
        stream.Write(bytes);
    }

    // Replaces the text where it is stored in the file, in whichever of its two encodings it was written — what
    // another user's write of that row in place leaves.
    private static void RewriteInFile(string path, string from, string to)
    {
        byte[] file;
        using (var read = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            file = new byte[read.Length];
            read.ReadExactly(file);
        }
        foreach (Encoding encoding in new Encoding[] { Encoding.Latin1, Encoding.Unicode })
        {
            int at = file.AsSpan().IndexOf(encoding.GetBytes(from));
            if (at < 0) continue;
            Assert.Equal(-1, file.AsSpan(at + 1).IndexOf(encoding.GetBytes(from)));
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            stream.Seek(at, SeekOrigin.Begin);
            stream.Write(encoding.GetBytes(to));
            return;
        }
        Assert.Fail($"'{from}' is not in the file.");
    }
}
