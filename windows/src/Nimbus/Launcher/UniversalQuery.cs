using System.Globalization;

namespace Nimbus.Launcher;

/// <summary>
/// Pure-C# query parser, bloom pre-filter, and scorer for universal file search.
/// Supports Portuguese and English filters, wildcards, negations, quoted phrases,
/// path matching, and prime-files style rank tiers. Case and Latin accents are ignored (see <see cref="TextFold"/>).
/// </summary>
public sealed class UniversalQuery
{
    private enum FileTypeKind
    {
        Image,
        Video,
        Audio,
        Document,
        Archive,
        Code,
        App,
        Project
    }

    private static readonly HashSet<string> ImageExts = new(StringComparer.Ordinal)
    {
        "png", "jpg", "jpeg", "gif", "webp", "bmp", "svg", "ico", "heic", "heif",
        "avif", "tiff", "tif", "raw", "cr2", "nef", "arw", "dng", "psd", "ai", "eps"
    };

    private static readonly HashSet<string> VideoExts = new(StringComparer.Ordinal)
    {
        "mp4", "mkv", "avi", "mov", "wmv", "flv", "webm", "m4v", "mpg", "mpeg", "3gp", "ts", "m2ts"
    };

    private static readonly HashSet<string> AudioExts = new(StringComparer.Ordinal)
    {
        "mp3", "wav", "flac", "aac", "ogg", "oga", "opus", "m4a", "wma", "aiff", "alac", "mid", "midi"
    };

    private static readonly HashSet<string> DocumentExts = new(StringComparer.Ordinal)
    {
        "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "odt", "ods", "odp",
        "rtf", "txt", "md", "markdown", "csv", "tsv", "epub", "pages", "numbers", "key", "tex"
    };

    private static readonly HashSet<string> ArchiveExts = new(StringComparer.Ordinal)
    {
        "zip", "rar", "7z", "tar", "gz", "tgz", "bz2", "xz", "zst", "cab", "iso", "img"
    };

    private static readonly HashSet<string> CodeExts = new(StringComparer.Ordinal)
    {
        "cs", "csx", "csproj", "sln", "slnx", "rs", "py", "pyw", "js", "mjs", "cjs",
        "ts", "tsx", "jsx", "c", "cpp", "cc", "cxx", "h", "hpp", "hxx", "go", "java",
        "kt", "kts", "swift", "rb", "php", "html", "htm", "css", "scss", "sass", "less",
        "json", "jsonc", "yaml", "yml", "toml", "xml", "xaml", "sql", "sh", "bash", "zsh",
        "ps1", "psm1", "bat", "cmd", "lua", "r", "dart", "vue", "svelte", "astro"
    };

    private static readonly HashSet<string> AppExts = new(StringComparer.Ordinal)
    {
        "exe", "msi", "msix", "appx", "bat", "cmd", "ps1", "lnk", "scr", "com", "msc", "cpl"
    };

    private static readonly HashSet<string> ProjectExts = new(StringComparer.Ordinal)
    {
        "sln", "slnx", "csproj", "fsproj", "vbproj", "vcxproj", "rvt", "rfa", "rte",
        "dwg", "dxf", "ifc", "skp", "psd", "ai", "aep", "prproj", "blend", "fig",
        "xd", "sketch", "uproject", "unity", "godot", "tres", "tscn", "kicad_pro", "qgs", "qgz"
    };

    private static readonly HashSet<string> ProjectFileNames = new(StringComparer.Ordinal)
    {
        "package.json", "cargo.toml", "pyproject.toml", "go.mod", "cmakelists.txt", "pom.xml", "build.gradle"
    };

    private readonly List<string> _posTerms = new();
    private readonly List<string> _negTerms = new();
    private readonly List<string> _pathTerms = new();
    private readonly List<string> _negPathTerms = new();
    private readonly List<string> _inPaths = new();
    private readonly List<string> _negInPaths = new();
    private readonly HashSet<string> _includeExts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _excludeExts = new(StringComparer.Ordinal);
    private readonly List<FileTypeKind> _typeFilters = new();

    private bool _hasWildcardPosTerm;
    private bool _requireDir;
    private bool _requireFile;
    private bool _impossible;

    private bool _hasSizeFilter;
    private long _minSize = 0;
    private long _maxSize = long.MaxValue;

    private bool _hasDateFilter;
    private long _minModifiedUnix = long.MinValue;
    private long _maxModifiedUnix = long.MaxValue;

    public uint RequiredMask { get; private set; }
    public bool IsEmpty { get; private set; }
    public bool HasFilters { get; private set; }
    public bool IsSinglePlainTerm { get; private set; }

    private UniversalQuery() { }

