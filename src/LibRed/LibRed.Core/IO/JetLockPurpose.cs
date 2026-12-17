using System.Diagnostics;

namespace LibRed.IO;

/// <summary>What a lock is taken for, which decides how long ACE retries it when refused and what the refusal ends in
/// (<see cref="JetUserRegistration.Lock"/>; locking.md §4): its terms — how many attempts, and ACE's error or no
/// exception at all. A page lock's purpose carries its terms, for the one lock it is the purpose of. A table lock's is
/// the statement's use of the table (<see cref="ForTable"/>), whose terms are those of the lock it takes in each region
/// (<see cref="Terms"/>). A lock no caller takes for a purpose has no terms.</summary>
internal sealed class JetLockPurpose
{
    // ACE's retry of a refused lock: 21 attempts in all, about 108 ms apart (measured, locking.md §4.1) — a long-value
    // read's too, each read of the value making one such round (measured: a DAO field read, a predicate's read).
    // A table's read byte refused — another user changing its design — is retried two rounds, about 4.4 s, when the
    // statement opens the table for reading (a SELECT, an UPDATE, a DELETE), and one when it opens it for writing (an
    // INSERT) (measured: 42 attempts and 21).
    private const int LockAttempts = JetEngineSettings.LockRetry + 1;
    private const int TableReadAttempts = 2 * LockAttempts;

    /// <summary>A page about to be written: region 2, exclusive; refused with 3218.</summary>
    public static readonly JetLockPurpose PageWrite =
        new(exclusive: true, LockAttempts, static _ => JetUserRegistration.CurrentlyLockedMessage);

    /// <summary>The locks of a table opened as a recordset opens it (<see cref="TableUse.Write"/>) — its read byte
    /// refused with 3008, its deny-write lock with 3009 and its table-write byte with 3008, each naming the table, after
    /// one round of retries (measured: DAO's <c>OpenRecordset</c>) — and a design change's exclusive lock in the
    /// table-read region (<see cref="TableUse.Design"/>): refused with 3211 naming the table after one round.</summary>
    public static readonly JetLockPurpose Table = new(TableUse.Write);

    /// <summary>The locks of a relationship's child table opened for writing as a parent row's children are looked for
    /// (<see cref="TableUse.Children"/>): refused after one round of retries with 3008 for the read byte and the
    /// table-write byte and 3009 for the deny-write lock, the table's name empty in each — which is the caller's to
    /// pass (measured).</summary>
    public static readonly JetLockPurpose TableChildren = new(TableUse.Children);

    /// <summary>The deny-write lock (region 6) and the table-write byte (region 5) of an <c>INSERT</c>'s target: refused
    /// after one round of retries with 3211 for region 6 and 3008 for region 5, naming the table (measured).</summary>
    /// <remarks>Its read byte is a table opened for writing's (<see cref="Table"/>).</remarks>
    public static readonly JetLockPurpose TableInsert = new(TableUse.Insert);

    /// <summary>The deny-write lock and the table-write byte of an <c>UPDATE</c>'s target: refused after one round of
    /// retries with 3073, <i>"Operation must use an updateable query."</i> (measured).</summary>
    /// <remarks>Its read byte is a table opened for writing's (<see cref="Table"/>).</remarks>
    public static readonly JetLockPurpose TableUpdate = new(TableUse.Update);

    /// <summary>The deny-write lock and the table-write byte of a <c>DELETE</c>'s target: refused after one round of
    /// retries with 3086, <i>"Could not delete from specified tables."</i> (measured).</summary>
    /// <remarks>Its read byte is a table opened for writing's (<see cref="Table"/>).</remarks>
    public static readonly JetLockPurpose TableDelete = new(TableUse.Delete);

    /// <summary>The read byte of a table a statement opens for reading — a query's, an <c>UPDATE</c>'s or a
    /// <c>DELETE</c>'s tables, which ACE opens twice: region 4, shared; refused with 3008 naming the table after two
    /// rounds of retries. A read outside every statement opens its table once, as a recordset's open does, and takes
    /// the byte on a recordset's terms (<see cref="Table"/>).</summary>
    public static readonly JetLockPurpose TableRead = new(TableUse.Read);

