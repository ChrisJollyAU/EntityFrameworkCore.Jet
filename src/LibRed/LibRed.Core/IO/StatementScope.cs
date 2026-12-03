namespace LibRed.IO;

/// <summary>The statement a channel's scopes belong to: the stale read it has met, whether something it wrote has been
/// committed, and the running of it again. One per database's channel, its <see cref="Owner"/>; the channel of an
/// external database a statement reaches through an <c>IN</c> externaldatabase clause holds its database's
/// (<see cref="JetDatabase.External"/>), so a stale read met or a commit made there is that statement's, and it is
/// that statement that is run again.</summary>
/// <remarks>A statement that took a lock only after another user committed (<see cref="PageChannel.StaleRead"/>) — a
/// page's write lock, or a table's lock — read or planned against what may be older than the file: a page the other
/// user changed, a table whose design it changed. That is the statement's, whatever became of the exception that said
/// so: one caught on its way — by a trial of a subquery, say, which then runs it another way — leaves the statement no
/// less stale. So the scope remembers it (<see cref="Stale"/>), and until the scope ends the statement can leave
/// nothing behind: its commit, or its savepoint's release, is refused with the same exception until what it wrote is
/// rolled back, and its rollback is one of a run that never was, not of a statement that failed
/// (<see cref="PageChannel.StaleReadIn"/>). Run again (<see cref="Run{T}"/>), it runs in a new scope, which looks at
/// the other users' slots, re-reads the catalog, and binds and plans afresh — where ACE in its place reads the page
/// again under its lock and qualifies each row again on it, which only the statement's executor can do — whether
/// the run ended in that exception, in another, or in a result. After <see cref="Attempts"/> runs the exception stands, with ACE's message for what could not be locked.
/// <para>A scope opened inside one that has already asked the database for something
/// (<see cref="PageChannel.Asked"/>) — as <c>EXEC</c> has looked its stored query up, and read its arguments, before it
/// runs the query — is part of that scope's statement: what the enclosing scope read is as old as what it read itself,
/// so it is not run again on its own, and the stale read is the enclosing scope's, which runs the whole again. One
/// opened inside a scope that has asked for nothing yet — a caller's scope round several statements — is a statement of
/// its own, run again on its own inside the enclosing scope, which neither ends nor lets go of what it holds meanwhile;
/// the stale read left after its last run is the enclosing scope's. A scope in which a transaction that wrote something
/// has been committed (<see cref="NoteCommit"/>) — a statement of its own that went before, or a write into an external
/// database — is not run again: the commit cannot be undone, and the stale read stands; a commit that left every page
/// as committed (<see cref="PageChannel.PublishBatch"/>) stops nothing. Nor is a write made with no transaction open let
/// through once the stale read is noted (<see cref="PageChannel.WritePage(int, ReadOnlySpan{byte})"/>). A scope Core
/// opens for itself — a close's writes — is never run again, and neither is one on a channel other than the owner's:
/// that one is part of the owner's statement, which is run again instead (<see cref="PageChannel.Statement{T}"/>).
/// </para></remarks>
internal sealed class StatementScope(PageChannel owner)
{
    /// <summary>How many times a statement is run when each run meets another user's commit (see
    /// <see cref="Run{T}"/>). LibRed's own: ACE runs no statement again. It reads a page again under the lock it has
    /// just taken and goes on from that page, row by row — the row gone, an <c>UPDATE</c> fails with 3197; the row
    /// changed, its <c>WHERE</c> and <c>SET</c> are evaluated again on it (measured, locking.md §6).</summary>
    private const int Attempts = 3;

    // Whether a transaction that wrote something has been committed inside the running scope, in the owner's file or an
    // external database's the statement writes in: the scope cannot then be run again (Run).
    private bool _committed;

    /// <summary>The channel of the database whose statements these are: the one whose scopes are run again.</summary>
    internal PageChannel Owner { get; } = owner;

    /// <summary>The stale read the open statement has met (<see cref="Note"/>), until its scope has dealt with it
    /// (<see cref="Run{T}"/>) — whether the exception reached the scope or something in between caught it. Null:
    /// none.</summary>
    internal StaleReadException? Stale { get; private set; }

    /// <summary>Notes <paramref name="stale"/> as the stale read of the open statement, for its scope to answer whether
    /// or not the exception reaches it.</summary>
    internal void Note(StaleReadException stale) => Stale = stale;

    /// <summary>Notes that a transaction that wrote something has been committed inside the running scope: it is not
    /// run again.</summary>
    internal void NoteCommit() => _committed = true;

    /// <summary>Runs <paramref name="scoped"/> as a statement of its own in a scope of the <see cref="Owner"/>, and runs
    /// it again in a new scope, with <paramref name="runAgain"/>, while it meets a stale read (see the remarks on this
    /// type). What the scope leaves noted is the enclosing scope's to deal with; the outermost leaves nothing.</summary>
    internal T Run<T>(Func<T> scoped, bool runAgain)
    {
        StaleReadException? enclosing = Stale;
        bool committedBefore = _committed;
        int attempt = 0;
        // Not after its last run, and not once it has committed something: that cannot be undone, and a second run
        // would do it twice.
        bool Last() => !runAgain || attempt == Attempts || _committed;
        try
        {
            while (true)
            {
                attempt++;
                Stale = null;
                _committed = false;
                Owner.BeginScope();
                try
                {
                    T result = scoped();
                    if (Stale is null) return result;
                    if (Last()) throw Stale;
                }
                catch (Exception failure) when ((Stale ?? failure as StaleReadException) is { } stale
                    && !(Last() && ReferenceEquals(failure, stale)))
                {
                    // Whatever a run that met a stale read ended in, it is the stale read that is answered.
                    if (Last()) throw stale;
                }
                finally { Owner.EndScope(); }
            }
        }
        finally
        {
            // What the scope leaves is the enclosing scope's to deal with; the outermost leaves nothing.
            Stale = Owner.ScopeDepth == 0 ? null : Stale ?? enclosing;
            _committed = Owner.ScopeDepth != 0 && (_committed || committedBefore);
        }
    }
}
