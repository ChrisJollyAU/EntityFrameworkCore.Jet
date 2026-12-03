using System.Buffers.Binary;
using System.Diagnostics;
using LibRed.Catalog;
using LibRed.Crypto;
using LibRed.Formats;
using LibRed.Pages;
using LibRed.Storage;

namespace LibRed.IO;

/// <summary>
/// The single primitive every higher layer reads through: page-aligned, optionally
/// decrypted access to the database file. Owns the <see cref="FileStream"/> and the
/// resolved <see cref="JetFormatBase"/>.
/// </summary>
public sealed class PageChannel : IDisposable
{
    private readonly FileStream _stream;
    private readonly bool _readOnly;

    // Shared, write-through buffer pool for this file (one pool per physical file, shared across every channel
    // open on it — see PageCache). Turns a page read from a Seek()+Read() syscall into a memory copy, and keeps
    // coexisting handles coherent because they all read/write through the same pool. Never null after Open.
    private readonly string _path;
    private readonly PageCache _cache;

    // The file's identity (FileIdentity.Key), worked out once: it names this file in both shared registries, on
    // the way in and on the way out, and each working-out is file-system calls on every open and close.
    private readonly string _identity;

    // Page decryptor for a password-encrypted database (null when the file is unencrypted). Applied to
    // every page as it comes off disk; page 0 (the readable header) is a no-op inside the codec.
    private readonly IPageCodec? _codec;

    // Cross-handle page coordination, shared per file path. Acquired here (refcounted, like the cache) unless a
    // manager is injected for a test; _ownsLocks records which, so Dispose releases only the one we acquired.
    private readonly ILockManager? _locks;
    private readonly bool _ownsLocks;

    // The open transaction's savepoint bookkeeping (null when none is open). This channel is the I/O executor;
    // the Transaction only tracks what a savepoint rollback must restore.
    private Transaction? _active;

    // Deferred-write overlay for the open transaction: page -> uncommitted plaintext bytes. Transactional writes
    // land here instead of on disk / in the shared cache, so a concurrent channel on the same file never sees
    // this channel's uncommitted pages (read-committed isolation). Commit replays it; rollback discards it.
    // Per-channel and only touched while a transaction is open, so a channel's own single thread owns it — no
    // lock. `_txPageCount` is the logical page count during a transaction (committed pages plus any the overlay
    // allocated), since deferred allocations do not grow the file until commit.
    private readonly Dictionary<int, byte[]> _overlay = [];
    // Higher-layer parses of overlay pages (see SetParsedPage), private to the transaction as the bytes are. The
    // shared cache's parse describes the committed image, so it cannot serve an overlay page; without this every
    // read of a page the transaction had written decoded it again — an index leaf, ~600 entries, several times
    // per index for every row inserted. A page's parse goes whenever its overlay bytes change.
    private readonly Dictionary<int, object> _overlayParsed = [];
    // Committed plaintext image from which each transactional page was first derived. At commit, every image
    // must still match; otherwise another channel committed the same page and publishing this stale overlay
    // would silently lose that writer's change. For a registered user it is also the set of pages this channel
    // holds a write lock on (LockForWrite): every page with a baseline, which is every page that was in the file
    // when first written — an appended page has none, and ACE locks none (locking.md §6).
    private readonly Dictionary<int, byte[]?> _commitBaselines = [];
    private bool _schemaDirty;
    private int _txPageCount;

    // Pages freed by this handle that are held until it closes, as ACE holds them (page-05 §9.1): `_releasing` is
    // what the open transaction has staged, `_released` what has committed. A commit moves the one into the other,
    // a rollback discards the staged pages, and a savepoint rollback truncates them to the savepoint's count. A staged
    // page that is to go to the free map at the session's next look at the maps (AtLook) goes to the allocator instead
    // (GiveBack) — given back in the commit's own batch when it was freed by a statement on its own (Own): outside
    // every savepoint, where a statement inside a caller's transaction runs under one.
    private readonly List<(int Page, bool AtLook, bool Own)> _releasing = [];
    private readonly List<int> _released = [];
    // Whether the open transaction's commit has looked at the maps for the pages it staged (CommitTransaction).
    private bool _lookedForStaged;

    // The TDEF pages the open transaction has published its AutoNumbers on and let go of ahead of its COMMIT
    // (PublishAheadOfCommit), each with the image it published: the page's overlay image derives from that image, not
    // from the file, which another user may have changed since. The transaction's next lock of the page — or its
    // COMMIT — reads the page again and puts the overlay's counting on top of it (LockForUpdate).
    private readonly Dictionary<int, byte[]> _publishedEarly = [];
    // The global free map's holder page as the open transaction last had it when its change to it was found to be more
    // than pages taken — a map grown or converted, a page given back — so not to be published ahead of the COMMIT
    // (PublishAheadOfCommit), with the committed image it was compared with. What the comparison finds depends on
    // those two images alone, so while the transaction still has both there is nothing to read or compare again: a
    // statement that leaves the maps as they were pays nothing for them.
    private (int Page, byte[] Baseline, byte[] Image)? _mapsHeldBack;
    // The definition pages a design change of the open transaction writes, in the order it wrote them, which are
    // locked as the transaction commits and not at the write (LockAtCommit).
    private readonly List<(int Page, bool Counts)> _lockAtCommit = [];
    // Usage-map records the open transaction retired, whose bytes ACE takes back only when it commits.
    private readonly List<(int Page, int Row)> _reclaimAtCommit = [];
    // The rows the open transaction's statements added or deleted, and the keys their UPDATEs moved, whose counting is
    // written as a lone statement ends or the transaction commits (CountAtStatementEnd), in the order they went: each
    // one's table definition page, its counting, and what writes it. A savepoint frame owns those added inside it.
    private readonly List<(int Page, HashSet<int> Row, StatementCount Count)> _countsAtStatementEnd = [];
    // How many of them, from the first, the statement had finished with when it last said so (AcceptCounters).
    private int _countsStanding;

    /// <summary>Writes the counting left to a statement's end for one table (<see cref="CountAtStatementEnd"/>).</summary>
    /// <param name="rows">The table's rows, in the order they went.</param>
    /// <param name="standing">How many of them, from the first, the statement had finished with
    /// (<see cref="AcceptCounters"/>); the rest it was still at work on.</param>
    /// <param name="failed">The statement failed: this is the counting its failure keeps.</param>
    /// <param name="last">The table is the statement's own — the first it wrote a row of — counted after those a
    /// cascade reached.</param>
    internal delegate void StatementCount(IReadOnlyList<HashSet<int>> rows, int standing, bool failed, bool last);

    // What the open transaction's writes depend on being TRUE of OTHER rows — a foreign key's parent row
    // existing, say. Reading a row writes no page, so such a dependency is invisible to the page-conflict
    // check above, and two transactions can each check the other's precondition and commit to a state neither
    // would have allowed (write skew). Each condition is re-evaluated at commit, under the publication lock,
    // so a commit that would leave a dangling reference is refused instead. A savepoint rollback truncates
    // them with the writes that needed them. A condition registered under a key is held once: `_dependencyKeys`
    // holds the keys of the conditions `_dependencies` still has.
    private readonly List<(Func<bool> StillHolds, string Violation, object? Key)> _dependencies = [];
    private readonly HashSet<object> _dependencyKeys = [];

    private PageChannel(FileStream stream, JetFormatBase format, bool readOnly, bool exclusive, string path,
        IPageCodec? codec, ILockManager? locks, JetUserRegistration? user)
    {
        _stream = stream;
        _readOnly = readOnly;
        IsExclusive = exclusive;
        _format = format;
        _path = path;
        _codec = codec;
        _identity = FileIdentity.Key(path);
        _user = user;   // registered by Open, once the file was opened
        // A test may inject its own manager; otherwise share the per-path one (refcounted, released on Dispose).
        _ownsLocks = locks is null;
        _locks = locks ?? MonitorLockManager.AcquireKey(_identity);
        _cache = PageCache.AcquireKey(_identity, registered: _user is null ? null : (Handle, format));
        Locks = new ConnectionLocks(this, _user, readOnly);
        // Between two attempts of a refused lock this channel lets the process's waiting batches be written.
        if (_user is not null) _user.BetweenAttempts = WaitRefused;
        _seenSchemaGeneration = _cache.SchemaGeneration;
        _cache.InitFileLength(stream.Length);
        // The commit slot this channel's batches write (PublishBatch): slot 0 when it holds the file exclusively,
        // its user's slot when it is registered, none otherwise — a read-only channel never publishes a batch.
        // The table's place is the same in every version a raise can move the file to.
        if (!readOnly && (exclusive ? 0 : _user?.User) is { } slot)
            _commitSlot = format.CommitByteTableOffset + slot * format.CommitByteSlotSize;
        StatementScope = new StatementScope(this);
        CatalogRewrite = new CatalogRewrite(this);
        Allocator = new PageAllocator(this);
    }

    // This channel's registration as a Jet user of the file — its user number, its lock-file handle and the locks it
    // holds through it — or null when it has none: an exclusive open, off Windows, or an open ACE makes read-only or
    // exclusive because its lock file cannot be had (Open). One per channel, as ACE's connections are users of their
    // own, so the operating system arbitrates between two channels of one process exactly as between two processes: a
    // page or table one holds refuses the other, with
    // ACE's retries and errors. Without one the channel takes no lock, and its transactions are checked against the
    // other channels' only at commit (PublishTransaction).
    private readonly JetUserRegistration? _user;

    // The file offset of this channel's commit slot, or null when it writes none (see the constructor).
    private readonly int? _commitSlot;

    // This channel's commit count: the value its slot held when it first published, and then its own count of its
    // batches — never read from the file again, as ACE keeps its own (measured: a slot overwritten under a connected
    // user is written next with that user's count plus one, locking.md §6).
    private ushort? _commitCount;

    // The pages the allocator has handed out that this channel has not yet published: free or reserved until now, so
    // with nothing committed on them — new pages, which a batch writes first as it writes the pages it appends
    // (PublishBatch). Not undone with a savepoint: a page taken, given back and taken again is as new.
    private readonly HashSet<int> _taken = [];

    /// <summary>Notes that the allocator handed out <paramref name="page"/> (<see cref="_taken"/>).</summary>
    internal void Taken(int page) => _taken.Add(page);

    /// <summary>One batch of page writes (<see cref="Gather"/>, <see cref="Write"/>): each page's image, the image of
    /// it the file holds (null for a page past its end), its parse when one is known, which of the pages are written
    /// with the new ones, and the page write locks that go once the batch has ended.</summary>
    private sealed class PageBatch
    {
        public readonly Dictionary<int, byte[]> Images = [];
        public readonly Dictionary<int, byte[]?> Baselines = [];
        // Read and written from the connection's thread while another thread may be writing the batch out (Waiting).
        public readonly System.Collections.Concurrent.ConcurrentDictionary<int, object> Parsed = new();
        public readonly HashSet<int> New = [];
        // The locks that go once the batch has been written: the write locks of its pages, and locks that only wait
        // to be let go (UnlockLater). Under _waitingGate once the batch waits.
        public readonly List<HeldLock> Locked = [];
        // The logical page count with the batch's pages: one past the highest page it appends.
        public int PageCount;
        // When the batch is written if nothing writes it sooner (Stopwatch ticks).
        public long Due;
        // Whether a thread with nobody to tell — the timer's, another connection's — has made its one attempt at
        // writing the batch as it waits (WriteWaitingUntold).
        public volatile bool Tried;

        /// <summary>Puts <paramref name="later"/> on top of this batch: a page both hold takes the later image and
        /// keeps what this batch knows of the file.</summary>
        public void Add(PageBatch later)
        {
            foreach ((int page, byte[] image) in later.Images)
            {
                if (Images.TryAdd(page, image))
                {
                    Baselines[page] = later.Baselines[page];
                    if (later.New.Contains(page)) New.Add(page);
                }
                else Images[page] = image;
                if (later.Parsed.TryGetValue(page, out object? parsed)) Parsed[page] = parsed;
                else Parsed.TryRemove(page, out _);
            }
            PageCount = Math.Max(PageCount, later.PageCount);
        }
    }

    // The batch that waits to be written (docs/format/locking.md §5): what a statement on its own committed, as ACE's
    // implicit commit leaves its pages unwritten and locked for FlushTransactionTimeout (JetEngineSettings) — this
    // connection reads them here, no other connection or user can — until the timer writes it (WaitingDue), or sooner
    // the connection's next statement on its own, its COMMIT or ROLLBACK, or its close (WriteWaiting). Null with
    // nothing waiting. Set and added to by the connection's thread under the exclusive publish gate, written out
    // under that gate by whichever thread gets there, and never changed once another thread may read it but for its
    // parses.
    private volatile PageBatch? _waiting;
    // Guards which batch waits and the locks that wait with it, which the connection's thread adds to with no gate
    // held (UnlockLater) while another thread may be writing the batch out.
    private readonly Lock _waitingGate = new();
    private Timer? _waitingTimer;
    // Counts the changes to what waits: with the cache's, the generation of the images this channel reads.
    private long _waitingGeneration;
    // Guards the stream's position: the timer's thread writes a waiting batch while the connection's may be reading.
    private readonly Lock _io = new();
    // The stream's handle, for the calls that go to the file by position and need none of the stream's buffering: the
    // look at the commit slots, the file's length, the flush. Asked of the stream once, under _io: each asking flushes
    // the stream and moves the file pointer, which is a call to the operating system and no work for two threads.
    private volatile Microsoft.Win32.SafeHandles.SafeFileHandle? _handle;

    private Microsoft.Win32.SafeHandles.SafeFileHandle Handle
    {
        get
        {
            if (_handle is { } handle) return handle;
            lock (_io) return _handle ??= _stream.SafeFileHandle;
        }
    }
    // Set once a reading statement of this channel has let the publish gate go while it waited for a lock, and a
    // batch was published meanwhile: what it read before is older than what it reads now (WaitRefused).
    private bool _yielded;

    /// <summary>Whether this channel's implicit commits wait to be written, as ACE's do: a registered user's and an
    /// exclusive holder's (measured for both). A channel that is neither — a shared open off Windows — checks its
    /// commit against the other channels' only as it publishes, so its batch is written while its caller can still be
    /// told of a conflict.</summary>
    private bool Defers => !JetEngineSettings.ImplicitCommitSync && !_readOnly && (_user is not null || IsExclusive);

    // The pages inside the file the open transaction writes with no lock of their own, being ones the allocator handed
    // out (LockForWrite): each has a committed image, as a locked page has, and no lock to let go.
    private readonly HashSet<int> _unlocked = [];

    // The pages the open transaction has changed — a write that left a page as it found it changed nothing, but for
    // one that says the page is written whatever it holds (WritePage's rewrite) — in the
    // order they were first changed. Its COMMIT writes every one of them, though a later write put the page back as
    // committed, as ACE's writes every page the transaction changed (measured, locking.md §6). A rollback to a
    // savepoint forgets those its frame changed (FrameMark.ChangedCount), as it forgets the writes.
    private readonly List<int> _changed = [];
    private readonly HashSet<int> _changedOnce = [];

    /// <summary>When this Jet user locks MSysObjects' definition page and writes it unchanged, once it has added or
    /// removed a row of a system table (locking.md §4).</summary>
    internal CatalogRewrite CatalogRewrite { get; }

    /// <summary>The allocator owning this channel's page allocation and release paths.</summary>
    internal PageAllocator Allocator { get; }

    /// <summary>Whether a transaction is currently open on this channel.</summary>
    public bool InTransaction => _active is not null;

    /// <summary>Whether what runs now is a statement inside a user's transaction — under a savepoint of it — rather than
    /// a statement on its own, whose transaction is its own.</summary>
    internal bool InUserTransaction => _active is { Depth: > 1 };

    /// <summary>Whether this channel was opened read-only, so it can never write a page.</summary>
    internal bool IsReadOnly => _readOnly;

    /// <summary>Refuses <paramref name="write"/> when this channel is read-only, with ACE's message for that kind of
    /// write; <paramref name="objectName"/> names the table or query a design change is to.</summary>
    /// <remarks>ACE reports these first, before the read-only refusal: the syntax, a name's legality, and a missing
    /// table, query, column, index or constraint that the statement finds or drops. It reports these after it: an
    /// INSERT's column list and values, a duplicate name, an index's columns, a relationship's target (verified vs
    /// ACE). So each writer calls this between the two, and the refusals below — at the first page written — are
    /// only what a writer that misses it meets.</remarks>
    internal void RefuseIfReadOnly(ReadOnlyWrite write, string? objectName = null)
    {
        if (!_readOnly) return;
        throw new InvalidOperationException(CannotWriteMessage(write, objectName));
    }

    /// <summary>ACE's message for <paramref name="write"/> refused: on a read-only database
    /// (<see cref="RefuseIfReadOnly"/>), and for an <c>UPDATE</c>'s and a <c>DELETE</c>'s table-write lock refused
    /// (<see cref="JetUserRegistration.Lock"/>) — the same text (measured).</summary>
    internal static string CannotWriteMessage(ReadOnlyWrite write, string? objectName = null) => write switch
    {
        ReadOnlyWrite.Row => "Operation must use an updateable query.",
        ReadOnlyWrite.RowDelete => "Could not delete from specified tables.",
        ReadOnlyWrite.Design => $"Cannot modify the design of table '{objectName}'. It is in a read-only database.",
        _ => "Cannot update. Database or object is read-only.",
    };

    /// <summary>Holds a freed page until this channel closes — or, with <paramref name="atLook"/>, until the session
    /// next looks at the global maps (<see cref="PageAllocator.Look"/>). Inside a transaction the page is staged with
    /// it — given back only if the transaction commits; outside one it is committed at once.</summary>
    internal void ReleaseAtClose(int page, bool atLook = false)
    {
        if (_readOnly)
            throw new InvalidOperationException("This channel was opened read-only.");
        if (_active is not null) _releasing.Add((page, atLook, !InUserTransaction));
        else GiveBack(page, atLook);
    }

    // A freed page whose freeing is committed: the allocator's to set in the free map at its next look, or the
    // session's to hold until close — either way that look is now due.
    private void GiveBack(int page, bool atLook)
    {
        if (atLook) Allocator.GiveBackAtLook(page);
        else
        {
            _released.Add(page);
            Allocator.LookDue();
        }
    }