    /// <summary>The query can match nothing (contradictory filters, unknown type).</summary>
    public bool IsImpossible => _impossible;

    /// <summary>Size or date filters, which <see cref="ToEverythingSearch"/> leaves to <see cref="ScoreMatch"/>.</summary>
    public bool HasPostFilters => _hasSizeFilter || _hasDateFilter;

    /// <summary>
    /// The same search in Everything's syntax: words and path pieces (AND), "!" for the excluded ones, ext: for extensions and
    /// types, folder:/file:. Size and date filters are not sent: the results are checked with <see cref="ScoreMatch"/> afterwards.
    /// </summary>
    public string ToEverythingSearch()
    {
        var parts = new List<string>();
        static string Quote(string s) => s.Contains(' ') ? "\"" + s.Replace("\"", "") + "\"" : s;

        foreach (var t in _posTerms) parts.Add(Quote(t));
        foreach (var t in _negTerms) parts.Add("!" + Quote(t));
        foreach (var t in _pathTerms) parts.Add(Quote(t));
        foreach (var t in _negPathTerms) parts.Add("!" + Quote(t));
        foreach (var t in _inPaths) parts.Add(Quote(t.TrimEnd('\\') + "\\"));
        foreach (var t in _negInPaths) parts.Add("!" + Quote(t.TrimEnd('\\') + "\\"));

        var exts = new HashSet<string>(_includeExts, StringComparer.Ordinal);
        foreach (var kind in _typeFilters)
        {
            var set = kind switch
            {
                FileTypeKind.Image => ImageExts,
                FileTypeKind.Video => VideoExts,
                FileTypeKind.Audio => AudioExts,
                FileTypeKind.Document => DocumentExts,
                FileTypeKind.Archive => ArchiveExts,
                FileTypeKind.Code => CodeExts,
                FileTypeKind.App => AppExts,
                _ => null
            };
            if (set != null) exts.UnionWith(set.Select(e => e.TrimStart('.')));
        }
        if (exts.Count > 0) parts.Add("ext:" + string.Join(";", exts));
        if (_excludeExts.Count > 0) parts.Add("!ext:" + string.Join(";", _excludeExts));
        if (_requireDir) parts.Add("folder:");
        if (_requireFile) parts.Add("file:");
        return string.Join(" ", parts);
    }

    public static UniversalQuery Parse(string raw)
    {
        var q = new UniversalQuery();
        if (string.IsNullOrWhiteSpace(raw))
        {
            q.IsEmpty = true;
            return q;
        }

        var tokens = Tokenize(raw);
        if (tokens.Count == 0)
        {
            q.IsEmpty = true;
            return q;
        }

        foreach (var tok in tokens)
        {
            string body = tok.Value;
            if (string.IsNullOrEmpty(body)) continue;

            bool neg = tok.Negated;

            if (!tok.IsWholeQuoted)
            {
                int colon = body.IndexOf(':');
                bool isDrivePath = colon == 1 && body.Length >= 3 && char.IsAsciiLetter(body[0]) && (body[2] == '\\' || body[2] == '/');
                if (colon > 0 && !isDrivePath)
                {
                    string prefix = body[..colon].ToLowerInvariant();
                    string val = body[(colon + 1)..];
                    if (q.TryApplyFilter(prefix, val, neg))
                    {
                        q.HasFilters = true;
                        continue;
                    }
                }
            }

            if (body.Contains('\\') || body.Contains('/'))
            {
                string norm = TextFold.Fold(body.Replace('/', '\\'));
                if (neg) q._negPathTerms.Add(norm);
                else q._pathTerms.Add(norm);
                q.HasFilters = true;
                continue;
            }

            string lower = TextFold.Fold(body);
            if (neg)
            {
                q._negTerms.Add(lower);
                q.HasFilters = true;
            }
            else
            {
                q._posTerms.Add(lower);
                if (lower.Contains('*') || lower.Contains('?'))
                    q._hasWildcardPosTerm = true;
            }
        }

        if (q._requireDir && q._requireFile)
            q._impossible = true;

        if (q._posTerms.Count == 0 && !q.HasFilters)
        {
            q.IsEmpty = true;
            return q;
        }

        uint reqMask = 0;
        foreach (string term in q._posTerms)
        {
            foreach (char c in term)
            {
                if (c is '*' or '?') continue;
                reqMask |= CharBit(c);
            }
        }
        q.RequiredMask = reqMask;
        q.IsSinglePlainTerm = q._posTerms.Count == 1
            && !q._hasWildcardPosTerm
            && q._posTerms[0].Length >= 3
            && q._pathTerms.Count == 0;

        return q;
    }

