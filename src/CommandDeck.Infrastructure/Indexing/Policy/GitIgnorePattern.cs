using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;

namespace CommandDeck;

// Git's wildmatch operates on bytes, not Unicode code points. Keep that property
// for '?' and bracket expressions while using a bounded, non-backtracking matcher.
//
// A non-backtracking regex keeps a few hundred kilobytes of automaton caches.
// A home folder holds thousands of ignore rules, so compiling one per rule held
// gigabytes. Most rules are a plain name, "*suffix" or "prefix*", which need no
// regex; the rest repeat the same templates across repositories and share one.
internal sealed partial class GitIgnorePattern
{
    private const int RegexTimeoutMilliseconds = 100;

    private static readonly SharedExpressions Expressions = new( );

    private readonly Regex? _expression;
    private readonly LiteralShape _shape;
    private readonly string _literal;
    private readonly bool _basenameOnly;
    private readonly bool _directoryOnly;

    private GitIgnorePattern( string text, int line, bool negated, bool basenameOnly, bool directoryOnly, LiteralShape shape, string literal,
        Regex? expression )
    {
        Text = text;
        Line = line;
        Negated = negated;
        _basenameOnly = basenameOnly;
        _directoryOnly = directoryOnly;
        _shape = shape;
        _literal = literal;
        _expression = expression;
    }

    public string Text { get; }
    public int Line { get; }
    public bool Negated { get; }

    public bool Matches( string relativePath, bool directory )
    {
        if ( _directoryOnly && !directory )
        {
            return false;
        }

        var path = _basenameOnly ? Path.GetFileName( relativePath ) : relativePath;

        return _shape switch
        {
            LiteralShape.Exact => string.Equals( path, _literal, StringComparison.Ordinal ),
            LiteralShape.Suffix => path.EndsWith( _literal, StringComparison.Ordinal ) &&
                                   path.AsSpan( 0, path.Length - _literal.Length ).IndexOf( '/' ) < 0,
            LiteralShape.Prefix => path.StartsWith( _literal, StringComparison.Ordinal ) && path.AsSpan( _literal.Length ).IndexOf( '/' ) < 0,
            _ => _expression!.IsMatch( AsBytes( path ) )
        };
    }

    public static GitIgnorePattern? Parse( string text, int line )
    {
        var pattern = TrimTrailingSpaces( text );
        if ( IsEmptyOrComment( pattern ) )
        {
            return null;
        }

        var original = pattern;
        var negated = pattern[0] == '!';
        if ( negated )
        {
            pattern = pattern[1..];
        }

        if ( pattern.Length == 0 )
        {
            return null;
        }

        var directoryOnly = pattern.EndsWith( '/' );
        if ( directoryOnly )
        {
            pattern = pattern[..^1];
        }

        var basenameOnly = !pattern.Contains( '/' );

        if ( pattern.StartsWith( '/' ) )
        {
            pattern = pattern[1..];
        }

        if ( pattern.Length == 0 )
        {
            return null;
        }

        // Without wildcards or escapes, Git compares bytes, and equal UTF-8 bytes
        // are equal strings. A star matches any run without a separator.
        var shape = GetLiteralShape( pattern, out var literal );
        if ( shape != LiteralShape.None )
        {
            return new GitIgnorePattern( original, line, negated, basenameOnly, directoryOnly, shape, literal, expression: null );
        }

        var expression = Translate( AsBytes( pattern ) );
        if ( expression is null )
        {
            return null;
        }

        var compiled = Expressions.Get( expression );

        return compiled is null ? null : new GitIgnorePattern( original, line, negated, basenameOnly, directoryOnly, LiteralShape.None, "", compiled );
    }

    private static LiteralShape GetLiteralShape( string pattern, out string literal )
    {
        literal = pattern;
        var wildcard = pattern.AsSpan( ).IndexOfAny( WildcardCharacters );
        if ( wildcard < 0 )
        {
            return LiteralShape.Exact;
        }

        var rest = pattern.AsSpan( 1 );
        if ( pattern[0] == '*' && rest.Length > 0 && rest.IndexOfAny( WildcardCharacters ) < 0 && rest.IndexOf( '/' ) < 0 )
        {
            literal = pattern[1..];

            return LiteralShape.Suffix;
        }

        var head = pattern.AsSpan( 0, pattern.Length - 1 );
        if ( pattern[^1] == '*' && head.Length > 0 && head.IndexOfAny( WildcardCharacters ) < 0 && head.IndexOf( '/' ) < 0 )
        {
            literal = pattern[..^1];

            return LiteralShape.Prefix;
        }

        return LiteralShape.None;
    }

