namespace CommandDeck;

internal enum IndexPathState
{
    Present,
    Absent,
    Inaccessible
}

internal static class IndexPathProbe
{
    // Exists returns false for access errors too. Only a confirmed absence
    // permits cleanup of a path that traversal could not inspect.
    public static bool Missing( string path ) => Probe( path ) == IndexPathState.Absent;
    public static bool Unavailable( string path ) => Probe( path ) == IndexPathState.Inaccessible;

    private static IndexPathState Probe( string path )
    {
        if ( OperatingSystem.IsLinux( ) )
        {
            return LinuxMountIdentity.Probe( path );
        }

        try
        {
            _ = File.GetAttributes( path );

            return IndexPathState.Present;
        }
        catch ( Exception error ) when ( error is FileNotFoundException or DirectoryNotFoundException )
        {
            return IndexPathState.Absent;
        }
        catch ( Exception error ) when ( error is IOException or UnauthorizedAccessException )
        {
            return IndexPathState.Inaccessible;
        }
    }
}
