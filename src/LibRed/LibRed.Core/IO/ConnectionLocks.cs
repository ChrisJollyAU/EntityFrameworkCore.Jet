using LibRed.Storage;

namespace LibRed.IO;

/// <summary>One lock a connection holds in the lock file (locking.md §4): its region, its page — a table's definition
/// page, a chained long value's first page, or a page of a parent's index the seek of a foreign key's referenced key
/// went down — and whether it is exclusive.</summary>
internal readonly record struct HeldLock(JetLockRegion Region, int Page, bool Exclusive);

/// <summary>The table locks, long-value locks and referenced-key locks a channel's connection holds (locking.md §4), and
/// who in the connection owns each: its open transaction, its running statement, or a result read after its statement
/// returned. One per <see cref="PageChannel"/> (<see cref="PageChannel.Locks"/>), as each channel is a Jet user of its
/// own. Only a registered user takes the operating-system locks; every channel keeps the record of what its statement,
/// its transaction and its results have in use.</summary>
/// <remarks>What it asks its channel is the channel's state the owners follow: how many scopes are open
/// (<see cref="PageChannel.ScopeDepth"/>), whether a transaction is (<see cref="PageChannel.InTransaction"/>) and how
/// many of its locks its earlier statements took (<see cref="PageChannel.StatementFrameTableLocks"/>), and the stale read
/// a lock taken after another user's commit raises (<see cref="PageChannel.StaleRead"/>).</remarks>
internal sealed class ConnectionLocks(PageChannel channel, JetUserRegistration? user, bool readOnly)
{
    // The locks this connection holds for its transaction and its statement, in the order taken. Those in
    // `_transactionLocks` — table locks and referenced keys — belong to the open transaction and go when it ends
    // (TransactionEnded), none at a savepoint rollback: ACE keeps a table a failed statement, or one rolled back in a
    // nested transaction, wrote in use until the transaction ends, and the shared bytes a child row's check took on
    // its parent's index pages with it (measured). FrameMark.TableLockCount says how many
    // of them were taken before a frame opened (InUseByThisConnection). Those in `_statementLocks` belong to the statement
    // and go when its outermost scope ends (StatementEnded), unless a result still to be read takes its table locks over
    // (HandBackStatementTables). Owned by the channel's own thread, as the overlay is.
    private readonly List<HeldLock> _transactionLocks = [];
    private readonly List<HeldLock> _statementLocks = [];

    // The table locks owned by something other than a statement or a transaction — a statement's result while it is
    // read, or one read or enumeration of a table outside every statement (OpenResult) — until it lets them go, or
    // the channel closes. Under its own lock: a result can be let go of from another thread.
    private readonly List<OpenResult> _heldTableLocks = [];

    /// <summary>How many locks the open transaction holds: what a savepoint notes, for
    /// <see cref="FrameMark.TableLockCount"/>.</summary>
    internal int TransactionLockCount => _transactionLocks.Count;

