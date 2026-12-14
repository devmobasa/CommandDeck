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
    public static bool Missing( string path, bool directory = false ) => Probe( path, directory ) == IndexPathState.Absent;
    public static bool Unavailable( string path ) => Probe( path ) == IndexPathState.Inaccessible;

    private static IndexPathState Probe( string path, bool directory = false )
    {
        if ( OperatingSystem.IsLinux( ) )
        {
            return LinuxMountIdentity.Probe( path, directory );
        }

        try
        {
            var attributes = File.GetAttributes( path );

            return directory && (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0
                ? IndexPathState.Absent
                : IndexPathState.Present;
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
