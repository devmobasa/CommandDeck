using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace CommandDeck.Specs;

public static partial class Program
{
    // Storage experiment only. A scope selects one visible generation for
    // both FTS and counts. Keep it separate from production catalog reads.
    private static async Task VersionedPublicationExperimentAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        Directory.CreateDirectory( sandbox );
        var database = Path.Combine( sandbox, "catalog.db" );
        var connectionString = new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString( );
        var files = int.TryParse( Environment.GetEnvironmentVariable( "COMMANDDECK_VERSIONED_FILES" ), out var n ) ? Math.Max( 8, n ) : 32;
        var batch = Math.Min( 1000, files / 4 );
        List<double> timings = [];
        IndexWriteBudget budget = new( );
        try
        {
            using ( var seed = Open( ) )
            {
                Execute( seed, """
                    PRAGMA journal_mode=WAL;
                    CREATE TABLE visible(scope TEXT PRIMARY KEY, generation INTEGER, items INTEGER);
                    INSERT INTO visible VALUES('tree', 1, 1);
                    CREATE TABLE entries(scope TEXT, generation INTEGER, stable_id TEXT, title TEXT, path TEXT, fts_id INTEGER NOT NULL UNIQUE,
                        UNIQUE(scope, generation, stable_id));
                    CREATE INDEX titles ON entries(title COLLATE NOCASE);
                    CREATE INDEX paths ON entries(path);
                    CREATE VIRTUAL TABLE search1 USING fts5(title, path, body);
                    CREATE VIRTUAL TABLE search2 USING fts5(title, path, body);
                    CREATE TABLE pending(seq INTEGER PRIMARY KEY, stable_id TEXT, body TEXT, destination TEXT);
                    INSERT INTO entries VALUES('tree',1,'file0','previous','/tree/previous',91);
                    INSERT INTO search1(rowid,title,path,body) VALUES(91,'previous','/tree/previous','previous');
                    """ );
            }

            await using ReplayCounters counters = new( "versioned" );
            using ( var interrupted = Open( ) )
            {
                await StageAsync( interrupted, 0, batch );
                AssertVisible( interrupted, 1, 1 );
                // An edit arrives after the first page, before publication.
                Execute( interrupted, """
                    INSERT INTO pending VALUES
                      (1,'file0','firstedit',NULL),(2,'file1','secondedit',NULL),
                      (3,'file2',NULL,NULL),(4,'file3','moved','renamed');
                    """ );
                using CancellationTokenSource stop = new( );
                stop.Cancel( );
                await ThrowsAsync<OperationCanceledException>( ( ) => PublishAsync( interrupted, 2, files, stop.Token ) );
            }

            // Reopen after interruption. The committed stage is still hidden.
            using ( var writer = Open( ) )
            {
                AssertVisible( writer, 1, 1 );
                for ( var start = batch; start < files; start += batch )
                {
                    await StageAsync( writer, start, Math.Min( batch, files - start ) );
                    AssertVisible( writer, 1, 1 );
                }

                using var reader = Open( );
                Execute( reader, "BEGIN;" );
                AssertVisible( reader, 1, 1 );
                await PublishAsync( writer, 2, files, default );
                AssertVisible( reader, 1, 1 );
                AssertVisible( writer, 2, files );
                // Simulate cancellation after the switch, before reclamation.
            }

            using ( var restarted = Open( ) )
            {
                AssertVisible( restarted, 2, files );
                var captured = Scalar( restarted, "SELECT max(seq) FROM pending;" );
                Execute( restarted, "INSERT INTO pending VALUES(5,'file0','lateedit',NULL);" );
                await ReplayAsync( restarted, captured );
                CheckEdit( restarted, "file0", "firstedit" );
                CheckEdit( restarted, "file1", "secondedit" );
                CheckEdit( restarted, "renamed", "moved" );
                Equal( 0L, Scalar( restarted, "SELECT count(*) FROM entries WHERE generation=2 AND stable_id IN ('file2','file3');" ) );
                Equal( 5L, Scalar( restarted, "SELECT seq FROM pending;" ) );
                await ReclaimAsync( restarted, 1 );
            }

            using ( var active = Open( ) )
            {
                await ReplayAsync( active, 5 );
                CheckEdit( active, "file0", "lateedit" );
                CheckEdit( active, "file1", "secondedit" );
                Equal( 0L, Scalar( active, "SELECT count(*) FROM pending;" ) );
                Equal( ( long ) files - 1, Scalar( active, "SELECT items FROM visible;" ) );
                await PublishAsync( active, 3, 0, default );
                await ReclaimAsync( active, 2, stopAfterBatch: true );
                True( Scalar( active, "SELECT count(*) FROM entries;" ) > 0 );
            }

            using ( var cleanup = Open( ) )
            {
                AssertVisible( cleanup, 3, 0 );
                await ReclaimAsync( cleanup, 2 );
                AssertVisible( cleanup, 3, 0 );
                Equal( 0L, Scalar( cleanup, "SELECT (SELECT count(*) FROM search1)+(SELECT count(*) FROM search2);" ) );
                Equal( 0L, Scalar( cleanup, "SELECT count(*) FROM entries;" ) );
                Equal( 0L, Scalar( cleanup, "PRAGMA wal_checkpoint(TRUNCATE);" ) );
            }

            await counters.ReportAsync( timings, 5, 1 );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }

        SqliteConnection Open( )
        {
            SqliteConnection connection = new( connectionString );
            connection.Open( );
            Execute( connection, "PRAGMA synchronous=NORMAL; PRAGMA wal_autocheckpoint=0;" );

            return connection;
        }