    /// <summary>Takes the table locks ACE takes for <paramref name="use"/> of the table whose definition is on
    /// <paramref name="tdefPage"/> (locking.md §4): its shared byte in the table-read region to read it; to write it,
    /// that and the table-write region's shared byte, taken under a momentary exclusive lock in the deny-write region;
    /// for a design change, the table-read region exclusively. A lock the connection already holds is not taken
    /// twice. The locks come back as <c>result</c> when the caller is to own them — a read outside every statement,
    /// which holds them until it disposes them — and it is null otherwise.</summary>
    /// <returns>False when the connection keeps no record of the use, and took nothing: a read-only channel's write
    /// other than as a statement's target, or its design change, or a write or design change outside both a statement
    /// and a transaction. True otherwise.</returns>
    /// <remarks>
    /// <para>A table's write and design locks belong to the open transaction, held until it commits or rolls back —
    /// for a statement on its own, its implicit transaction, so ACE's DDL locks go inside the statement as measured,
    /// and in an explicit one until <c>COMMIT</c>, as ACE holds a table it has written or changed the design of
    /// (measured: another connection's <c>ALTER TABLE</c> is refused until then, after a statement that failed too);
    /// outside one, to the statement — the outermost <see cref="PageChannel.ReadConsistent{T}"/> or
    /// <see cref="PageChannel.WriteExclusive{T}"/> scope. A statement's read locks belong to the statement inside a
    /// transaction too — a query's, and those of the tables a writing statement only reads — since ACE's go when the
    /// query's reader closes, before <c>COMMIT</c>, and an <c>INSERT … SELECT</c>'s source is another connection's to
    /// alter once the statement has returned (measured); a query's result can take them over
    /// (<see cref="PageChannel.HandBackResult"/>). A design change of a table this connection itself has in use is
    /// refused at once (<see cref="InUseByThisConnection"/>).
    /// Outside every statement — a table read through the Core API, or a query's rows read after it returned, in a
    /// transaction or not — the read lock is the caller's, for the read or the enumeration it makes: a read-only
    /// recordset opened for it, which a rollback of a transaction it was opened in closes (<see cref="RolledBack"/>);
    /// a write or design change outside both a statement and a transaction takes none (the Core API's writes open a
    /// transaction of their own). Only a registered user takes the operating-system locks. Every channel keeps the
    /// record of what its statement, its transaction and its results have in use — an exclusive one and one
    /// off Windows too, since ACE refuses a connection's own design change on an exclusive open as on a shared one
    /// (measured: beside a recordset open on the table, and after its transaction wrote it) — though a channel that is
    /// no Jet user is asked for the caller-owned read only by one that lasts, an enumeration, not by the read of one row
    /// (<see cref="Table.LockForRead"/>). A read-only channel takes its read locks, and those of the target of an <c>INSERT</c>,
    /// <c>UPDATE</c> or <c>DELETE</c>, which its caller then refuses (<see cref="Table.BeginUpdate"/>).</para>
    /// <para>Refused, each lock is retried as ACE retries and then refused with ACE's error for the lock and what
    /// opens the table (measured): the read byte with 3008 naming <paramref name="name"/>, after two rounds when a
    /// statement opens the table for reading and one when the table is opened once — for writing, or by a read outside
    /// every statement, as a recordset's open; the deny-write lock and the table-write byte after one round, an
    /// <c>UPDATE</c>'s with 3073 and a <c>DELETE</c>'s with 3086 — the texts of <see cref="PageChannel.RefuseIfReadOnly"/>
    /// — an <c>INSERT</c>'s with 3211 for the deny-write lock and 3008 for the table-write byte, a write through the
    /// Core API's (a recordset's) with 3009 and 3008, and a parent row's child table's with those two and an empty
    /// name; a design lock with 3211. One newly taken after another user's slot has moved since the statement's scope
    /// looked throws <see cref="StaleReadException"/>, with what this call took let go: the other user may have changed
    /// the table's design, and what the statement planned against is older than the file. A caller-owned one, with no
    /// statement to run again, drops the cache instead, so the rows are read as the file has them.</para>
    /// <para>For <see cref="TableUse.Reference"/> — a child row's lookup of its parent — the read byte alone is taken,
    /// for the lookup: owned by nothing here, and let go by the caller as soon as it has looked
    /// (<see cref="UnlockReferencedTable"/>), as ACE takes the parent's read byte before the lookup and lets it go
    /// right after, for each row it checks (measured). Refused — another user changing the parent's design — it is
    /// retried one round and fails with 3008, the table's name empty in it, as ACE's does (measured: <c>The table ''
    /// is already opened exclusively…</c>, an <c>INSERT</c>'s and an <c>UPDATE</c>'s alike). True when the caller has
    /// the byte to let go: false for a channel that is no Jet user.</para>
    /// </remarks>
    internal bool LockTable(int tdefPage, string name, TableUse use, out OpenResult? result)
    {
        result = null;
        if (use == TableUse.Reference)
        {
            // The one holder more of the table's read byte for the lookup: no lock call when the connection holds the
            // byte already — its statement's, its transaction's or a result's — as ACE makes none (measured).
            if (user is null) return false;
            if (user.Lock(JetLockRegion.TableRead, tdefPage, exclusive: false, JetLockPurpose.TableReference, table: "") == true
                && channel.OthersCommitted())
            {
                user.Unlock(JetLockRegion.TableRead, tdefPage, exclusive: false);
                throw channel.StaleRead(JetUserRegistration.TableInUseMessage(name));
            }
            return true;
        }

        // A read-only user opens the target of its INSERT, UPDATE or DELETE as a read-write user does, and the statement
        // fails once it has (measured); nothing else of a read-only channel writes.
        if (readOnly && use is not (TableUse.Read or TableUse.Insert or TableUse.Update or TableUse.Delete)) return false;
        // A table the open transaction holds the design lock of is its own: its later statements take no lock of it,
        // to read it or to write it, as ACE's take none (measured: a reader, and an INSERT, after a design change of
        // the table in the transaction).
        if (use != TableUse.Design && _transactionLocks.Contains(new(JetLockRegion.TableRead, tdefPage, true))) return true;
        bool write = use is not (TableUse.Read or TableUse.Design);
        if (use == TableUse.Update && channel.InTransaction) _updates = true;
        bool statement = channel.ScopeDepth > 0 && (!channel.InTransaction || use == TableUse.Read);
        bool callers = channel.ScopeDepth == 0 && use == TableUse.Read;
        if (!statement && !callers && !channel.InTransaction)
        {
            // Nothing owns a lock here, and none is taken; a design change of a table the connection has in use is
            // refused all the same, as ACE refuses it with no lock call (measured).
            if (use == TableUse.Design && InUseByThisConnection(tdefPage))
                throw new InvalidOperationException(JetUserRegistration.TableInUseMessage(name));
            return false;
        }
        List<HeldLock> owner = statement ? _statementLocks : callers ? [] : _transactionLocks;
        // Held already by the owner, or — for a statement — by its transaction, which outlasts it.
        bool Holds(JetLockRegion region, bool exclusive) =>
            owner.Contains(new(region, tdefPage, exclusive)) || statement && _transactionLocks.Contains(new(region, tdefPage, exclusive));

        int from = owner.Count;
        bool took = false;
        // A read outside every statement opens the table once, as a read-only recordset's open does, where a statement
        // opens a table it reads twice: its read byte is retried the one round of a recordset's (measured). A parent
        // row's child table is refused with its name empty (measured).
        JetLockPurpose purpose = JetLockPurpose.ForTable(callers ? TableUse.Write : use);
        string named = use == TableUse.Children ? "" : name;
        if (write && use != TableUse.Children) _openedForChildren.Remove(tdefPage);
        try
        {
            if (callers || !Holds(JetLockRegion.TableRead, use == TableUse.Design))
            {
                // A table the statement itself opened to read before changing its design is in use too: ACE's design
                // lock is always its first lock of the table, the single range, never an upgrade of a read byte
                // (measured), so there is none to take over one.
                if (use == TableUse.Design
                    && (InUseByThisConnection(tdefPage) || _statementLocks.Contains(new(JetLockRegion.TableRead, tdefPage, false))))
                    throw new InvalidOperationException(JetUserRegistration.TableInUseMessage(name));
                took |= user?.Lock(JetLockRegion.TableRead, tdefPage, use == TableUse.Design, purpose, named) == true;
                owner.Add(new(JetLockRegion.TableRead, tdefPage, use == TableUse.Design));
            }
            if (write && !Holds(JetLockRegion.TableWrite, exclusive: false))
            {
                user?.Lock(JetLockRegion.TableDenyWrite, tdefPage, exclusive: true, purpose, named);
                try
                {
                    took |= user?.Lock(JetLockRegion.TableWrite, tdefPage, exclusive: false, purpose, named) == true;
                    owner.Add(new(JetLockRegion.TableWrite, tdefPage, false));
                    if (use == TableUse.Children) _openedForChildren.Add(tdefPage);
                }
                finally { user?.Unlock(JetLockRegion.TableDenyWrite, tdefPage, exclusive: true); }
            }
        }
        catch
        {
            UnlockHeld(owner, from);
            throw;
        }

        if (took && channel.OthersCommitted() && !callers)
        {
            UnlockHeld(owner, from);
            throw channel.StaleRead(JetUserRegistration.TableInUseMessage(name));
        }

        if (callers) result = Hold(owner, started: true, channel.TransactionDepth, OpenResult.RecordsetClosedMessage);
        return true;
    }

