using System.Globalization;
using System.Runtime.Versioning;
using System.Text;

namespace CommandDeck;

internal enum IncrementalEventKind
{
    Upsert,
    Delete,
    Rename,
    Overflow,
    PolicyChanged
}

internal sealed record IncrementalJournalEvent( long Sequence, IncrementalEventKind Kind, string Path, string? OldPath )
{
    public long QueuedAt { get; init; } = Environment.TickCount64;
}

// Events, the applied checkpoint and journal compaction are written without
// flushing to disk while a durable window marker is open. A process crash keeps
// them in the page cache; an operating-system crash leaves the marker open, and
// the next boot reconciles. Settle flushes everything and closes the marker once
// indexing has been quiet for a while, so a burst of batches costs a few disk
// flushes in total instead of several per batch. On a copy-on-write filesystem
// each flush also writes filesystem metadata, about 50-130 KiB.
internal sealed partial class IncrementalEventJournal : IDisposable
{
    private readonly string _journalPath;
    private readonly string _statePath;
    private readonly string _ownerPath;
    private readonly string _windowPath;
    private readonly Action<FileStream> _flushToDisk;
    private readonly string? _bootId;
    private readonly string _ageClock;
    private readonly long _openedAt = Environment.TickCount64;
    private readonly object _gate = new( );
    private readonly List<IncrementalJournalEvent> _events = [];
    private readonly int _capacity;
    private long _onDisk;
    private StreamReader? _tail;
    private FileStream? _journalWriter;
    private long _checkpoint;
    private FileStream? _ownerLease;
    private bool _unflushed;
    private bool _stateUnflushed;
    private bool _parentUnflushed;
    private long _lastWriteAt;
    private long _windowOpenedAt;

    // Counts checkpoint writes. A settle covers the catalog only up to the
    // version it made durable, so a checkpoint written meanwhile keeps the window open.
    private long _checkpointVersion;

    // Lines in the journal file, applied or not: compaction waits until the
    // applied ones are at least half of them.
    private long _journalLines;

    public IncrementalEventJournal( string databasePath ) : this( databasePath, static stream => stream.Flush( flushToDisk: true ), ReadBootId( ) )
    {
    }

    // Specs substitute the flush to count disk flushes and the boot ID to model
    // a restart after a process crash or after an operating-system crash.
    internal IncrementalEventJournal( string databasePath, Action<FileStream> flushToDisk, string? bootId, int capacity = 32_768 )
    {
        ArgumentNullException.ThrowIfNull( flushToDisk );

        var expanded = PathExpansion.Expand( databasePath );
        _journalPath = expanded + ".index-events";
        _statePath = expanded + ".index-state";
        _ownerPath = expanded + ".index-owner";
        _windowPath = expanded + ".index-window";
        _capacity = capacity;
        _flushToDisk = flushToDisk;
        _bootId = string.IsNullOrWhiteSpace( bootId ) ? null : bootId;
        _ageClock = _bootId ?? Guid.NewGuid( ).ToString( "N" );
    }

    public bool IsCorrupted { get; private set; }
    public string? ExtractorVersion { get; private set; }
    public long LastSequence { get; private set; }
    public bool UnsyncedWindowLost { get; private set; }

    public long CheckpointVersion
    {
        get
        {
            lock ( _gate )
            {
                return _checkpointVersion;
            }
        }
    }

    public long PendingCount
    {
        get
        {
            lock ( _gate )
            {
                return _events.Count + _onDisk;
            }
        }
    }

    public long OldestPendingMilliseconds
    {
        get
        {
            lock ( _gate )
            {
                return _events.Count == 0 ? 0 : Environment.TickCount64 - _events[0].QueuedAt;
            }
        }
    }

    public bool IsOwner => _ownerLease is not null;