        async Task WriteAsync( SqliteConnection db, string sql )
        {
            var before = WriteChars( );
            Execute( db, $"BEGIN IMMEDIATE; {sql} COMMIT;" );
            var bytes = Math.Max( 0, WriteChars( ) - before );
            await budget.PaceAsync( 2 * bytes, false, default );
            Execute( db, "PRAGMA wal_checkpoint(PASSIVE);" );
        }

        Task StageAsync( SqliteConnection db, int start, int count ) =>
            WriteAsync( db, FormattableString.Invariant( $"""
                WITH RECURSIVE n(i) AS (SELECT {start} UNION ALL SELECT i+1 FROM n WHERE i+1<{start + count})
                INSERT INTO entries SELECT 'tree',2,'file'||i,'file'||i||hex(zeroblob(50)), '/tree/file'||i||hex(zeroblob(50)),1001+2*i FROM n;
                INSERT INTO search2(rowid,title,path,body)
                    SELECT fts_id,title,path,'incoming' FROM entries WHERE generation=2 AND fts_id BETWEEN {1001L + 2L * start} AND {999L + 2L * (start + count)};
                """ ) );

        async Task PublishAsync( SqliteConnection db, int generation, int count, CancellationToken token )
        {
            token.ThrowIfCancellationRequested( );
            await WriteAsync( db, FormattableString.Invariant( $"""
                UPDATE visible SET generation={generation}, items={count} WHERE scope='tree'
                    AND (SELECT count(*) FROM entries WHERE scope='tree' AND generation={generation})={count};
                """ ) );
        }

        static void CheckEdit( SqliteConnection db, string id, string body ) =>
            Equal( 1L, Scalar( db, $"""
                SELECT count(*) FROM entries e JOIN visible USING(scope,generation) JOIN search2 f ON f.rowid=e.fts_id
                WHERE e.stable_id='{id}' AND f.body='{body}' AND f.path=e.path;
                """ ) );

        async Task ReplayAsync( SqliteConnection db, long captured )
        {
            // Apply and acknowledge one durable identity at a time. A missing
            // target aborts this fixture instead of discarding the event.
            while ( Scalar( db, $"SELECT count(*) FROM pending WHERE seq<={captured};" ) > 0 )
            {
                await WriteAsync( db, FormattableString.Invariant( $"""
                    CREATE TEMP TABLE event AS
                      SELECT p.*, e.fts_id FROM pending p JOIN entries e USING(stable_id)
                      JOIN visible v USING(scope,generation)
                      WHERE p.seq=(SELECT min(seq) FROM pending) AND p.seq<={captured} AND e.generation=2;
                    UPDATE search2 SET body=event.body, path=coalesce('/tree/'||destination,search2.path),
                        title=coalesce(destination,search2.title)
                      FROM event WHERE search2.rowid=event.fts_id AND event.body IS NOT NULL;
                    UPDATE entries SET stable_id=destination,title=destination,path='/tree/'||destination
                      FROM event WHERE entries.fts_id=event.fts_id AND destination IS NOT NULL;
                    DELETE FROM search2 WHERE rowid IN (SELECT fts_id FROM event WHERE body IS NULL);
                    DELETE FROM entries WHERE fts_id IN (SELECT fts_id FROM event WHERE body IS NULL);
                    UPDATE visible SET items=(SELECT count(*) FROM entries WHERE generation=2) WHERE scope='tree';
                    DELETE FROM pending WHERE seq IN (SELECT seq FROM event);
                    """ ) );
                Equal( 1L, Scalar( db, "SELECT count(*) FROM event;" ) );
                Execute( db, "DROP TABLE event;" );
            }
        }

        async Task ReclaimAsync( SqliteConnection db, int generation, bool stopAfterBatch = false )
        {
            while ( Scalar( db, $"SELECT count(*) FROM entries WHERE generation={generation};" ) > 0 )
            {
                await WriteAsync( db, FormattableString.Invariant( $"""
                    CREATE TEMP TABLE retired AS SELECT e.rowid AS id,e.fts_id FROM entries e JOIN visible v USING(scope)
                        WHERE e.generation={generation} AND e.generation<>v.generation LIMIT {batch};
                    DELETE FROM search{generation} WHERE rowid IN (SELECT fts_id FROM retired);
                    DELETE FROM entries WHERE rowid IN (SELECT id FROM retired);
                    DROP TABLE retired;
                    """ ) );
                if ( stopAfterBatch )
                {
                    return;
                }
            }
        }

        void AssertVisible( SqliteConnection db, int generation, int count )
        {
            var start = Stopwatch.GetTimestamp( );
            var term = generation == 1 ? "previous" : "incoming";
            var current = Scalar( db, "SELECT generation FROM visible;" );
            if ( current != 3 )
            {
                Equal( ( long ) count, Scalar( db, $"""
                    SELECT count(*) FROM search{current} f JOIN entries e ON f.rowid=e.fts_id JOIN visible v USING(scope,generation)
                    WHERE search{current} MATCH '{term}' AND v.items={count};
                    """ ) );
            }
            Equal( ( long ) count, Scalar( db, "SELECT count(*) FROM entries JOIN visible USING(scope,generation);" ) );
            Equal( ( long ) generation, Scalar( db, "SELECT generation FROM visible;" ) );
            timings.Add( Stopwatch.GetElapsedTime( start ).TotalMilliseconds );
        }

        static long Scalar( SqliteConnection db, string sql )
        {
            using var command = db.CreateCommand( );
            command.CommandText = sql;

            return ( long ) command.ExecuteScalar( )!;
        }

        static void Execute( SqliteConnection db, string sql )
        {
            using var command = db.CreateCommand( );
            command.CommandText = sql;
            command.ExecuteNonQuery( );
        }
    }
}
