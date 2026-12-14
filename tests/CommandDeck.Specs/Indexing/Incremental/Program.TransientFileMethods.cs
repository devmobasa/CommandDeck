using Microsoft.Data.Sqlite;

namespace CommandDeck.Specs;

public static partial class Program
{
    private static async Task StartCatalogAuditAsync( SqliteCommand command )
    {
        command.CommandText = "CREATE TABLE audit(items INTEGER, search INTEGER); INSERT INTO audit VALUES(0,0);";
        foreach ( var verb in new[] { "INSERT", "UPDATE", "DELETE" } )
        {
            command.CommandText += $"""
                                     CREATE TRIGGER items_{verb} AFTER {verb} ON catalog_items BEGIN UPDATE audit SET items=items+1; END;
                                     CREATE TRIGGER search_{verb} AFTER {verb} ON catalog_fts_content BEGIN UPDATE audit SET search=search+1; END;
                                     """;
        }

        await command.ExecuteNonQueryAsync( );
    }

    private static async Task TransientFileBatchAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        try
        {
            var root = Directory.CreateDirectory( Path.Combine( sandbox, "documents" ) ).FullName;
            var database = Path.Combine( sandbox, "catalog.db" );
            var options = BatchOptions( database, root );
            var file = Path.Combine( root, "ordinary.txt" );
            var draft = Path.Combine( root, "draft.txt" );
            await using SqliteCatalog catalog = new( options.Storage );
            await using IndexCoordinator indexer = new( catalog, catalog, options );
            await indexer.ReindexAsync( null, default );
            var engine = indexer.Incremental;
            IDirectoryWatchSink sink = engine;
            await using SqliteConnection audit = new( $"Data Source={database};Pooling=False" );
            await audit.OpenAsync( );
            await using var command = audit.CreateCommand( );
            await StartCatalogAuditAsync( command );

            // An admitted file comes and goes entirely inside one publication window.
            var baseline = (await catalog.GetStatsAsync( default )).ItemCount;
            Equal( 0, (await SearchAsync( catalog, "ordinary" )).Count );
            Save( file, "fleetingmarker" );
            Delete( );
            await ApplyCapturedAsync( engine, 2 );
            await CheckAsync( "fleetingmarker", null );
            await CheckAuditAsync( changed: false );

            // The identical pair must remove a previously published file.
            Save( file, "baselinecontent" );
            await ApplyCapturedAsync( engine, 1 );
            await CheckAsync( "fleetingmarker", "baselinecontent" );
            await CheckAuditAsync( changed: true );
            Save( file, "fleetingmarker" );
            Delete( );
            await ApplyCapturedAsync( engine, 2 );
            await CheckAsync( "baselinecontent", null );
            await CheckAuditAsync( changed: true );

            Save( file, "initialcontent" );
            await ApplyCapturedAsync( engine, 1 );
            await CheckAsync( "baselinecontent", "initialcontent" );
            Delete( );
            Save( file, "recreatedcontent" );
            await ApplyCapturedAsync( engine, 2 );
            await CheckAsync( "initialcontent", "recreatedcontent" );

            Save( draft, "atomicsavemarker" );
            File.Move( draft, file, overwrite: true );
            sink.OnChange( IncrementalEventKind.Rename, file, draft );
            await ApplyCapturedAsync( engine, 2 );
            await CheckAsync( "recreatedcontent", "atomicsavemarker" );
            Delete( );
            await ApplyCapturedAsync( engine, 1 );
            await CheckAsync( "atomicsavemarker", null );

            void Save( string path, string marker )
            {
                File.WriteAllText( path, marker );
                sink.OnChange( IncrementalEventKind.Upsert, path, null );
            }

            void Delete( )
            {
                File.Delete( file );
                sink.OnChange( IncrementalEventKind.Delete, file, null );
            }

            async Task CheckAsync( string absent, string? present )
            {
                Equal( 0, (await SearchAsync( catalog, absent )).Count );
                if ( present is not null )
                {
                    Equal( "ordinary.txt", (await SearchAsync( catalog, present )).Single( ).Title );
                }

                Equal( present is null ? baseline : baseline + 1, (await catalog.GetStatsAsync( default )).ItemCount );
                Equal( 0L, await CountUnlinkedCatalogRowsAsync( database ) );
            }

            async Task CheckAuditAsync( bool changed )
            {
                command.CommandText = "SELECT items, search FROM audit";
                await using ( var reader = await command.ExecuteReaderAsync( ) )
                {
                    True( await reader.ReadAsync( ) );
                    Equal( changed, reader.GetInt64( 0 ) > 0 );
                    Equal( changed, reader.GetInt64( 1 ) > 0 );
                }

                command.CommandText = "UPDATE audit SET items=0, search=0;";
                await command.ExecuteNonQueryAsync( );
            }
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }
}