    /// <summary>The read byte of a table a child row's check looks its parent up in: region 4, shared; refused with
    /// 3008 after one round of retries — the name in it empty, which is the caller's to pass (measured).</summary>
    public static readonly JetLockPurpose TableReference = new(TableUse.Reference);

    /// <summary>A chained long value read inside a statement — a value the statement itself reads, and the read an
    /// <c>UPDATE</c> makes of the value it replaces: region 2, the shared byte on the chain's first page; refused with
    /// 3624 after one round of retries (measured).</summary>
    public static readonly JetLockPurpose LongValueRead =
        new(exclusive: false, LockAttempts, static _ => JetUserRegistration.CouldNotReadMessage);

    /// <summary>A chained long value a write reads only to key an index entry that holds it — an <c>UPDATE</c> setting
    /// another column of the index, a <c>DELETE</c> of the row: the same byte; refused with 3709 after one round of
    /// retries (measured).</summary>
    public static readonly JetLockPurpose LongValueKey =
        new(exclusive: false, LockAttempts, static _ => JetUserRegistration.SearchKeyNotFoundMessage);

    /// <summary>A chained long value read for the first row of a statement's result, read after the statement
    /// returned: the same byte; refused with 3624 after three rounds of retries, back to back — the one ACE's reader
    /// makes as it opens on its first row and the two of the row's fetch (measured: 63 attempts, about 6.6 s).</summary>
    public static readonly JetLockPurpose LongValueFirstRow =
        new(exclusive: false, 3 * LockAttempts, static _ => JetUserRegistration.CouldNotReadMessage);

    /// <summary>A chained long value read for a later row of a statement's result: the same byte; refused with 3624
    /// after the two rounds of the row's fetch (measured: 42 attempts, about 4.4 s).</summary>
    public static readonly JetLockPurpose LongValueLaterRow =
        new(exclusive: false, 2 * LockAttempts, static _ => JetUserRegistration.CouldNotReadMessage);

    /// <summary>The page of a single-page long value that the cached image of it does not have, read again for a row of a
    /// statement's result: region 2, the shared byte; refused after one round of retries, nothing is raised and the page
    /// is read from the file without it (measured: an <c>UPDATE</c>'s and a <c>WHERE</c>'s read fail there with 3624,
    /// <see cref="LongValueRead"/>).</summary>
    public static readonly JetLockPurpose LongValueAgain = new(exclusive: false, LockAttempts, refusal: null);

    /// <summary>A chained long value an <c>UPDATE</c> replaces: region 2, exclusive on the old chain's first page, on
    /// top of the shared byte its read took (<see cref="LongValueRead"/>); refused with 3202 after one round
    /// (measured).</summary>
    public static readonly JetLockPurpose LongValueReplace =
        new(exclusive: true, LockAttempts, static _ => JetUserRegistration.CouldNotSaveMessage);

    /// <summary>A chained long value a <c>DELETE</c> removes: region 2, the shared byte on the chain's first page and
    /// then (<see cref="LongValueRemove"/>) the exclusive lock on top of it; refused after one round, the row is
    /// deleted without it and the chain is left where it is (measured).</summary>
    public static readonly JetLockPurpose LongValueRemoveRead = new(exclusive: false, LockAttempts, refusal: null);

    /// <inheritdoc cref="LongValueRemoveRead"/>
    public static readonly JetLockPurpose LongValueRemove = new(exclusive: true, LockAttempts, refusal: null);

    /// <summary>The key a foreign key references, sought for a child row's check: region 2, the shared byte on each
    /// page of the parent's index the seek goes down; refused with 3624 after one round of retries (measured, the root
    /// and the leaf).</summary>
    public static readonly JetLockPurpose ReferencedKey =
        new(exclusive: false, LockAttempts, static _ => JetUserRegistration.CouldNotReadMessage);

    /// <summary>A page of an index between its root and a leaf, gone through on the way down to an entry a statement
    /// adds, removes or writes again: region 2, the shared byte — the root and the leaf are locked exclusively, as a
    /// page written is (<see cref="PageWrite"/>), and a node the statement then changes takes the exclusive lock on top
    /// of the byte; refused with 3624 after one round of retries (measured: an <c>INSERT</c> and a <c>DELETE</c> beside
    /// another user's lock on a node of a four-level index).</summary>
    public static readonly JetLockPurpose IndexNode =
        new(exclusive: false, LockAttempts, static _ => JetUserRegistration.CouldNotReadMessage);