    public bool Initialize( )
    {
        lock ( _gate )
        {
            if ( _ownerLease is not null )
            {
                return true;
            }

            var directory = Path.GetDirectoryName( _journalPath )!;
            var directoryExists = Directory.Exists( directory );
            Directory.CreateDirectory( directory );

            if ( ShouldCreatePrivateDirectory( directoryExists ) )
            {
                File.SetUnixFileMode( directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute );
            }

            try
            {
                var ownerExisted = File.Exists( _ownerPath );

                _ownerLease = OpenPrivateFile( _ownerPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None );

                if ( !LinuxFileLease.TryAcquire( _ownerLease.SafeFileHandle ) )
                {
                    _ownerLease.Dispose( );
                    _ownerLease = null;

                    return false;
                }

                if ( !ownerExisted )
                {
                    LinuxDirectoryDurability.FlushParent( _ownerPath );
                }
            }
            catch ( IOException )
            {
                return false;
            }

            var journalExisted = File.Exists( _journalPath );

            using ( OpenPrivateFile( _journalPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read ) )
            {
            }

            if ( !journalExisted )
            {
                LinuxDirectoryDurability.FlushParent( _journalPath );
            }

            ReadState( );
            ReadJournal( );
            LastSequence = Math.Max( LastSequence, _checkpoint );
            RecoverWindow( );

            return true;
        }
    }

    // Writes without flushing: the event survives a process crash in the page
    // cache, and the open window marker covers an operating-system crash.
    public long Append( IncrementalEventKind kind, string path, string? oldPath )
    {
        lock ( _gate )
        {
            var sequence = checked(LastSequence + 1);
            IncrementalJournalEvent entry = new( sequence, kind, path, oldPath );
            var line = Serialize( entry );
            OpenWindow( );

            var stream = EnsureJournalWriter( );
            var bytes = Encoding.UTF8.GetBytes( line + Environment.NewLine );
            stream.Write( bytes );
            stream.Flush( flushToDisk: false );

            _unflushed = true;
            _lastWriteAt = Environment.TickCount64;
            Remember( entry );
            _journalLines++;
            LastSequence = sequence;

            return sequence;
        }
    }

    // Bound the additional recovery plan. Entries beyond the captured window
    // are still pending, including any later overflow. Extractor-only work
    // covers no filesystem events and therefore takes an empty window.
    public IncrementalJournalEvent[] CaptureRecovery( int limit, out long checkpoint )
    {
        lock ( _gate )
        {
            var count = Math.Min( _events.Count, limit );
            checkpoint = count == 0 ? _checkpoint : _events[count - 1].Sequence;

            return [.. _events.Take( count )];
        }
    }

    public IReadOnlyList<IncrementalJournalEvent> ReadPending( ) => ReadPending( int.MaxValue );

    public IReadOnlyList<IncrementalJournalEvent> ReadPending( int maximumCount )
    {
        lock ( _gate )
        {
            return _events
                .Where( value => value.Sequence > _checkpoint )
                .Take( Math.Max( 1, maximumCount ) )
                .ToArray( );
        }
    }

    public void AdvanceCheckpoint( long sequence, string? extractorVersion )
    {
        lock ( _gate )
        {
            var next = Math.Max( _checkpoint, Math.Min( sequence, LastSequence ) );

            // The checkpoint is written without a flush, so a durable window
            // must cover it, as it covers unflushed events.
            OpenWindow( );
            WriteState( next, extractorVersion );
            _checkpointVersion++;
            Refill( next );
            _checkpoint = next;
            ExtractorVersion = extractorVersion;
            _events.RemoveAll( value => value.Sequence <= _checkpoint );
            _lastWriteAt = Environment.TickCount64;

            // A burst is applied one batch at a time. Rewriting the retained
            // events after each batch would copy the burst's tail once per batch;
            // applied lines left in the file are skipped on reading, because the
            // state above already records the checkpoint past them.
            if ( _onDisk > 0 || !NeedsCompaction( ) )
            {
                return;
            }

            var reconciled = IsCorrupted || UnsyncedWindowLost;
            if ( _events.Count == 0 && !reconciled )
            {
                // Every line is applied: empty the file in place. A crash that
                // keeps old lines only replays nothing, as the checkpoint covers them.
                TruncateJournal( );

                return;
            }

            RewriteJournal( );
            if ( !reconciled )
            {
                return;
            }

            // The caller has reconciled whatever a lost window or a corrupt line
            // left behind. The window stays open, now for this boot, so the next
            // settle makes the catalog durable before it closes the window.
            if ( UnsyncedWindowLost )
            {
                WriteWindowMarker( open: true, durable: true );
                UnsyncedWindowLost = false;
            }

            IsCorrupted = false;
        }
    }