    /// <summary>
    /// Records a condition this transaction's writes depend on — something it read and found true of rows it
    /// did not write, such as the parent row a foreign key needs. <paramref name="stillHolds"/> is evaluated
    /// again at commit, and a commit whose condition has since stopped holding is refused with
    /// <paramref name="violation"/>. Outside a transaction there is nothing to record: the statement's check
    /// and its write are one publication, which no other connection can interleave with.
    /// <para>A <paramref name="key"/> names the condition, by its own equality: one already held under an equal
    /// key is not registered again, so a transaction inserting a thousand children of one parent checks that
    /// parent once at commit, not a thousand times.</para>
    /// <para>A condition a row's reference check found under the locks ACE holds a referenced key with — a registered
    /// user's, on the index pages its seek went down (<see cref="ReferencedKeyLocked"/>) — is held by those locks until
    /// the transaction ends, as ACE holds it, and is not recorded: ACE's <c>COMMIT</c> reads no parent again
    /// (measured).</para>
    /// </summary>
    public void DependOn(Func<bool> stillHolds, string violation, object? key = null)
    {
        ArgumentNullException.ThrowIfNull(stillHolds);
        if (_active is null || _checkingReferences && _referencedKeyLocked) return;
        if (key is not null && !_dependencyKeys.Add(key)) return;
        _dependencies.Add((stillHolds, violation, key));
    }

    /// <summary>The committed pages held for release at close, in the order they were freed.</summary>
    internal IReadOnlyList<int> PagesReleasedAtClose => _released;

    /// <summary>Forgets the held pages once they have been returned to the global free map.</summary>
    internal void ClearPagesReleasedAtClose() => _released.Clear();

    private JetFormatBase _format;
    private long _seenSchemaGeneration;

    /// <summary>
    /// The resolved on-disk format, refreshed when another handle publishes a schema change. A database's
    /// format version can move up in place when DDL introduces a type that needs a newer one, which is what
    /// Access itself does. Local upgrades and rollback update the same format state.
    /// </summary>
    public JetFormatBase Format
    {
        get
        {
            if (_seenSchemaGeneration != _cache.SchemaGeneration)
                ResyncFormatVersion();
            return _format;
        }
    }

    internal void MarkSchemaChanged()
    {
        if (_active is not null) _schemaDirty = true;
        else
        {
            // A design change made with no transaction open has written its pages in transactions of their own: they
            // are in the file as it ends, as ACE writes a design change inside the call (locking.md §5).
            WriteWaiting();
            _cache.MarkSchemaChanged();
        }
    }

    /// <summary>The shared invalidation generation for catalog/format state on this file.</summary>
    internal long SchemaGeneration => _cache.SchemaGeneration;

    /// <summary>Changes whenever a committed page image this channel reads is replaced or removed: in the cache, or
    /// in the batch of its own that waits to be written (<see cref="_waiting"/>).</summary>
    internal long ImageGeneration => _cache.ImageGeneration + Interlocked.Read(ref _waitingGeneration);

    public int PageSize => _format.PageSize;

    /// <summary>The most pages a file can hold: ACE's 2 GiB limit (524288 Jet4/ACE pages).</summary>
    internal int MaxPageCount => (int)((1L << 31) / PageSize);

    /// <summary>Number of pages currently in the file — or, inside a transaction, the logical count including
    /// pages the overlay has allocated but not yet written to disk. Read from the shared cache's record of the
    /// file's length rather than the stream, so it costs no syscall.</summary>
    /// <remarks>Inside a transaction it is never less than the file's own count: another handle can commit pages
    /// onto the end of the file while this transaction is open, and a row, index entry or long value on one of them
    /// is committed data this transaction must be able to read — a commit-time dependency check reads exactly
    /// that. Alone on the file the two are the same, since this transaction's own pages do not reach the file
    /// until it commits.</remarks>
    public int PageCount => _active is not null ? Math.Max(_txPageCount, CommittedPageCount) : CommittedPageCount;

    // The pages committed as this channel sees them: the file's, and those its waiting batch appends.
    private int CommittedPageCount => Math.Max((int)(_cache.FileLength / PageSize), _waiting?.PageCount ?? 0);