    /// <summary>Lets go of the read byte <see cref="LockTable"/> took for a child row's lookup of its parent
    /// (<see cref="TableUse.Reference"/>).</summary>
    internal void UnlockReferencedTable(int tdefPage) => user!.Unlock(JetLockRegion.TableRead, tdefPage, exclusive: false);

    // The tables the open transaction opened for writing only to look for a parent row's children
    // (TableUse.Children), none of whose rows it has written since: they are open for writing and not written.
    private readonly HashSet<int> _openedForChildren = [];

    /// <summary>How many distinct tables the open transaction holds table-write locks on among its locks from position
    /// <paramref name="from"/> on — those a frame opened at that count has taken — to write their rows: not a child
    /// table opened only to look for a parent row's children, which ACE's statement does not count as written
    /// (measured: an <c>UPDATE</c> of a referenced key that finds no child rewrites no catalog page).</summary>
    internal int TablesWrittenSince(int from) =>
        _transactionLocks.Skip(from).Where(l => l.Region == JetLockRegion.TableWrite && !_openedForChildren.Contains(l.Page))
            .Select(l => l.Page).Distinct().Count();

    /// <summary>How many distinct tables the running statement and the open transaction hold table locks on: the
    /// tables a statement on its own has open.</summary>
    internal int TablesOpen => _transactionLocks.Concat(_statementLocks)
        .Where(l => l.Region is JetLockRegion.TableRead or JetLockRegion.TableWrite).Select(l => l.Page).Distinct().Count();

    /// <summary>The table locks the running statement has taken go to a result its caller reads after it returns
    /// (<see cref="PageChannel.HandBackResult"/>), which holds them until it is disposed; null with no table lock the
    /// statement owns (a transaction's are the transaction's).</summary>
    /// <remarks>The result holds them from its hand-back until the reading of its rows is disposed, as ACE's reader
    /// holds its table from <c>ExecuteReader</c> to its close, through the connection's later statements (measured).
    /// A result has no close of its own: one whose reading has not begun by the time the connection's next statement
    /// begins lets them go then (<see cref="StatementBegins"/>), and its rows are read, if ever, as a Core API read
    /// is, each enumeration under locks of its own. A rollback of a transaction it was opened in closes it
    /// (<see cref="RolledBack"/>), and the channel's close lets go of all of them
    /// (<see cref="ChannelClosing"/>).</remarks>
    internal OpenResult? HandBackStatementTables()
    {
        List<HeldLock> tables = [.. _statementLocks.Where(l => l.Region != JetLockRegion.WriteRead)];
        if (tables.Count == 0) return null;
        _statementLocks.RemoveAll(l => l.Region != JetLockRegion.WriteRead);
        return Hold(tables, started: false, channel.ScopeTransactionDepth, OpenResult.ClosedByRollbackMessage);
    }

    /// <summary>As a statement begins: lets go of the locks of every result whose reading never began
    /// (<see cref="HandBackStatementTables"/>).</summary>
    internal void StatementBegins()
    {
        OpenResult[] unread;
        lock (_heldTableLocks)
        {
            if (_heldTableLocks.Count == 0) return;
            unread = [.. _heldTableLocks.Where(h => !h.ReadingBegun)];
        }
        foreach (OpenResult held in unread) Release(held);
    }

    private OpenResult Hold(List<HeldLock> locks, bool started, int openedAtDepth, string closedMessage)
    {
        var held = new OpenResult(this, locks, started, openedAtDepth, closedMessage, followsRows: user is not null);
        lock (_heldTableLocks)
        {
            _heldTableLocks.Add(held);
            held.Held = true;
        }
        if (started) ReadingBegun();
        return held;
    }

    /// <summary>Lets go of <paramref name="held"/>'s locks, once: its table locks — the read byte and then the write
    /// byte a transaction left it (<see cref="TransactionEnded"/>), as ACE's reader lets them go at its close — and the
    /// long-value locks of the row it is on (<see cref="KeepForRow"/>).</summary>
    internal void Release(OpenResult held)
    {
        int[]? row;
        lock (_heldTableLocks)
        {
            if (!_heldTableLocks.Remove(held)) return;
            held.Held = false;
            row = held.TakeRowLocks();
        }
        UnlockHeld(held.Locks, 0);
        UnlockRow(row);
    }

    /// <summary>The shared byte this connection has just taken on <paramref name="page"/>, the first page of a chained
    /// long value read for a row of <paramref name="result"/>, is the result's while its reading stays on that row: let
    /// go as the reading moves to its next row (<see cref="NextRow"/>) or the result lets go of everything
    /// (<see cref="Release"/>), as ACE's reader and its recordsets hold it while they stay on the row (measured,
    /// locking.md §4). False when the result holds its locks no longer, and the byte is the caller's to let go.</summary>
    internal bool KeepForRow(OpenResult result, int page)
    {
        lock (_heldTableLocks)
        {
            if (!result.Held) return false;
            result.KeepRowLock(page);
            return true;
        }
    }

