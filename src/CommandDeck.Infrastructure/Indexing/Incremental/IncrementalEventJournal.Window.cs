using System.Text;

namespace CommandDeck;

internal sealed partial class IncrementalEventJournal
{
    private const string ClosedWindowMarker = "closed";
    private const string OpenWindowMarkerPrefix = "open|";
    private const int WindowMarkerCharacters = 64;
    private const int MaximumWindowMarkerBytes = 256;
    private const string BootIdPath = "/proc/sys/kernel/random/boot_id";
    private const int StateRecordCharacters = 96;

    private bool _windowOpen;

    // True once the open window has been quiet for idleMilliseconds, or open for
    // maximumOpenMilliseconds. A window left open by a lost boot is not settled
    // here: only the reconcile that follows it may close that window.
    public bool IsSettleDue( long idleMilliseconds, long maximumOpenMilliseconds ) =>
        MillisecondsUntilSettle( idleMilliseconds, maximumOpenMilliseconds ) == 0;

    // -1 when no window needs settling.
    public long MillisecondsUntilSettle( long idleMilliseconds, long maximumOpenMilliseconds )
    {
        lock ( _gate )
        {
            if ( !_windowOpen || UnsyncedWindowLost || _ownerLease is null )
            {
                return -1;
            }

            var now = Environment.TickCount64;
            var quietFor = idleMilliseconds - (now - _lastWriteAt);
            var openFor = maximumOpenMilliseconds - (now - _windowOpenedAt);

            return Math.Max( 0, Math.Min( quietFor, openFor ) );
        }
    }

    // For a journal without a catalog behind it.
    public void Settle( )
    {
        lock ( _gate )
        {
            Settle( _checkpointVersion );
        }
    }

    // Flushes every event, the checkpoint and any compaction written in the open
    // window, then closes it durably. The caller first makes the catalog durable
    // and passes the checkpoint version it read before doing so. A checkpoint
    // written since may cover a catalog commit after that sync, so the window
    // then stays open and the call returns false.
    public bool Settle( long syncedVersion )
    {
        lock ( _gate )
        {
            if ( !_windowOpen || UnsyncedWindowLost || _ownerLease is null || syncedVersion != _checkpointVersion )
            {
                return false;
            }

            SettleWindow( );

            return true;
        }
    }

    public void Dispose( )
    {
        lock ( _gate )
        {
            Dispose( _checkpointVersion );
        }
    }