    public bool LooksLikeAbsolutePath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (s.Length >= 3 && char.IsAsciiLetter(s[0]) && s[1] == ':' && (s[2] == '\\' || s[2] == '/'))
            return true;
        if (s.StartsWith(@"\\", StringComparison.Ordinal))
            return true;
        return false;
    }

    /// <summary>True when the span <c>ScoreMatch</c> looks at the parent folder at all (path terms or in:/path: filters),
    /// so a caller can skip building it.</summary>
    public bool NeedsParent =>
        _inPaths.Count > 0 || _negInPaths.Count > 0 || _pathTerms.Count > 0 || _negPathTerms.Count > 0;

    public int ScoreMatch(
        string name,
        string nameLower,
        string parentLower,
        bool isDir,
        bool isNoise,
        long sizeBytes,
        long modifiedUnixSeconds,
        uint nameMask,
        bool allowFuzzy) =>
        ScoreMatch(name.AsSpan(), TextFold.Fold(nameLower).AsSpan(), TextFold.Fold(parentLower).AsSpan(), isDir, isNoise, sizeBytes, modifiedUnixSeconds, nameMask, allowFuzzy);

    /// <summary>Same scoring as the string overload, on spans (no allocation). <paramref name="nameLower"/> and
    /// <paramref name="parentLower"/> must already be folded with <see cref="TextFold"/>; the latter may be empty when
    /// <see cref="NeedsParent"/> is false.</summary>
    public int ScoreMatch(
        ReadOnlySpan<char> name,
        ReadOnlySpan<char> nameLower,
        ReadOnlySpan<char> parentLower,
        bool isDir,
        bool isNoise,
        long sizeBytes,
        long modifiedUnixSeconds,
        uint nameMask,
        bool allowFuzzy)
    {
        if (IsEmpty || _impossible) return -1;
        if ((nameMask & RequiredMask) != RequiredMask) return -1;

        if (_requireDir && !isDir) return -1;
        if (_requireFile && isDir) return -1;

        if (_hasSizeFilter)
        {
            if (isDir || sizeBytes < 0) return -1;
            if (sizeBytes < _minSize || sizeBytes > _maxSize) return -1;
        }

        if (_hasDateFilter)
        {
            if (modifiedUnixSeconds <= 0) return -1;
            if (modifiedUnixSeconds < _minModifiedUnix || modifiedUnixSeconds > _maxModifiedUnix) return -1;
        }

        ReadOnlySpan<char> extSpan = default;
        bool hasExt = false;
        if (!isDir && (_includeExts.Count > 0 || _excludeExts.Count > 0 || _typeFilters.Count > 0))
        {
            int dot = nameLower.LastIndexOf('.');
            if (dot >= 0 && dot < nameLower.Length - 1)
            {
                extSpan = nameLower.Slice(dot + 1);
                hasExt = true;
            }
        }

        if (_includeExts.Count > 0)
        {
            if (isDir || !hasExt || !_includeExts.GetAlternateLookup<ReadOnlySpan<char>>().Contains(extSpan))
                return -1;
        }

        if (_excludeExts.Count > 0 && !isDir && hasExt)
        {
            if (_excludeExts.GetAlternateLookup<ReadOnlySpan<char>>().Contains(extSpan))
                return -1;
        }

        if (_typeFilters.Count > 0)
        {
            if (!MatchesAnyType(nameLower, isDir, hasExt, extSpan))
                return -1;
        }

        for (int i = 0; i < _inPaths.Count; i++)
        {
            if (!parentLower.Contains(_inPaths[i].AsSpan(), StringComparison.Ordinal))
                return -1;
        }

        for (int i = 0; i < _negInPaths.Count; i++)
        {
            if (parentLower.Contains(_negInPaths[i].AsSpan(), StringComparison.Ordinal))
                return -1;
        }

        for (int i = 0; i < _pathTerms.Count; i++)
        {
            if (!FullPathMatches(parentLower, nameLower, _pathTerms[i]))
                return -1;
        }

        for (int i = 0; i < _negPathTerms.Count; i++)
        {
            if (FullPathMatches(parentLower, nameLower, _negPathTerms[i]))
                return -1;
        }

        for (int i = 0; i < _negTerms.Count; i++)
        {
            string nt = _negTerms[i];
            if (nt.Contains('*') || nt.Contains('?'))
            {
                if (MatchesWildcard(nameLower, nt)) return -1;
            }
            else if (nameLower.Contains(nt.AsSpan(), StringComparison.Ordinal))
            {
                return -1;
            }
        }

        int matchClass = 0;
        if (_posTerms.Count > 0)
        {
            for (int i = 0; i < _posTerms.Count; i++)
            {
                string term = _posTerms[i];
                int termClass;
                if (term.Contains('*') || term.Contains('?'))
                {
                    if (!MatchesWildcard(nameLower, term)) return -1;
                    int wildIdx = term.IndexOfAny(['*', '?']);
                    termClass = wildIdx > 0 && nameLower.StartsWith(term.AsSpan(0, wildIdx), StringComparison.Ordinal) ? 1 : 3;
                }
                else if (nameLower.SequenceEqual(term.AsSpan()))
                {
                    termClass = 0;
                }
                else if (nameLower.StartsWith(term.AsSpan(), StringComparison.Ordinal))
                {
                    termClass = 1;
                }
                else if (IsWordStartMatch(name, nameLower, term))
                {
                    termClass = 2;
                }
                else if (nameLower.Contains(term.AsSpan(), StringComparison.Ordinal))
                {
                    termClass = 3;
                }
                else if (allowFuzzy && IsSinglePlainTerm && IsSubsequenceWithinSpan(term, nameLower))
                {
                    termClass = 5;
                }
                else
                {
                    return -1;
                }

                if (termClass > matchClass)
                    matchClass = termClass;
            }
        }

        int noiseBit = isNoise ? 1 : 0;
        int recency = ComputeRecency(modifiedUnixSeconds);
        return (matchClass << 8) | (noiseBit << 4) | recency;
    }

    public static uint ComputeLetterMask(ReadOnlySpan<char> text)
    {
        uint mask = 0;
        for (int i = 0; i < text.Length; i++)
            if (!TextFold.IsCombiningMark(text[i])) mask |= CharBit(TextFold.Char(text[i]));
        return mask;
    }

    public static bool MatchesWildcard(string text, string pattern)
    {
        if (text == null || pattern == null) return false;
        return MatchesWildcard(text.AsSpan(), pattern);
    }

    public static bool MatchesWildcard(ReadOnlySpan<char> text, string pattern)
    {
        if (pattern == null) return false;
        int ti = 0, pi = 0, starIdx = -1, matchIdx = 0;
        while (ti < text.Length)
        {
            if (pi < pattern.Length && (pattern[pi] == '?' || char.ToLowerInvariant(pattern[pi]) == char.ToLowerInvariant(text[ti])))
            {
                ti++;
                pi++;
            }
            else if (pi < pattern.Length && pattern[pi] == '*')
            {
                starIdx = pi++;
                matchIdx = ti;
            }
            else if (starIdx != -1)
            {
                pi = starIdx + 1;
                ti = ++matchIdx;
            }
            else
            {
                return false;
            }
        }
        while (pi < pattern.Length && pattern[pi] == '*') pi++;
        return pi == pattern.Length;
    }

    public static bool IsSubsequenceWithinSpan(string term, string text) =>
        IsSubsequenceWithinSpan(term, text.AsSpan());

    public static bool IsSubsequenceWithinSpan(string term, ReadOnlySpan<char> text)
    {
        if (string.IsNullOrEmpty(term)) return true;
        if (text.IsEmpty || term.Length > text.Length) return false;

        int maxSpan = 2 * term.Length;
        char first = char.ToLowerInvariant(term[0]);
        int limit = text.Length - term.Length;

        for (int start = 0; start <= limit; start++)
        {
            if (char.ToLowerInvariant(text[start]) != first) continue;
            if (term.Length == 1) return true;

            int ti = 1;
            int endBound = Math.Min(text.Length, start + maxSpan);
            for (int j = start + 1; j < endBound; j++)
            {
                if (char.ToLowerInvariant(text[j]) == char.ToLowerInvariant(term[ti]))
                {
                    ti++;
                    if (ti == term.Length) return true;
                }
            }
        }
        return false;
    }

    private static uint CharBit(char c)
    {
        if (c is >= 'a' and <= 'z') return 1u << (c - 'a');
        if (c is >= 'A' and <= 'Z') return 1u << (c - 'A');
        if (c is >= '0' and <= '9') return 1u << (26 + ((c - '0') % 3));
        char lower = char.ToLowerInvariant(c);
        return 1u << (29 + (lower % 3));
    }

    private static int ComputeRecency(long modifiedUnixSeconds)
    {
        if (modifiedUnixSeconds <= 0) return 3;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long age = now - modifiedUnixSeconds;
        if (age < 7L * 86400L) return 0;
        if (age < 90L * 86400L) return 1;
        return 2;
    }

    private static bool IsWordStartMatch(ReadOnlySpan<char> name, ReadOnlySpan<char> nameLower, string term)
    {
        int start = 1;
        while (start <= nameLower.Length - term.Length)
        {
            int idx = nameLower.Slice(start).IndexOf(term.AsSpan(), StringComparison.Ordinal);
            if (idx < 0) return false;
            idx += start;

            char prev = nameLower[idx - 1];
            if (prev is ' ' or '-' or '_' or '.' or '(' or '[' or '{' or '+' or ',' or ';')
                return true;

            if (name.Length == nameLower.Length && char.IsLower(name[idx - 1]) && char.IsUpper(name[idx]))
                return true;

            start = idx + 1;
        }
        return false;
    }

    private bool MatchesAnyType(ReadOnlySpan<char> nameLower, bool isDir, bool hasExt, ReadOnlySpan<char> extSpan)
    {
        for (int i = 0; i < _typeFilters.Count; i++)
        {
            switch (_typeFilters[i])
            {
                case FileTypeKind.Image:
                    if (!isDir && hasExt && ImageExts.GetAlternateLookup<ReadOnlySpan<char>>().Contains(extSpan)) return true;
                    break;
                case FileTypeKind.Video:
                    if (!isDir && hasExt && VideoExts.GetAlternateLookup<ReadOnlySpan<char>>().Contains(extSpan)) return true;
                    break;
                case FileTypeKind.Audio:
                    if (!isDir && hasExt && AudioExts.GetAlternateLookup<ReadOnlySpan<char>>().Contains(extSpan)) return true;
                    break;
                case FileTypeKind.Document:
                    if (!isDir && hasExt && DocumentExts.GetAlternateLookup<ReadOnlySpan<char>>().Contains(extSpan)) return true;
                    break;
                case FileTypeKind.Archive:
                    if (!isDir && hasExt && ArchiveExts.GetAlternateLookup<ReadOnlySpan<char>>().Contains(extSpan)) return true;
                    break;
                case FileTypeKind.Code:
                    if (!isDir && hasExt && CodeExts.GetAlternateLookup<ReadOnlySpan<char>>().Contains(extSpan)) return true;
                    break;
                case FileTypeKind.App:
                    if (!isDir && hasExt && AppExts.GetAlternateLookup<ReadOnlySpan<char>>().Contains(extSpan)) return true;
                    break;
                case FileTypeKind.Project:
                    if (!isDir && ((hasExt && ProjectExts.GetAlternateLookup<ReadOnlySpan<char>>().Contains(extSpan)) || ProjectFileNames.GetAlternateLookup<ReadOnlySpan<char>>().Contains(nameLower)))
                        return true;
                    break;
            }
        }
        return false;
    }

    private static bool FullPathMatches(ReadOnlySpan<char> parentLower, ReadOnlySpan<char> nameLower, string pathTerm)
    {
        if (string.IsNullOrEmpty(pathTerm)) return true;
        if (pathTerm.Contains('*') || pathTerm.Contains('?'))
        {
            string full = parentLower.IsEmpty
                ? nameLower.ToString()
                : string.Concat(parentLower, "\\", nameLower);
            string pat = pathTerm.StartsWith('*') ? pathTerm : "*" + pathTerm;
            if (!pat.EndsWith('*')) pat += "*";
            return MatchesWildcard(full, pat);
        }

        if (parentLower.Contains(pathTerm.AsSpan(), StringComparison.Ordinal))
            return true;

        // Check if pathTerm spans across parentLower + "\" + nameLower without allocating.
        int termLen = pathTerm.Length;
        bool trailingSep = parentLower.Length > 0 && parentLower[^1] == '\\';
        int sepPos = trailingSep ? parentLower.Length - 1 : parentLower.Length;
        int fullLen = sepPos + 1 + nameLower.Length;
        if (termLen > fullLen) return false;

        // Try alignments where the '\' inside pathTerm aligns with sepPos.
        for (int i = 0; i < termLen; i++)
        {
            if (pathTerm[i] != '\\') continue;
            int parentStart = sepPos - i;
            if (parentStart < 0) continue;
            int nameNeed = termLen - i - 1;
            if (nameNeed > nameLower.Length) continue;

            if (parentLower.Slice(parentStart, i).SequenceEqual(pathTerm.AsSpan(0, i))
                && nameLower.Slice(0, nameNeed).SequenceEqual(pathTerm.AsSpan(i + 1, nameNeed)))
            {
                return true;
            }
        }

        return false;
    }

    private bool TryApplyFilter(string prefix, string val, bool neg)
    {
        switch (prefix)
        {
            case "ext":
            case "extensão":
            case "extensao":
                if (string.IsNullOrWhiteSpace(val)) return true;
                foreach (var part in val.Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    string ext = TextFold.Fold(part.TrimStart('.'));
                    if (ext.Length == 0) continue;
                    if (neg) _excludeExts.Add(ext);
                    else _includeExts.Add(ext);
                }
                return true;

            case "tipo":
            case "type":
            case "is":
                if (string.IsNullOrWhiteSpace(val)) return true;
                foreach (var part in val.Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    string t = part.ToLowerInvariant();
                    switch (t)
                    {
                        case "imagem": case "imagens": case "image": case "images": case "img": case "foto": case "fotos": case "photo": case "photos":
                            _typeFilters.Add(FileTypeKind.Image); break;
                        case "video": case "vídeo": case "videos": case "vídeos":
                            _typeFilters.Add(FileTypeKind.Video); break;
                        case "audio": case "áudio": case "som": case "musica": case "música": case "music": case "sound":
                            _typeFilters.Add(FileTypeKind.Audio); break;
                        case "doc": case "docs": case "documento": case "documentos": case "document": case "documents":
                            _typeFilters.Add(FileTypeKind.Document); break;
                        case "compactado": case "compactados": case "zip": case "archive": case "archives":
                            _typeFilters.Add(FileTypeKind.Archive); break;
                        case "codigo": case "código": case "code": case "src":
                            _typeFilters.Add(FileTypeKind.Code); break;
                        case "programa": case "programas": case "app": case "apps": case "exe": case "executavel": case "executável":
                            _typeFilters.Add(FileTypeKind.App); break;
                        case "projeto": case "projetos": case "project": case "projects":
                            _typeFilters.Add(FileTypeKind.Project); break;
                        case "pasta": case "pastas": case "folder": case "folders": case "dir": case "dirs":
                            if (neg) _requireFile = true; else _requireDir = true;
                            break;
                        case "arquivo": case "arquivos": case "file": case "files":
                            if (neg) _requireDir = true; else _requireFile = true;
                            break;
                        default:
                            _impossible = true;
                            break;
                    }
                }
                return true;

            case "pasta":
            case "folder":
            case "dir":
                if (neg) _requireFile = true; else _requireDir = true;
                if (!string.IsNullOrWhiteSpace(val))
                {
                    string lower = TextFold.Fold(val);
                    if (neg) _negTerms.Add(lower);
                    else
                    {
                        _posTerms.Add(lower);
                        if (lower.Contains('*') || lower.Contains('?')) _hasWildcardPosTerm = true;
                    }
                }
                return true;

            case "arquivo":
            case "file":
                if (neg) _requireDir = true; else _requireFile = true;
                if (!string.IsNullOrWhiteSpace(val))
                {
                    string lower = TextFold.Fold(val);
                    if (neg) _negTerms.Add(lower);
                    else
                    {
                        _posTerms.Add(lower);
                        if (lower.Contains('*') || lower.Contains('?')) _hasWildcardPosTerm = true;
                    }
                }
                return true;

            case "tamanho":
            case "size":
            case "tam":
                ParseSizeFilter(val);
                return true;

            case "data":
            case "date":
            case "modificado":
            case "modified":
            case "dm":
            case "mod":
                ParseDateFilter(val);
                return true;

            case "em":
            case "in":
            case "dentro":
            case "caminho":
            case "path":
                if (!string.IsNullOrWhiteSpace(val))
                {
                    string norm = TextFold.Fold(val.Replace('/', '\\'));
                    if (neg) _negInPaths.Add(norm);
                    else _inPaths.Add(norm);
                }
                return true;

            default:
                return false;
        }
    }

    private void ParseSizeFilter(string val)
    {
        if (string.IsNullOrWhiteSpace(val)) return;
        string s = val.Trim().ToLowerInvariant();
        _hasSizeFilter = true;

        if (s is "vazio" or "empty")
        {
            _minSize = Math.Max(_minSize, 0);
            _maxSize = Math.Min(_maxSize, 0);
            return;
        }

        int dots = s.IndexOf("..", StringComparison.Ordinal);
        if (dots >= 0)
        {
            string left = s[..dots].Trim();
            string right = s[(dots + 2)..].Trim();
            if (!string.IsNullOrEmpty(left))
            {
                if (TryParseSizeBytes(left, out long minB)) _minSize = Math.Max(_minSize, minB);
                else _impossible = true;
            }
            if (!string.IsNullOrEmpty(right))
            {
                if (TryParseSizeBytes(right, out long maxB)) _maxSize = Math.Min(_maxSize, maxB);
                else _impossible = true;
            }
            return;
        }

        if (s.StartsWith(">=", StringComparison.Ordinal))
        {
            if (TryParseSizeBytes(s[2..], out long b)) _minSize = Math.Max(_minSize, b);
            else _impossible = true;
        }
        else if (s.StartsWith("<=", StringComparison.Ordinal))
        {
            if (TryParseSizeBytes(s[2..], out long b)) _maxSize = Math.Min(_maxSize, b);
            else _impossible = true;
        }
        else if (s.StartsWith('>'))
        {
            if (TryParseSizeBytes(s[1..], out long b)) _minSize = Math.Max(_minSize, b < long.MaxValue ? b + 1 : b);
            else _impossible = true;
        }
        else if (s.StartsWith('<'))
        {
            if (TryParseSizeBytes(s[1..], out long b)) _maxSize = Math.Min(_maxSize, b > 0 ? b - 1 : -1);
            else _impossible = true;
        }
        else if (s.StartsWith('='))
        {
            if (TryParseSizeBytes(s[1..], out long b)) { _minSize = Math.Max(_minSize, b); _maxSize = Math.Min(_maxSize, b); }
            else _impossible = true;
        }
        else
        {
            if (TryParseSizeBytes(s, out long b)) { _minSize = Math.Max(_minSize, b); _maxSize = Math.Min(_maxSize, b); }
            else _impossible = true;
        }
    }

    private static bool TryParseSizeBytes(string raw, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim().ToLowerInvariant();

        int numEnd = 0;
        while (numEnd < s.Length && (char.IsAsciiDigit(s[numEnd]) || s[numEnd] is '.' or ','))
            numEnd++;

        if (numEnd == 0) return false;

        string numStr = s[..numEnd].Replace(',', '.');
        if (!double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) || val < 0)
            return false;

        string unit = s[numEnd..].Trim();
        double mult = unit switch
        {
            "" or "b" => 1.0,
            "k" or "kb" or "kib" => 1024.0,
            "m" or "mb" or "mib" => 1024.0 * 1024.0,
            "g" or "gb" or "gib" => 1024.0 * 1024.0 * 1024.0,
            "t" or "tb" or "tib" => 1024.0 * 1024.0 * 1024.0 * 1024.0,
            _ => -1.0
        };

        if (mult < 0) return false;
        double scaled = val * mult;
        bytes = scaled >= long.MaxValue ? long.MaxValue : (long)Math.Round(scaled);
        return true;
    }

    private void ParseDateFilter(string val)
    {
        if (string.IsNullOrWhiteSpace(val)) return;
        string s = val.Trim().ToLowerInvariant();
        _hasDateFilter = true;

        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var todayLocal = DateTime.Today;

        switch (s)
        {
            case "hoje":
            case "today":
                _minModifiedUnix = Math.Max(_minModifiedUnix, LocalStartUnix(todayLocal));
                _maxModifiedUnix = Math.Min(_maxModifiedUnix, LocalStartUnix(todayLocal.AddDays(1)) - 1);
                return;
            case "ontem":
            case "yesterday":
                _minModifiedUnix = Math.Max(_minModifiedUnix, LocalStartUnix(todayLocal.AddDays(-1)));
                _maxModifiedUnix = Math.Min(_maxModifiedUnix, LocalStartUnix(todayLocal) - 1);
                return;
            case "semana":
            case "week":
                _minModifiedUnix = Math.Max(_minModifiedUnix, nowUnix - 7L * 86400L);
                return;
            case "mes":
            case "mês":
            case "month":
                _minModifiedUnix = Math.Max(_minModifiedUnix, nowUnix - 30L * 86400L);
                return;
            case "ano":
            case "year":
                _minModifiedUnix = Math.Max(_minModifiedUnix, nowUnix - 365L * 86400L);
                return;
        }

        int dots = s.IndexOf("..", StringComparison.Ordinal);
        if (dots >= 0)
        {
            string left = s[..dots].Trim();
            string right = s[(dots + 2)..].Trim();
            if (!string.IsNullOrEmpty(left))
            {
                if (TryParseDateRange(left, out long start, out _)) _minModifiedUnix = Math.Max(_minModifiedUnix, start);
                else _impossible = true;
            }
            if (!string.IsNullOrEmpty(right))
            {
                if (TryParseDateRange(right, out _, out long end)) _maxModifiedUnix = Math.Min(_maxModifiedUnix, end);
                else _impossible = true;
            }
            return;
        }

        // Relative age e.g. <7d, <=7d, >30d, >=30d, <24h, >2w
        string op = "";
        string arg = s;
        if (s.StartsWith(">=", StringComparison.Ordinal) || s.StartsWith("<=", StringComparison.Ordinal))
        {
            op = s[..2];
            arg = s[2..].Trim();
        }
        else if (s[0] is '>' or '<' or '=')
        {
            op = s[..1];
            arg = s[1..].Trim();
        }

        if (TryParseDurationSeconds(arg, out long durSeconds))
        {
            long cutoff = nowUnix - durSeconds;
            if (op is "<" or "<=" or "")
                _minModifiedUnix = Math.Max(_minModifiedUnix, op == "<" ? cutoff + 1 : cutoff);
            else if (op is ">" or ">=")
                _maxModifiedUnix = Math.Min(_maxModifiedUnix, op == ">" ? cutoff - 1 : cutoff);
            return;
        }

        if (TryParseDateRange(arg, out long rStart, out long rEnd))
        {
            switch (op)
            {
                case ">":
                    _minModifiedUnix = Math.Max(_minModifiedUnix, rEnd + 1);
                    break;
                case ">=":
                    _minModifiedUnix = Math.Max(_minModifiedUnix, rStart);
                    break;
                case "<":
                    _maxModifiedUnix = Math.Min(_maxModifiedUnix, rStart - 1);
                    break;
                case "<=":
                    _maxModifiedUnix = Math.Min(_maxModifiedUnix, rEnd);
                    break;
                default:
                    _minModifiedUnix = Math.Max(_minModifiedUnix, rStart);
                    _maxModifiedUnix = Math.Min(_maxModifiedUnix, rEnd);
                    break;
            }
            return;
        }

        _impossible = true;
    }

    private static bool TryParseDurationSeconds(string s, out long seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(s) || s.Length < 2) return false;
        char unit = s[^1];
        long mult = unit switch
        {
            'h' => 3600L,
            'd' => 86400L,
            'w' => 7L * 86400L,
            'y' or 'a' => 365L * 86400L,
            _ => 0L
        };
        if (mult == 0) return false;
        if (!long.TryParse(s[..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) || n < 0)
            return false;
        seconds = n * mult;
        return true;
    }

    private static bool TryParseDateRange(string s, out long startUnix, out long endUnix)
    {
        startUnix = 0;
        endUnix = 0;
        if (string.IsNullOrWhiteSpace(s)) return false;

        // Year only: "2026"
        if (s.Length == 4 && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int year) && year is >= 1970 and <= 2100)
        {
            var dt = new DateTime(year, 1, 1);
            startUnix = LocalStartUnix(dt);
            endUnix = LocalStartUnix(dt.AddYears(1)) - 1;
            return true;
        }

        // Year-Month: "2026-10"
        if (s.Length == 7 && s[4] == '-'
            && int.TryParse(s.AsSpan(0, 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ymYear)
            && int.TryParse(s.AsSpan(5, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ymMonth)
            && ymYear is >= 1970 and <= 2100 && ymMonth is >= 1 and <= 12)
        {
            var dt = new DateTime(ymYear, ymMonth, 1);
            startUnix = LocalStartUnix(dt);
            endUnix = LocalStartUnix(dt.AddMonths(1)) - 1;
            return true;
        }

        // Exact date: "dd/MM/yyyy" or "yyyy-MM-dd"
        if (DateTime.TryParseExact(s, ["dd/MM/yyyy", "d/M/yyyy", "yyyy-MM-dd", "yyyy/MM/dd"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
        {
            startUnix = LocalStartUnix(exact.Date);
            endUnix = LocalStartUnix(exact.Date.AddDays(1)) - 1;
            return true;
        }

        return false;
    }

    private static long LocalStartUnix(DateTime localDate) =>
        new DateTimeOffset(DateTime.SpecifyKind(localDate, DateTimeKind.Local)).ToUnixTimeSeconds();

    private readonly struct ParsedToken
    {
        public readonly string Value;
        public readonly bool Negated;
        public readonly bool IsWholeQuoted;

        public ParsedToken(string value, bool negated, bool isWholeQuoted)
        {
            Value = value;
            Negated = negated;
            IsWholeQuoted = isWholeQuoted;
        }
    }

    private static List<ParsedToken> Tokenize(string raw)
    {
        var list = new List<ParsedToken>();
        int i = 0;
        int n = raw.Length;

        while (i < n)
        {
            while (i < n && char.IsWhiteSpace(raw[i])) i++;
            if (i >= n) break;

            bool neg = false;
            if (raw[i] == '-' && i + 1 < n && !char.IsWhiteSpace(raw[i + 1]))
            {
                neg = true;
                i++;
            }

            if (raw[i] == '"')
            {
                i++;
                int start = i;
                while (i < n && raw[i] != '"') i++;
                string phrase = raw[start..i];
                if (i < n && raw[i] == '"') i++;
                if (phrase.Length > 0)
                    list.Add(new ParsedToken(phrase, neg, isWholeQuoted: true));
                continue;
            }

            // Unquoted token (may include prefix:"quoted value")
            var sb = new System.Text.StringBuilder();
            bool inQuotes = false;
            while (i < n)
            {
                char c = raw[i];
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    i++;
                    continue;
                }
                if (!inQuotes && char.IsWhiteSpace(c))
                    break;
                sb.Append(c);
                i++;
            }

            if (sb.Length > 0)
                list.Add(new ParsedToken(sb.ToString(), neg, isWholeQuoted: false));
        }

        return list;
    }
}