    /// <summary>The reading of <paramref name="result"/> moves to its next row: lets go of the long-value locks of the
    /// row it was on (<see cref="KeepForRow"/>).</summary>
    /// <exception cref="InvalidOperationException">A rollback closed the result (<see cref="RolledBack"/>).</exception>
    internal void NextRow(OpenResult result)
    {
        int[]? row;
        lock (_heldTableLocks)
        {
            if (result.Closed) throw new InvalidOperationException(result.ClosedMessage);
            row = result.TakeRowLocks(moved: true);
        }
        UnlockRow(row);
    }

    // A row's long-value bytes go with the connection's waiting batch, as ACE's reader lets them go about 0.5 s
    // after it moves to its next row or is closed (measured, locking.md §4).
    private void UnlockRow(int[]? pages)
    {
        if (pages is null) return;
        for (int i = pages.Length - 1; i >= 0; i--) channel.UnlockLater(new(JetLockRegion.WriteRead, pages[i], false));
    }

    /// <summary>As the channel's statement ends — its outermost scope: lets go of the locks the statement owns. Its
    /// table locks go now, as ACE's go as the statement returns; its long-value locks — the shared byte it read a
    /// chain under, a writer's lock on the old chain's first page — with the connection's waiting batch, as ACE lets
    /// them go about 500 ms after the statement or at what writes that batch sooner, inside a transaction too
    /// (measured, locking.md §5; <see cref="PageChannel.UnlockLater"/>) — not with <paramref name="later"/> false: a
    /// design change on its own, which ACE writes inside the statement, the long-value byte it took let go right
    /// after its batch (measured).</summary>
    internal void StatementEnded(bool later)
    {
        for (int i = _statementLocks.Count - 1; i >= 0; i--)
        {
            HeldLock held = _statementLocks[i];
            _statementLocks.RemoveAt(i);
            if (later && held.Region == JetLockRegion.WriteRead) channel.UnlockLater(held);
            else user?.Unlock(held.Region, held.Page, held.Exclusive);
        }
    }

    /// <summary>As the open transaction ends, committed or rolled back: lets go of its table and referenced-key locks,
    /// as ACE's go at <c>COMMIT</c> (locking.md §5) — but for the write byte of a table a result of the connection
    /// still holds the read byte of, which stays with that result and goes after its read byte as the result lets go:
    /// ACE keeps a table a transaction wrote open for writing until the reader of it is closed, after a
    /// <c>COMMIT</c> and after the <c>ROLLBACK</c> of a transaction begun with the reader open alike
    /// (measured).</summary>
    /// <param name="keysLater">The referenced keys' bytes go with the connection's waiting batch
    /// (<see cref="PageChannel.UnlockLater"/>) rather than now: those of a statement on its own whose batch waits to be
    /// written, and those of an <c>UPDATE</c> on its own that failed, as ACE lets them go (measured, locking.md
    /// §5).</param>
    internal void TransactionEnded(bool keysLater = false)
    {
        _updates = false;
        lock (_heldTableLocks)
        {
            foreach (HeldLock written in _transactionLocks)
            {
                if (written.Region != JetLockRegion.TableWrite) continue;
                foreach (OpenResult result in _heldTableLocks)
                {
                    int read = result.Locks.IndexOf(new(JetLockRegion.TableRead, written.Page, false));
                    if (read < 0 || result.Locks.Contains(written)) continue;
                    user?.Lock(JetLockRegion.TableWrite, written.Page, exclusive: false, JetLockPurpose.Table);   // joined
                    result.Locks.Insert(read, written);   // let go after the read byte (UnlockHeld)
                }
            }
            // A result handed back inside the transaction that outlives it is inside no transaction any more.
            foreach (OpenResult result in _heldTableLocks)
                if (result.OpenedAtDepth > 0) result.OpenedAtDepth = 0;
        }
        // The referenced keys' bytes first, the newest first, then the table locks: ACE's COMMIT lets go of its shared
        // page bytes after the pages it wrote and before any table lock (measured).
        for (int i = _transactionLocks.Count - 1; i >= 0; i--)
        {
            (JetLockRegion region, int page, bool exclusive) = _transactionLocks[i];
            if (region != JetLockRegion.WriteRead) continue;
            _transactionLocks.RemoveAt(i);
            if (keysLater) channel.UnlockLater(new(region, page, exclusive));
            else user?.Unlock(region, page, exclusive);
        }
        UnlockHeld(_transactionLocks, 0);
        _openedForChildren.Clear();
    }

    // Whether the open transaction has opened a table as an UPDATE's target (Updates).
    private bool _updates;

    /// <summary>Whether the open transaction has opened a table as an <c>UPDATE</c>'s target: the statement on its own
    /// whose transaction it is, is an <c>UPDATE</c>.</summary>
    internal bool Updates => _updates;

    /// <summary>The transaction's frame at <paramref name="depth"/> — 1 the transaction itself — has been rolled back,
    /// with every frame inside it: each result handed back inside it is closed, its locks let go, and its reading fails
    /// from then on (<see cref="NextRow"/>), as ACE's <c>ROLLBACK</c> closes the readers opened inside the transaction
    /// it rolls back — their table bytes go at the rollback and their next <c>Read</c> fails — and leaves one opened
    /// before it began, or in an enclosing transaction, open (measured).</summary>
    internal void RolledBack(int depth)
    {
        OpenResult[] inside;
        lock (_heldTableLocks)
        {
            if (_heldTableLocks.Count == 0) return;
            inside = [.. _heldTableLocks.Where(r => r.OpenedAtDepth >= depth)];
            foreach (OpenResult result in inside) result.Close();
        }
        foreach (OpenResult result in inside) Release(result);
    }