    // syncedVersion is the checkpoint version the catalog was made durable at,
    // as for Settle. When the sync failed or a checkpoint followed it, the open
    // window makes the next boot reconcile after an operating-system crash.
    public void Dispose( long syncedVersion )
    {
        lock ( _gate )
        {
            if ( _ownerLease is not null )
            {
                try
                {
                    FlushUnsettled( );
                    if ( syncedVersion == _checkpointVersion )
                    {
                        CloseWindow( durable: false );
                    }
                }
                catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException )
                {
                    // The marker stays open: the next start flushes or reconciles.
                }
            }

            CloseJournalWriter( );
            _tail?.Dispose( );
            _ownerLease?.Dispose( );
            _ownerLease = null;
        }
    }

    private void RecoverWindow( )
    {
        var marker = ReadWindowMarker( );
        if ( marker is null )
        {
            // Journals written before group commit flushed every event.
            WriteWindowMarker( open: false, durable: true );
            LinuxDirectoryDurability.FlushParent( _windowPath );

            return;
        }

        if ( !marker.Value.Open )
        {
            return;
        }

        _windowOpen = true;
        _windowOpenedAt = Environment.TickCount64;
        _lastWriteAt = _windowOpenedAt;

        if ( IsCurrentBoot( marker.Value ) )
        {
            // Only the process stopped: its writes, catalog commits included, are
            // still in the page cache. The window stays open until the owner makes
            // the catalog durable and settles it, like any other open window.
            _unflushed = true;
            _stateUnflushed = File.Exists( _statePath );
            _parentUnflushed = true;

            return;
        }

        UnsyncedWindowLost = true;
    }

    // The marker is durable before the first unflushed event is written.
    private void OpenWindow( )
    {
        if ( _windowOpen )
        {
            return;
        }

        WriteWindowMarker( open: true, durable: true );
        _windowOpen = true;
        _windowOpenedAt = Environment.TickCount64;
        _lastWriteAt = _windowOpenedAt;
    }

    private void SettleWindow( )
    {
        FlushUnsettled( );
        CloseWindow( durable: false );
    }

    private void FlushUnsettled( )
    {
        if ( _unflushed )
        {
            FlushJournal( );
            _unflushed = false;
        }

        if ( _stateUnflushed )
        {
            using var stream = OpenPrivateFile( _statePath, FileMode.Open, FileAccess.Write, FileShare.None );
            _flushToDisk( stream );
            _stateUnflushed = false;
        }

        if ( _parentUnflushed )
        {
            LinuxDirectoryDurability.FlushParent( _journalPath );
            _parentUnflushed = false;
        }
    }

    // A closed marker that is lost in a crash only costs an extra reconcile.
    private void CloseWindow( bool durable )
    {
        if ( CannotOpenWindow( durable ) )
        {
            return;
        }

        WriteWindowMarker( open: false, durable );
        _windowOpen = false;
    }

    private void FlushJournal( )
    {
        if ( _journalLines == 0 && _journalWriter is { Length: 0 } )
        {
            return;
        }

        var stream = EnsureJournalWriter( );
        _flushToDisk( stream );
    }

    private void WriteWindowMarker( bool open, bool durable )
    {
        var text = open ? OpenWindowMarkerPrefix + _bootId : ClosedWindowMarker;
        var bytes = Encoding.UTF8.GetBytes( text.PadRight( WindowMarkerCharacters ) );

        // Rewrite one fixed-length record in place: no crash leaves it empty.
        using var stream = OpenPrivateFile( _windowPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None );

        stream.Write( bytes );

        if ( stream.Length != bytes.Length )
        {
            stream.SetLength( bytes.Length );
        }

        if ( durable )
        {
            _flushToDisk( stream );
        }
    }

    private WindowMarker? ReadWindowMarker( )
    {
        string text;

        try
        {
            if ( !File.Exists( _windowPath ) )
            {
                return null;
            }

            using var stream = new FileStream( _windowPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite );
            var buffer = new byte[MaximumWindowMarkerBytes + 1];
            var length = stream.ReadAtLeast( buffer, buffer.Length, throwOnEndOfStream: false );
            if ( length > MaximumWindowMarkerBytes )
            {
                return new WindowMarker( Open: true, BootId: null );
            }

            text = Encoding
                .UTF8.GetString( buffer, 0, length )
                .Trim( );
        }
        catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException )
        {
            // A marker that cannot be read cannot vouch for the journal.
            return new WindowMarker( Open: true, BootId: null );
        }

        if ( string.Equals( text, ClosedWindowMarker, StringComparison.Ordinal ) )
        {
            return new WindowMarker( Open: false, BootId: null );
        }

        string bootId;

        if ( text.StartsWith( OpenWindowMarkerPrefix, StringComparison.Ordinal ) )
        {
            bootId = text[OpenWindowMarkerPrefix.Length..];
        }
        else
        {
            bootId = string.Empty;
        }

        return new WindowMarker( Open: true, BootId: bootId.Length == 0 ? null : bootId );
    }

    private static string? ReadBootId( )
    {
        if ( !OperatingSystem.IsLinux( ) )
        {
            return null;
        }

        try
        {
            var bootId = File
                .ReadAllText( BootIdPath, Encoding.ASCII )
                .Trim( );

            return bootId.Length == 0 ? null : bootId;
        }
        catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException )
        {
            // Without a boot ID every open window is treated as possibly lost.
            return null;
        }
    }

    private readonly record struct WindowMarker( bool Open, string? BootId );

    private bool IsCurrentBoot( WindowMarker marker )
    {
        return _bootId is not null && string.Equals( marker.BootId, _bootId, StringComparison.Ordinal );
    }

    private bool CannotOpenWindow( bool durable )
    {
        return UnsyncedWindowLost || (!_windowOpen && !durable);
    }
}
