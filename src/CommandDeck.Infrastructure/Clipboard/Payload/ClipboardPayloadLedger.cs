using Microsoft.Data.Sqlite;

namespace CommandDeck;

internal sealed record ClipboardCompletedPayload( Guid Id, ClipboardPlannedOffer Offer, long Length, string Digest );

/// <summary>Shares the store connection and gate so entry publication and ledger state commit together.</summary>
internal sealed partial class ClipboardPayloadLedger( SqliteConnection connection, ClipboardPayloadDirectory directory, object gate )
{
    private const long MinimumQuotaBytes = 64L * ByteUnits.BytesPerMebibyte;
    private const long MaximumQuotaBytes = ( long ) ByteUnits.BytesPerGibibyte;
    private const long MaximumPendingBytes = 48L * ByteUnits.BytesPerMebibyte;
    private const int MaximumPayloadRows = 32768;

    private readonly HashSet<Guid> _admitted = [];

    internal void CreateSchema( )
    {
        Execute( """
                 CREATE TABLE clipboard_payloads(
                     id TEXT PRIMARY KEY, selection_id TEXT NOT NULL, state INTEGER NOT NULL CHECK(state IN (0,1,2)),
                     charge INTEGER NOT NULL CHECK(charge>=0), actual INTEGER, digest TEXT,
                     CHECK(actual IS NULL OR actual>=0));
                 CREATE INDEX clipboard_payload_selection ON clipboard_payloads(selection_id);
                 """ );
    }

    internal long ChargedBytes
    {
        get
        {
            lock ( gate )
            {
                return Scalar( "SELECT coalesce(sum(charge),0) FROM clipboard_payloads" );
            }
        }
    }

    internal ClipboardPayloadReservation Reserve( ClipboardOfferPlan plan, long quotaBytes )
    {
        if ( IsReservationInvalid( plan, quotaBytes ) )
        {
            throw new InvalidOperationException( "Clipboard payload reservation has invalid admission or quota." );
        }

        lock ( gate )
        {
            var selection = Guid.NewGuid( );

            var payloads = plan
                .Offers.Select( offer => (Id: Guid.NewGuid( ), Offer: offer) )
                .ToArray( );

            Transaction( ( ) =>
            {
                if ( ExceedsQuota( plan, quotaBytes ) )
                {
                    throw new IOException( "Clipboard payload capacity is occupied; cleanup or pending capture must finish." );
                }

                foreach ( var payload in payloads )
                {
                    Execute( "INSERT INTO clipboard_payloads(id,selection_id,state,charge) VALUES($id,$selection,0,$charge)",
                        ("$id", payload.Id.ToString( "N" )), ("$selection", selection.ToString( "N" )), ("$charge", payload.Offer.MaximumBytes) );
                }
            } );

            _admitted.Add( selection );

            return new( this, selection, payloads );
        }
    }

    internal ClipboardPayloadWriter OpenWriter( ClipboardPayloadReservation reservation, int inventoryIndex )
    {
        lock ( gate )
        {
            RequireAdmitted( reservation );

            var payload = reservation.Payloads.SingleOrDefault( value => value.Offer.InventoryIndex == inventoryIndex );
            if ( payload.Id == Guid.Empty || !reservation.Started.Add( payload.Id ) )
            {
                throw new InvalidOperationException( "Clipboard offer was not admitted or was already received." );
            }

            try
            {
                return new( this, reservation, payload.Id, payload.Offer, directory.CreateStaging( payload.Id ) );
            }
            catch
            {
                Abandon( reservation );

                throw;
            }
        }
    }

    internal void CompletePayload( ClipboardPayloadReservation reservation, ClipboardCompletedPayload payload )
    {
        lock ( gate )
        {
            RequireAdmitted( reservation );
            directory.Publish( payload.Id );
            reservation.Completed.Add( payload );
        }
    }

    internal void Publish( ClipboardPayloadReservation reservation, IReadOnlySet<Guid> retainedIds, Func<bool> canPublish,
        Action<SqliteConnection, IReadOnlyList<ClipboardCompletedPayload>> publishEntry )
    {
        lock ( gate )
        {
            RequireAdmitted( reservation );

            if ( reservation.Completed.Count != reservation.Payloads.Count )
            {
                throw new InvalidOperationException( "Clipboard selection still has incomplete offers." );
            }

            var retained = reservation
                .Completed.Where( payload => retainedIds.Contains( payload.Id ) )
                .ToArray( );

            if ( AreRetainedPayloadsInvalid( retainedIds, retained ) )
            {
                throw new InvalidOperationException( "Clipboard retained offers are missing or contain validation-only control bytes." );
            }

            Transaction( ( ) =>
            {
                if ( !canPublish( ) )
                {
                    throw new InvalidOperationException( "Clipboard capture authority changed before publication." );
                }

                Execute( "UPDATE clipboard_payloads SET state=2 WHERE selection_id=$selection AND state=0", ("$selection", reservation.Id.ToString( "N" )) );

                foreach ( var payload in retained )
                {
                    Execute( "UPDATE clipboard_payloads SET state=1,charge=$actual,actual=$actual,digest=$digest WHERE id=$id",
                        ("$actual", payload.Length), ("$digest", payload.Digest), ("$id", payload.Id.ToString( "N" )) );
                }

                publishEntry( connection, Array.AsReadOnly( retained ) );
            } );

            _admitted.Remove( reservation.Id );
        }
    }

