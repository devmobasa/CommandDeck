using System.Buffers;
using System.Text;

namespace CommandDeck;

public sealed class BoundedLineReader
{
    private const int ReadBufferBytes = 4096;

    private static readonly UTF8Encoding StrictUtf8 = new( encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true );

    private readonly Stream _stream;
    private readonly int _maximumBytes;
    private readonly byte[] _buffer = new byte[ReadBufferBytes];
    private int _position;
    private int _length;
    private bool _endOfInput;

    public BoundedLineReader( Stream stream, int maximumBytes )
    {
        ArgumentNullException.ThrowIfNull( stream );
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero( maximumBytes );

        _stream = stream;
        _maximumBytes = maximumBytes;
    }

    public async ValueTask<string?> ReadLineAsync( CancellationToken cancellationToken )
    {
        if ( _position < _length )
        {
            var buffered = _buffer.AsSpan( _position, _length - _position );
            var fastNewline = buffered.IndexOf( ( byte ) '\n' );
            if ( fastNewline >= 0 )
            {
                _position += fastNewline + 1;

                return DecodeLine( buffered[..fastNewline], fastNewline > _maximumBytes );
            }
        }

        ArrayBufferWriter<byte>? line = null;
        var overflow = false;
        var sawInput = false;
        while ( true )
        {
            if ( _position >= _length )
            {
                if ( _endOfInput )
                {
                    return !sawInput ? null : DecodeLine( line is null ? ReadOnlySpan<byte>.Empty : line.WrittenSpan, overflow );
                }

                _length = await _stream
                    .ReadAsync( _buffer, cancellationToken )
                    .ConfigureAwait( false );

                _position = 0;

                if ( _length == 0 )
                {
                    _endOfInput = true;

                    continue;
                }
            }

            ReadOnlySpan<byte> available = _buffer.AsSpan( _position, _length - _position );
            var newline = available.IndexOf( ( byte ) '\n' );
            var count = newline >= 0 ? newline : available.Length;

            if ( line is null && !overflow && newline >= 0 )
            {
                _position += count + 1;

                return DecodeLine( available[..count], count > _maximumBytes );
            }

            sawInput = sawInput || count > 0 || newline >= 0;
            line ??= new ArrayBufferWriter<byte>( Math.Min( _maximumBytes, ReadBufferBytes ) );

            if ( CanAppendToLine( line, overflow, count ) )
            {
                available[..count]
                    .CopyTo( line.GetSpan( count ) );

                line.Advance( count );
            }
            else if ( count > 0 )
            {
                overflow = true;
            }

            _position += count;

            if ( newline < 0 )
            {
                continue;
            }

            _position++;

            return DecodeLine( line.WrittenSpan, overflow );
        }
    }

    private string DecodeLine( ReadOnlySpan<byte> bytes, bool overflow )
    {
        if ( overflow )
        {
            throw new PayloadTooLargeException( $"JSONL frame exceeds the {_maximumBytes}-byte UTF-8 limit." );
        }

        if ( HasTrailingCarriageReturn( bytes ) )
        {
            bytes = bytes[..^1];
        }

        try
        {
            return StrictUtf8.GetString( bytes );
        }
        catch ( DecoderFallbackException exception )
        {
            throw new InvalidDataException( "JSONL frame is not valid UTF-8.", exception );
        }
    }

    private bool CanAppendToLine( ArrayBufferWriter<byte> line, bool overflow, int count )
    {
        return !overflow && line.WrittenCount + count <= _maximumBytes;
    }

    private static bool HasTrailingCarriageReturn( ReadOnlySpan<byte> bytes )
    {
        return !bytes.IsEmpty && bytes[^1] == ( byte ) '\r';
    }
}

public sealed class PayloadTooLargeException( string message ) : Exception( message );