    /// <summary>
    /// Opens a database file, sniffs its Jet/ACE version from page 0 and resolves the
    /// matching <see cref="JetFormatBase"/>.
    /// </summary>
    /// <remarks><c>exclusive</c> takes the file for this channel alone (<c>FileShare.None</c>), the equivalent
    /// of ACE's <c>Mode=Share Exclusive</c>: the open fails while anyone else holds the file — with ACE's 3704 naming
    /// the lock file's first record, or its 3045 when there is none (<see cref="JetUserRegistration.RefusedOpen"/>) —
    /// and nobody else can open it until this channel closes. Off by default, because the ordinary state of a Jet database is
    /// shared. Operations that rewrite the whole file — changing a password or the page encoding — require it,
    /// exactly as ACE requires an exclusive connection for the same statements.</remarks>
    public static PageChannel Open(string path, bool readOnly = true, string? password = null,
        ILockManager? locks = null, bool exclusive = false)
    {
        // A Jet/ACE file is a shared-file database — Access, ODBC and OLE DB all open it with multiple
        // concurrent handles (a store's long-lived connection plus per-context connections to the same
        // file, as EF's test infrastructure does). So the default is to share read+write; an exclusive open
        // (FileShare.None) throws IOException the moment a second connection touches the same .accdb, which
        // is exactly what the caller of one asks for. Coexisting handles stay coherent by sharing a single
        // per-file write-through buffer pool (PageCache) rather than each caching independently — one pool
        // means one connection's writes are seen by the others, as the old straight-to-disk reads guaranteed.
        //
        // A shared open, read-only included, opens the file and then registers the channel as a Jet user of it, in
        // ACE's order, as each ACE connection is one — two connections in one process included (measured, locking.md
        // §3); an exclusive one takes no lock file, as ACE. Every number taken, or another user barring new
        // connections, refuses the open there (IOException). A lock file that cannot be had opens the file as ACE then
        // does (measured, locking.md §1): access to it denied, read-only and shared for reading only; held open by
        // another process, or gone between its two opens, exclusively — and refused that, read-only as before. A
        // read-only open is refused by either with ACE's 3050. And a file Windows will not share as asked is refused
        // with what ACE reports from the lock file (JetUserRegistration.RefusedOpen), but that a writable shared open
        // first tries it read-only, shared for reading only, registering as no user (measured).
        JetUserRegistration? user = null;
        JetFormatBase? known = null;   // the format, once read from the stream the channel keeps
        FileStream stream;
        if (exclusive)
            stream = OpenFile(path, readOnly, FileShare.None) ?? throw new IOException(JetUserRegistration.RefusedOpen(path));
        else if (OpenFile(path, readOnly, FileShare.ReadWrite) is { } shared)
        {
            stream = shared;
            try
            {
                // The lock file is named by the format, which ACE has read from the file by now too — with the commit
                // slots, which say which numbers are to be had and whether the file was left mid-write.
                JetFormatBase detected = JetFormatBase.Detect(stream);
                user = JetUserRegistration.Connect(path, detected.IsAccdb, readOnly, () => ReadCommitTable(shared, detected),
                    out LockFileUnavailable unavailable);
                if (unavailable == LockFileUnavailable.None) known = detected;
                else
                {
                    stream.Dispose();
                    if (readOnly) throw new IOException(JetUserRegistration.CouldNotLockFileMessage);
                    FileStream? alone = unavailable == LockFileUnavailable.InUse ? OpenFile(path, readOnly: false, FileShare.None) : null;
                    exclusive = alone is not null;
                    readOnly = alone is null;
                    stream = alone ?? OpenFile(path, readOnly: true, FileShare.Read)
                        ?? throw new IOException(JetUserRegistration.RefusedOpen(path));
                }
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
        else
        {
            string refusal = JetUserRegistration.RefusedOpen(path);
            if (readOnly) throw new IOException(refusal);
            stream = OpenFile(path, readOnly: true, FileShare.Read) ?? throw new IOException(JetUserRegistration.RefusedOpen(path));
            readOnly = true;
        }

        try
        {
            JetFormatBase format = known ?? JetFormatBase.Detect(stream);

            // Read page 0 (always unencrypted) to detect encryption: a nonzero database key at 0x3E means the
            // data pages are ACE-encrypted, and the EncryptionInfo descriptor lives in the clear on this page.
            // Through the stream, which may hand back what it read before the channel registered as a user: what is
            // taken from it here is the page's header — the database key, the encryption descriptor — which changes
            // only under an exclusive holder, and this handle has had the file open since before it was read. The
            // commit slots, which every other user changes, are never taken from it on an open others share.
            byte[] page0 = ReadPage0(stream, format, asItIsNow: false);
            // With no lock file to ask whether a slot's user is still writing — an exclusive open — a slot left
            // mid-write, or at a corrupted page, refuses the open, as ACE's is refused (measured, locking.md §6). A
            // registered user has looked already, asking (JetUserRegistration.Connect). An exclusive holder's file is
            // nobody else's to change, and the slots are as the page was read; an open that registers as no user and
            // has the file to itself no more than that — off Windows — looks at them as the file has them now.
            if (user is null && JetUserRegistration.LeftMidWrite(
                    exclusive ? page0.AsSpan(format.CommitByteTableOffset) : ReadCommitTable(stream, format)))
                throw new InvalidDataException(JetUserRegistration.UnrecognizedFormatMessage(path));
            int databaseKey = DatabaseDefinitionPage.ReadDatabaseKey(page0, format);
            // A nonzero database key means the pages are encrypted. ACE (.accdb) uses Office Agile encryption
            // (with a password); the pre-ACE Jet 3/4 formats (.mdb and the .mdw workgroup file) use the legacy
            // RC4 scheme keyed by the database key alone (no password).
            // ACE (.accdb) may use Agile (XML descriptor) or the older Office "Standard"/CryptoAPI scheme (binary
            // descriptor) — detect by descriptor, trying Agile first then Standard. The pre-ACE Jet 3/4 formats
            // (.mdb and the .mdw workgroup file) use the legacy RC4 scheme keyed by the database key alone.
            IPageCodec? codec = format.IsAccdb
                ? (IPageCodec?)AgileEncryption.TryCreate(page0, databaseKey, password, format)
                    ?? OfficeStandardEncryption.TryCreate(page0, databaseKey, password, format)
                : JetLegacyEncryption.TryCreate(databaseKey);

            // A nonzero database key means the file is encrypted; if no codec recognised the descriptor the scheme
            // is unsupported — fail clearly rather than decoding ciphertext as plaintext (which corrupts downstream).
            if (databaseKey != 0 && codec is null)
                throw new NotSupportedException("The database is encrypted with an unsupported scheme.");

            return new PageChannel(stream, format, readOnly, exclusive, path, codec, locks, user);
        }
        catch
        {
            stream.Dispose();
            user?.Dispose();
            throw;
        }
    }

    // Page 0, read in full. With asItIsNow, as the file has it at this moment, on the handle itself — what a look at
    // the commit slots needs; without, through the stream, which may hand back what it buffered as the format was
    // read from it, before the channel registered as a user: the open's own read, for what no commit changes (Open),
    // and no call to the operating system for an open that made none in between. A file too short to hold one page is truncated, not a database — say so,
    // rather than hand back a short read, which callers handling a damaged file do not expect.
    private static byte[] ReadPage0(FileStream stream, JetFormatBase format, bool asItIsNow)
    {
        var page0 = new byte[format.PageSize];
        int read;
        if (asItIsNow) read = RandomAccess.Read(stream.SafeFileHandle, page0, 0);
        else
        {
            stream.Seek(0, SeekOrigin.Begin);
            read = stream.ReadAtLeast(page0, page0.Length, throwOnEndOfStream: false);
        }
        if (read < page0.Length)
            throw new InvalidDataException(
                $"The file is {stream.Length} bytes, shorter than the {format.PageSize}-byte page 0 a "
                + $"{format.Version} database begins with.");
        return page0;
    }

    // The commit-slot table as the file has it now: ACE reads page 0 in full for it (measured).
    private static byte[] ReadCommitTable(FileStream stream, JetFormatBase format) =>
        ReadPage0(stream, format, asItIsNow: true)[format.CommitByteTableOffset..];

    // The database file opened for reading, or for reading and writing, shared as asked; null when Windows refuses
    // with a sharing violation: another handle has the file open in a way the two do not allow each other.
    private static FileStream? OpenFile(string path, bool readOnly, FileShare share)
    {
        try { return new FileStream(path, FileMode.Open, readOnly ? FileAccess.Read : FileAccess.ReadWrite, share); }
        catch (IOException e) when (e.HResult == JetUserRegistration.SharingViolation) { return null; }
    }

    /// <summary>Whether this channel holds the file to itself — see the <c>exclusive</c> argument to
    /// <see cref="Open"/>. Rewriting the file as a whole is only allowed on such a channel.</summary>
    public bool IsExclusive { get; }

    /// <summary>The database file this channel reads and writes.</summary>
    internal string Path => _path;

    /// <summary>The Jet user number this channel holds on the file — each channel its own — or null when it is not
    /// registered: an exclusive open, off Windows, or an open made read-only or exclusive because its lock file
    /// cannot be had (see <see cref="Open"/>).</summary>
    internal int? UserNumber => _user?.User;

    /// <summary>Bars new connections, or admits them again, through this channel's registration
    /// (<see cref="JetUserRegistration.SetConnectionControl"/>); a channel that is not registered does nothing.</summary>
    internal void SetConnectionControl(bool bar) => _user?.SetConnectionControl(bar);

    /// <summary>Whether no other Jet user is connected, by ACE's probe of the other users' group-0 bytes
    /// (<see cref="JetUserRegistration.TryLockOthers"/>), and if so runs <paramref name="alone"/> holding them — as ACE
    /// holds them while it locks and reads page 1 to give pages back (locking.md §3) — and lets them go. With another
    /// user connected it runs nothing and returns false. A channel that is no Jet user — exclusive, off Windows, no lock
    /// file — is alone by definition.</summary>
    internal bool WhileAlone(Action? alone = null)
    {
        if (_user is null)
        {
            alone?.Invoke();
            return true;
        }
        if (!_user.TryLockOthers()) return false;
        try { alone?.Invoke(); }
        finally { _user.UnlockOthers(); }
        return true;
    }

    /// <summary>Leaves the counting of a row the open statement added or deleted — <paramref name="row"/>, the real
    /// indexes it brought a new key to, or was the last holder of a key in — or of a key its <c>UPDATE</c> moved —
    /// <paramref name="row"/>, the real index it moved in — to the statement's end, where <paramref name="count"/>
    /// writes every such row of the table on definition page <paramref name="definitionPage"/> in one write, in the
    /// order they went (<see cref="WriteCounts"/>): as a statement on its own commits, and inside a caller's
    /// transaction as that commits — ACE's statements there lock no definition page for their counts, and its
    /// <c>COMMIT</c> locks each (measured: an <c>INSERT</c> into a table with no AutoNumber, a <c>DELETE</c>, one with
    /// no <c>WHERE</c>, an <c>UPDATE</c> moving a key). ACE's statement on its own locks MSysObjects' definition page
    /// and the table's once, after every row's pages (measured: one row and many, over several pages). Each savepoint
    /// frame owns the rows left to it: a rollback to the savepoint drops them with the rows — once a statement that
    /// failed has kept its counting (<see cref="KeepCountsOfFailure"/>). Returns false, leaving the row to be counted
    /// now, outside a statement's transaction.</summary>
    internal bool CountAtStatementEnd(int definitionPage, HashSet<int> row, StatementCount count)
    {
        if (_active is null || _scopeDepth == 0) return false;
        _countsAtStatementEnd.Add((definitionPage, row, count));
        return true;
    }

    /// <summary>The statement has finished with the rows it has written so far: a failure of it later on keeps their
    /// counting, as ACE's does (<see cref="TdefCounters.Accept"/>, <see cref="KeepCountsOfFailure"/>).</summary>
    internal void AcceptCounters()
    {
        Counters.Accept();
        _countsStanding = _countsAtStatementEnd.Count;
    }

    /// <summary>Writes the counting left to the statement's end (<see cref="CountAtStatementEnd"/>) from the
    /// <paramref name="from"/>th row on, and forgets it: a table's rows of one kind in one write. The tables a cascade
    /// reached come first, in the order their first rows went, and the statement's own table — the first it wrote a row
    /// of — last, as ACE's cascading <c>DELETE</c> locks the child's definition page, the grandchild's, MSysObjects'
    /// and then its own table's (measured).</summary>
    private void WriteCounts(int from, bool failed)
    {
        var counts = _countsAtStatementEnd.Skip(from).Select((c, i) => (c.Page, c.Row, c.Count, Standing: from + i < _countsStanding))
            .GroupBy(c => (c.Page, c.Count.Method))
            .Select(g => (g.Key.Page, Rows: (IReadOnlyList<HashSet<int>>)[.. g.Select(c => c.Row)],
                Standing: g.Count(c => c.Standing), g.First().Count)).ToList();
        _countsAtStatementEnd.RemoveRange(from, _countsAtStatementEnd.Count - from);
        _countsStanding = Math.Min(_countsStanding, from);
        if (counts.Count == 0) return;
        int own = counts[0].Page;
        foreach (var count in counts.Where(c => c.Page != own).Concat(counts.Where(c => c.Page == own)))
            count.Count(count.Rows, count.Standing, failed, last: count.Page == own);
    }

    /// <summary>A statement that failed keeps the counting of what it had done, as ACE's does, before its writes are
    /// undone: the rows it had finished with, and of a row it was deleting when it was refused the index entries it had
    /// removed (measured: <c>DELETE</c> of five rows refused at the fourth by a relationship leaves the table's five
    /// rows, its row count three lower and each counting index's total four lower; <c>INSERT … SELECT</c> refused at
    /// its third row leaves the row count two higher). Written onto the definition pages for the rollback to keep
    /// (<see cref="KeepThroughRollback"/>).</summary>
    /// <param name="from">The first row of the frame the failure rolls back.</param>
    /// <param name="depth">That frame's depth: one a stale read was met in keeps nothing, the statement being run
    /// again (<see cref="StaleReadIn"/>) — as one whose counting meets a stale read keeps nothing either.</param>
    private void KeepCountsOfFailure(int from, int depth)
    {
        if (StaleReadIn(depth) is not null) return;
        try
        {
            Counters.Refuse();   // what the row it failed at had counted is not kept
            WriteCounts(from, failed: true);
            Counters.Accept();
        }
        catch (StaleReadException) { /* noted for the statement's scope, which runs it again */ }
    }

    /// <summary>Locks <paramref name="page"/>, a catalog definition page, for the open transaction — tried once
    /// (<see cref="JetLockPurpose.CatalogRewrite"/>) — and puts it in the overlay as the file has it, unless the overlay
    /// holds it already (<see cref="CatalogRewrite"/>). Returns false when another user holds it: nothing is locked, and
    /// the page is not the transaction's.</summary>
    internal bool LockToWriteAsItIs(int page)
    {
        if (!LockForUpdate(page, refuseStale: false, JetLockPurpose.CatalogRewrite) || _commitBaselines[page] is not { } committed)
            return false;
        if (!_overlay.ContainsKey(page)) _overlay[page] = (byte[])committed.Clone();
        return true;
    }

    /// <summary>A design change of the open transaction is about to write <paramref name="definitionPage"/>, the
    /// definition page of a table it holds the design lock of: the page's write lock is taken as the transaction
    /// commits — a statement on its own as it ends, after the other pages it locks; inside a caller's transaction at
    /// its <c>COMMIT</c> — and not at the write, as ACE's design changes lock a table's definition page (measured,
    /// locking.md §4: <c>CREATE</c> and <c>DROP INDEX</c>, <c>ADD</c>, <c>ALTER</c> and <c>DROP COLUMN</c>,
    /// <c>ADD</c> and <c>DROP CONSTRAINT</c>, a relationship's parent). Until then the page is the transaction's in its
    /// overlay alone: the design lock keeps every other user from the table, and so from its counts. Only a registered
    /// user's: a channel that takes no locks notes at the write the image its commit is checked against
    /// (<see cref="LockForUpdate"/>). A page the transaction has locked already stays as it is.</summary>
    /// <param name="definitionPage">The definition page.</param>
    /// <param name="counts">The page is a system table's, written only for the counts of the rows a design change
    /// adds to or removes from the catalog: ACE locks MSysObjects', MSysACEs', MSysQueries' and MSysRelationships'
    /// definition pages after every row and index page of its statement, and inside a transaction at its
    /// <c>COMMIT</c> (measured). Nothing keeps another user from such a page meanwhile, so the counting goes onto the
    /// page as the file has it when it is locked, as a definition page let go after an early publication takes it
    /// (<see cref="_publishedEarly"/>); and it is tried once then, the counts left as the file has them when another
    /// user holds it, as a statement's are.</param>
    /// <returns>Whether the page's lock is left to the commit: false for a channel that takes no locks, outside a
    /// transaction, and for a page the transaction has locked — the caller then locks it itself.</returns>
    internal bool LockAtCommit(int definitionPage, bool counts = false)
    {
        if (_active is null || _user is null || _readOnly || _commitBaselines.ContainsKey(definitionPage)) return false;
        if (_lockAtCommit.Exists(l => l.Page == definitionPage)) return true;
        _lockAtCommit.Add((definitionPage, counts));
        if (counts && !_publishedEarly.ContainsKey(definitionPage) && ReadCommittedPageOrNull(definitionPage) is { } committed)
            _publishedEarly[definitionPage] = committed;
        return true;
    }

    /// <summary>Takes the locks left to the commit (<see cref="LockAtCommit"/>), in the order their pages were first
    /// written: a design change's definition pages as any written page is locked; a system table's, counted on, once —
    /// held by another user, its counting is dropped and the page left out of the batch.</summary>
    private void LockLeftToCommit()
    {
        foreach ((int page, bool counts) in _lockAtCommit)
        {
            if (!_overlay.ContainsKey(page) || _commitBaselines.ContainsKey(page)) continue;
            if (!counts) LockForUpdate(page);
            else if (!LockForUpdate(page, refuseStale: false, JetLockPurpose.DefinitionCounts))
            {
                _overlay.Remove(page);
                _overlayParsed.Remove(page);
                _publishedEarly.Remove(page);
            }
        }
        _lockAtCommit.Clear();
    }

    /// <summary>Rejects a page number that cannot exist in this file. Page numbers come out of the file
    /// itself, so a bad one is corruption — without this the read seeks past the end and throws
    /// <c>EndOfStreamException</c>, which callers handling a damaged file do not catch. Called only on the
    /// paths that reach disk: a cache or overlay hit has already proved the page exists, and
    /// <see cref="PageCount"/> measures the stream.</summary>
    private void ValidatePageNumber(int pageNumber)
    {
        if (pageNumber < 0 || pageNumber >= PageCount)
            throw new InvalidDataException(
                $"Page {pageNumber} is outside the database, which holds {PageCount} pages.");
    }

    // One page read from the file at its place and decrypted (page 0 is a no-op inside the codec); the stream's
    // position and the codec are guarded against the thread that writes a waiting batch (_io). A read the file
    // refuses is ACE's 3046, as a write is (FileRefuses; measured, locking.md §6).
    private void ReadFromFile(int pageNumber, Span<byte> destination)
    {
        lock (_io)
        {
            try
            {
                _stream.Seek((long)pageNumber * PageSize, SeekOrigin.Begin);
                _stream.ReadExactly(destination);
            }
            catch (IOException refused) when (FileRefuses(refused)) { throw CouldNotSave(refused); }
            _codec?.DecryptPage(pageNumber, destination);
        }
    }

    /// <summary>Reads a single page into a freshly allocated buffer.</summary>
    public PageBuffer ReadPage(int pageNumber)
    {
        var buffer = new byte[PageSize];
        ReadPage(pageNumber, buffer);
        return new PageBuffer(buffer, pageNumber);
    }

    /// <summary>
    /// Returns a page backed by the shared cache's own buffer, without copying it out — a zero-allocation read
    /// for callers that consume the bytes without mutating them (e.g. decoding one row
    /// during an index seek, where <see cref="ReadPage(int)"/>'s per-call 4 KB copy dominated). On a cache miss
    /// the page is read from disk and cached, then returned. Copy-on-write keeps an existing image stable,
    /// but it is no longer current after a write or eviction: a caller retaining it as a decode identity
    /// must compare it with a fresh read before reusing the decode.
    /// </summary>
    internal PageBuffer ReadPageShared(int pageNumber)
    {
        // Read-your-own-writes: a page this transaction has written lives only in the overlay until commit.
        if (_active is not null && _overlay.TryGetValue(pageNumber, out byte[]? buffered))
            return new PageBuffer(buffered, pageNumber);
        // And a page it has committed that waits to be written (_waiting).
        if (_waiting is { } waiting && waiting.Images.TryGetValue(pageNumber, out byte[]? unwritten))
            return new PageBuffer(unwritten, pageNumber);

        // Cache hit: the cache's own lock makes the lookup atomic and copy-on-write Store keeps the returned
        // array stable, so no page lock is needed — this is the hot path and stays coordination-free.
        if (_cache.TryGetArray(pageNumber, out byte[] cached))
            return new PageBuffer(cached, pageNumber);

        // Miss: read from disk under a shared page lock so a concurrent cross-handle write of this page can't
        // tear the read. Re-check the cache after acquiring — another handle may have filled it while we waited.
        _locks?.EnterShared(pageNumber);
        try
        {
            if (_cache.TryGetArray(pageNumber, out cached))
                return new PageBuffer(cached, pageNumber);

            ValidatePageNumber(pageNumber);
            var buffer = new byte[PageSize];
            ReadFromFile(pageNumber, buffer);
            _cache.Adopt(pageNumber, buffer); // handed back read-only, as a cache hit's array is
            return new PageBuffer(buffer, pageNumber);
        }
        finally { _locks?.ExitShared(pageNumber); }
    }

    /// <summary>Reads a single page into the supplied buffer (must be at least <see cref="PageSize"/>).</summary>
    public void ReadPage(int pageNumber, Span<byte> destination)
    {
        if (destination.Length < PageSize)
            throw new ArgumentException($"Buffer must be at least {PageSize} bytes.", nameof(destination));

        // Read-your-own-writes: a page this transaction has written lives only in the overlay until commit.
        if (_active is not null && _overlay.TryGetValue(pageNumber, out byte[]? buffered))
        {
            buffered.CopyTo(destination);
            return;
        }
        if (_waiting is { } waiting && waiting.Images.TryGetValue(pageNumber, out byte[]? unwritten))
        {
            unwritten.CopyTo(destination);
            return;
        }

        // Cache hit: served under the cache's own lock, no page lock needed (the hot path).
        if (_cache.TryRead(pageNumber, destination))
            return;

        // Miss: read from disk under a shared page lock (coordinates with a cross-handle write), re-checking
        // the cache after acquiring in case another handle filled it while we waited.
        _locks?.EnterShared(pageNumber);
        try
        {
            if (_cache.TryRead(pageNumber, destination))
                return;

            ValidatePageNumber(pageNumber);
            ReadFromFile(pageNumber, destination[..PageSize]);
            _cache.Store(pageNumber, destination[..PageSize]);
        }
        finally { _locks?.ExitShared(pageNumber); }
    }

    /// <summary>
    /// Writes a full page back to the file at <paramref name="pageNumber"/>. If the page lies beyond
    /// the current end of the file, the file is grown to accommodate it (any intervening pages are
    /// zero-filled). This is legitimate: a page taken from the global free-pages map can lie past the
    /// physical end (the map pre-accounts for growth, and allocation defers the physical write), and
    /// writing the page is what materialises it — the same growth Access performs on such a write.
    /// </summary>
    internal void WritePage(int pageNumber, ReadOnlySpan<byte> source) => WritePage(pageNumber, source, parsed: null);

    /// <summary>
    /// Writes a page as <see cref="WritePage(int, ReadOnlySpan{byte})"/> does, and keeps <paramref name="parsed"/>
    /// as its parse (see <see cref="SetParsedPage"/>), so the next read of the page need not decode the bytes just
    /// written. The caller vouches that it is exactly what parsing <paramref name="source"/> gives. Attached in the
    /// same publication as the write, so no other channel's write of the page can come between the two.
    /// <paramref name="rewrite"/> says the page is written whatever it holds: inside a transaction it is one the COMMIT
    /// writes though the write left it as committed — the page of a row an <c>UPDATE</c> matched, the leaf of an index
    /// on a column it names — as ACE writes them, its slot one higher, when no byte differs (measured, locking.md §4).
    /// </summary>
    internal void WritePage(int pageNumber, ReadOnlySpan<byte> source, object? parsed, bool rewrite = false)
    {
        if (_readOnly)
            throw new InvalidOperationException("This channel was opened read-only.");
        if (source.Length != PageSize)
            throw new ArgumentException($"A page write must be exactly {PageSize} bytes.", nameof(source));
        ArgumentOutOfRangeException.ThrowIfNegative(pageNumber);

        // ACE-only full-database probe: the file reaches exactly 2 GiB (524288 Jet4/ACE pages)
        // and rejects the next allocation. Check before staging a page or extending the stream.
        if (pageNumber >= MaxPageCount)
            throw new InvalidOperationException("The database cannot grow beyond 2 GiB, the maximum file size.");

        // Inside a transaction, defer the write into the private overlay — invisible to other channels until
        // commit. Snapshot the page's prior overlay state (once per savepoint frame) so a savepoint rollback can
        // restore it, then buffer a private copy of the new bytes and advance the logical page count.
        if (_active is not null)
        {
            // A page let go after an early publication: what the caller read and changed derives from the image
            // published, and goes on top of the page as the lock now reads it, as the overlay's own image does.
            // A definition page a design change writes is locked as the transaction commits (LockAtCommit): until
            // then what is written derives from the page as the file has it, with nothing to put it on top of.
            bool atCommit = !_commitBaselines.ContainsKey(pageNumber) && _lockAtCommit.Exists(l => l.Page == pageNumber);
            byte[]? published = atCommit ? null : _publishedEarly.GetValueOrDefault(pageNumber);
            if (!atCommit) LockForUpdate(pageNumber);
            byte[]? baseline = atCommit ? ReadCommittedPageOrNull(pageNumber) : _commitBaselines[pageNumber];
            _undoneFrom = int.MaxValue;
            _overlay.TryGetValue(pageNumber, out byte[]? prior);
            if (_active.NeedsBeforeImage(pageNumber))
                _active.RecordBeforeImage(pageNumber, prior);
            if (!_changedOnce.Contains(pageNumber)
                && (rewrite || !((prior ?? baseline) is { } found && source[..PageSize].SequenceEqual(found.AsSpan(0, PageSize))))
                && _changedOnce.Add(pageNumber))
                _changed.Add(pageNumber);
            bool rebased = published is not null && baseline is not null;
            _overlay[pageNumber] = rebased
                ? Counters.Rebased(pageNumber, source[..PageSize], published!, baseline!)
                : source[..PageSize].ToArray();
            if (parsed is null || rebased) _overlayParsed.Remove(pageNumber);
            else _overlayParsed[pageNumber] = parsed;
            if (pageNumber >= _txPageCount) _txPageCount = pageNumber + 1;
            return;
        }

        // With no transaction the write goes straight to the file, where nothing can take it back: refused once the
        // statement has met a stale read, whatever became of that exception (Statement).
        if (_scopeDepth > 0 && StatementScope.Stale is { } stale) throw stale;
        WriteThrough(pageNumber, source, parsed);
    }

    /// <summary>Writes a page to disk and the shared cache (the committed path) outside a transaction: a batch of
    /// its own (see <see cref="PublishBatch"/>).</summary>
    private void WriteThrough(int pageNumber, ReadOnlySpan<byte> source, object? parsed)
    {
        byte[] copy = source[..PageSize].ToArray();
        _cache.PublishLocked(Handle, () =>
        {
            // A write that leaves the page as committed is no batch (PublishBatch), and has no use for the page's lock.
            if (ReadCommittedPageOrNull(pageNumber) is { } committed && SamePage(pageNumber, committed, copy)) return;
            // Taken before the write replaces it: what a failed slot write puts the page back to. The page's lock
            // goes after the batch's closing slot write, as ACE's does (locking.md §6).
            byte[]? baseline = LockForWrite(pageNumber, JetLockPurpose.PageWrite, out _);
            try { PublishNow(Gather([pageNumber], _ => copy, _ => baseline, _ => parsed)); }
            finally { if (baseline is not null && !_unlocked.Remove(pageNumber)) _user?.Unlock(JetLockRegion.WriteRead, pageNumber, exclusive: true); }
        });
    }

    /// <summary>Inside a transaction, takes the write lock on <paramref name="pageNumber"/> the first time the
    /// transaction is to change it, and notes the committed image the change derives from (<see cref="LockForWrite"/>);
    /// a page already locked is left as it is. A page written is locked here on its first write; a page whose current
    /// contents decide the change — a table's counters, the global maps — is locked here before it is read, as ACE
    /// locks, re-reads and then changes it (locking.md §4), so no image read before the lock is used after it. Held as
    /// a written page's lock is: to the end of the transaction, or of the savepoint frame that took it. Outside a
    /// transaction it does nothing: each page write is a batch of its own and locks its page (<see cref="WriteThrough"/>).</summary>
    /// <param name="pageNumber">The page.</param>
    /// <param name="refuseStale">False for a caller that reads everything it uses only after this call — a rollback
    /// putting the global maps right, the close's merge: a lock newly taken after another user changed the page then
    /// only drops the cache, rather than refusing the statement as <see cref="LockForWrite"/> otherwise does.</param>
    /// <remarks>A TDEF page the transaction let go of after publishing its AutoNumbers ahead of COMMIT
    /// (<see cref="PublishAheadOfCommit"/>) is locked again here, and read as the file has it now — another user may
    /// have drawn an AutoNumber, or counted a row, meanwhile — and the transaction's overlay image of it is put on top
    /// of that (<see cref="TdefCounters.Rebased"/>), as ACE's COMMIT writes its counting onto the page as the file has it then
    /// (locking.md §5). The counters the transaction keeps through a rollback move with it: each is still its change
    /// on top of what is committed.</remarks>
    /// <param name="purpose">What the page is locked for: <see cref="JetLockPurpose.PageWrite"/>, as null is;
    /// <see cref="JetLockPurpose.CatalogRewrite"/> for a catalog definition page written as it is
    /// (<see cref="LockToWriteAsItIs"/>); <see cref="JetLockPurpose.DefinitionCounts"/> for a table's definition page a
    /// statement only counts on; <see cref="JetLockPurpose.GiveBack"/> for the global maps' holder page when pages are
    /// given back; <see cref="JetLockPurpose.RowPlacement"/> for a data page a row is to go on.</param>
    /// <returns>False when <paramref name="purpose"/> is one whose refusal ends in no lock and another user holds the
    /// page: nothing is locked, and the page is not the transaction's. True otherwise.</returns>
    internal bool LockForUpdate(int pageNumber, bool refuseStale = true, JetLockPurpose? purpose = null)
    {
        if (_active is null || _readOnly || _commitBaselines.ContainsKey(pageNumber)) return true;
        byte[]? committed = LockForWrite(pageNumber, purpose ?? JetLockPurpose.PageWrite, out bool refused, refuseStale);
        if (refused) return false;
        _commitBaselines[pageNumber] = committed;
        if (!_publishedEarly.Remove(pageNumber, out byte[]? published) || committed is null) return true;

        if (_overlay.TryGetValue(pageNumber, out byte[]? image))
        {
            _overlay[pageNumber] = Counters.Rebased(pageNumber, image, published, committed);
            _overlayParsed.Remove(pageNumber);
        }
        Counters.Move(pageNumber, published, committed);
        return true;
    }

    /// <summary>Takes this user's write lock on <paramref name="pageNumber"/>, an index page the open transaction goes
    /// through on its way down to an entry it adds, removes or writes again: ACE locks every page from the root to the
    /// leaf, reads each under its lock, and holds them as it holds the leaf — an <c>INSERT</c>'s, a <c>DELETE</c>'s
    /// and an <c>UPDATE</c>'s alike, the pages above the leaf never written (measured, locking.md §4). Refused and
    /// retried as a written page's lock is (<see cref="LockForUpdate"/>).</summary>
    /// <remarks>The page joins the transaction as the file has it, so it is held and let go exactly as a page it
    /// wrote: to its end, or to the rollback of the savepoint frame that first took it. A batch leaves a page out that
    /// is as committed (<see cref="PublishBatch"/>), so it is not written. Only a registered user's: a channel that
    /// takes no locks has nothing to hold, and its commit is not to be refused over a page it only read.</remarks>
    internal void LockOnTheWay(int pageNumber)
    {
        if (_active is not { } transaction || _user is null || _readOnly || _overlay.ContainsKey(pageNumber)) return;
        LockForUpdate(pageNumber);
        if (_commitBaselines[pageNumber] is not { } committed) return;
        if (transaction.NeedsBeforeImage(pageNumber)) transaction.RecordBeforeImage(pageNumber, null);
        // Its parse stays the committed one's: the image is that one.
        if (TryGetCommittedParsed(pageNumber, out object? parsed) && parsed is not null) _overlayParsed[pageNumber] = parsed;
        _overlay[pageNumber] = committed;
    }

    /// <summary>Takes this user's write lock on <paramref name="pageNumber"/>, which is about to be written for the
    /// first time in a batch, and then reads the committed image the write derives from (null for a page past the
    /// end of the committed file). Locked only for a registered user, and only a page already in the file: ACE locks
    /// no page it appends (locking.md §4, §6). Held until the batch that writes it has ended, or the transaction or
    /// savepoint frame that first wrote it is rolled back — <see cref="_commitBaselines"/> records which pages.</summary>
    /// <exception cref="InvalidOperationException">Another user holds the page and does not let go within ACE's
    /// retries.</exception>
    /// <exception cref="StaleReadException">The lock was newly taken, another user has committed since this
    /// statement's scope began, and the page as the file now has it is not the image this process held of it before
    /// (or that image cannot be known — <see cref="PageCache.RefreshAtLock"/>): what the caller read of it is older
    /// than the file, so the write cannot go ahead on it. The cache is dropped first; the caller rolls back what it
    /// did and runs the statement again. Not with <paramref name="refuseStale"/> false (see
    /// <see cref="LockForUpdate"/>).</exception>
    /// <remarks>The lock is taken for <paramref name="purpose"/>; one whose refusal ends in no lock rather than an
    /// exception (<see cref="JetLockPurpose.Refuse"/>) sets <paramref name="refused"/>, holds nothing and returns
    /// null.</remarks>
    private byte[]? LockForWrite(int pageNumber, JetLockPurpose purpose, out bool refused, bool refuseStale = true)
    {
        refused = false;
        // A page past the file's end is locked all the same once this channel has committed it and it only waits to
        // be written (_waiting): it is in the file before the transaction ends, for every user to find.
        if (_user is not { } user
            || pageNumber >= (int)(_cache.FileLength / PageSize) && _waiting?.Images.ContainsKey(pageNumber) != true)
            return ReadCommittedPageOrNull(pageNumber);
        // A page the global map has just given this session — taken out of the free map under page 1's lock, so no
        // other user's — is written with no lock of its own, inside the file as past its end, and another user's lock
        // on it is not met (measured: a chain written onto pages a DELETE had freed, one of them held by another user).
        if (_taken.Contains(pageNumber))
        {
            _unlocked.Add(pageNumber);
            return ReadCommittedPageOrNull(pageNumber);
        }

        // Joined: this channel has held the page throughout, so nobody else has written it since this caller read it.
        // Newly taken: the page is read again, as ACE reads a page it has just locked, and what the caller may have
        // read of it — the image this process held before another process's commit dropped it — must still be what
        // the file holds; a commit that left the page as it was is no reason to stop. Another channel of this process
        // publishes through the shared cache, and not while this statement holds the publish gate, so what the
        // statement read of the page is what that channel left.
        if (LockPageThenLook(user, pageNumber, exclusive: true, purpose, comparePage: true, refuseStale) is null)
        {
            refused = true;
            return null;
        }

        byte[]? baseline = ReadCommittedPageOrNull(pageNumber);
        // A page with no baseline holds no lock. A transactional write made outside the publish gate can meet another
        // channel's failed publication truncating the file back below the page.
        if (baseline is null) user.Unlock(JetLockRegion.WriteRead, pageNumber, exclusive: true);
        return baseline;
    }

    /// <summary>Takes <paramref name="user"/>'s lock on <paramref name="page"/> in the page write/read region for
    /// <paramref name="purpose"/> (<see cref="JetUserRegistration.Lock"/>) and, when the lock is newly taken, looks
    /// whether another user has committed since this statement's scope looked — which drops the cache if so. With
    /// <paramref name="comparePage"/> the page is stale when the file now has it other than as the image this process
    /// held of it, or that image cannot be known (<see cref="PageCache.RefreshAtLock"/>), as <see cref="LockForWrite"/>
    /// asks; without, when any other user has committed (<see cref="PageCache.RefreshIfOthersCommitted"/>), as
    /// <see cref="ConnectionLocks.LockPage"/> asks. A lock joined, or refused, is not looked at.</summary>
    /// <returns>What <see cref="JetUserRegistration.Lock"/> answered: true newly taken, false joined, null refused
    /// with nothing held.</returns>
    /// <exception cref="StaleReadException">The lock was newly taken, the page is stale and
    /// <paramref name="refuseStale"/>: the lock is let go first, and the exception carries
    /// <paramref name="message"/> (<see cref="StaleRead"/>).</exception>
    internal bool? LockPageThenLook(JetUserRegistration user, int page, bool exclusive, JetLockPurpose purpose,
        bool comparePage, bool refuseStale, string? message = null)
    {
        bool? took = user.Lock(JetLockRegion.WriteRead, page, exclusive, purpose);
        if (took is true
            && (comparePage
                ? !_cache.RefreshAtLock(Handle, page, out byte[]? before)
                    || before is not null && !SamePage(page, before, ReadCommittedPageOrNull(page))
                : OthersCommitted())
            && refuseStale)
        {
            user.Unlock(JetLockRegion.WriteRead, page, exclusive);
            throw StaleRead(message);
        }
        return took;
    }

    /// <summary>The pages the open transaction holds write locks on (see <see cref="LockForWrite"/>) — taken before its
    /// state is cleared, for <see cref="Unlock"/> to let go of once its commit's batch has ended or its rollback is
    /// done. Empty for a channel that takes no locks.</summary>
    private int[] LockedPages() => _user is null
        ? []
        : [.. _commitBaselines.Where(kv => kv.Value is not null && !_unlocked.Contains(kv.Key)).Select(kv => kv.Key)];

    private void Unlock(int[] pages)
    {
        foreach (int page in pages) _user!.Unlock(JetLockRegion.WriteRead, page, exclusive: true);
    }

    /// <summary>The table locks, long-value locks and referenced-key locks this channel's connection holds, and who in it
    /// owns each: its transaction, its statement, or a result read after its statement returned.</summary>
    internal ConnectionLocks Locks { get; }

    /// <summary>The TDEF counters the open transaction keeps through a rollback (<see cref="KeepThroughRollback"/>).</summary>
    internal TdefCounters Counters { get; } = new();

    // How many scopes are open (ScopeDepth); the outermost is a statement, whose own locks go as it ends (EndScope).
    private int _scopeDepth;
    // The open transaction's depth as the outermost scope began (0: none open), against which StaleReadIn tells a
    // frame the statement opened for itself.
    private int _scopeTransactionDepth;
    // The depth from which the open transaction's frames hold nothing of a run that met a stale read: rolled back
    // since it did, and not written since (StaleReadIn). int.MaxValue: none.
    private int _undoneFrom = int.MaxValue;
    // The shallowest scope depth at which the open statement has asked for anything (Asked) since its outermost scope
    // began. int.MaxValue: nothing yet.
    private int _askedAt = int.MaxValue;

    /// <summary>Takes the table locks ACE takes for <paramref name="use"/> of the table whose definition is on
    /// <paramref name="tdefPage"/> (<see cref="ConnectionLocks.LockTable"/>), then does what the channel does once a
    /// statement has them: rewrites the catalog's definition page for a statement writing two tables, and locks again a
    /// definition page a design change reads that the transaction published early.</summary>
    /// <returns>What <see cref="ConnectionLocks.LockTable"/> returns: whether the table is locked for the use — for
    /// <see cref="TableUse.Reference"/>, whether the caller has the read byte to let go — and, out, the locks when the
    /// caller is to own them: a read outside every statement, which holds them until it disposes them; null
    /// otherwise.</returns>
    internal bool LockTable(int tdefPage, string name, TableUse use, out OpenResult? result)
    {
        Asked();
        // A read outside every statement opens the table as a recordset is opened, and ACE's OpenRecordset writes what
        // waits to be written before it takes its first lock, as a statement on its own does (measured, locking.md §5).
        if (_waiting is not null && _scopeDepth == 0 && _active is null && use == TableUse.Read) WriteWaiting();
        if (!Locks.LockTable(tdefPage, name, use, out result)) return false;
        // A statement writing two tables rewrites the catalog's definition page (CatalogRewrite.TableLocked). A design
        // change says so itself, once it is one ACE's rewrites it for (CatalogRewrite.DesignChange): its design lock
        // alone has no COMMIT rewrite it (measured: an ADD COLUMN, and a DROP COLUMN or DROP TABLE refused).
        if (use != TableUse.Design) CatalogRewrite.TableLocked(write: use is not (TableUse.Read or TableUse.Reference));

        // A design change reads the definition page and lays it out afresh, which can move the counters on it (a dropped
        // index's entry goes from the real-index block): a page let go after an early publication is locked again
        // first, so what it reads already carries the file's counting, at the offsets the transaction counted on.
        if (use == TableUse.Design && _publishedEarly.ContainsKey(tdefPage)) LockForUpdate(tdefPage);
        return true;
    }

    /// <summary>How many of the open transaction's table and referenced-key locks (<see cref="ConnectionLocks"/>) were
    /// taken before the running statement's own frame — a lone statement's transaction, or its savepoint in an explicit
    /// one — opened, which is what its earlier statements took; 0 with no transaction open.</summary>
    internal int StatementFrameTableLocks =>
        _active is { } transaction ? transaction.MarkAt(new Savepoint(transaction.Depth - 1)).TableLockCount : 0;

    /// <summary>How many frames the open transaction has — 1 the transaction itself; 0 with none open.</summary>
    internal int TransactionDepth => _active?.Depth ?? 0;

    /// <summary>The statement hands back a result whose rows its caller reads after it returns: the table locks the
    /// statement has taken go to the result, which holds them until it has been read, as ACE's open reader holds the
    /// table's read byte until it is closed — whether or not its rows have all been fetched, inside a transaction too
    /// (measured, locking.md §4, §5). Called by the statement as it returns, inside its outermost scope; null when there
    /// is nothing to hand over — inside an enclosing scope, which holds them to its own end, or with no table lock the
    /// statement owns (a transaction's are the transaction's).</summary>
    /// <remarks>The result disposes them when its rows have been read or it is closed
    /// (<see cref="ConnectionLocks.HandBackStatementTables"/>).</remarks>
    internal OpenResult? HandBackResult()
    {
        if (_scopeDepth != 1 || Locks.HandBackStatementTables() is not { } result) return null;
        _statementSerial++;   // the statement holds them no longer: a table read after this asks again (StatementSerial)
        return result;
    }

    // Counts the statements this channel has run, the hand-backs of their locks and the transactions ended
    // (StatementSerial).
    private long _statementSerial;

    /// <summary>Names the stretch of the running statement over which the table read locks that cover its reads stay
    /// held, its own and its transaction's — from its outermost scope's beginning, from its hand-back of its own
    /// (<see cref="HandBackResult"/>), or from the end of a transaction inside it, whose locks go with it
    /// (<see cref="ConnectionLocks.TransactionEnded"/>), to the next of those or the scope's end — or 0 outside every
    /// scope. A table told its read lock is held (<see cref="LockTable"/>) under one
    /// value need not ask again while this still reads that value, at a scope no shallower than it asked at
    /// (<see cref="ScopeDepth"/>, <see cref="Asked"/>): <see cref="Table.LockForRead"/>.</summary>
    internal long StatementSerial => _scopeDepth == 0 ? 0 : _statementSerial;

    /// <summary>How many scopes are open on this channel, the outermost a statement (<see cref="Statement{T}"/>).</summary>
    internal int ScopeDepth => _scopeDepth;

    /// <summary>Runs <paramref name="reference"/> on <paramref name="values"/>: the check of the reference a row makes
    /// through <paramref name="relationship"/>, one of its table's relationships, made as the row's key goes into that
    /// relationship's index (<see cref="RowInserter.CheckReferences"/>). Returns why the row is refused, or null. A
    /// key the check seeks in a table a statement opened is the key the foreign key references: the table's read byte
    /// is taken for the seek alone, and the index pages the seek goes down are locked as ACE locks them
    /// (<see cref="CheckingReferences"/>).</summary>
    internal string? CheckReference(Func<object?[], LogicalIndexDef, string?> reference, object?[] values, LogicalIndexDef relationship)
    {
        (bool outer, bool outerKeys, bool outerLocked) = (_checkingReferences, _lockingReferencedKeys, _referencedKeyLocked);
        _checkingReferences = true;
        _lockingReferencedKeys = relationship.ForeignKeyType != ForeignKeyType.OutgoingNoIndex;
        _referencedKeyLocked = false;
        try { return reference(values, relationship); }
        finally { (_checkingReferences, _lockingReferencedKeys, _referencedKeyLocked) = (outer, outerKeys, outerLocked); }
    }

    /// <summary>Whether what runs now is a row's reference check (<see cref="CheckReference"/>): an index seek of a
    /// table a statement opened is then a child row's seek of the key it references, made under the table's read byte
    /// taken for that seek alone (<see cref="Table.SeekRowsWithIds"/>) — where the commit-time re-check of the same
    /// key, and a parent's lookup of its children, are a statement's reads like any other.</summary>
    internal bool CheckingReferences => _checkingReferences;

    /// <summary>Whether the seek of a reference check (<see cref="CheckingReferences"/>) takes ACE's shared byte on
    /// each index page it goes down, root to leaf, held for the transaction (<see cref="ConnectionLocks.LockPage"/>,
    /// <see cref="IndexTree.Seek"/>): not for a relationship declared <c>NO INDEX</c>, whose check ACE makes under the
    /// parent's read byte and no page lock (measured).</summary>
    internal bool LockingReferencedKeys => _checkingReferences && _lockingReferencedKeys;

    /// <summary>The running reference check has locked the index pages its seek went down
    /// (<see cref="ConnectionLocks.LockPage"/>) — or, for a <c>NO INDEX</c> relationship, has made its seek under the
    /// parent's read byte, which is all ACE holds for one: the key it found, or did not find, is held as ACE holds it,
    /// and its transaction's commit has nothing to check again (<see cref="DependOn"/>).</summary>
    internal void ReferencedKeyLocked() => _referencedKeyLocked = true;

    private bool _checkingReferences;
    private bool _lockingReferencedKeys;
    private bool _referencedKeyLocked;

    /// <summary>Gathers the pages of one batch (<see cref="PublishBatch"/>) from <paramref name="pages"/>: each with its
    /// image, the committed image it derives from (<paramref name="baselineOf"/>: null for a page past the end of the
    /// file) and its parse. A page nothing changed is left out, and a batch of none is no batch. A page in
    /// <paramref name="changed"/> — one the transaction changed and put back — is written as it is, as ACE writes it
    /// (locking.md §6); so is a catalog definition page the transaction rewrites (<see cref="CatalogRewrite"/>). The
    /// new pages, which a batch writes first, are those past the end of the file as the transaction saw it and those
    /// the allocator handed out, in the file or not.</summary>
    private PageBatch Gather(int[] pages, Func<int, byte[]> imageOf, Func<int, byte[]?> baselineOf,
        Func<int, object?> parsedOf, HashSet<int>? changed = null)
    {
        var batch = new PageBatch { PageCount = CommittedPageCount };
        foreach (int page in pages)
        {
            byte[] image = imageOf(page);
            byte[]? baseline = baselineOf(page);
            if (baseline is not null && SamePage(page, baseline, image) && !CatalogRewrite.Writes(page)
                && changed?.Contains(page) != true)
                continue;
            batch.Images[page] = image;
            batch.Baselines[page] = baseline;
            if (baseline is null || _taken.Contains(page)) batch.New.Add(page);
            if (parsedOf(page) is { } parsed) batch.Parsed[page] = parsed;
            batch.PageCount = Math.Max(batch.PageCount, page + 1);
        }
        return batch;
    }

    /// <summary>Writes <paramref name="batch"/> now, under the publish gate the caller holds, and with it — in the one
    /// batch, under it — whatever of this channel's waits to be written (<see cref="_waiting"/>), as ACE's
    /// <c>COMMIT</c> writes the pages that waited with its own (measured, locking.md §5); the locks that waited go
    /// after it. Returns whether <paramref name="batch"/> itself held a page.</summary>
    /// <remarks>A close's own batch that the file refuses with what waited in it is the close's second and last
    /// attempt at what waited, as ACE's is (measured, locking.md §6): what waited is lost with the connection, and
    /// nothing of the close after it tries it again (<see cref="Closing"/>).</remarks>
    private bool PublishNow(PageBatch batch, bool synchronous = false)
    {
        bool wrote;
        if (_waiting is not { } waiting) wrote = PublishBatch(batch, synchronous);
        else
        {
            var both = new PageBatch();
            both.Add(waiting);
            both.Add(batch);
            try { PublishBatch(both, synchronous); }
            catch (Exception refused) when (_closing && IsFileRefusal(refused))
            {
                Waited(waiting);
                throw;
            }
            Waited(waiting);
            wrote = batch.Images.Count != 0;   // what waited was committed before: this publication's own pages count
        }
        foreach (int page in batch.Images.Keys) _taken.Remove(page);
        return wrote;
    }

    /// <summary>Leaves <paramref name="batch"/> to be written later, its pages' write locks held meanwhile
    /// (<see cref="_waiting"/>): on top of what already waits, or as what waits. The wait
    /// (<see cref="JetEngineSettings.WaitingBatchDelay"/>) starts when nothing waited and starts again when a page joins
    /// what waits, as ACE's does (measured, locking.md §5). Under the exclusive publish gate. Returns whether the batch
    /// holds a page.</summary>
    private bool PublishLater(PageBatch batch)
    {
        foreach (int page in batch.Images.Keys) _taken.Remove(page);
        if (batch.Images.Count == 0 && batch.Locked.Count == 0) return false;
        lock (_waitingGate)
        {
            PageBatch? waiting = _waiting;
            bool joins = waiting is null || batch.Images.Keys.Any(page => !waiting.Images.ContainsKey(page));
            if (waiting is null) waiting = batch;
            else
            {
                waiting.Add(batch);
                waiting.Locked.AddRange(batch.Locked);
            }
            if (joins) Wait(waiting);
            _waiting = waiting;
        }
        Interlocked.Increment(ref _waitingGeneration);
        return batch.Images.Count != 0;
    }

    // Starts the wait of what waits to be written, or starts it again — and with it the one attempt made when it is
    // over: a page that joins a batch the file refused has ACE's timer write both, about 500 ms after it (measured,
    // locking.md §6). Under _waitingGate.
    private void Wait(PageBatch waiting)
    {
        waiting.Tried = false;
        TimeSpan delay = JetEngineSettings.WaitingBatchDelay;
        Volatile.Write(ref waiting.Due, Stopwatch.GetTimestamp() + (long)(delay.TotalSeconds * Stopwatch.Frequency));
        lock (_flushGate)
        {
            if (!_closed)
            {
                _waitingTimer ??= new Timer(static channel => ((PageChannel)channel!).WaitingDue(), this,
                    Timeout.Infinite, Timeout.Infinite);
                _waitingTimer.Change(delay, Timeout.InfiniteTimeSpan);
            }
        }
        _cache.Waits(this);
    }

    /// <summary>Lets go of <paramref name="held"/>, a lock of this connection's that ACE keeps until its waiting batch
    /// is written (measured, locking.md §5) — the shared byte a statement read a chained long value under, a writer's
    /// lock on the old chain's first page, a foreign key's byte on the parent's index page — with that batch: when the
    /// wait is over, or sooner at what writes the batch sooner (<see cref="WriteWaiting"/>). With nothing waiting the
    /// lock waits on its own, and its wait starts; it never starts a wait again. At once on a channel whose commits do
    /// not wait.</summary>
    internal void UnlockLater(HeldLock held)
    {
        if (_user is not { } user) return;
        if (JetEngineSettings.ImplicitCommitSync || _closing)
        {
            user.Unlock(held.Region, held.Page, held.Exclusive);
            return;
        }

        lock (_waitingGate)
        {
            PageBatch? waiting = _waiting;
            if (waiting is null)
            {
                waiting = new PageBatch();
                Wait(waiting);
                _waiting = waiting;
            }
            waiting.Locked.Add(held);
        }
    }

    /// <summary>Writes what waits to be written (<see cref="_waiting"/>) now, and lets its page locks go: as this
    /// connection's next statement on its own begins, at its <c>COMMIT</c> or <c>ROLLBACK</c>, and as it closes — when
    /// ACE writes its waiting batch too (measured, locking.md §5). Nothing waiting, it does nothing.</summary>
    /// <remarks>Its scope does not look at the other users' slots: the batch was committed, its pages are this
    /// channel's by their locks, and writing it reads nothing another user's commit could have made stale. What runs
    /// after it looks for itself.
    /// <para>A write that fails is the caller's failure, and the batch still waits, its page locks held, for the
    /// connection's next attempt. A statement on its own fails before it takes a lock, as ACE's does (measured,
    /// locking.md §6: every statement on its own, a <c>SELECT</c> included, while the file refused the waiting page;
    /// ACE's 3046). A <c>COMMIT</c> fails with its transaction still open. A <c>ROLLBACK</c> has rolled its transaction
    /// back by then, and fails all the same: the transaction is over, as ACE's is (measured: the <c>ROLLBACK</c>
    /// reports 3046, its transaction is completed, and the statements after it run on their own).</para></remarks>
    /// <exception cref="InvalidOperationException">The file refused the write
    /// (<see cref="JetUserRegistration.LockViolation"/>): the batch still waits.</exception>
    /// <exception cref="IOException">The write failed otherwise: the batch still waits.</exception>
    internal void WriteWaiting()
    {
        if (_waiting is not null) _cache.PublishLocked(look: null, WriteWaitingHeld);
    }

    // A write the file refuses — another program's lock on those bytes of the database itself — is ACE's 3046, whichever
    // write of a batch it is: a page, the byte that grows the file, the commit slot (measured, locking.md §6).
    private static bool FileRefuses(IOException failure) => failure.HResult == JetUserRegistration.LockViolation;

    private static InvalidOperationException CouldNotSave(IOException refused) =>
        new(JetUserRegistration.CouldNotSaveMessage, refused);

    /// <summary>Whether <paramref name="failure"/> is a batch the file refused a write or a read of
    /// (<see cref="FileRefuses"/>) and that left the file as it was (<see cref="PublishBatch"/>): what ACE's close
    /// meets as it writes what waits and reports nothing of (measured, locking.md §6). Nothing else is — not a write
    /// that failed otherwise, nor a batch that could not be taken back, which leaves the file mid-publish.</summary>
    internal static bool IsFileRefusal(Exception failure) =>
        failure is InvalidOperationException { InnerException: IOException refused } && FileRefuses(refused);

    // Under the exclusive publish gate, on whichever thread holds it.
    private void WriteWaitingHeld()
    {
        if (_waiting is not { } waiting) return;
        PublishBatch(waiting);
        Waited(waiting);
    }

    // The same for a thread with nobody to tell — the timer's, another connection's: one attempt, and no second from
    // such a thread while the batch waits, as ACE makes none (measured, locking.md §6). Nothing the attempt meets
    // leaves it: the batch still waits, the file as it was, and its own connection's next attempt — a statement on its
    // own, a COMMIT, a ROLLBACK, the close (WriteWaiting, PublishNow) — makes the write again and reports what it
    // meets then.
    private void WriteWaitingUntold()
    {
        if (_waiting is not { Tried: false } waiting) return;
        waiting.Tried = true;
        try { WriteWaitingHeld(); }
        catch (Exception)
        {
            // its connection's next attempt meets it
        }
    }

    // The batch waits no longer: written — this channel reads its pages from the cache from now on, and the page locks
    // that waited with it go, after its closing slot write, as ACE's do — or lost with the connection, whose close
    // could not write it and lets its locks go with everything else (Dispose).
    private void Waited(PageBatch waiting)
    {
        HeldLock[] locked;
        lock (_waitingGate)
        {
            if (ReferenceEquals(_waiting, waiting))
            {
                _waiting = null;
                _cache.WaitsNoLonger(this);
                lock (_flushGate) _waitingTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
            locked = [.. waiting.Locked];
            waiting.Locked.Clear();
        }
        Interlocked.Increment(ref _waitingGeneration);
        foreach ((JetLockRegion region, int page, bool exclusive) in locked) _user!.Unlock(region, page, exclusive);
    }

    // The timer's: the wait is over, and the batch is written — tried once, as ACE tries once and not again while the
    // connection idles, its 5-second ticks included (measured, locking.md §6). A write that fails leaves the batch
    // waiting with its page locks held — the file is as it was (PublishBatch) — and nothing leaves this thread
    // (WriteWaitingUntold): the connection's next statement on its own, its COMMIT, its ROLLBACK or its close makes
    // the write again.
    private void WaitingDue()
    {
        try { _cache.PublishLocked(look: null, WriteWaitingUntold); }
        catch (Exception)
        {
            // the gate itself was not to be had — the channel is closing: the close writes what waits
        }
    }

    /// <summary>For another channel of this process, whose statement holds the exclusive publish gate while it waits
    /// for a lock (<see cref="WaitRefused"/>): writes this channel's waiting batch when its wait is over, as its own
    /// timer would were the gate free — ACE's is written while another connection of the process waits out its retries
    /// (measured, locking.md §5). The images the cache held of its pages are set aside first: what the waiting
    /// statement may have read of them (<see cref="PageCache.SetAside"/>). Tried once, as the timer's attempt is
    /// (<see cref="WriteWaitingUntold"/>).</summary>
    internal void WriteWaitingIfDue()
    {
        if (_waiting is not { Tried: false } waiting || Stopwatch.GetTimestamp() < Volatile.Read(ref waiting.Due)) return;
        foreach (int page in waiting.Images.Keys) _cache.SetAside(page);
        WriteWaitingUntold();
    }

    /// <summary>What this channel's user does between two attempts of a lock another user holds
    /// (<see cref="JetUserRegistration.BetweenAttempts"/>): waits <paramref name="delay"/>, and lets the waiting
    /// batches of the process's other channels be written meanwhile, as ACE writes one connection's while another
    /// waits for its lock. Holding the exclusive publish gate — a writing statement — it writes those whose wait is
    /// over itself, once it has slept; holding the shared one — a reading statement — it lets the gate go for the
    /// sleep, and what it read before is then older than what it reads after when a batch was published meanwhile
    /// (<see cref="OthersCommitted"/>).</summary>
    internal void WaitRefused(TimeSpan delay)
    {
        if (_cache.IsPublishing)
        {
            Thread.Sleep(delay);
            _cache.WriteDue(this);
        }
        else if (_cache.Yield(delay)) _yielded = true;
    }

    /// <summary>Whether another user has committed since this statement's scope looked — which drops the cache
    /// (<see cref="PageCache.RefreshIfOthersCommitted"/>) — or a batch was published while the statement had let the
    /// publish gate go to wait for a lock (<see cref="WaitRefused"/>).</summary>
    internal bool OthersCommitted()
    {
        bool yielded = _yielded;
        _yielded = false;
        return _cache.RefreshIfOthersCommitted(Handle) | yielded;
    }

    /// <summary>
    /// Writes one batch of page writes — a transaction's commit, a write outside one, or what waited to be written —
    /// as ACE does (docs/format/locking.md §6), under the publish gate the caller holds. New pages go first — one byte
    /// written at the end of the highest, then each in full; then, when two or more existing pages follow, this
    /// channel's commit slot is set to <c>00 00</c>; then the existing pages; and the batch ends with the slot set to
    /// its counter plus one. A channel with no slot writes the pages alone, in the same order.
    /// <paramref name="synchronous"/> says the batch is a COMMIT's or a design change's, which ACE writes inside the
    /// call.
    /// </summary>
    /// <remarks>
    /// <para>A write that fails part-way is not something ACE can be made to meet, so what follows is LibRed's own
    /// failure handling, not ACE's: the pages already published are put back from the batch's baselines, the
    /// file is cut back to where it ended, and the slot is put back to the value it had, since nothing the batch wrote
    /// remains — the caller's transaction is still open, to retry or roll back, and a batch that waited still waits.
    /// If a page cannot be put back, the slot
    /// is left as the batch left it — <c>00 00</c> for a batch of two or more existing pages, which says, truthfully,
    /// that the file is mid-write, and refuses every later open as a user killed mid-batch does — and the failure says
    /// the file is left mid-publish.</para>
    /// <para>Nothing here waits for another user: a registered user already holds the write lock on every existing
    /// page the batch writes (<see cref="LockForWrite"/>), and its caller releases them after the closing slot
    /// write.</para>
    /// </remarks>
    /// <returns>Whether there was a batch: false when it held no page, and nothing was written.</returns>
    private bool PublishBatch(PageBatch batch, bool synchronous = false)
    {
        // New pages first, ascending, as ACE writes them (locking.md §6).
        bool New(int p) => batch.New.Contains(p);
        byte[] imageOf(int p) => batch.Images[p];
        byte[]? baselineOf(int p) => batch.Baselines[p];
        int[] fresh = [.. batch.Images.Keys.Where(New).Order()];
        int[] ordered = [.. fresh, .. batch.Images.Keys.Where(p => !New(p)).Order()];
        int existing = ordered.Length - fresh.Length;

        ushort? counter = _commitSlot is null
            ? null
            : _commitCount ??= BinaryPrimitives.ReadUInt16LittleEndian(ReadFilePageOrNull(0).AsSpan(_commitSlot.Value));
        bool slotWritten = false;
        var published = new List<int>(ordered.Length);
        (long From, long To)? grown = null;
        try
        {
            if (fresh.Length > 0)
            {
                // ACE's one-byte write at the last byte of the highest new page, wherever the file ends — which is
                // what grows the file, and what leaves zeros below a page written past its end. Made twice by a
                // COMMIT and by a design change, once otherwise (measured).
                long last = (long)(fresh[^1] + 1) * PageSize - 1;
                long length = FileLengthOnDisk();
                for (int write = 0; write < (synchronous ? 2 : 1); write++)
                {
                    // By position, past the stream's buffer, as the slot is written (WriteCommitSlot).
                    try { RandomAccess.Write(Handle, [0], last); }
                    catch (IOException refused) when (FileRefuses(refused)) { throw CouldNotSave(refused); }
                    if (last >= length) grown = (length, last + 1);
                }
                if (grown is not null) _cache.SetFileLength(last + 1);
            }

            foreach (int page in ordered)
            {
                if (counter is not null && existing >= 2 && !New(page) && !slotWritten)
                {
                    WriteCommitSlot(0);
                    slotWritten = true;
                }
                byte[] image = imageOf(page);
                // A page past the end holding zeros is one the allocator stepped over to reach a page it took —
                // another user's, reserved and perhaps written since — and is never written: the one-byte write
                // above has grown the file over it, as ACE's does (locking.md §6).
                if (baselineOf(page) is null && IsZeroPage(image)) continue;
                WriteThroughUnderPublishLock(page, image);
                // The image is now the committed one, so a parse of it stays true: handed on, the next statement's
                // read of the page does not decode it again — each SQL statement is a transaction of its own, and
                // consecutive inserts write the same index leaves.
                if (batch.Parsed.TryGetValue(page, out object? parsed)) _cache.SetParsed(page, parsed);
                published.Add(page);
            }

            if (counter is { } previous && ordered.Length > 0)
            {
                ushort next = NextCommitCount(previous);
                WriteCommitSlot(next);
                slotWritten = true;   // a slot the file refused holds what it held: there is nothing of it to put back
                _commitCount = next;
            }
            if (ordered.Length > 0)
            {
                _cache.Published();
                FlushAtNextTick();
            }
        }
        catch (Exception publishFailure)
        {
            // The restore writes to the same file that just failed to accept a write, so they can fail
            // too — and if one does, the original cause must not be swallowed by the cleanup's exception.
            // Collect both: the caller needs the publish failure to know why the commit failed, and the
            // restore failure to know the file was left mid-publish rather than rolled back.
            List<Exception>? restoreFailures = null;
            for (int i = published.Count - 1; i >= 0; i--)
            {
                int page = published[i];
                try
                {
                    if (baselineOf(page) is { } baseline)
                    {
                        WriteThroughUnderPublishLock(page, baseline);
                    }
                    else
                    {
                        _cache.Remove(page);   // past the end of the file as it was: cut off below, or left unreferenced
                    }
                }
                catch (Exception restoreFailure)
                {
                    (restoreFailures ??= []).Add(
                        new IOException($"Could not restore page {page} after a failed commit publication.", restoreFailure));
                }
            }

            // The file this batch grew is cut back to where it ended — while the publish gate excludes this process's
            // other writers — unless another user has grown it further since: then the pages stay, unreferenced, rather
            // than cut that user's pages off.
            if (grown is { } growth)
            {
                try
                {
                    if (FileLengthOnDisk() <= growth.To)
                    {
                        lock (_io) _stream.SetLength(growth.From);
                        _cache.SetFileLength(growth.From);
                    }
                }
                catch (Exception restoreFailure)
                {
                    (restoreFailures ??= []).Add(
                        new IOException("Could not cut the file back after a failed commit publication.", restoreFailure));
                }
            }

            if (restoreFailures is null && slotWritten)
            {
                try { WriteCommitSlot(counter!.Value); }
                catch (Exception restoreFailure)
                {
                    restoreFailures = [new IOException("Could not restore the commit slot after a failed commit publication.", restoreFailure)];
                }
            }

            if (restoreFailures is null) throw;
            throw new AggregateException(
                "A commit publication failed and the already-published pages could not all be restored; " +
                "the file is left mid-publish.", [publishFailure, .. restoreFailures]);
        }
        return ordered.Length != 0;
    }

    // ACE's FlushFileBuffers (measured, locking.md §6): a connection ticks every 5 seconds from its open, and a tick
    // that finds pages written since the last flush, the last of them at least 2 seconds ago, flushes the database
    // file; a tick sooner after the last batch leaves it to the next. Nothing else flushes: not a COMMIT, not the
    // close. The timer runs only from a batch to the flush that covers it.
    // The tick is the one ACE reads the commit slots on, whose period is PageTimeout (measured).
    private static readonly TimeSpan FlushTick = JetEngineSettings.PageTimeout, FlushAfter = TimeSpan.FromSeconds(2);
    private readonly long _opened = Stopwatch.GetTimestamp();
    private readonly Lock _flushGate = new();
    private Timer? _flush;
    private long _lastBatch;
    private bool _flushPending, _closed;

    private TimeSpan UntilNextTick() =>
        TimeSpan.FromTicks(FlushTick.Ticks - Stopwatch.GetElapsedTime(_opened).Ticks % FlushTick.Ticks);

    /// <summary>Notes a batch written now, to be flushed at the first of this channel's ticks that comes two seconds
    /// or more after its last batch.</summary>
    private void FlushAtNextTick()
    {
        Volatile.Write(ref _lastBatch, Stopwatch.GetTimestamp());
        lock (_flushGate)
        {
            if (_flushPending || _closed) return;
            _flushPending = true;
            _flush ??= new Timer(static channel => ((PageChannel)channel!).FlushTicked(), this, Timeout.Infinite, Timeout.Infinite);
            _flush.Change(UntilNextTick(), Timeout.InfiniteTimeSpan);
        }
    }

    private void FlushTicked()
    {
        lock (_flushGate)
        {
            if (_closed) return;
            if (Stopwatch.GetElapsedTime(Volatile.Read(ref _lastBatch)) < FlushAfter)
            {
                _flush!.Change(UntilNextTick(), Timeout.InfiniteTimeSpan);
                return;
            }
            _flushPending = false;
            try { RandomAccess.FlushToDisk(Handle); }
            catch (IOException)
            {
                // the next batch's flush is tried in its turn
            }
        }
    }

    /// <summary>The file's length as it is now: for a registered user measured, since another user appends without
    /// telling this process until its slot is next read (locking.md §4); otherwise the length this process's channels
    /// keep, which only they change.</summary>
    private long FileLengthOnDisk() => _user is null
        ? _cache.FileLength
        : Math.Max(_cache.FileLength, RandomAccess.GetLength(Handle));

    private bool IsZeroPage(ReadOnlySpan<byte> page) => page[..PageSize].IndexOfAnyExcept((byte)0) < 0;

    /// <summary>The counter a batch stores after <paramref name="previous"/>: one more, little-endian 16-bit
    /// (page-00 §2.2), and after <c>FF FF</c> <c>00 01</c>, the value a fresh file's slot starts at (measured). A
    /// channel never counts on from a slot below that: no user takes the number of one, and an exclusive open is
    /// refused by <c>00 00</c> and <c>01 00</c> (<see cref="Open"/>).</summary>
    private static ushort NextCommitCount(ushort previous) =>
        previous == ushort.MaxValue ? JetUserRegistration.FirstCommitCount : (ushort)(previous + 1);

    /// <summary>Writes <paramref name="value"/> to this channel's commit slot: a 2-byte write at its offset in the
    /// file, handed to the OS at once as ACE's is, never by writing page 0 — every other user's slot is theirs —
    /// and the same bytes into the cached image of page 0, so readers in this process see what the file holds.</summary>
    private void WriteCommitSlot(ushort value)
    {
        int offset = _commitSlot!.Value;
        Span<byte> bytes = stackalloc byte[sizeof(ushort)];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
        // By position, past the stream's buffer: bytes the file refuses are not left there to be written later.
        try { RandomAccess.Write(Handle, bytes, offset); }
        catch (IOException refused) when (FileRefuses(refused)) { throw CouldNotSave(refused); }
        // A slot of this process's own: nothing for its channels, which share the cache, to refresh for.
        _cache.OwnSlotWritten(offset, bytes);

        // Copy-on-write, as every cached image is replaced rather than written into; not resident, the next read
        // takes it from the file, which already has it.
        if (_cache.TryGetArray(0, out byte[] cached))
        {
            byte[] page0 = cached.AsSpan(0, PageSize).ToArray();
            bytes.CopyTo(page0.AsSpan(offset));
            _cache.Adopt(0, page0);
        }
    }

    /// <summary>Runs a logical read against one committed page-set generation. Shared: other readers on this
    /// file run concurrently; only a publication excludes them. The outermost scope is a statement: the table locks
    /// it took for itself go when it ends, unless its result takes them over (<see cref="LockTable"/>,
    /// <see cref="HandBackResult"/>). With <paramref name="runAgain"/> — a scope the database's caller opens
    /// (<see cref="JetDatabase.ReadConsistent{T}"/>) — it is run again when it meets another user's commit
    /// (<see cref="Statement{T}"/>); one Core opens for itself is not.</summary>
    internal T ReadConsistent<T>(Func<T> action, bool runAgain = false) =>
        Statement(() => _cache.ReadConsistent(Handle, action), runAgain);

    /// <summary>Runs a logical write with every other reader and writer on this file excluded, so its pages
    /// publish as one unit. A statement, as <see cref="ReadConsistent{T}"/> is: one that succeeds inside a transaction
    /// still open when it returns leaves what it took of the global maps, and the AutoNumbers it drew, to be written
    /// ahead of the COMMIT before it lets the gate go — one that fails there, once rolled back, the AutoNumbers
    /// (<see cref="PublishAheadOfCommit"/>).
    /// <paramref name="runAgain"/> is as for <see cref="ReadConsistent{T}"/>.</summary>
    internal T WriteExclusive<T>(Func<T> action, bool runAgain = false) => Statement(() => _cache.PublishLocked(Handle, () =>
    {
        T result;
        try { result = action(); }
        catch when (_scopeDepth == 1)
        {
            PublishAheadOfCommit(failed: true);
            throw;
        }
        if (_scopeDepth == 1) PublishAheadOfCommit(failed: false);
        return result;
    }), runAgain);

    /// <summary>Runs <paramref name="scoped"/> — <see cref="ReadConsistent{T}"/>'s or <see cref="WriteExclusive{T}"/>'s
    /// work — in a scope of this channel, the outermost of which is a statement: run by the
    /// <see cref="StatementScope"/>, which with <paramref name="runAgain"/> runs it again when it meets another user's
    /// commit (<see cref="StatementScope.Run{T}"/>).</summary>
    private T Statement<T>(Func<T> scoped, bool runAgain)
    {
        // Part of another statement: an external database's scope, or one inside a scope that has already asked for
        // something (Asked). A stale read it meets is that statement's, and stays noted for its scope.
        if (StatementScope.Owner != this || _scopeDepth > 0 && _askedAt <= _scopeDepth)
        {
            BeginScope();
            try { return scoped(); }
            finally { EndScope(); }
        }
        // A statement of the database's caller, on its own: one Core opens for itself — the look's, a close's — is not.
        // What waits to be written is written first, as ACE's next statement on its own writes it before it takes its
        // first lock (measured, locking.md §5).
        if (runAgain && _scopeDepth == 0 && _active is null)
        {
            WriteWaiting();
            LookBeforeStatement();
        }
        return StatementScope.Run(scoped, runAgain);
    }

    /// <summary>Notes that the running scope has asked the database for something a later stale read makes as old as
    /// what the statement read itself: it consulted the catalog (<see cref="JetDatabase.Catalog"/>), took a table's lock
    /// (<see cref="LockTable"/>), or opened a transaction or a savepoint. A scope then opened inside it is part of its
    /// statement and is not run again on its own (<see cref="Statement{T}"/>). Nothing outside a scope.</summary>
    internal void Asked()
    {
        if (_scopeDepth != 0 && _scopeDepth < _askedAt) _askedAt = _scopeDepth;
    }

    /// <summary>The statement this channel's scopes belong to: its own, or — for the channel of a database another one's
    /// statements reach through an <c>IN</c> externaldatabase clause — that database's (<see cref="JetDatabase.External"/>).
    /// A stale read the scopes meet is that statement's (<see cref="StaleRead"/>), and it is that statement that is run
    /// again.</summary>
    internal StatementScope StatementScope { get; set; }

    /// <summary>The exception for a lock newly taken after another user committed, with <paramref name="message"/>
    /// (<see cref="StaleReadException"/>). Inside a scope, it is also noted as the statement's
    /// (<see cref="StatementScope.Note"/>) for the scope to answer whether or not the exception reaches it.</summary>
    internal StaleReadException StaleRead(string? message = null)
    {
        var stale = new StaleReadException(message);
        if (_scopeDepth > 0) StatementScope.Note(stale);
        return stale;
    }

    /// <summary>The stale read the running statement has met (<see cref="StaleRead"/>), when the frame at
    /// <paramref name="depth"/> of this channel's transaction is one the statement opened for itself — its implicit
    /// transaction, or its savepoint inside the caller's — and null otherwise. Such a frame holds what a run that is to
    /// be undone as though it had never been wrote, in this file — the statement's own database's, or an external
    /// database's it writes in:</summary>
    /// <remarks><list type="bullet">
    /// <item>its rollback keeps nothing only a failure keeps — the whole statement is run again, and counts its rows
    /// again (<see cref="RollbackTransaction"/>, <see cref="RollbackToSavepoint"/>,
    /// <see cref="RestoreKeptCounters"/>);</item>
    /// <item>its commit or release is refused with the same exception, unless it has been rolled back since the stale
    /// read was met and nothing has been written in it after (<see cref="CommitTransaction"/>,
    /// <see cref="ReleaseSavepoint"/>).</item>
    /// </list></remarks>
    private StaleReadException? StaleReadIn(int depth) =>
        _scopeDepth > 0 && depth > _scopeTransactionDepth ? StatementScope.Stale : null;

    /// <summary>Publishes, ahead of the open transaction's COMMIT, the pages it has taken out of the global free-pages
    /// map and the AutoNumbers it has drawn, and lets go of the maps' pages and of the tables' definition pages it has
    /// only counted on, as ACE writes page 1 and the TDEF page (its AutoNumber only) and lets them go about 500 ms
    /// after an INSERT inside a transaction (locking.md §5): another user can then reserve a run of its own and draw
    /// the next AutoNumber while the transaction is open, and none of them can take a page or an id this one took.
    /// Called at the end of each statement in the transaction, and what it gathers waits to be written as an implicit
    /// commit does (<see cref="PublishLater"/>), the pages locked until then: ACE's about 500 ms, a burst of statements
    /// as one batch, or the transaction's COMMIT or ROLLBACK when that comes first. For a statement that
    /// <paramref name="failed"/>, once its savepoint is rolled back, only the definition pages, as ACE writes a failed
    /// INSERT's AutoNumber early and lets the page go (measured).</summary>
    /// <remarks>
    /// <para>Only a registered user's transaction. The maps only after a statement that succeeded, and only when what it
    /// changed of them is pages taken — bits cleared, in place (<see cref="PageAllocator.TakenOnly"/>): a page it freed
    /// is still used by the committed rows until it commits, and a map it grew or converted cannot be split from the rest
    /// of its change. A definition page
    /// only when what it changed of it is counters (<see cref="CountersAheadOfCommit"/>). Otherwise the pages stay in
    /// the overlay, locked, and publish at COMMIT as before. Nor when another channel of this process has committed one
    /// of them since this transaction locked it — the commit-time conflict check is left to refuse that — or a rollback
    /// to an open savepoint would put an image of one back.</para>
    /// <para>What is published goes as one batch (<see cref="PublishBatch"/>), which moves this user's commit slot — a
    /// batch with no page changed writes nothing, a definition page the statement only counted on included — and the
    /// pages' locks go with it. The maps' pages leave the overlay: the next change to the maps in the transaction locks page 1
    /// again and reads it as the file has it then. A definition page stays in it with the transaction's counting on it,
    /// which goes onto the page as the file has it at the transaction's next lock of it, or at its COMMIT
    /// (<see cref="LockForUpdate"/>). A rollback gives back the pages its undone writes had taken
    /// (<see cref="PageAllocator.RollBackTo"/>), and keeps the AutoNumbers, which are the file's now.</para>
    /// </remarks>
    private void PublishAheadOfCommit(bool failed)
    {
        if (_active is not { } transaction || _user is not { } user || _readOnly) return;
        var images = new Dictionary<int, byte[]>();

        // Not while the free map's holder page is still the image found to be more than pages taken
        // (_mapsHeldBack): the maps are read and compared again only once the transaction has written it again.
        int[] holders = failed || _mapsHeldBack is { } held && ReferenceEquals(_overlay.GetValueOrDefault(held.Page), held.Image)
            && ReferenceEquals(_commitBaselines.GetValueOrDefault(held.Page), held.Baseline)
            ? []
            : Allocator.GlobalMapPages(page => _commitBaselines.GetValueOrDefault(page) is not null);
        int[] maps = [.. holders.Where(page => _commitBaselines.GetValueOrDefault(page) is not null)];
        var taken = new List<int>();
        foreach (int page in maps)
        {
            if (!_overlay.TryGetValue(page, out byte[]? image)) continue;   // locked to be read, left as it was
            byte[] baseline = _commitBaselines[page]!;
            int[]? pages = null;
            bool otherwise = transaction.RestoresImageOf(page) || !SamePage(page, baseline, ReadCommittedPageOrNull(page));
            if (otherwise || (pages = Allocator.TakenOnly(page, baseline, image)) is null)
            {
                if (!otherwise && page == holders[0]) _mapsHeldBack = (page, baseline, image);
                images.Clear();
                taken.Clear();
                maps = [];
                break;
            }
            images[page] = image;
            taken.AddRange(pages);
        }

        var definitions = new List<int>();
        foreach (int page in Counters.Pages())
        {
            if (CountersAheadOfCommit(transaction, page) is not { } image) continue;
            images[page] = image;
            definitions.Add(page);
        }
        if (maps.Length == 0 && definitions.Count == 0) return;

        // The batch waits to be written, and the pages' locks with it, as an implicit commit's does: ACE writes it
        // about 500 ms after the statement, with what else waits, or in its COMMIT's batch when that comes first
        // (measured, locking.md §5).
        PageBatch batch = Gather([.. images.Keys], page => images[page], page => _commitBaselines[page], _ => null);
        bool later = Defers && !_closing;
        if (later)
        {
            batch.Locked.AddRange(maps.Concat(definitions).Select(page => new HeldLock(JetLockRegion.WriteRead, page, true)));
            PublishLater(batch);
        }
        else PublishNow(batch);
        foreach (int page in maps)
        {
            _overlay.Remove(page);
            _overlayParsed.Remove(page);
            _commitBaselines.Remove(page);
            if (!later) user.Unlock(JetLockRegion.WriteRead, page, exclusive: true);
        }
        Allocator.TakenEarly(taken);
        foreach (int page in definitions)
        {
            _commitBaselines.Remove(page);
            if (!later) user.Unlock(JetLockRegion.WriteRead, page, exclusive: true);
            _publishedEarly[page] = images[page];
            // The AutoNumbers drawn are the file's now: kept through a rollback, as each is, with nothing left of them
            // for the rollback to write (RestoreKeptCounters).
            Counters.Published(page);
        }
    }

    /// <summary>What the open transaction publishes of definition page <paramref name="page"/> ahead of its COMMIT: the
    /// page as it locked it with the AutoNumbers it has drawn there — the counters kept through every rollback — and
    /// nothing else, as ACE's early write carries only the AutoNumber, its row and index counts written at COMMIT
    /// (locking.md §5). Null when the page is not one to let go: not locked by the transaction, or changed by it in
    /// more than counters (a design change), or carrying another counter kept through every rollback (a catalog
    /// table's counts), or changed in the file since it was locked, or one a rollback to an open savepoint would put
    /// an image of back.</summary>
    private byte[]? CountersAheadOfCommit(Transaction transaction, int page)
    {
        if (_commitBaselines.GetValueOrDefault(page) is not { } baseline || !_overlay.TryGetValue(page, out byte[]? image)
            || transaction.RestoresImageOf(page) || !SamePage(page, baseline, ReadCommittedPageOrNull(page)))
            return null;

        byte[] counted = (byte[])baseline.Clone();
        foreach (int offset in Counters.Offsets(page))
            image.AsSpan(offset, sizeof(int)).CopyTo(counted.AsSpan(offset));
        if (!SamePage(page, counted, image)) return null;

        byte[] published = (byte[])baseline.Clone();
        foreach (int offset in Counters.KeptThroughEveryRollback(page))
        {
            if (offset != _format.TdefLastAutoNumberOffset && offset != _format.TdefComplexAutoNumberOffset) return null;
            image.AsSpan(offset, sizeof(int)).CopyTo(published.AsSpan(offset));
        }
        return published;
    }

    // The outermost scope is a statement: it lets go of the results before it that were never read
    // (ConnectionLocks.StatementBegins), and notes how deep the transaction was as it began (StaleReadIn,
    // ScopeTransactionDepth). Opened by Statement, or by the StatementScope running this channel's statement.
    internal void BeginScope()
    {
        if (_scopeDepth++ != 0) return;
        _yielded = false;
        _designWritten = false;
        _statementSerial++;
        _askedAt = int.MaxValue;
        _scopeTransactionDepth = _active?.Depth ?? 0;
        Locks.StatementBegins();
    }

    /// <summary>How many frames the open transaction had as the running statement's outermost scope began — 0 with
    /// none open: the frames a result the statement hands back was opened inside
    /// (<see cref="ConnectionLocks.RolledBack"/>).</summary>
    internal int ScopeTransactionDepth => _scopeTransactionDepth;

    internal void EndScope()
    {
        // A design change on its own has written its batch inside the statement, and its long-value byte — the
        // first row's, which it read — goes with it there, as ACE's goes right after the batch (measured).
        if (--_scopeDepth == 0) Locks.StatementEnded(later: !_designWritten);
    }

    // Whether the running statement, on its own, has committed a design change: written inside the statement.
    private bool _designWritten;

    /// <remarks><paramref name="source"/> is a whole page the cache takes over as it stands — this channel's own
    /// copy of a write, an overlay page, or a committed baseline — so it must be one nothing writes into again.</remarks>
    private void WriteThroughUnderPublishLock(int pageNumber, byte[] source)
    {
        _locks?.EnterExclusive(pageNumber);
        try
        {
            // The cache holds plaintext and the disk holds ciphertext (for an encrypted file), so encrypt a copy
            // on the way to disk — the mirror of ReadPage's decrypt — while caching the plaintext. Page 0 is a
            // no-op inside the codec (never page-encrypted).
            ReadOnlySpan<byte> toDisk = source.AsSpan(0, PageSize);
            byte[]? encrypted = null;
            if (_codec is not null)
            {
                encrypted = source.AsSpan(0, PageSize).ToArray();
                lock (_io) _codec.EncryptPage(pageNumber, encrypted);
                toDisk = encrypted;
            }

            // Page 0 ends in the commit-slot table, and every slot but this user's own belongs to another user, who
            // writes it with no lock (locking.md §6). So page 0 is written up to the table and no further, and its
            // cached image takes the table from the file — every other user's slot as it is now, not as this
            // image last saw it. Our own slot is the batch's to write (PublishBatch).
            int table = pageNumber == 0 ? _format.CommitByteTableOffset : PageSize;
            if (table < PageSize) toDisk = toDisk[..table];

            // A page past the end of the file lies inside it by now: the batch's one-byte write grew the file over
            // its new pages first (PublishBatch).
            long offset = (long)pageNumber * PageSize;
            lock (_io)
            {
                try
                {
                    _stream.Seek(offset, SeekOrigin.Begin);
                    _stream.Write(toDisk);
                    // A partial write is shorter than the stream's buffer: handed to the OS now, as a whole page's goes.
                    if (table < PageSize) _stream.Flush(flushToDisk: false);
                }
                catch (IOException refused) when (FileRefuses(refused)) { throw CouldNotSave(refused); }
            }
            if (offset + PageSize > _cache.FileLength)
                _cache.SetFileLength(Math.Max(FileLengthOnDisk(), offset + PageSize));

            if (table < PageSize)
            {
                // The table is taken back as the file has it. The whole page is read — a read as long as the stream's
                // buffer goes straight to the file, where a short one would leave the start of page 1 sitting in that
                // buffer — and only the table is kept from it.
                byte[] merged = new byte[PageSize];
                ReadFromFile(0, merged);
                source.AsSpan(0, table).CopyTo(merged);
                source = merged;
            }

            // Write through: the pool now holds the just-written (plaintext) image, so a subsequent read (this
            // channel or any other on the file) sees it without touching disk.
            _cache.Adopt(pageNumber, source);
        }
        finally { _locks?.ExitExclusive(pageNumber); }
    }

    /// <summary>
    /// Begins a page-level transaction. Subsequent <see cref="WritePage(int, ReadOnlySpan{byte})"/> calls snapshot the
    /// original bytes of each page they touch, so <see cref="RollbackTransaction"/> can undo them.
    /// Reads continue to see writes made within the transaction (read-your-writes). Nesting is not
    /// supported.
    /// </summary>
    public Transaction BeginTransaction()
    {
        // Allowed read-only, as ACE allows it: nothing can be written into it, so it commits and rolls back nothing.
        if (_active is not null)
            throw new InvalidOperationException("A transaction is already in progress.");
        Asked();
        ClearTransactionState();
        _schemaDirty = false;
        _txPageCount = PageCount; // committed count at start (PageCount is still file-based while _active is null)
        return _active = new Transaction(new FrameMark(_txPageCount, Allocation: Allocator.State));
    }

    /// <summary>Commits the current transaction: publishes every buffered overlay page to disk and the shared
    /// cache — making the writes visible to other channels for the first time — as one batch
    /// (<see cref="PublishBatch"/>). No-op if no transaction is open. <paramref name="flush"/> hands the stream's
    /// buffer to the OS before returning — used by an explicit user commit, which ACE writes synchronously; an
    /// implicit per-statement autocommit passes false, and its batch then waits to be written where this channel's
    /// commits wait (<see cref="PublishLater"/>): the transaction is over, and the channel reads its pages from what
    /// waits. Neither forces the OS cache to disk: ACE calls
    /// FlushFileBuffers on its 5-second tick alone, never on commit or close, and so does LibRed
    /// (<see cref="FlushAtNextTick"/>). Refused for the implicit transaction of a
    /// statement that has met a stale read, which is left open for the caller to roll back
    /// (<see cref="StaleReadIn"/>).</summary>
    public void CommitTransaction(bool flush = true)
    {
        if (_active is null) return;
        if (_undoneFrom > 1 && StaleReadIn(1) is { } stale) throw stale;
        // The definition pages its design changes wrote, in the order they wrote them (LockAtCommit), ahead of the
        // counting and of MSysObjects' definition page.
        LockLeftToCommit();
        CatalogRewrite.StatementEnded();
        WriteCounts(0, failed: false);
        LookAtCommit();
        Allocator.ReturnGroups();
        ReclaimRetiredRecords();
        bool wrote = PublishTransaction(synchronous: flush, later: !flush && !_closing);
        Allocator.TakenEarly(null);   // the pages it took early are the committed file's now
        Counters.Clear();   // the counters it kept are on its TDEF pages
        // A commit that wrote something cannot be undone: its scope is not run again (Statement). One that left every
        // page as committed did nothing a second run would do twice.
        if (wrote && _scopeDepth > 0) StatementScope.NoteCommit();
        if (flush)
            lock (_io) _stream.Flush(flushToDisk: false);
    }

    // Whether the channel is closing (Closing): what it commits from then on is written at once, as ACE's close
    // writes it, and nothing waits.
    private bool _closing;

    /// <summary>The writes of a close, made once, before the channel lets anything go (<see cref="Dispose"/>): what
    /// waits to be written first, as ACE's close writes it (measured, locking.md §5), then
    /// <paramref name="ownBatch"/> — what a database's close writes of its own (<see cref="JetDatabase.Dispose"/>);
    /// a channel closed with no database has none. Nothing waits from here on.</summary>
    /// <remarks>What waits is tried twice, as ACE's close tries it (measured, locking.md §6): as the close begins,
    /// and with the close's own batch, which carries it (<see cref="PublishNow"/>) — on its own again when the close
    /// has no batch. A refusal of it by the file (<see cref="IsFileRefusal"/>) is not reported, as ACE's close
    /// reports none: what waited is lost with the connection, the file as it was, and the batch that was to carry it
    /// is not written. Anything else is thrown, and what still waits is lost with the connection.
    /// <para>A transaction still open is rolled back first, and its rollback's batch carries what waits: refused
    /// with it, ACE's close goes on to its two attempts and reports nothing (measured, locking.md §6). The rollback
    /// has then not put the allocator back, and the close makes no batch of its own.</para></remarks>
    internal void Closing(Action? ownBatch)
    {
        bool refused = false;
        try
        {
            if (_active is not null && !_readOnly)
            {
                bool waited = _waiting is not null;
                try { RollbackTransaction(); }
                catch (Exception failure) when (waited && IsFileRefusal(failure)) { ownBatch = null; }
            }
            _closing = true;   // made again, by the channel's own close after its database's, it finds nothing waiting
            void WriteWhatWaits()
            {
                try { WriteWaiting(); }
                catch (Exception failure) when (IsFileRefusal(failure)) { refused = true; }   // still waits
            }
            WriteWhatWaits();
            try { ownBatch?.Invoke(); }
            catch (Exception failure) when (refused && IsFileRefusal(failure))
            {
                // the batch was to carry what waited: refused with it, that was its second attempt (PublishNow)
            }
            if (refused) WriteWhatWaits();
        }
        finally
        {
            if (_waiting is { } lost) Waited(lost);
        }
    }

    /// <summary>The look at the global maps a commit makes, after the definition pages it counts on and before its batch
    /// is gathered, as ACE's does (measured, locking.md §3; <see cref="PageAllocator.Look"/>). A statement on its own
    /// that gave pages back — a chain's, or pages it holds to close — looks for them itself: granted, the chains go
    /// to the free map in its batch. A caller's <c>COMMIT</c> looks only when a look is due from before — a rollback's
    /// pages, an earlier statement's — and what its own statements gave back, each under its savepoint, waits for the
    /// session's next look. A statement that changed a table's design does not look as it ends. Nor does a read-only
    /// channel, which gives nothing back.</summary>
    /// <remarks>A write made through the Core API in a transaction with no savepoint is a statement on its own here,
    /// whoever opened the transaction: ACE has no such caller.</remarks>
    private void LookAtCommit()
    {
        if (_readOnly) return;
        if (_releasing.Exists(r => r.Own))
        {
            if (_schemaDirty) return;
            _lookedForStaged = Allocator.Look([.. _releasing.Where(r => r.AtLook && r.Own).Select(r => r.Page)]);
            if (_lookedForStaged) _releasing.RemoveAll(r => r.AtLook && r.Own);
        }
        else if (Allocator.IsLookDue && !(_scopeDepth > 0 && _scopeTransactionDepth == 0)) Allocator.Look();
    }

    /// <summary>The look at the global maps a statement on its own makes as it begins, once pages have been given back
    /// since the session last looked (<see cref="PageAllocator.Look"/>): in a transaction of its own, whose batch — page
    /// 1 and the slot — is written before the statement takes its first lock, as ACE's is; a look with nothing to set
    /// in the free map locks and reads page 1 and writes nothing. Refused — another user connected, or page 1 held past
    /// the retries — it is asked a second time, as ACE asks twice as a statement begins (measured), and the statement
    /// goes on without it.</summary>
    private void LookBeforeStatement()
    {
        if (_readOnly) return;
        for (int ask = 0; ask < 2 && Allocator.IsLookDue; ask++)
            WriteExclusive(() =>
            {
                BeginTransaction();
                try
                {
                    Allocator.Look();
                    CommitTransaction();   // written now: its batch holds no new page, and the stream nothing to flush
                }
                catch
                {
                    RollbackTransaction();
                    throw;
                }
                return true;
            });
    }

    /// <summary>Publishes the open transaction's pages as one batch (<see cref="PublishBatch"/>), once they are checked
    /// against what other channels and users have committed since, and ends it: its page and table locks go. Left open
    /// if the check or the publication fails, for the caller to roll back. Returns whether the batch wrote
    /// anything. <paramref name="synchronous"/>: the user's own COMMIT; a transaction that changed the design is
    /// written so whoever commits it (<see cref="PublishBatch"/>). <paramref name="later"/>: an implicit commit, whose
    /// batch waits to be written with its page locks held, where this channel's commits wait
    /// (<see cref="PublishLater"/>) — never a design change's, which ACE writes inside the statement.</summary>
    private bool PublishTransaction(bool synchronous = false, bool later = false)
    {
        bool wrote = false;
        // The catalog's definition page, where a statement asked for it at its batch (CatalogRewrite.Publishing).
        CatalogRewrite.Publishing();
        int[] pages = _overlay.Keys.ToArray();
        Array.Sort(pages);
        _cache.PublishLocked(Handle, () =>
        {
            // A definition page it let go of after publishing its AutoNumbers is locked again, briefly, and its counting
            // goes onto the page as the file has it now, as ACE's COMMIT does (locking.md §5): an AutoNumber another
            // user drew meanwhile, and a row another user counted, stay.
            foreach (int page in _publishedEarly.Keys.ToArray()) LockForUpdate(page, refuseStale: false);
            foreach (int page in pages)
            {
                byte[]? current = ReadCommittedPageOrNull(page);
                byte[]? baseline = _commitBaselines[page];
                // A page this transaction appended that the file now reaches — another user or channel grew it past
                // the page — conflicts only where both wrote it: a zero page on either side is one that only keeps the
                // file contiguous, and the publication leaves the other's (PublishBatch).
                if (!SamePage(page, baseline, current)
                    && !(baseline is null && current is not null && (IsZeroPage(current) || IsZeroPage(_overlay[page]))))
                    throw new InvalidOperationException(
                        $"Transaction write conflict on page {page}: another connection committed a change to this page.");
            }

            // And what the transaction merely READ and relied on. Evaluated here, inside the publication lock,
            // so nothing can change between the check and the publish it guards.
            foreach ((Func<bool> stillHolds, string violation, _) in _dependencies)
                if (!stillHolds())
                    throw new InvalidOperationException(violation);

            // Keep the transaction open until every page has published: a failure part-way puts the published
            // ones back from their validated committed baselines, so the caller can still roll back.
            PageBatch batch = Gather(pages, page => _overlay[page], page => _commitBaselines[page],
                page => _overlayParsed.GetValueOrDefault(page), _changedOnce);
            int[] locked = LockedPages();
            // Not a design change's, nor what a statement commits after it has written one: ACE writes a design
            // change, whole, inside the statement.
            bool waits = later && !_schemaDirty && !_designWritten && Defers;
            if (waits)
            {
                // Left to be written, the pages' locks with it, as ACE leaves an implicit commit (locking.md §5).
                batch.Locked.AddRange(locked.Select(page => new HeldLock(JetLockRegion.WriteRead, page, true)));
                locked = [];
                wrote = PublishLater(batch);
            }
            // Else the batch ends with its slot write, and its page locks go now, as ACE's do (locking.md §6).
            else
            {
                wrote = PublishNow(batch, synchronous || _schemaDirty);
                // A design change on its own lets go of everything inside the statement (EndScope).
                if (_schemaDirty && _scopeDepth > 0 && _scopeTransactionDepth == 0) _designWritten = true;
            }
            _active = null;
            // The pages it freed are now the session's: to hold until close, or to give back at its next look — which
            // is due, unless the commit has just made it (LookAtCommit).
            bool looked = _lookedForStaged;
            foreach ((int page, bool atLook, bool own) in _releasing)
            {
                if (atLook) Allocator.GiveBackAtLook(page);
                else if (looked && own) _released.Add(page);
                else GiveBack(page, atLook: false);
            }
            ClearTransactionState();
            Unlock(locked);
            // And its table and referenced-key locks, as ACE's go at COMMIT (locking.md §5) — the keys' with the
            // batch, when that waits.
            Locks.TransactionEnded(keysLater: waits);
            _statementSerial++;   // a table read under them asks again (StatementSerial)
            if (_schemaDirty) _cache.MarkSchemaChanged();
            _schemaDirty = false;
        });
        return wrote;
    }

    /// <summary>
    /// Rolls the current transaction back by discarding its overlay. Nothing the transaction wrote ever reached
    /// disk or the shared cache, so there is nothing to restore, truncate or flush. No-op if none is open.
    /// <paramref name="failed"/> says a statement failed, rather than a ROLLBACK asked for it (see
    /// <see cref="KeepThroughRollback"/>) — and is not heeded for the implicit transaction of a statement that has met
    /// a stale read, which did not fail but is to be run again (<see cref="StaleReadIn"/>).
    /// </summary>
    public void RollbackTransaction(bool failed = false)
    {
        if (_active is null) return;
        if (failed) KeepCountsOfFailure(0, depth: 1);
        bool stale = StaleReadIn(1) is not null;
        failed &= !stale;
        int tables = Locks.TablesOpen;
        Locks.RolledBack(depth: 1);   // the results handed back inside it are closed, as ACE's readers are
        Storage.PageAllocator.AllocationState? allocation = _active.MarkAt(new Savepoint(0)).Allocation;
        if (allocation is not null) Allocator.LockGlobalMapsFor(allocation);
        // Its page locks go last: the kept counters below are written back onto TDEF pages it may hold, and a page
        // still held is written without waiting for another user.
        int[] locked = LockedPages();
        ClearTransactionState();   // including the staged releases: a rolled-back free frees nothing
        _schemaDirty = false;
        _active = null;
        try
        {
            ResyncFormatVersion();   // a discarded format raise must not stay raised in memory
            // What the rollback writes is gathered into two transactions of its own, each published as one batch, a page
            // it leaves as committed not at all: first the AutoNumbers drawn, as ACE writes them at once, then the global
            // maps put right and the counting a failure keeps, as ACE's rollback writes them (locking.md §6).
            foreach (bool failedOnly in (ReadOnlySpan<bool>)[false, true])
            {
                BeginTransaction();
                try
                {
                    // A statement that failed on its own looks at the maps at once for the pages its undone writes took,
                    // as ACE's does: while the look is refused, once for each table it has open — the last after the
                    // definition pages of the counts it keeps (measured: an INSERT refused beside another user, one
                    // probe; an INSERT … SELECT refused page 1 — the probe and 21 attempts, twice). A ROLLBACK leaves
                    // them to the session's next look.
                    if (failedOnly && allocation is not null) Allocator.RollBackTo(allocation);
                    for (int table = 1; failedOnly && failed && table < tables && Allocator.IsLookDue; table++) Allocator.Look();
                    RestoreKeptCounters(failed, onCommitted: true, failedOnly);
                    if (failedOnly && failed && Allocator.IsLookDue) Allocator.Look();
                    // What a statement's failure keeps waits to be written, as ACE writes it about 500 ms after the
                    // statement (measured, locking.md §6); the AutoNumbers, and everything of a ROLLBACK, at once.
                    PublishTransaction(later: failedOnly && failed && !_closing);
                }
                catch
                {
                    Unlock(LockedPages());
                    ClearTransactionState();
                    _active = null;
                    throw;
                }
            }
        }
        finally
        {
            // The counters were this transaction's: written or not — a rollback whose own writes fail — they are no
            // later transaction's to write.
            Counters.Clear();
            Unlock(locked);
            // An UPDATE on its own that failed keeps its referenced keys' bytes with what waits, as ACE's lets its
            // pages go at once and those bytes about 500 ms after; an INSERT's go at once (measured, locking.md §5).
            Locks.TransactionEnded(keysLater: failed && Locks.Updates && !_closing);
            _statementSerial++;   // a table read under its locks asks again (StatementSerial)
            if (stale) _undoneFrom = 1;
        }
    }

    /// <summary>Notes <paramref name="value"/> as the counter at <paramref name="offset"/> of TDEF page
    /// <paramref name="page"/> that the open transaction just wrote, for a rollback to keep — with
    /// <paramref name="failedOnly"/>, only the rollback of a statement that failed, and only once
    /// <see cref="TdefCounters.Accept"/> has accepted it.</summary>
    internal void KeepThroughRollback(int page, int offset, int value, bool failedOnly = false)
    {
        if (_active is null) return;
        if (!Counters.TryGetBaseline(page, offset, out int? baseline))
            baseline = ReadCommittedPageOrNull(page) is { } committed && PageHeader.ReadType(committed) == PageType.TableDefinition
                ? BinaryPrimitives.ReadInt32LittleEndian(committed.AsSpan(offset))
                : null;
        Counters.Note(page, offset, baseline, value, failedOnly);
    }

    /// <summary>Takes back usage-map record <paramref name="row"/> of page <paramref name="page"/>, flagged deleted
    /// with its bytes still in place: inside a statement of a user transaction — run under a savepoint — when the
    /// transaction commits, as ACE takes back a retired map record's bytes then (see
    /// <c>SchemaEditor.RetireMapRecords</c>); otherwise now, as ACE does for a statement on its own (measured: a
    /// DROP TABLE's records each slide as they go).</summary>
    internal void ReclaimAtCommit(int page, int row)
    {
        _reclaimAtCommit.Add((page, row));
        if (!InUserTransaction) ReclaimRetiredRecords();
    }

    /// <summary>Takes back each retired map record still flagged — a savepoint rollback may have put one back.</summary>
    private void ReclaimRetiredRecords()
    {
        foreach ((int page, int row) in _reclaimAtCommit)
        {
            byte[] bytes = ReadPage(page).Span.ToArray();
            if (DataPage.ReadSlot(bytes, Format, row).Flags != RowSlotFlags.Deleted) continue;
            DataPage.ReclaimRow(bytes, Format, row);
            WritePage(page, bytes);
        }
        _reclaimAtCommit.Clear();
    }

    /// <summary>Writes each kept counter back onto its TDEF — where that page still is one, the table not having
    /// been created by the writes just undone. Into the enclosing transaction after a savepoint rollback, as the
    /// value written where the overlay still holds the page; with <paramref name="onCommitted"/>, after the
    /// transaction's, and onto a page the overlay no longer holds, as the change written on top of what is committed
    /// now. A rollback no statement's failure caused takes back what only a failure keeps, which no
    /// later rollback then writes back either. With <paramref name="only"/>, only the counters only a failure keeps
    /// (true), or only those every rollback keeps (false).</summary>
    private void RestoreKeptCounters(bool failed, bool onCommitted, bool? only = null)
    {
        foreach ((int page, int offset, int? baseline, int value) in Counters.ToRestore(failed, only))
        {
            // A page the overlay no longer holds is the committed page — which another user may have moved on since an
            // early publication let it go — and takes the change, as after the transaction's rollback.
            bool ontoCommitted = onCommitted || !_overlay.ContainsKey(page);
            if (page >= PageCount || ontoCommitted && baseline is null) continue;
            byte[] tdef = ReadPage(page).Span.ToArray();
            int current = BinaryPrimitives.ReadInt32LittleEndian(tdef.AsSpan(offset));
            int kept = ontoCommitted ? unchecked(current + value - baseline!.Value) : value;
            if (PageHeader.ReadType(tdef) != PageType.TableDefinition || current == kept) continue;
            BinaryPrimitives.WriteInt32LittleEndian(tdef.AsSpan(offset), kept);
            WritePage(page, tdef);
        }
    }

    /// <summary>Drops everything the open transaction accumulated — its unpublished pages, the images they
    /// were derived from, the conditions its writes depend on, and the page releases it staged. A commit has
    /// already moved the releases into the session's committed list before calling this; a rollback has not,
    /// which is the whole difference between them.</summary>
    private void ClearTransactionState()
    {
        _reclaimAtCommit.Clear();
        _taken.Clear();
        _unlocked.Clear();
        _changed.Clear();
        _changedOnce.Clear();
        CatalogRewrite.TransactionEnded();
        _countsAtStatementEnd.Clear();
        _countsStanding = 0;
        _overlay.Clear();
        _overlayParsed.Clear();
        _commitBaselines.Clear();
        _publishedEarly.Clear();
        _mapsHeldBack = null;
        _lockAtCommit.Clear();
        _dependencies.Clear();
        _dependencyKeys.Clear();
        _releasing.Clear();
        _lookedForStaged = false;
    }

    /// <summary>
    /// Raises the file's format version byte (page 0, <c>0x14</c>) to <paramref name="version"/>, in place,
    /// clears the minor byte at <c>0x15</c> as ACE's own raise does — to <c>0x00</c> whatever the target, even
    /// <c>0x03</c>, whose created files carry <c>0x01</c> — and swaps <see cref="Format"/> to match. Returns false — writing nothing — when the file already meets it,
    /// so callers can call this unconditionally.
    /// </summary>
    /// <remarks>
    /// The write goes through <see cref="WritePage(int, ReadOnlySpan{byte})"/> rather than to the stream, so it joins the calling
    /// statement's transaction overlay: the upgrade commits with the DDL that needed it, or is discarded with
    /// it. Page 0 is never page-encrypted, so the write is byte-transparent even on an encrypted file.
    /// Only those two bytes move. The ACE format classes above 0x02 override nothing but
    /// <see cref="JetFormatBase.Version"/> — same page size, same offsets — so the swap changes what the
    /// database reports about itself and nothing about how it is parsed.
    /// </remarks>
    internal bool RaiseFormatVersion(byte version)
    {
        byte[] page0 = ReadPage(0).Span.ToArray();
        if (JetFormatBase.ReadVersionByte(page0) >= version) return false;

        // A Jet MDB carries the "Standard Jet DB" identifier, which JetFormatBase.Detect pairs with version
        // 0x00/0x01 only. Raising one to an ACE version writes a file nothing can reopen — not LibRed, not
        // Access. JetDatabase refuses to create that same pair; refuse to upgrade into it too.
        if (!Format.IsAccdb)
            throw new NotSupportedException(
                $"Cannot raise this database to version 0x{version:X2}: it is a Jet MDB " +
                $"(\"{JetFormatBase.JetIdentifier}\"), and only an ACCDB can take that version. " +
                "The statement needs a data type this format cannot store.");

        Format.WriteVersion(page0, version, minor: 0x00);
        // Page 0 is locked where the statement that raises the version locks it, after the pages its version
        // properties take (SchemaEditor.DeclareMinimumVersion) — or as it commits.
        LockAtCommit(0);
        WritePage(0, page0);
        _format = JetFormatBase.FromVersionByte(version);
        return true;
    }

    /// <summary>Re-derives <see cref="Format"/> from the version byte now visible on page 0 — after a rollback
    /// that may have discarded a raise, and when another handle's schema change becomes visible, since a raise
    /// is something ANOTHER connection can do to this file and this one would otherwise go on reporting the
    /// version the file had when it opened. Only on those paths, so it costs nothing in the ordinary case, and
    /// page 0 is cached by then.</summary>
    internal void ResyncFormatVersion()
    {
        long generation = _cache.SchemaGeneration;
        byte onDisk = JetFormatBase.ReadVersionByte(ReadPageShared(0).Span);
        _seenSchemaGeneration = generation;
        if ((byte)_format.Version == onDisk) return;
        try
        {
            _format = JetFormatBase.FromVersionByte(onDisk);
        }
        catch (NotSupportedException)
        {
            // A version byte this build does not know is not a reason to fail a rollback. The open already
            // decided how to read the file — JetFormatBase.Detect reads an unknown ACE byte with the latest
            // known layout — and re-deriving it strictly here disagrees with that decision, so every rollback
            // on such a file threw although the file had opened and read perfectly well. The format the open
            // chose stands.
        }
    }

    /// <summary>Opens a savepoint in the current transaction; pass the handle to
    /// <see cref="RollbackToSavepoint"/> or <see cref="ReleaseSavepoint"/>.</summary>
    public Savepoint CreateSavepoint()
    {
        if (_active is null)
            throw new InvalidOperationException("No transaction is in progress.");
        Asked();
        return _active.Save(new FrameMark(_txPageCount, _releasing.Count, _dependencies.Count,
            Allocation: Allocator.State, TableLockCount: Locks.TransactionLockCount,
            StatementCountCount: _countsAtStatementEnd.Count, ChangedCount: _changed.Count));
    }

    /// <summary>Rolls the transaction back to <paramref name="savepoint"/>: undoes every write made since it was
    /// created and drops pages allocated after it, leaving the savepoint (and the transaction) open.
    /// <paramref name="failed"/> as for <see cref="RollbackTransaction"/>, the savepoint a statement opened for itself
    /// as its implicit transaction.</summary>
    public void RollbackToSavepoint(Savepoint savepoint, bool failed = false)
    {
        if (_active is null)
            throw new InvalidOperationException("No transaction is in progress.");
        FrameMark mark = _active.MarkAt(savepoint);
        if (failed) KeepCountsOfFailure(mark.StatementCountCount, savepoint.Index + 1);
        bool stale = StaleReadIn(savepoint.Index + 1) is not null;
        failed &= !stale;
        // The rows written since it are undone, and the statement rolled back rewrites nothing at its end.
        _countsAtStatementEnd.RemoveRange(mark.StatementCountCount, _countsAtStatementEnd.Count - mark.StatementCountCount);
        _countsStanding = Math.Min(_countsStanding, mark.StatementCountCount);
        CatalogRewrite.StatementRolledBack();
        // The page changes its frame noted are forgotten with the writes.
        for (int i = _changed.Count - 1; i >= mark.ChangedCount; i--) _changedOnce.Remove(_changed[i]);
        _changed.RemoveRange(mark.ChangedCount, _changed.Count - mark.ChangedCount);
        int[] unlocked = RestoreOverlay(_active.TakeForRollbackTo(savepoint), mark.PageCount);
        // Before the allocator's rollback, which may itself hold pages the undone writes took (PageAllocator.RollBackTo).
        _releasing.RemoveRange(mark.ReleaseCount, _releasing.Count - mark.ReleaseCount);
        try
        {
            // Locked once the overlay is restored, which lets go of every page the frame first locked: the maps' pages
            // among them when the transaction published them early since (PublishAheadOfCommit).
            if (mark.Allocation is { } allocation)
            {
                Allocator.LockGlobalMapsFor(allocation);
                Allocator.RollBackTo(allocation);
            }
            // Before the pages first written after the savepoint are let go: a kept counter goes back onto a TDEF
            // page among them, which is then written again without waiting for another user.
            RestoreKeptCounters(failed, onCommitted: false);
        }
        finally
        {
            // The page locks the frame first took go with its writes. Its table locks stay to the end of the
            // transaction: a table a failed statement wrote, or one rolled back in a nested transaction, refuses
            // another connection's ALTER TABLE until ACE's outer transaction ends (measured).
            Unlock(unlocked);
            Locks.RolledBack(savepoint.Index + 1);   // a result handed back inside the frame is closed with it
        }
        // The writes that needed them are undone, so the conditions are no longer anything to hold the commit to —
        // and a key they held is free to be registered again by a write made after the rollback.
        _dependencies.RemoveRange(mark.DependencyCount, _dependencies.Count - mark.DependencyCount);
        _dependencyKeys.Clear();
        foreach ((_, _, object? key) in _dependencies)
            if (key is not null) _dependencyKeys.Add(key);
        if (stale) _undoneFrom = savepoint.Index + 1;
    }

    /// <summary>Releases <paramref name="savepoint"/>, merging its changes into the enclosing scope. Only the
    /// innermost open savepoint may be released. Refused, as <see cref="CommitTransaction"/> is, for the savepoint of
    /// a statement that has met a stale read, which is left open for the caller to roll back.</summary>
    public void ReleaseSavepoint(Savepoint savepoint)
    {
        if (_active is null)
            throw new InvalidOperationException("No transaction is in progress.");
        if (_undoneFrom > savepoint.Index + 1 && StaleReadIn(savepoint.Index + 1) is { } stale) throw stale;
        // Its rows' counting stays with the transaction, whose COMMIT writes it (CountAtStatementEnd).
        CatalogRewrite.StatementEnded();
        _active.Release(savepoint);
        Locks.FrameReleased(savepoint.Index + 1);
    }

    /// <summary>Restores the overlay to a savepoint: each before-image is re-applied newest-first so the oldest
    /// snapshot wins for a page touched in several frames — a <c>null</c> image means the page was absent at the
    /// savepoint, so drop it. The logical page count is reset, dropping overlay pages the rolled-back frames
    /// allocated. Nothing touches disk or the shared cache; the overlay never left this channel. Returns the pages
    /// whose write locks the dropped baselines held — those first written after the savepoint — for the caller to let
    /// go of (see <see cref="LockForWrite"/>).</summary>
    private int[] RestoreOverlay(List<KeyValuePair<int, byte[]?>> before, int pageCount)
    {
        foreach (var (page, image) in before)
        {
            if (image is null) _overlay.Remove(page);
            else _overlay[page] = image;
            _overlayParsed.Remove(page);
        }
        _txPageCount = pageCount;
        _lockAtCommit.RemoveAll(l => !_overlay.ContainsKey(l.Page));
        var unlocked = new List<int>();
        foreach (int page in _commitBaselines.Keys.Where(p => !_overlay.ContainsKey(p)).ToArray())
        {
            if (_commitBaselines[page] is not null && _user is not null && !_unlocked.Remove(page)) unlocked.Add(page);
            _commitBaselines.Remove(page);
        }
        // A definition page let go after an early publication, and first written in a frame rolled back, is the file's
        // again: the transaction has nothing on it but the AutoNumbers it published (RestoreKeptCounters).
        foreach (int page in _publishedEarly.Keys.Where(p => !_overlay.ContainsKey(p)).ToArray())
            _publishedEarly.Remove(page);
        ResyncFormatVersion();   // page 0 may have been one of the restored images
        return [.. unlocked];
    }

    private byte[]? ReadCommittedPageOrNull(int pageNumber)
    {
        // What this channel has committed and not yet written is committed, to it (_waiting).
        if (_waiting is { } waiting && waiting.Images.TryGetValue(pageNumber, out byte[]? unwritten)) return unwritten;
        return ReadFilePageOrNull(pageNumber);
    }

    // The page as the file has it — through the cache — or null past the file's end.
    private byte[]? ReadFilePageOrNull(int pageNumber)
    {
        int committedPageCount = (int)(_cache.FileLength / PageSize);
        if (pageNumber < 0 || pageNumber >= committedPageCount) return null;

        // The cache's own array serves: it is never written into (a store replaces it), and a baseline is only
        // compared and, on a failed publish, written back — so a copy of it bought nothing, once per page a
        // transaction touched and again for each page at commit.
        if (_cache.TryGetArray(pageNumber, out byte[] cached)) return cached;

        _locks?.EnterShared(pageNumber);
        try
        {
            if (_cache.TryGetArray(pageNumber, out cached)) return cached;
            var buffer = new byte[PageSize];
            ReadFromFile(pageNumber, buffer);
            _cache.Adopt(pageNumber, buffer); // a baseline is only ever compared or published, never written into
            return buffer;
        }
        finally { _locks?.ExitShared(pageNumber); }
    }

    // One array is one image: the cache replaces an array rather than writing into it, so a baseline that is still
    // the committed array has not changed. Only a page reloaded since (evicted, read back) needs its bytes compared.
    // Page 0's commit-slot table is not part of it: every batch, ours or another user's, changes a slot there, and
    // no page write carries the table (WriteThroughUnderPublishLock), so a difference confined to it is no conflict.
    internal bool SamePage(int page, byte[]? left, byte[]? right) =>
        ReferenceEquals(left, right)
        || left is not null && right is not null
            && left.AsSpan(0, page == 0 ? _format.CommitByteTableOffset : PageSize)
                .SequenceEqual(right.AsSpan(0, page == 0 ? _format.CommitByteTableOffset : PageSize));

    /// <summary>Retrieves a higher-layer parse of a page previously stored via <see cref="SetParsedPage"/>
    /// (e.g. an index page's decoded entries), or false if none is cached. The parse is dropped automatically
    /// when the page is written (any channel) or evicted, so a hit is always consistent with the current bytes.</summary>
    internal bool TryGetParsedPage(int pageNumber, out object? parsed)
    {
        // A page buffered in this transaction's overlay has uncommitted bytes; the shared parsed cache reflects
        // the committed image, so it is served from the transaction's own parses instead.
        if (_active is not null && _overlay.ContainsKey(pageNumber))
            return _overlayParsed.TryGetValue(pageNumber, out parsed);
        return TryGetCommittedParsed(pageNumber, out parsed);
    }

    // The parse of the page as this channel has it committed: its waiting batch's (_waiting), else the cache's.
    private bool TryGetCommittedParsed(int pageNumber, out object? parsed) =>
        _waiting is { } waiting && waiting.Images.ContainsKey(pageNumber)
            ? waiting.Parsed.TryGetValue(pageNumber, out parsed)
            : _cache.TryGetParsed(pageNumber, out parsed);

    /// <summary>Caches a higher-layer parse of a (resident) page so repeated reads — e.g. a B-tree descent that
    /// re-visits the same root/internal pages — can skip re-decoding it. The caller must not mutate the object
    /// afterwards, as it is shared with other readers of the same file.</summary>
    internal void SetParsedPage(int pageNumber, object parsed)
    {
        // A transaction-local parse goes with the transaction's bytes, never onto the shared (committed) entry.
        if (_active is not null && _overlay.ContainsKey(pageNumber))
        {
            _overlayParsed[pageNumber] = parsed;
            return;
        }
        // Nor does the parse of a page that waits to be written: the cache still holds the image before it.
        if (_waiting is { } waiting && waiting.Images.ContainsKey(pageNumber))
        {
            waiting.Parsed[pageNumber] = parsed;
            return;
        }
        _cache.SetParsed(pageNumber, parsed);
    }

    public void Flush()
    {
        lock (_io) _stream.Flush(flushToDisk: true);
    }

    /// <summary>Closes the channel: makes the close's writes (<see cref="Closing"/>) and lets go of everything it
    /// holds, each thing whatever letting go of the one before it met; what the steps met is reported once all have
    /// run. A transaction still open is discarded.</summary>
    /// <remarks>A channel is one connection's, and its close is that connection's call: a second call, and one made
    /// while another thread is still inside the first, lets go of nothing again and returns at once.</remarks>
    public void Dispose()
    {
        // Everything is let go once: the cache and the lock manager are counted.
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        // Each thing the channel holds is let go whatever letting go of the one before it met; what the steps met is
        // reported once all have run.
        List<Exception>? met = null;
        void LetGo(Action step)
        {
            try { step(); }
            catch (Exception failure) { (met ??= []).Add(failure); }
        }

        // A transaction left open publishes nothing; the pages it held are let go for the other channels and users.
        if (_active is not null)
        {
            LetGo(() => Unlock(LockedPages()));
            LetGo(ClearTransactionState);
            _active = null;
        }
        // The close's writes, where a database's close has not made them with its own (Closing).
        LetGo(() => Closing(ownBatch: null));
        LetGo(Locks.ChannelClosing);
        if (!_readOnly)
            LetGo(() => { lock (_io) _stream.Flush(flushToDisk: false); });
        LetGo(() => _user?.Closing());   // its look at the commit slots, the database still open (locking.md §6)
        LetGo(() =>
        {
            lock (_flushGate)
            {
                _closed = true;   // a close flushes nothing (FlushAtNextTick)
                _flush?.Dispose();
                _waitingTimer?.Dispose();
            }
        });
        LetGo(() => _cache.WaitsNoLonger(this));
        LetGo(_stream.Dispose);
        LetGo(() => _user?.Dispose());   // deregisters, once the file is closed as ACE closes it first, and deletes the lock file
        LetGo(() => PageCache.ReleaseKey(_identity));   // last channel on this file drops the shared pool
        if (_ownsLocks) LetGo(() => MonitorLockManager.ReleaseKey(_identity));   // and the shared lock manager

        if (met is [var only]) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(only);
        if (met is { Count: > 1 }) throw new AggregateException("Closing the database met more than one failure.", met);
    }

    // Set by the first Dispose, on whichever thread makes it.
    private int _disposed;
}

/// <summary>The kinds of write a read-only database refuses, each with its own message from ACE.</summary>
public enum ReadOnlyWrite
{
    /// <summary>An SQL INSERT or UPDATE: <i>"Operation must use an updateable query."</i></summary>
    Row,
    /// <summary>An SQL DELETE: <i>"Could not delete from specified tables."</i></summary>
    RowDelete,
    /// <summary>A change to a table's design, or the drop of a table, index or query:
    /// <i>"Cannot modify the design of table 'X'. It is in a read-only database."</i></summary>
    Design,
    /// <summary>A new query (CREATE VIEW/PROCEDURE), a make-table query, or a row written through the table API
    /// rather than SQL — as a DAO recordset's AddNew, Edit and Delete are (all verified):
    /// <i>"Cannot update. Database or object is read-only."</i></summary>
    DatabaseOrObject,
}
