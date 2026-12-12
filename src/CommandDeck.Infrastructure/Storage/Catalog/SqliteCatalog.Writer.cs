using Microsoft.Data.Sqlite;

namespace CommandDeck;

public sealed partial class SqliteCatalog
{
    private Writer MeasureWriter( SqliteConnection connection ) => new( this, connection );

    private sealed class Writer : IDisposable
    {
        private readonly SqliteCatalog _catalog;
        private readonly long _requested = Environment.TickCount64;
        private readonly long _acquired;
        private readonly long _pacing;

        internal Writer( SqliteCatalog catalog, SqliteConnection connection )
        {
            _catalog = catalog;
            Transaction = connection.BeginTransaction( );
            _acquired = Environment.TickCount64;
            _pacing = catalog._writeWindow.Waited;
        }

        internal SqliteTransaction Transaction { get; }

        public void Dispose( )
        {
            Transaction.Dispose( );
            var elapsed = Environment.TickCount64 - _acquired;
            lock ( _catalog._metricsLock )
            {
                var previous = _catalog._publication;
                _catalog._publication = previous with
                {
                    WriterWaitMilliseconds = previous.WriterWaitMilliseconds + _acquired - _requested,
                    WriterHeldMilliseconds = previous.WriterHeldMilliseconds + elapsed,
                    WriterPacingMilliseconds = previous.WriterPacingMilliseconds + _catalog._writeWindow.Waited - _pacing
                };
            }
        }
    }
}