    private void ReadState( )
    {
        if ( !File.Exists( _statePath ) )
        {
            return;
        }

        try
        {
            var fields = File
                .ReadAllText( _statePath, Encoding.UTF8 )
                .TrimEnd( ' ' )
                .Split( '|' );

            if ( !TryReadCheckpoint( fields, out var last ) )
            {
                IsCorrupted = true;

                return;
            }

            LastSequence = last;
            ExtractorVersion = IndexStateEncoding.Decode( fields[2] );
        }
        catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException or FormatException )
        {
            IsCorrupted = true;
        }
    }

    private void ReadJournal( )
    {
        if ( !File.Exists( _journalPath ) )
        {
            return;
        }

        try
        {
            foreach ( var line in File.ReadLines( _journalPath, Encoding.UTF8 ) )
            {
                if ( line.Length == 0 )
                {
                    continue;
                }

                _journalLines++;
                var entry = Deserialize( line );
                if ( entry is null )
                {
                    IsCorrupted = true;

                    continue;
                }

                // Lines applied before the last compaction stay in the file.
                if ( entry.Sequence > _checkpoint )
                {
                    Remember( entry );
                }

                LastSequence = Math.Max( LastSequence, entry.Sequence );
            }
        }
        catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException or FormatException )
        {
            IsCorrupted = true;
        }
    }

    // One fixed-length record rewritten in place with a single write: a process
    // crash cannot leave it torn, and no rename or directory flush is needed.
    private void WriteState( long checkpoint, string? extractorVersion )
    {
        var content = string.Join( '|', checkpoint.ToString( CultureInfo.InvariantCulture ), LastSequence.ToString( CultureInfo.InvariantCulture ),
            IndexStateEncoding.Encode( extractorVersion ) );

        if ( content.Length > StateRecordCharacters )
        {
            WriteStateAtomically( content );

            return;
        }

        var created = !File.Exists( _statePath );
        var bytes = Encoding.UTF8.GetBytes( content.PadRight( StateRecordCharacters ) );
        using ( var stream = OpenPrivateFile( _statePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None ) )
        {
            stream.Write( bytes );
            if ( stream.Length != bytes.Length )
            {
                stream.SetLength( bytes.Length );
            }
        }

        _stateUnflushed = true;
        _parentUnflushed |= created;
    }

    private void WriteStateAtomically( string content )
    {
        var temporaryPath = _statePath + AtomicFileNames.TemporarySuffix;
        using ( var stream = OpenPrivateFile( temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None ) )
        {
            using ( StreamWriter writer = new( stream, Encoding.UTF8, leaveOpen: true ) )
            {
                writer.Write( content );
                writer.Flush( );
            }
        }

        File.Move( temporaryPath, _statePath, overwrite: true );
        EnsurePrivateMode( _statePath );
        _stateUnflushed = true;
        _parentUnflushed = true;
    }

    private void TruncateJournal( )
    {
        var stream = EnsureJournalWriter( );
        stream.SetLength( 0 );
        stream.Position = 0;

        _unflushed = true;
        _journalLines = 0;
    }

    private void RewriteJournal( )
    {
        CloseJournalWriter( );
        var temporaryPath = _journalPath + AtomicFileNames.TemporarySuffix;
        using ( var stream = OpenPrivateFile( temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None ) )
        {
            using ( StreamWriter writer = new( stream, Encoding.UTF8, leaveOpen: true ) )
            {
                foreach ( var entry in _events )
                {
                    writer.WriteLine( Serialize( entry ) );
                }

                writer.Flush( );
            }
        }

        File.Move( temporaryPath, _journalPath, overwrite: true );
        _unflushed = true;
        _parentUnflushed = true;
        _journalLines = _events.Count;
    }

    private FileStream EnsureJournalWriter( )
    {
        if ( _journalWriter is not null )
        {
            return _journalWriter;
        }

        // Keep a single open write handle positioned at EOF so bursts avoid per-event open/chmod/close syscalls.
        FileStreamOptions options = CreateJournalFileOptions( FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read );
        if ( OperatingSystem.IsLinux( ) )
        {
            options.UnixCreateMode = FilePermissions.PrivateFile;
        }

        _journalWriter = new FileStream( _journalPath, options );
        _journalWriter.Seek( 0, SeekOrigin.End );

        return _journalWriter;
    }

    private void CloseJournalWriter( )
    {
        _journalWriter?.Dispose( );
        _journalWriter = null;
    }

    private bool NeedsCompaction( )
    {
        return _events.Count == 0 || IsCorrupted || UnsyncedWindowLost || _journalLines - _events.Count >= _events.Count;
    }

    private string Serialize( IncrementalJournalEvent entry ) =>
        string.Join( '|', entry.Sequence.ToString( CultureInfo.InvariantCulture ), (( int ) entry.Kind).ToString( CultureInfo.InvariantCulture ),
            _ageClock, entry.QueuedAt.ToString( CultureInfo.InvariantCulture ),
            IndexStateEncoding.Encode( entry.Path ), IndexStateEncoding.Encode( entry.OldPath ) );

    private IncrementalJournalEvent? Deserialize( string line )
    {
        var fields = line.Split( '|' );
        if ( CannotReadEventHeader( fields, out var sequence, out var kindValue ) )
        {
            return null;
        }

        // The monotonic clock survives a process restart on Linux, but not a
        // reboot. Older records and foreign clocks can only claim time since open.
        var queued = _openedAt;
        if ( fields.Length == 6 && fields[2] == _ageClock &&
             long.TryParse( fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var saved ) && saved <= Environment.TickCount64 )
        {
            queued = saved;
        }

        return new IncrementalJournalEvent( sequence, ( IncrementalEventKind ) kindValue,
            IndexStateEncoding.Decode( fields[^2] ) ?? string.Empty, IndexStateEncoding.Decode( fields[^1] ) )
        { QueuedAt = queued };
    }

    private static FileStream OpenPrivateFile( string path, FileMode mode, FileAccess access, FileShare share )
    {
        FileStreamOptions options = CreateJournalFileOptions( mode, access, share );

        if ( OperatingSystem.IsLinux( ) && mode is not (FileMode.Open or FileMode.Truncate) )
        {
            options.UnixCreateMode = FilePermissions.PrivateFile;
        }

        FileStream stream = new( path, options );
        EnsurePrivateMode( path );

        return stream;
    }

    private static void EnsurePrivateMode( string path )
    {
        if ( OperatingSystem.IsLinux( ) )
        {
            File.SetUnixFileMode( path, FilePermissions.PrivateFile );
        }
    }

    [SupportedOSPlatformGuard( "linux" )]
    private static bool ShouldCreatePrivateDirectory( bool directoryExists )
    {
        return !directoryExists && OperatingSystem.IsLinux( );
    }

    private bool TryReadCheckpoint( string[] fields, out long last )
    {
        last = default;

        return fields.Length == 3 &&
               long.TryParse( fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out _checkpoint ) &&
               long.TryParse( fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out last );
    }

    private static bool CannotReadEventHeader( string[] fields, out long sequence, out int kindValue )
    {
        sequence = default;
        kindValue = default;

        return fields.Length is not (4 or 6) ||
               !long.TryParse( fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out sequence ) ||
               !int.TryParse( fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out kindValue ) ||
               !Enum.IsDefined( ( IncrementalEventKind ) kindValue );
    }

    private static FileStreamOptions CreateJournalFileOptions( FileMode mode, FileAccess access, FileShare share )
    {
        return new( )
        {
            Mode = mode,
            Access = access,
            Share = share,
            Options = FileOptions.SequentialScan
        };
    }
}