    /// <summary>The transaction's frame at <paramref name="depth"/> has been released into the one around it: a
    /// result handed back inside it is from now on one opened in that one.</summary>
    internal void FrameReleased(int depth)
    {
        lock (_heldTableLocks)
            foreach (OpenResult result in _heldTableLocks)
                if (result.OpenedAtDepth >= depth) result.OpenedAtDepth = depth - 1;
    }

    /// <summary>As the channel closes: lets go of every lock its transaction, its statement and its results
    /// hold.</summary>
    internal void ChannelClosing()
    {
        UnlockHeld(_transactionLocks, 0);
        UnlockHeld(_statementLocks, 0);
        OpenResult[] held;
        lock (_heldTableLocks) held = [.. _heldTableLocks];
        foreach (OpenResult owner in held) Release(owner);
    }

    /// <summary>Whether this connection itself has the table whose definition is on <paramref name="tdefPage"/> in use,
    /// which refuses its own design change of the table at once, with 3211 and no retries, as ACE refuses it
    /// (measured, locking.md §4): a result of its own still open on the table, or one read or enumeration of it; or its
    /// open transaction, having written the table in an earlier statement — one that matched no row, failed or was
    /// rolled back in a nested transaction included. Not a table the transaction only read, nor one it created or
    /// changed the design of (it then holds the design lock, and is not asked here).</summary>
    private bool InUseByThisConnection(int tdefPage)
    {
        // The innermost frame is the statement's own (a lone statement's transaction, or its savepoint in an explicit
        // one): what the transaction held when it opened, earlier statements took. A design change made through the
        // Core API inside its caller's transaction has no frame of its own, and everything the transaction holds is
        // from before it — as DAO's design change after its workspace's transaction wrote the table is refused
        // (measured: BeginTrans, AddNew and Update, the recordset closed, then a TableDef change: 3211).
        int earlier = channel.ScopeDepth > 0 && channel.TransactionDepth > channel.ScopeTransactionDepth
            ? channel.StatementFrameTableLocks : _transactionLocks.Count;
        for (int i = 0; i < earlier && i < _transactionLocks.Count; i++)
            if (_transactionLocks[i] == new HeldLock(JetLockRegion.TableWrite, tdefPage, false)) return true;
        return ResultReading(tdefPage, begun: false) is not null;
    }

    /// <summary>A result of this connection that holds the read lock of the table whose definition is on
    /// <paramref name="tdefPage"/> — a statement's handed-back result, or one read or enumeration of the table outside
    /// every statement — or null when none does. With <paramref name="begun"/>, only one whose reading has begun: such
    /// a result covers the reads made under it, each key sought and each row fetched for its rows, which take nothing
    /// of their own while it holds the lock (<see cref="OpenResult.Held"/>, <see cref="Table.LockForRead"/>). Another
    /// user sees the table's read byte held from the result's first read to its disposal.</summary>
    internal OpenResult? ResultReading(int tdefPage, bool begun)
    {
        lock (_heldTableLocks)
        {
            foreach (OpenResult held in _heldTableLocks)
                if ((!begun || held.ReadingBegun) && held.Locks.Contains(new(JetLockRegion.TableRead, tdefPage, false)))
                    return held;
            return null;
        }
    }

    // Counts the readings begun of this connection's results (ReadingsBegun).
    private int _readingsBegun;

    /// <summary>Moves each time a result of this connection becomes one whose reading has begun
    /// (<see cref="ResultReading"/>): handed out so, or as a reading of it begins. A table that found no such result
    /// covering its reads has none to find until this has moved (<see cref="Table.LockForRead"/>).</summary>
    internal int ReadingsBegun => Volatile.Read(ref _readingsBegun);

    /// <summary>A reading of a result of this connection has begun (<see cref="ReadingsBegun"/>).</summary>
    internal void ReadingBegun() => Interlocked.Increment(ref _readingsBegun);

    /// <summary>Runs <paramref name="read"/>, the read of a chained long value whose first page is
    /// <paramref name="firstPage"/>, under this user's shared byte on that page, as ACE reads one (locking.md §4): a
    /// writer holding the page refuses it, retried one round as ACE retries it. Only the first page of a chain is
    /// locked, and no page of a value stored on a single page or in its row — ACE locks none of those
    /// (measured).</summary>
    /// <param name="firstPage">The chain's first page.</param>
    /// <param name="cover">The result whose row the value is read for, outside every statement — the connection's
    /// result being read, or the read or enumeration of the table itself (<see cref="Table.LockForRead"/>); null with
    /// none.</param>
    /// <param name="read">The read.</param>
    /// <exception cref="InvalidOperationException">The byte was refused: ACE's 3624. After one round of retries for a
    /// value a statement reads, and for one read through the Core API, as a recordset's field read is refused; for a
    /// row of a statement's result read after the statement returned, after three rounds for its first row and two for
    /// a later one, as ACE's reader makes one round as it opens on its first row and two as it fetches a row
    /// (measured, locking.md §4). The row is not read: it carries its values, and has none for that
    /// column.</exception>
    /// <remarks>
    /// <para>Held for the statement — the outermost <see cref="PageChannel.ReadConsistent{T}"/> or
    /// <see cref="PageChannel.WriteExclusive{T}"/> scope — inside an explicit transaction too, since ACE lets it go after
    /// the statement there as outside one; one newly taken after another user's slot has moved since the scope looked
    /// throws <see cref="StaleReadException"/>, with the lock let go, as <see cref="LockTable"/> does: what the statement
    /// read may be older than the file. A read outside every scope — a query's rows read after the statement returned, a
    /// Core API read or enumeration — holds it while its <paramref name="cover"/> stays on the row
    /// (<see cref="KeepForRow"/>), and with nothing covering it for the read alone; a lock newly taken there drops the
    /// cache if another user has committed, so the chain is read as the file has it.</para>
    /// <para>Only a registered user, read-only included, as ACE's read-only user takes it too; a page this connection
    /// holds already, a write lock included, is joined (<see cref="JetUserRegistration.Lock"/>).</para>
    /// </remarks>
    internal T ReadLongValue<T>(int firstPage, OpenResult? cover, Func<T> read)
    {
        JetLockPurpose purpose = channel.ScopeDepth > 0 || cover is not { OfStatement: true } ? JetLockPurpose.LongValueRead
            : cover.OnFirstRow ? JetLockPurpose.LongValueFirstRow : JetLockPurpose.LongValueLaterRow;
        LockPage(firstPage, purpose, out bool alone);
        if (!alone || cover is not null && KeepForRow(cover, firstPage)) return read();
        try { return read(); }
        finally { UnlockPage(firstPage, exclusive: false); }
    }

