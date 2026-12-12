using Microsoft.Data.Sqlite;

namespace CommandDeck;

public sealed partial class SqliteCatalog
{
    // One staged version per connection. Only TEMP is writable in this phase.
    // Deferred transactions let other roots, favorites and usage keep writing
    // main. No staged postings enter the live FTS statistics. If interrupted,
    // the event journal still owns the entire change, including earlier chunks.
    private sealed class StageBatch( SqliteConnection connection, SqliteCommand? compare, SqliteCommand? remove, RowStager stager,
        CatalogWriteVfs.Window? window ) : IDisposable
    {
        private SqliteTransaction? _transaction;
        private long _bytes;
        private int _rows;

        internal void Reserve( long bytes )
        {
            if ( _rows >= 2048 || _bytes + bytes > 4_000_000 )
            {
                Finish( );
            }

            if ( _transaction is null )
            {
                _transaction = connection.BeginTransaction( deferred: true );
                compare?.Transaction = _transaction;
                remove?.Transaction = _transaction;
                stager.SetTransaction( _transaction );
            }

            _rows++;
            _bytes += bytes;
        }

        internal void Finish( )
        {
            if ( _transaction is not null )
            {
                using var scope = window is null ? default : window.Enter( );
                _transaction.Commit( );
                Dispose( );
            }
        }

        public void Dispose( )
        {
            _transaction?.Dispose( );
            _transaction = null;
            stager.SetTransaction( null );
            compare?.Transaction = null;
            remove?.Transaction = null;
            _rows = 0;
            _bytes = 0;
        }
    }
}
