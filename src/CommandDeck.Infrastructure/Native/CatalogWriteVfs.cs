using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CommandDeck;

// SQLite's pager versions *all* pages (including FTS corpus statistics) in
// the WAL. Only the commit record makes that version visible. Limit physical
// write requests below the pager so one large blob, index split or PASSIVE
// checkpoint cannot bypass the admission estimate. No SQLite reentry here.
internal static unsafe partial class CatalogWriteVfs
{
    private const string Name = "commanddeck-paced";
    private static readonly Lazy<string?> Registered = new( Register );
    internal static string? Default => Registered.Value;

    [ThreadStatic] private static Window? _active;

    // SQLite calls xWrite synchronously on the issuing thread. Scope only the
    // synchronous operation, never an await or another connection's reads.
    internal sealed class Window
    {
        private const long Burst = 4_000_000;
        private const long Rate = 26_000; // bytes per millisecond
        private long _next;
        private long _credit = Burst;
        private readonly object _gate = new( );
        internal long Waited => Interlocked.Read( ref _waited );
        internal long Charged => Interlocked.Read( ref _charged );
        private long _charged;
        private long _waited;

        internal Scope Enter( )
        {
            var previous = _active;
            _active = this;
            return new Scope( previous );
        }

        internal void Charge( int count )
        {
            long delay;
            lock ( _gate )
            {
                Interlocked.Add( ref _charged, count );
                var now = Environment.TickCount64;
                _credit = Math.Min( Burst, _credit + Math.Max( 0, now - _next ) * Rate ) - count;
                _next = Math.Max( _next, now );
                if ( _credit < 0 )
                {
                    // Reserve a few ms together instead of sleeping per page.
                    var quantum = Math.Max( 8, (-_credit + Rate - 1) / Rate );
                    _next += quantum;
                    _credit += quantum * Rate;
                }

                delay = _next - now;
            }

            if ( delay > 0 )
            {
                Thread.Sleep( ( int ) delay );
                Interlocked.Add( ref _waited, delay );
            }
        }
    }

    internal readonly ref struct Scope( Window? previous )
    {
        public void Dispose( ) => _active = previous;
    }

    // Public sqlite3.h layouts. Copy the unix VFS, retaining its private data,
    // native file prefix, lock methods and shared-memory implementation. The
    // extra tail belongs to this file and is freed by SQLite with the file.
    [StructLayout( LayoutKind.Sequential )]
    private struct Vfs
    {
        internal int Version, FileSize, MaxPath;
        internal nint Next, Name, AppData;
        internal delegate* unmanaged[Cdecl]< Vfs*, byte*, Io**, int, int*, int > Open;
        private fixed long _otherMethods[15];
    }

    [StructLayout( LayoutKind.Sequential )]
    private struct Io
    {
        internal int Version;
        internal nint Close, Read;
        internal delegate* unmanaged[Cdecl]< Io**, void*, int, long, int > Write;
        private fixed long _otherMethods[15];
    }

    [StructLayout( LayoutKind.Sequential )]
    private struct FileTail
    {
        internal Io Methods;
        internal long NextOffset;
        internal delegate* unmanaged[Cdecl]< Io**, void*, int, long, int > Write;
    }

    private static Vfs* _unix;
    private static int _offset;

    private static string? Register( )
    {
        if ( !OperatingSystem.IsLinux( ) || IntPtr.Size != 8 )
        {
            return null;
        }

        _unix = Find( "unix" );
        if ( _unix == null || _unix->Version != 3 )
        {
            throw new InvalidOperationException( "The catalog requires the SQLite unix VFS v3." );
        }

        // Registration lasts for the process, just like SQLite's built-in VFS.
        var vfs = ( Vfs* ) NativeMemory.Alloc( ( nuint ) sizeof( Vfs ) );
        *vfs = *_unix;
        _offset = (_unix->FileSize + 7) & ~7;
        vfs->FileSize = _offset + sizeof( FileTail );
        vfs->Next = 0;
        vfs->Name = Marshal.StringToCoTaskMemUTF8( Name );
        vfs->Open = &Open;
        if ( RegisterNative( vfs, 0 ) != 0 )
        {
            Marshal.FreeCoTaskMem( vfs->Name );
            NativeMemory.Free( vfs );
            throw new InvalidOperationException( "Could not register the catalog SQLite VFS." );
        }

        return Name;
    }

    [UnmanagedCallersOnly( CallConvs = [typeof( CallConvCdecl )] )]
    private static int Open( Vfs* vfs, byte* name, Io** file, int flags, int* output )
    {
        var result = _unix->Open( _unix, name, file, flags, output );
        if ( result == 0 && *file != null && (*file)->Version is >= 1 and <= 3 )
        {
            var tail = ( FileTail* ) (( byte* ) file + _offset);
            var slots = (*file)->Version switch { 1 => 13, 2 => 17, _ => 19 };
            NativeMemory.Copy( *file, &tail->Methods, ( nuint ) (slots * sizeof( nint )) );
            tail->NextOffset = 0;
            tail->Write = (*file)->Write;
            tail->Methods.Write = &Write;
            *file = &tail->Methods;
        }

        return result;
    }

    [UnmanagedCallersOnly( CallConvs = [typeof( CallConvCdecl )] )]
    private static int Write( Io** file, void* buffer, int count, long offset )
    {
        try
        {
            // After a cache spill SQLite can reread every WAL frame and
            // rewrite just its checksum header. Each discontiguous tiny
            // write can dirty a fresh filesystem page. A sequential header
            // immediately followed by its payload needs no extra charge.
            var tail = ( FileTail* ) *file;
            _active?.Charge( offset == tail->NextOffset ? count : Math.Max( count, 4096 ) );
            tail->NextOffset = offset + count;
        }
        catch ( Exception )
        {
            // Exceptions must never cross the unmanaged SQLite boundary.
            return 10 | (3 << 8); // SQLITE_IOERR_WRITE
        }

        return (( FileTail* ) *file)->Write( file, buffer, count, offset );
    }

    [LibraryImport( "e_sqlite3", EntryPoint = "sqlite3_vfs_find", StringMarshalling = StringMarshalling.Utf8 )]
    private static partial Vfs* Find( string name );

    [LibraryImport( "e_sqlite3", EntryPoint = "sqlite3_vfs_register" )]
    private static partial int RegisterNative( Vfs* vfs, int makeDefault );
}