    /// <summary>Lets go of a page lock <see cref="LockPage"/> left to its caller: the shared byte, or a writer's
    /// exclusive lock and then the shared byte under it.</summary>
    /// <remarks>A writer's goes with the connection's waiting batch (<see cref="PageChannel.UnlockLater"/>), as the
    /// lock a recordset's Memo assignment took goes with the deferred write after its <c>Update</c> (measured,
    /// locking.md §3).</remarks>
    internal void UnlockPage(int page, bool exclusive)
    {
        if (!exclusive)
        {
            user!.Unlock(JetLockRegion.WriteRead, page, exclusive: false);
            return;
        }
        channel.UnlockLater(new(JetLockRegion.WriteRead, page, true));
        channel.UnlockLater(new(JetLockRegion.WriteRead, page, false));
    }

    /// <summary>Takes this user's lock on <paramref name="page"/> in the page write/read region for something other
    /// than writing it (locking.md §4): on the first page of a chained long value, the shared byte to read it
    /// (<see cref="ReadLongValue{T}"/>), and for an <c>UPDATE</c> that replaces it or a <c>DELETE</c> that removes it
    /// the shared byte and then the exclusive lock on top of it — ACE's upgrade — as ACE's writer locks the old chain's
    /// first page before it gives the chain back (measured); on a page of the parent's index a child row's seek of the
    /// key it references goes down, root to leaf, the shared byte for the check, as ACE's <c>INSERT</c> and
    /// foreign-key <c>UPDATE</c> take it on each (measured). A refusal ends as <see cref="JetLockPurpose"/> says for the purpose: 3624 for a
    /// read, a referenced key and the shared byte of a replacement, 3202 for a replacement's upgrade; a
    /// removal refused either lock returns false — the caller deletes the row and
    /// leaves the chain allocated, as ACE does (measured). A writer refused
    /// its upgrade keeps the shared byte as it keeps the locks of the pages it wrote, as ACE's does.</summary>
    /// <param name="page">The chain's first page, or a page of the parent's index on the way to the referenced key.</param>
    /// <param name="purpose">What the page is locked for.</param>
    /// <param name="alone">True when the lock belongs to no statement or transaction — a long-value read or write
    /// outside every statement — and the caller lets it go (<see cref="UnlockPage"/>) once it has read the chain, or
    /// given it back.</param>
    /// <returns>False for a removal refused; true otherwise, a page no lock is taken on included (no registered user, a
    /// read-only writer, a write or a referenced key outside every transaction).</returns>
    /// <remarks>
    /// <para>A long-value lock is held for the statement — the outermost scope — inside an explicit transaction too:
    /// ACE lets go of the read byte after the statement there as outside one, and of the writer's lock within 1.5 s of
    /// the statement, where the data page it wrote is held to <c>COMMIT</c> (measured). Outside every statement — a Core
    /// API read or write, a result's row — it is left to the caller (<paramref name="alone"/>), which holds a read's
    /// while its reading stays on the row (<see cref="ReadLongValue{T}"/>) and a write's for that write alone, never to
    /// the end of the transaction: another
    /// connection reading the value meanwhile reads the committed chain, as it does beside ACE's transaction once ACE has
    /// let go.</para>
    /// <para>A referenced key's byte is the transaction's, held as the pages it writes are — to the end of an explicit
    /// transaction, to the statement's for one on its own — as ACE holds it with the statement's page locks, to
    /// <c>COMMIT</c> or <c>ROLLBACK</c> (measured): another user's <c>DELETE</c> or <c>INSERT</c> of a parent row,
    /// which locks those pages exclusively on its own way down, is refused meanwhile. Taken once per page in a
    /// transaction, whether the key is then found or not; the rollback of a nested transaction, and of a statement that
    /// failed after its check — or at it, the parent missing — does not let it go, as ACE's does not (measured: the
    /// pages such a statement wrote are let go, the bytes kept to the outer transaction's end).</para>
    /// <para>One newly taken after another user's slot has moved since the scope looked throws
    /// <see cref="StaleReadException"/>, with the lock let go, as <see cref="LockTable"/> does: what the statement, or
    /// the Core API's writer, read may be older than the file. A read lock newly taken outside every scope drops the
    /// cache if another user has committed, so the chain is read as the file has it.</para>
    /// <para>Only a registered user; a read-only one takes the read lock, as ACE's read-only user takes it too.</para>
    /// </remarks>
    internal bool LockPage(int page, JetLockPurpose purpose, out bool alone)
    {
        alone = false;
        bool exclusive = purpose == JetLockPurpose.LongValueReplace || purpose == JetLockPurpose.LongValueRemove;
        // A referenced key's byte, and that of an index node a write goes down through, are the transaction's: held as
        // the pages it writes are, taken once per page in it.
        bool referenced = purpose == JetLockPurpose.ReferencedKey || purpose == JetLockPurpose.IndexNode;
        if (user is not { } registered || page <= 0 || page >= channel.PageCount || exclusive && readOnly) return true;
        bool statement = channel.ScopeDepth > 0;
        if (purpose == JetLockPurpose.ReferencedKey && channel.InTransaction) channel.ReferencedKeyLocked();
        if (referenced ? !channel.InTransaction || _transactionLocks.Contains(new(JetLockRegion.WriteRead, page, false))
            : !statement && exclusive && !channel.InTransaction)
            return true;   // a write or a referenced key outside every transaction, or a key's page held already

        bool Take(bool exclusively, JetLockPurpose terms) =>
            channel.LockPageThenLook(registered, page, exclusively, terms, comparePage: false,
                refuseStale: statement || exclusive || referenced,
                exclusively ? JetUserRegistration.CouldNotSaveMessage : JetUserRegistration.CouldNotReadMessage) is not null;

        if (!exclusive)
        {
            if (!Take(exclusively: false, purpose)) return false;
        }
        else
        {
            if (!Take(exclusively: false,
                    purpose == JetLockPurpose.LongValueReplace ? JetLockPurpose.LongValueRead : JetLockPurpose.LongValueRemoveRead))
                return false;
            if (statement) _statementLocks.Add(new(JetLockRegion.WriteRead, page, false));
            bool upgraded = false;
            try { upgraded = Take(exclusively: true, purpose); }
            finally
            {
                if (!upgraded && !statement) registered.Unlock(JetLockRegion.WriteRead, page, exclusive: false);
            }
            if (!upgraded) return false;
        }

        if (referenced) _transactionLocks.Add(new(JetLockRegion.WriteRead, page, false));
        else if (statement) _statementLocks.Add(new(JetLockRegion.WriteRead, page, exclusive));
        else alone = true;
        return true;
    }

