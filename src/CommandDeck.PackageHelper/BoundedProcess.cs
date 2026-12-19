using System.Diagnostics;
using System.Text;

namespace CommandDeck.PackageHelper;

internal sealed record PackageProcessResult
{
    public required int ExitCode { get; init; }
    public required string StandardOutput { get; init; }
    public required string StandardError { get; init; }
    public bool TimedOut { get; init; }
    public bool OutputLimitExceeded { get; init; }
}

/// <summary>
/// Runs one literal argv with a cleared environment, a bounded amount of
/// captured output, and a hard timeout. The helper never builds a shell
/// string and never forwards caller-supplied environment.
/// </summary>
internal static class BoundedProcess
{
    private const int InitialCaptureBytes = 4 * ByteUnits.BytesPerKibibyte;
    private const int ReadBufferBytes = 8 * ByteUnits.BytesPerKibibyte;
    public const int DefaultOutputLimitBytes = ByteUnits.BytesPerMebibyte;

    public static async Task<PackageProcessResult> RunAsync( string fileName, IReadOnlyList<string> arguments, int maximumOutputBytes, TimeSpan timeout,
        CancellationToken cancellationToken )
    {
        ArgumentException.ThrowIfNullOrEmpty( fileName );
        ArgumentNullException.ThrowIfNull( arguments );
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero( maximumOutputBytes );

        ProcessStartInfo startInfo = CreateStartInfo( fileName );

        foreach ( var argument in arguments )
        {
            startInfo.ArgumentList.Add( argument );
        }

        startInfo.Environment.Clear( );
        startInfo.Environment[EnvironmentVariableNames.ExecutablePath] = ProcessEnvironmentDefaults.SystemExecutablePath;
        startInfo.Environment[EnvironmentVariableNames.Language] = ProcessEnvironmentDefaults.Utf8Locale;
        using Process process = new( ) { StartInfo = startInfo };

        try
        {
            if ( !process.Start( ) )
            {
                return StartFailure( );
            }
        }
        catch ( Exception exception ) when ( exception is System.ComponentModel.Win32Exception or InvalidOperationException )
        {
            return StartFailure( );
        }

        var truncated = 0;
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource( cancellationToken );
        timeoutSource.CancelAfter( timeout );

        void OnOutputExceeded( )
        {
            Interlocked.Exchange( ref truncated, 1 );
            TryKill( process );
        }

        var outputTask = ReadAsync( process.StandardOutput, maximumOutputBytes, OnOutputExceeded, timeoutSource.Token );
        var errorTask = ReadAsync( process.StandardError, maximumOutputBytes, OnOutputExceeded, timeoutSource.Token );
        var readers = Task.WhenAll( outputTask, errorTask );
        var timedOut = false;

        try
        {
            await process
                .WaitForExitAsync( timeoutSource.Token )
                .ConfigureAwait( false );

            await readers.WaitAsync( timeoutSource.Token )
                .ConfigureAwait( false );
            timeoutSource.Token.ThrowIfCancellationRequested( );
        }
        catch ( OperationCanceledException )
        {
            timedOut = !cancellationToken.IsCancellationRequested;
            TryKill( process );

            await process
                .WaitForExitAsync( CancellationToken.None )
                .ConfigureAwait( false );

            if ( !timedOut )
            {
                throw;
            }
        }
        finally
        {
            await timeoutSource.CancelAsync( )
                .ConfigureAwait( false );
            await readers.ConfigureAwait( false );
        }

        var standardOutput = await outputTask.ConfigureAwait( false );
        var standardError = await errorTask.ConfigureAwait( false );

        return new PackageProcessResult
        {
            ExitCode = timedOut ? -1 : process.ExitCode,
            StandardOutput = standardOutput,
            StandardError = standardError,
            TimedOut = timedOut,
            OutputLimitExceeded = Volatile.Read( ref truncated ) != 0
        };
    }

    private static async Task<string> ReadAsync( StreamReader reader, int maximumBytes, Action exceeded, CancellationToken cancellationToken )
    {
        using MemoryStream captured = new( Math.Min( maximumBytes, InitialCaptureBytes ) );
        var buffer = new byte[ReadBufferBytes];
        var limitReached = false;

        while ( true )
        {
            int read;
            try
            {
                read = await reader.BaseStream.ReadAsync( buffer, cancellationToken )
                    .ConfigureAwait( false );
            }
            catch ( OperationCanceledException ) when ( cancellationToken.IsCancellationRequested )
            {
                break;
            }

            if ( read == 0 )
            {
                break;
            }

            var writable = Math.Max( 0, Math.Min( read, maximumBytes - ( int ) captured.Length ) );
            if ( writable > 0 )
            {
                captured.Write( buffer, 0, writable );
            }

            if ( writable < read && !limitReached )
            {
                limitReached = true;
                exceeded( );
            }
        }

        return Encoding.UTF8.GetString( captured.GetBuffer( ), 0, ( int ) captured.Length );
    }

    private static PackageProcessResult StartFailure( ) => new( )
    {
        ExitCode = -1,
        StandardOutput = string.Empty,
        StandardError = "The package manager could not be started."
    };

    private static void TryKill( Process process )
    {
        try
        {
            if ( !process.HasExited )
            {
                process.Kill( entireProcessTree: true );
            }
        }
        catch ( InvalidOperationException )
        {
        }
    }

    private static ProcessStartInfo CreateStartInfo( string fileName )
    {
        return new( )
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            CreateNoWindow = true,
            WorkingDirectory = "/"
        };
    }
}