    /// <summary>A catalog definition page a statement or a close writes though no byte of it changes
    /// (<see cref="IO.CatalogRewrite"/>): region 2, exclusive; tried once, and refused, the page is left out and
    /// nothing is raised, as ACE's statement goes on without it at once (measured).</summary>
    public static readonly JetLockPurpose CatalogRewrite = new(exclusive: true, 1, refusal: null);

    /// <summary>A table's definition page a statement only counts on — a <c>DELETE</c>'s, an <c>UPDATE</c>'s and the
    /// <c>INSERT</c> into a table with no AutoNumber's row and index counts: region 2, exclusive; tried once, and
    /// refused, the counts are left as the file has them and nothing is raised, as ACE's statement goes on without the
    /// page (measured). An <c>INSERT</c> into a table with an AutoNumber locks the page as a page write.</summary>
    public static readonly JetLockPurpose DefinitionCounts = new(exclusive: true, 1, refusal: null);

    /// <summary>The global maps' holder page (page 1) locked to give pages back into the free map, at a statement or a
    /// close: region 2, exclusive; refused once the retries are spent, nothing is raised — the caller holds the pages,
    /// or leaves them, as ACE does (measured).</summary>
    public static readonly JetLockPurpose GiveBack = new(exclusive: true, LockAttempts, refusal: null);

    /// <summary>A data page with room that a row is to go on — an <c>INSERT</c>'s, or one an <c>UPDATE</c> moves out of
    /// its page: region 2, exclusive; tried once, and refused, the page is passed over and nothing is raised, as ACE puts
    /// the row on another page at once (measured).</summary>
    public static readonly JetLockPurpose RowPlacement = new(exclusive: true, 1, refusal: null);

    // The terms of a table's locks, by the lock and the statement's use of the table (TableTerms; measured, locking.md
    // §7). The read byte (region 4) of a table opened for reading: two rounds, 3008. Of one opened for writing, and of
    // one a child row's parent is looked up in: one round, 3008. Its deny-write lock (region 6) and table-write byte
    // (region 5), which ACE reports a refusal of by what opens the table: an UPDATE's 3073 and a DELETE's 3086 — the
    // texts of PageChannel.RefuseIfReadOnly — an INSERT's 3211 for the deny-write lock and 3008 for the table-write
    // byte, and a recordset's and a parent row's child table's 3009 for the deny-write lock and 3008 for the
    // table-write byte, each after one round. A design lock: one round, 3211.
    private static readonly JetLockPurpose ReadByteOpenedForReading = new(TableReadAttempts, OpenedExclusively);
    private static readonly JetLockPurpose ReadByteOpenedForWriting = new(LockAttempts, OpenedExclusively);
    private static readonly JetLockPurpose UpdateTarget =
        new(LockAttempts, static _ => PageChannel.CannotWriteMessage(ReadOnlyWrite.Row));
    private static readonly JetLockPurpose DeleteTarget =
        new(LockAttempts, static _ => PageChannel.CannotWriteMessage(ReadOnlyWrite.RowDelete));
    private static readonly JetLockPurpose WriteByteOpenedExclusively = new(LockAttempts, OpenedExclusively);
    private static readonly JetLockPurpose OpenedDenyWrite =
        new(LockAttempts, static table => JetUserRegistration.TableCannotBeLockedMessage(Named(table)));
    private static readonly JetLockPurpose InUse =
        new(LockAttempts, static table => JetUserRegistration.TableInUseMessage(Named(table)));

    // Terms: the attempts, and the message of the refusal (null: no exception). A page lock's purpose is its terms, and
    // says which lock of the page write/read region they are measured for: the exclusive one, or the shared byte. A
    // table lock's purpose holds its use, and no terms of its own.
    private readonly Func<string?, string>? _refusal;
    private readonly bool? _page;
    private readonly TableUse? _table;

    private JetLockPurpose(int attempts, Func<string?, string>? refusal)
    {
        Attempts = attempts;
        _refusal = refusal;
    }