    /// <summary>Lets go of the locks in <paramref name="held"/> from position <paramref name="from"/> on, the
    /// newest first.</summary>
    private void UnlockHeld(List<HeldLock> held, int from)
    {
        for (int i = held.Count - 1; i >= from; i--)
        {
            (JetLockRegion region, int page, bool exclusive) = held[i];
            held.RemoveAt(i);
            user?.Unlock(region, page, exclusive);
        }
    }
}

/// <summary>What a statement does with a table, which decides the table locks it takes
/// (<see cref="PageChannel.LockTable"/>).</summary>
internal enum TableUse
{
    /// <summary>Reads its rows.</summary>
    Read,
    /// <summary>Looks up in it the key a child row of another table references (<see cref="PageChannel.CheckReference"/>):
    /// its read byte for the lookup alone.</summary>
    Reference,
    /// <summary>Writes its rows as an updatable recordset opened on it does: a write through the Core API
    /// (<see cref="Table"/>'s own writes), which is such a recordset opened for the write — <c>AddNew</c>, <c>Edit</c>
    /// or <c>Delete</c>, and <c>Update</c> — and closed after it (measured: DAO's table-type recordset).</summary>
    Write,
    /// <summary>Looks in it for the rows that reference a row of a relationship's parent a statement deletes or
    /// re-keys (<see cref="Table.BeginChildSearch"/>), and writes those a cascade reaches: opened for writing as ACE
    /// opens each child table to look, with or without a row then found or written (measured).</summary>
    Children,
    /// <summary>Writes its rows as an <c>INSERT</c>'s target (<see cref="JetDatabase.BeginInsert"/>), and as
    /// <c>CREATE TABLE</c> writes the catalog's complex-column table: opened once, for writing (measured).</summary>
    Insert,
    /// <summary>Writes its rows as an <c>UPDATE</c>'s target (<see cref="Table.BeginUpdate"/>).</summary>
    Update,
    /// <summary>Writes its rows as a <c>DELETE</c>'s target (<see cref="Table.BeginDelete"/>).</summary>
    Delete,
    /// <summary>Changes its design, creates it or drops it.</summary>
    Design,
}

/// <summary>A result whose rows are read after it is handed back: a statement's result, from its hand-back
/// (<see cref="JetDatabase.HandBackResult"/>) until its caller's reading of it ends, or one read or enumeration of a table
/// outside every statement (<see cref="ConnectionLocks.LockTable"/>). Its caller reports as the reading begins
/// (<see cref="BeginReading"/>) and as it ends (<see cref="Dispose"/>); so does the channel's close.</summary>
/// <remarks>What the connection keeps for it is the table locks its statement or read took, held until it is disposed
/// (<see cref="ConnectionLocks.HandBackStatementTables"/>), the write byte a transaction that ended meanwhile left it
/// (<see cref="ConnectionLocks.TransactionEnded"/>), and the long-value locks of the row its reading is on
/// (<see cref="ConnectionLocks.KeepForRow"/>).
/// <para>What it is in ACE's terms (measured, locking.md §4): a statement's result is an OLE DB reader, open from
/// <c>ExecuteReader</c> to its close, and a row read from it is the reader's <c>Read</c> and the fetch of its columns
/// together, since the row carries its values; a read or enumeration of a table outside every statement is a read-only
/// recordset opened for it and closed as it ends.</para></remarks>
internal sealed class OpenResult : IDisposable
{
    /// <summary>What a reading of a statement's result closed by a rollback fails with: ACE's OLE DB reader, opened
    /// inside a transaction since rolled back, fails its next <c>Read</c> with <c>E_UNEXPECTED</c> and this text
    /// (measured).</summary>
    internal const string ClosedByRollbackMessage = "Catastrophic failure";