    private static readonly SearchValues<char> WildcardCharacters = SearchValues.Create( "*?[\\" );

    private enum LiteralShape
    {
        None,
        Exact,
        Suffix,
        Prefix
    }

    // Rules with the same translation share one compiled expression while any
    // rule file still uses it; a weak reference lets an edited file's old ones go.
    private sealed class SharedExpressions
    {
        private readonly Dictionary<string, WeakReference<Regex>> _expressions = new( StringComparer.Ordinal );
        private readonly object _lock = new( );
        private int _pruneAt = 256;

        public Regex? Get( string expression )
        {
            lock ( _lock )
            {
                if ( _expressions.TryGetValue( expression, out var reference ) && reference.TryGetTarget( out var shared ) )
                {
                    return shared;
                }

                Regex compiled;

                try
                {
                    compiled = new Regex( expression, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
                        TimeSpan.FromMilliseconds( RegexTimeoutMilliseconds ) );
                }
                catch ( ArgumentException )
                {
                    // Invalid wildmatch ranges and incomplete escapes never match in Git.
                    return null;
                }

                _expressions[expression] = new WeakReference<Regex>( compiled );
                PruneCollected( );

                return compiled;
            }
        }

        private void PruneCollected( )
        {
            if ( _expressions.Count < _pruneAt )
            {
                return;
            }

            foreach ( var (key, reference) in _expressions )
            {
                if ( !reference.TryGetTarget( out _ ) )
                {
                    _expressions.Remove( key );
                }
            }

            _pruneAt = Math.Max( 256, _expressions.Count * 2 );
        }
    }

    private static string? Translate( string pattern )
    {
        StringBuilder result = new( "\\A" );

        for ( var index = 0; index < pattern.Length; index++ )
        {
            var character = pattern[index];
            switch ( character )
            {
                case '*':
                    AppendStars( result, pattern, ref index );

                    break;
                case '?':
                    result.Append( "[^/]" );

                    break;
                case '[':
                    if ( !AppendClass( result, pattern, ref index ) )
                    {
                        return null;
                    }

                    break;
                case '\\':
                    if ( ++index == pattern.Length )
                    {
                        return null;
                    }

                    result.Append( Regex.Escape( pattern[index]
                        .ToString( ) ) );

                    break;
                default:
                    result.Append( Regex.Escape( character.ToString( ) ) );

                    break;
            }
        }

        return result
            .Append( "\\z" )
            .ToString( );
    }

    private static void AppendStars( StringBuilder result, string pattern, ref int index )
    {
        var start = index;

        while ( index + 1 < pattern.Length && pattern[index + 1] == '*' )
        {
            index++;
        }

        var recursive = index > start && (start == 0 || pattern[start - 1] == '/') && (index + 1 == pattern.Length || pattern[index + 1] == '/');
        if ( HasRecursiveSuffix( pattern, index, recursive ) )
        {
            result.Append( "(?:[^/]+/)*" );
            index++;
        }
        else
        {
            result.Append( recursive ? "[\\s\\S]*" : "[^/]*" );
        }
    }

    private static string TrimTrailingSpaces( string value )
    {
        var end = value.Length;
        while ( end > 0 && value[end - 1] == ' ' )
        {
            var escapes = 0;

            for ( var index = end - 2; index >= 0 && value[index] == '\\'; index-- )
            {
                escapes++;
            }

            if ( escapes % 2 != 0 )
            {
                break;
            }

            end--;
        }

        return value[..end];
    }

    private static string AsBytes( string value ) => Encoding.Latin1.GetString( Encoding.UTF8.GetBytes( value ) );

    private static bool IsEmptyOrComment( string pattern )
    {
        return pattern.Length == 0 || pattern[0] == '#';
    }

    private static bool HasRecursiveSuffix( string pattern, int index, bool recursive )
    {
        return recursive && index + 1 < pattern.Length;
    }
}