    private JetLockPurpose(bool exclusive, int attempts, Func<string?, string>? refusal) : this(attempts, refusal) =>
        _page = exclusive;

    private JetLockPurpose(TableUse table) => _table = table;

    /// <summary>How many times the lock is tried before it is refused: these terms' — a table lock's are its region's
    /// (<see cref="Terms"/>).</summary>
    public int Attempts { get; }

    /// <summary>The purpose of a table lock taken for <paramref name="use"/> of the table (<see cref="ConnectionLocks.LockTable"/>).</summary>
    public static JetLockPurpose ForTable(TableUse use) => use switch
    {
        TableUse.Read => TableRead,
        TableUse.Reference => TableReference,
        TableUse.Insert => TableInsert,
        TableUse.Update => TableUpdate,
        TableUse.Delete => TableDelete,
        TableUse.Children => TableChildren,
        _ => Table,
    };

    /// <summary>The terms of the lock in <paramref name="region"/>, <paramref name="exclusive"/> or shared, taken for
    /// this purpose: a page lock's own, and a table lock's those of the lock it takes there.</summary>
    /// <exception cref="UnreachableException">No lock is taken there for this purpose, and it has no terms: a page
    /// lock's purpose is that of one lock in the page write/read region, and a table's use takes the locks
    /// <see cref="ConnectionLocks.LockTable"/> takes for it and no other.</exception>
    public JetLockPurpose Terms(JetLockRegion region, bool exclusive) =>
        _table is { } use ? TableTerms(use, region, exclusive)
        : region == JetLockRegion.WriteRead && _page == exclusive ? this
        : throw NoSuchLock(region, exclusive);

    /// <summary>Ends a refusal once the attempts are spent: throws ACE's error for these terms, naming
    /// <paramref name="table"/> where it names one, or returns — no exception, and the caller goes ahead without the
    /// lock.</summary>
    /// <exception cref="InvalidOperationException">ACE's error.</exception>
    /// <exception cref="ArgumentNullException">The error names the table, and <paramref name="table"/> is
    /// null.</exception>
    public void Refuse(string? table)
    {
        if (_refusal is { } message) throw new InvalidOperationException(message(table));
    }

    // The locks ConnectionLocks.LockTable takes, each with its terms: the read byte for every use; for a write, the
    // deny-write lock and the table-write byte; for a design change — the purpose Table, as a recordset's — the
    // table-read region exclusively. A table's use takes no other lock, and has terms for none.
    private static JetLockPurpose TableTerms(TableUse use, JetLockRegion region, bool exclusive) => (use, region, exclusive) switch
    {
        (TableUse.Read, JetLockRegion.TableRead, false) => ReadByteOpenedForReading,
        (TableUse.Insert or TableUse.Update or TableUse.Delete or TableUse.Write or TableUse.Reference or TableUse.Children,
            JetLockRegion.TableRead, false) => ReadByteOpenedForWriting,
        (TableUse.Write, JetLockRegion.TableRead, true) => InUse,
        (TableUse.Write or TableUse.Children, JetLockRegion.TableDenyWrite, true) => OpenedDenyWrite,
        (TableUse.Write or TableUse.Children, JetLockRegion.TableWrite, false) => WriteByteOpenedExclusively,
        (TableUse.Update, JetLockRegion.TableDenyWrite, true) or (TableUse.Update, JetLockRegion.TableWrite, false) =>
            UpdateTarget,
        (TableUse.Delete, JetLockRegion.TableDenyWrite, true) or (TableUse.Delete, JetLockRegion.TableWrite, false) =>
            DeleteTarget,
        (TableUse.Insert, JetLockRegion.TableDenyWrite, true) => InUse,
        (TableUse.Insert, JetLockRegion.TableWrite, false) => WriteByteOpenedExclusively,
        _ => throw NoSuchLock(region, exclusive),
    };

    private static UnreachableException NoSuchLock(JetLockRegion region, bool exclusive) =>
        new($"No {(exclusive ? "exclusive" : "shared")} lock is taken in region {(int)region} for this purpose.");

    private static string OpenedExclusively(string? table) => JetUserRegistration.TableOpenedExclusivelyMessage(Named(table));

    private static string Named(string? table) => table ?? throw new ArgumentNullException(nameof(table));
}
