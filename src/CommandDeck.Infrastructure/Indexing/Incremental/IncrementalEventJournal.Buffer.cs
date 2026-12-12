using System.Text;

namespace CommandDeck;

internal sealed partial class IncrementalEventJournal
{
    // Keep a bounded prefix. Every append is already in the journal. Once
    // the prefix fills, later events stay there in sequence, including losses.
    private void Remember( IncrementalJournalEvent entry )
    {
        if ( _events.Count < _capacity && _onDisk == 0 )
        {
            _events.Add( entry );
        }
        else
        {
            _onDisk++;
        }
    }

    // Keep the cursor between batches and postpone compaction until the
    // entire tail fits. A failed read leaves the current batch replayable.
    private void Refill( long next )
    {
        if ( _onDisk == 0 )
        {
            return;
        }

        var retained = _events.Count( entry => entry.Sequence > next );
        if ( retained > _capacity / 2 )
        {
            return;
        }

        var bufferedThrough = _events[^1].Sequence;
        long consumed = 0;
        List<IncrementalJournalEvent> refill = [];
        try
        {
            _tail ??= new StreamReader( new FileStream( _journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ), Encoding.UTF8 );
            while ( consumed < _onDisk && retained + refill.Count < _capacity )
            {
                var line = _tail.ReadLine( ) ?? throw new IOException( "The pending journal tail is incomplete." );
                var entry = Deserialize( line );
                if ( entry is null || entry.Sequence <= bufferedThrough )
                {
                    continue;
                }

                consumed++;
                if ( entry.Sequence > next )
                {
                    refill.Add( entry );
                }
            }
        }
        catch
        {
            _tail?.Dispose( );
            _tail = null;

            throw;
        }

        _events.AddRange( refill );
        _onDisk -= consumed;
        if ( _onDisk == 0 )
        {
            _tail.Dispose( );
            _tail = null;
        }
    }
}