    internal void Abandon( ClipboardPayloadReservation reservation )
    {
        lock ( gate )
        {
            if ( reservation.Owner != this || !_admitted.Remove( reservation.Id ) )
            {
                return;
            }

            Execute( "UPDATE clipboard_payloads SET state=2 WHERE selection_id=$selection AND state=0", ("$selection", reservation.Id.ToString( "N" )) );
        }
    }

    // Called inside the same transaction that removes entry/offers/FTS rows.
    internal void MarkGarbage( Guid id ) => Execute( "UPDATE clipboard_payloads SET state=2 WHERE id=$id", ("$id", id.ToString( "N" )) );

    internal int Cleanup( )
    {
        lock ( gate )
        {
            using var command = connection.CreateCommand( );

            command.CommandText = $"SELECT id FROM clipboard_payloads WHERE state=2 ORDER BY id LIMIT {MaximumPayloadRows}";

            using var reader = command.ExecuteReader( );
            List<Guid> garbage = [];

            while ( reader.Read( ) )
            {
                garbage.Add( Guid.ParseExact( reader.GetString( 0 ), "N" ) );
            }

            reader.Close( );
            if ( garbage.Count == 0 )
            {
                return 0;
            }

            List<Guid> cleaned = new( garbage.Count );
            var unlinkedAny = false;

            foreach ( var id in garbage )
            {
                try
                {
                    unlinkedAny |= directory.DeleteWithoutFlush( id, true );
                    unlinkedAny |= directory.DeleteWithoutFlush( id, false );
                }
                catch ( IOException )
                {
                    continue;
                }

                cleaned.Add( id );
            }

            if ( unlinkedAny )
            {
                directory.FlushDirectoryChanges( );
            }

            if ( cleaned.Count == 0 )
            {
                return 0;
            }

            Transaction( ( ) =>
            {
                using var delete = connection.CreateCommand( );
                delete.CommandText = "DELETE FROM clipboard_payloads WHERE id=$id AND state=2";
                var idParameter = delete.Parameters.Add( "$id", SqliteType.Text );
                delete.Prepare( );

                foreach ( var id in cleaned )
                {
                    idParameter.Value = id.ToString( "N" );
                    delete.ExecuteNonQuery( );
                }
            } );

            return cleaned.Count;
        }
    }

    private void RequireAdmitted( ClipboardPayloadReservation reservation )
    {
        if ( IsReservationStale( reservation ) )
        {
            throw new InvalidOperationException( "Clipboard payload reservation is no longer admitted." );
        }
    }

    private void Execute( string sql, params (string Name, object Value)[] parameters )
    {
        using var command = connection.CreateCommand( );
        command.CommandText = sql;

        foreach ( var (name, value) in parameters )
        {
            command.Parameters.AddWithValue( name, value );
        }

        command.ExecuteNonQuery( );
    }

    private long Scalar( string sql )
    {
        using var command = connection.CreateCommand( );
        command.CommandText = sql;

        return Convert.ToInt64( command.ExecuteScalar( ), System.Globalization.CultureInfo.InvariantCulture );
    }

    private void Transaction( Action mutation )
    {
        Execute( "BEGIN IMMEDIATE" );

        try
        {
            mutation( );
            Execute( "COMMIT" );
        }
        catch
        {
            Execute( "ROLLBACK" );

            throw;
        }
    }

    private static bool IsReservationInvalid( ClipboardOfferPlan plan, long quotaBytes )
    {
        return !plan.Accepted || plan.ReservedBytes <= 0 || quotaBytes is < MinimumQuotaBytes or > MaximumQuotaBytes;
    }

    private bool ExceedsQuota( ClipboardOfferPlan plan, long quotaBytes )
    {
        return Scalar( "SELECT count(DISTINCT selection_id) FROM clipboard_payloads WHERE state IN (0,2)" ) >= 4 ||
               Scalar( "SELECT coalesce(sum(charge),0) FROM clipboard_payloads WHERE state IN (0,2)" ) + plan.ReservedBytes > MaximumPendingBytes ||
               ChargedBytes + plan.ReservedBytes > quotaBytes;
    }

    private static bool AreRetainedPayloadsInvalid( IReadOnlySet<Guid> retainedIds, ClipboardCompletedPayload[] retained )
    {
        return retained.Length == 0 || retained.Length != retainedIds.Count || retained.Any( static payload => payload.Offer.HeaderOnly );
    }

    private bool IsReservationStale( ClipboardPayloadReservation reservation )
    {
        return reservation.Owner != this || !_admitted.Contains( reservation.Id );
    }
}

internal sealed class ClipboardPayloadReservation( ClipboardPayloadLedger owner, Guid id, (Guid Id, ClipboardPlannedOffer Offer)[] payloads ) : IDisposable
{
    internal ClipboardPayloadLedger Owner { get; } = owner;
    internal Guid Id { get; } = id;
    internal IReadOnlyList<(Guid Id, ClipboardPlannedOffer Offer)> Payloads { get; } = Array.AsReadOnly( payloads );
    internal HashSet<Guid> Started { get; } = [];
    internal List<ClipboardCompletedPayload> Completed { get; } = [];
    public void Dispose( ) => Owner.Abandon( this );
}