    /// <summary>What an enumeration of a table begun outside every statement, inside a transaction since rolled back,
    /// fails its next row with: ACE's error 3420, a DAO recordset's opened inside a workspace's transaction and moved
    /// after its <c>Rollback</c> (measured: a read-only and an updatable table-type recordset; one opened before
    /// <c>BeginTrans</c> moves on).</summary>
    internal const string RecordsetClosedMessage = "Object invalid or no longer set.";

    private readonly ConnectionLocks _owner;

    internal OpenResult(ConnectionLocks owner, List<HeldLock> locks, bool started, int openedAtDepth, string closedMessage,
        bool followsRows)
    {
        _owner = owner;
        Locks = locks;
        _started = started;
        OfStatement = !started;
        OpenedAtDepth = openedAtDepth;
        ClosedMessage = closedMessage;
        FollowsRows = followsRows;
        _attention = followsRows && OfStatement;   // its first two moves are counted (OnFirstRow)
    }

    /// <summary>What its reading fails with once a rollback has closed it (<see cref="Closed"/>).</summary>
    internal string ClosedMessage { get; }

    /// <summary>Whether it is a statement's result, handed back, rather than a read of a table made outside every
    /// statement.</summary>
    internal bool OfStatement { get; }

    /// <summary>Whether its reading is followed from row to row (<see cref="NextRow"/>): a registered user's, which
    /// holds a row's long-value locks while the reading stays on the row and whose readers a rollback closes, as ACE's
    /// (measured, locking.md §4). A channel that is no Jet user has neither lock to follow a row for.</summary>
    internal bool FollowsRows { get; }

    /// <summary>Whether the reading of a statement's result has not moved past its first row.</summary>
    internal bool OnFirstRow => _moves < 2;

    private volatile bool _started;
    private volatile bool _held;
    // Whether the reading's move to its next row has something to do: a move to count (OnFirstRow), long-value locks of
    // the row it is on to let go, or a rollback's close to report (NextRow). The one thing a row read under a followed
    // result looks at.
    private volatile bool _attention;
    private bool _closed;
    private int _moves;
    private List<int>? _rowLocks;

    internal List<HeldLock> Locks { get; }

    /// <summary>How many frames the connection's transaction had open as the statement that handed the result back
    /// began — 0 with none — which is the frames it was opened inside (<see cref="ConnectionLocks.RolledBack"/>).
    /// Under the owner's gate.</summary>
    internal int OpenedAtDepth { get; set; }

    /// <summary>Whether a rollback closed it (<see cref="ConnectionLocks.RolledBack"/>). Under the owner's gate.</summary>
    internal bool Closed => _closed;

    internal void Close()
    {
        _closed = true;
        _attention = true;
    }

    internal void KeepRowLock(int page)
    {
        (_rowLocks ??= []).Add(page);
        _attention = true;
    }

    internal int[]? TakeRowLocks(bool moved = false)
    {
        if (moved && _moves < 2) _moves++;
        _attention = _closed || FollowsRows && OfStatement && _moves < 2;
        if (_rowLocks is not { Count: > 0 } pages) return null;
        int[] taken = [.. pages];
        pages.Clear();
        return taken;
    }

    /// <summary>The reading moves to its next row: the long-value locks of the row it was on go, and a result a
    /// rollback closed fails (<see cref="ConnectionLocks.NextRow"/>). One field read for a row with neither.</summary>
    internal void NextRow()
    {
        if (_attention) _owner.NextRow(this);
    }

    /// <summary>The rows of this result as its caller reads them: each enumeration begun reports to it as it begins
    /// and as it is disposed (<see cref="BeginReading"/>, <see cref="Dispose"/>), and — where its reading is followed
    /// (<see cref="FollowsRows"/>) — as it moves to each row (<see cref="NextRow"/>).</summary>
    internal IEnumerable<object?[]> Rows(IEnumerable<object?[]> rows) => new ResultRows(rows, this);

    private sealed class ResultRows(IEnumerable<object?[]> rows, OpenResult result) : IEnumerable<object?[]>
    {
        public IEnumerator<object?[]> GetEnumerator()
        {
            result.BeginReading();
            return new Reading(rows.GetEnumerator(), result, result.FollowsRows ? result : null);
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        private sealed class Reading(IEnumerator<object?[]> rows, OpenResult result, OpenResult? followed) : IEnumerator<object?[]>
        {
            public object?[] Current => rows.Current;
            object System.Collections.IEnumerator.Current => rows.Current;

            public bool MoveNext()
            {
                followed?.NextRow();
                return rows.MoveNext();
            }

            public void Reset() => rows.Reset();

            private bool _disposed;

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                try { rows.Dispose(); }
                finally { result.Dispose(); }
            }
        }
    }

    /// <summary>Whether the connection holds its locks now: from the moment it is handed out until it is let go
    /// (<see cref="ConnectionLocks.Release"/>). While it does, and its reading has begun, it covers the reads made under
    /// it (<see cref="ConnectionLocks.ResultReading"/>).</summary>
    internal bool Held { get => _held; set => _held = value; }

    /// <summary>Whether the caller's reading of it has begun.</summary>
    internal bool ReadingBegun => _started;

    // How many readings of it have begun and not ended: its rows can be enumerated more than once, the enumerations
    // interleaved, and it covers the reads of each until the last has ended.
    private int _readings;

    /// <summary>The caller begins a reading of it — each enumeration of its rows is one: what is kept for it is then
    /// kept until every reading begun has been disposed.</summary>
    internal void BeginReading()
    {
        Interlocked.Increment(ref _readings);
        _started = true;
        _owner.ReadingBegun();
    }

    /// <summary>A reading of it has ended — or it is let go unread; the last to end lets go of what is kept for
    /// it.</summary>
    public void Dispose()
    {
        if (Interlocked.Decrement(ref _readings) <= 0) _owner.Release(this);
    }
}
