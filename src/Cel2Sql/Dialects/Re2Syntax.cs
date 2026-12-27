using System.Text;

namespace Cel2Sql.Dialects;

/// <summary>
/// Whether a pattern compiles as RE2.
///
/// <para>A CEL pattern is RE2, and the conformance suite asks that a pattern that does not
/// compile as RE2 be refused on every dialect, whatever its engine (SPEC.md, "Regular expression
/// safety", rule 9): Go's <c>regexp/syntax</c>, which parses with the <c>syntax.Perl</c> flags.
/// .NET has no RE2 binding, so <see cref="Error"/> is a port of that parser's checks, by way of
/// the Python library's port (<c>pycel2sql._re2</c>, checked against Go on about 1.05 million
/// patterns): it reads the pattern as <c>regexp/syntax.Parse</c> does and reports the first error
/// it would report, without building the program. What RE2 does not have is then refused: a
/// backreference (<c>\1</c>; a single digit after a backslash is no octal escape), lookaround and
/// atomic groups (<c>(?=</c>, <c>(?&lt;=</c>, <c>(?&gt;</c>, ...), conditionals and comments
/// (<c>(?(</c>, <c>(?#</c>), a possessive or doubled quantifier (<c>a++</c>, <c>a**</c>), an
/// escape RE2 does not know (<c>\Z</c>, <c>\G</c>, <c>\k&lt;n&gt;</c>, <c>\C</c>), an unknown
/// Unicode class or POSIX class name, a count above 1000, and unbalanced parentheses or
/// brackets. A <c>[</c> in a bracket expression is a member, as in RE2: <c>([a[b]c)]+)+b</c> ends
/// its set at the first <c>]</c> and has an unbalanced <c>)</c>.</para>
///
/// <para>The size and nesting limits of the compiled program (<c>ErrLarge</c>,
/// <c>ErrNestingDepth</c>) are not checked: the pattern limits of <see cref="RegexGuard"/> (500
/// characters, nesting depth 10) and its nested-quantifier refusal keep a pattern far below them.
/// The Unicode class names are those of Go 1.27's <c>unicode</c> package (categories, scripts and
/// category aliases, matched as <c>regexp/syntax</c> matches them, ignoring case, <c>_</c>,
/// <c>-</c> and spaces). A character outside the Basic Multilingual Plane, a surrogate pair in a
/// .NET string, is read as the one code point it is.</para>
/// </summary>
internal static class Re2Syntax
{
    /// <summary>The canonical names (regexp/syntax canonicalName) <c>\p{...}</c> accepts.</summary>
    private static readonly HashSet<string> UnicodeClassNames = new(
        (
            "Adlam Ahom Anatolianhieroglyphs Any Arabic Armenian Ascii Assigned Avestan Balinese Bamum " +
            "Bassavah Batak Bengali Beriaerfe Bhaiksuki Bopomofo Brahmi Braille Buginese Buhid C " +
            "Canadianaboriginal Carian Casedletter Caucasianalbanian Cc Cf Chakma Cham Cherokee " +
            "Chorasmian Closepunctuation Cn Cntrl Co Combiningmark Common Connectorpunctuation Control " +
            "Coptic Cs Cuneiform Currencysymbol Cypriot Cyprominoan Cyrillic Dashpunctuation " +
            "Decimalnumber Deseret Devanagari Digit Divesakuru Dogra Duployan Egyptianhieroglyphs Elbasan " +
            "Elymaic Enclosingmark Ethiopic Finalpunctuation Format Garay Georgian Glagolitic Gothic " +
            "Grantha Greek Gujarati Gunjalagondi Gurmukhi Gurungkhema Han Hangul Hanifirohingya Hanunoo " +
            "Hatran Hebrew Hiragana Imperialaramaic Inherited Initialpunctuation Inscriptionalpahlavi " +
            "Inscriptionalparthian Javanese Kaithi Kannada Katakana Kawi Kayahli Kharoshthi " +
            "Khitansmallscript Khmer Khojki Khudawadi Kiratrai L Lao Latin Lc Lepcha Letter Letternumber " +
            "Limbu Lineara Linearb Lineseparator Lisu Ll Lm Lo Lowercaseletter Lt Lu Lycian Lydian M " +
            "Mahajani Makasar Malayalam Mandaic Manichaean Marchen Mark Masaramgondi Mathsymbol Mc Me " +
            "Medefaidrin Meeteimayek Mendekikakui Meroiticcursive Meroitichieroglyphs Miao Mn Modi " +
            "Modifierletter Modifiersymbol Mongolian Mro Multani Myanmar N Nabataean Nagmundari " +
            "Nandinagari Nd Newa Newtailue Nko Nl No Nonspacingmark Number Nushu Nyiakengpuachuehmong " +
            "Ogham Olchiki Oldhungarian Olditalic Oldnortharabian Oldpermic Oldpersian Oldsogdian " +
            "Oldsoutharabian Oldturkic Olduyghur Olonal Openpunctuation Oriya Osage Osmanya Other " +
            "Otherletter Othernumber Otherpunctuation Othersymbol P Pahawhhmong Palmyrene " +
            "Paragraphseparator Paucinhau Pc Pd Pe Pf Phagspa Phoenician Pi Po Privateuse Ps " +
            "Psalterpahlavi Punct Punctuation Rejang Runic S Samaritan Saurashtra Sc Separator Sharada " +
            "Shavian Siddham Sidetic Signwriting Sinhala Sk Sm So Sogdian Sorasompeng Soyombo " +
            "Spaceseparator Spacingmark Sundanese Sunuwar Surrogate Sylotinagri Symbol Syriac Tagalog " +
            "Tagbanwa Taile Taitham Taiviet Taiyo Takri Tamil Tangsa Tangut Telugu Thaana Thai Tibetan " +
            "Tifinagh Tirhuta Titlecaseletter Todhri Tolongsiki Toto Tulutigalari Ugaritic Unassigned " +
            "Uppercaseletter Vai Vithkuqi Wancho Warangciti Yezidi Yi Z Zanabazarsquare Zl Zp Zs"
        ).Split(' ', StringSplitOptions.RemoveEmptyEntries),
        StringComparer.Ordinal);

    private static readonly HashSet<string> PosixClasses = new(
        from neg in new[] { "", "^" }
        from name in new[]
        {
            "alnum", "alpha", "ascii", "blank", "cntrl", "digit", "graph",
            "lower", "print", "punct", "space", "upper", "word", "xdigit",
        }
        select "[:" + neg + name + ":]",
        StringComparer.Ordinal);

    private const string Octal = "01234567";
    private const int MaxRune = 0x10FFFF;
    private const int MaxRepeat = 1000;

    /// <summary>
    /// The error Go's regexp/syntax reports for <paramref name="pattern"/> parsed with the Perl
    /// flags (RE2's syntax), or null if it compiles.
    /// </summary>
    internal static string? Error(string pattern)
    {
        try
        {
            new Parser(pattern).Parse();
        }
        catch (SyntaxError e)
        {
            return e.Message;
        }
        return null;
    }

    /// <summary>A pattern that regexp/syntax rejects; the message is its error.</summary>
    private sealed class SyntaxError(string message) : Exception(message);

    private enum NodeOp { LParen, VBar, Atom, Group, Star, Plus, Quest, Repeat }

    /// <summary>
    /// An item of the parse stack: an expression, or the pseudo-operator <c>(</c> or <c>|</c>.
    /// Only what the checks read is kept: a counted repetition's bounds and the expressions
    /// under a node.
    /// </summary>
    private sealed class Node(NodeOp op, int min = 0, int max = 0, List<Node>? subs = null)
    {
        public NodeOp Op { get; } = op;
        public int Min { get; } = min;
        public int Max { get; } = max;
        public List<Node> Subs { get; } = subs ?? new List<Node>();
        public bool Pseudo => Op is NodeOp.LParen or NodeOp.VBar;
    }

    /// <summary>regexp/syntax repeatIsValid: nested counted repetitions multiply to no more than 1000.</summary>
    private static bool RepeatIsValid(Node node, int n)
    {
        if (node.Op == NodeOp.Repeat)
        {
            int m = node.Max;
            if (m == 0)
            {
                return true;
            }
            if (m < 0)
            {
                m = node.Min;
            }
            if (m > n)
            {
                return false;
            }
            if (m > 0)
            {
                n /= m;
            }
        }
        return node.Subs.All(sub => RepeatIsValid(sub, n));
    }

    /// <summary>
    /// regexp/syntax canonicalName: the first letter upper case, the rest lower case, without
    /// <c>_</c>, <c>-</c> and spaces (ASCII letters only).
    /// </summary>
    private static string CanonicalName(string name)
    {
        var output = new StringBuilder(name.Length);
        bool first = true;
        foreach (char ch in name)
        {
            char c = ch;
            if (c is '_' or '-' or ' ')
            {
                continue;
            }
            if (first)
            {
                first = false;
                if (c is >= 'a' and <= 'z')
                {
                    c = (char)(c - 'a' + 'A');
                }
            }
            else if (c is >= 'A' and <= 'Z')
            {
                c = (char)(c - 'A' + 'a');
            }
            output.Append(c);
        }
        return output.ToString();
    }

    private static int Unhex(int c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };

    private static bool IsAsciiAlnum(int c) => c is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    private sealed class Parser(string pattern)
    {
        private readonly string _s = pattern;
        private readonly int _n = pattern.Length;
        private readonly List<Node> _stack = new();

        /// <summary>The code point at <c>s[i]</c> and the offset after it.</summary>
        private (int Rune, int Next) RuneAt(int i)
        {
            if (char.IsHighSurrogate(_s[i]) && i + 1 < _n && char.IsLowSurrogate(_s[i + 1]))
            {
                return (char.ConvertToUtf32(_s[i], _s[i + 1]), i + 2);
            }
            return (_s[i], i + 1);
        }

        private string Slice(int from, int to) => _s.Substring(from, Math.Min(to, _n) - from);

        private SyntaxError InvalidEscape(int i, int t) => new("invalid escape sequence: " + Slice(i, t));

        // --- escapes and classes ---

        /// <summary>
        /// The code point of the escape at <c>s[i]</c> (a backslash) and the offset after it
        /// (regexp/syntax parseEscape).
        /// </summary>
        public (int Rune, int Next) ParseEscape(int i)
        {
            int t = i + 1;
            if (t >= _n)
            {
                throw new SyntaxError("trailing backslash at end of expression");
            }
            (int c, t) = RuneAt(t);
            if (c is >= '1' and <= '7')
            {
                // A single non-zero digit is a backreference, not supported.
                if (t >= _n || !Octal.Contains(_s[t], StringComparison.Ordinal))
                {
                    throw InvalidEscape(i, t);
                }
            }
            if (c is >= '0' and <= '7')
            {
                int r = c - '0';
                for (int k = 0; k < 2; k++)
                {
                    if (t >= _n || !Octal.Contains(_s[t], StringComparison.Ordinal))
                    {
                        break;
                    }
                    r = r * 8 + _s[t] - '0';
                    t++;
                }
                return (r, t);
            }
            if (c == 'x')
            {
                if (t < _n)
                {
                    (c, t) = RuneAt(t);
                    if (c == '{')
                    {
                        int nhex = 0;
                        int r = 0;
                        while (true)
                        {
                            if (t >= _n)
                            {
                                throw InvalidEscape(i, t);
                            }
                            (c, t) = RuneAt(t);
                            if (c == '}')
                            {
                                break;
                            }
                            int v = Unhex(c);
                            if (v < 0)
                            {
                                throw InvalidEscape(i, t);
                            }
                            r = r * 16 + v;
                            if (r > MaxRune)
                            {
                                throw InvalidEscape(i, t);
                            }
                            nhex++;
                        }
                        if (nhex == 0)
                        {
                            throw InvalidEscape(i, t);
                        }
                        return (r, t);
                    }
                    int x = Unhex(c);
                    int y = -1;
                    if (t < _n)
                    {
                        (int d, t) = RuneAt(t);
                        y = Unhex(d);
                    }
                    if (x >= 0 && y >= 0)
                    {
                        return (x * 16 + y, t);
                    }
                }
                throw InvalidEscape(i, t);
            }
            switch (c)
            {
                case 'a': return ('\a', t);
                case 'f': return ('\f', t);
                case 'n': return ('\n', t);
                case 'r': return ('\r', t);
                case 't': return ('\t', t);
                case 'v': return ('\v', t);
            }
            if (c < 0x80 && !IsAsciiAlnum(c))
            {
                // An escaped punctuation character is itself.
                return (c, t);
            }
            throw InvalidEscape(i, t);
        }

        /// <summary>
        /// The offset after the <c>\p</c> or <c>\P</c> class at <c>s[i]</c>, or -1 if there is
        /// none there (regexp/syntax parseUnicodeClass).
        /// </summary>
        public int ParseUnicodeClass(int i)
        {
            if (_n - i < 2 || _s[i] != '\\' || (_s[i + 1] != 'p' && _s[i + 1] != 'P'))
            {
                return -1;
            }
            int t = i + 2;
            string name;
            int rest;
            if (t < _n && _s[t] == '{')
            {
                int end = _s.IndexOf('}', i);
                if (end < 0)
                {
                    throw new SyntaxError("invalid character class range: " + _s.Substring(i));
                }
                name = _s.Substring(i + 3, end - (i + 3));
                rest = end + 1;
            }
            else if (t < _n)
            {
                rest = RuneAt(t).Next;
                name = _s.Substring(t, rest - t);
            }
            else
            {
                name = "";
                rest = _n;
            }
            string seq = _s.Substring(i, rest - i);
            if (name.StartsWith('^'))
            {
                name = name.Substring(1);
            }
            if (!UnicodeClassNames.Contains(CanonicalName(name)))
            {
                throw new SyntaxError("invalid character class range: " + seq);
            }
            return rest;
        }

        private (int Rune, int Next) ParseClassChar(int i, int start)
        {
            if (i >= _n)
            {
                throw new SyntaxError("missing closing ]: " + _s.Substring(start));
            }
            return _s[i] == '\\' ? ParseEscape(i) : RuneAt(i);
        }

        private bool IsPerlClassAt(int i) =>
            i + 1 < _n && _s[i] == '\\' && "dDsSwW".Contains(_s[i + 1], StringComparison.Ordinal);

        /// <summary>
        /// The offset after the bracket expression at <c>s[start]</c> (regexp/syntax parseClass,
        /// Perl mode: <c>-</c> is a member anywhere).
        /// </summary>
        public int ParseClass(int start)
        {
            int i = start + 1;
            if (i < _n && _s[i] == '^')
            {
                i++;
            }
            bool first = true;
            while (i >= _n || _s[i] != ']' || first)
            {
                first = false;
                if (_n - i > 2 && _s[i] == '[' && _s[i + 1] == ':')
                {
                    int end = _s.IndexOf(":]", i + 2, StringComparison.Ordinal);
                    if (end >= 0)
                    {
                        string name = _s.Substring(i, end + 2 - i);
                        if (!PosixClasses.Contains(name))
                        {
                            throw new SyntaxError("invalid character class range: " + name);
                        }
                        i = end + 2;
                        continue;
                    }
                }
                int rest = i < _n ? ParseUnicodeClass(i) : -1;
                if (rest >= 0)
                {
                    i = rest;
                    continue;
                }
                if (IsPerlClassAt(i))
                {
                    i += 2;
                    continue;
                }
                int rangeStart = i;
                (int lo, int next) = ParseClassChar(i, start);
                i = next;
                if (_n - i >= 2 && _s[i] == '-' && _s[i + 1] != ']')
                {
                    (int hi, int after) = ParseClassChar(i + 1, start);
                    i = after;
                    if (hi < lo)
                    {
                        throw new SyntaxError("invalid character class range: " + Slice(rangeStart, i));
                    }
                }
            }
            return i + 1;
        }

        // --- groups and repetition ---

        /// <summary>
        /// A group that opens with <c>(?</c> (regexp/syntax parsePerlFlags): a named group, or
        /// flags and then <c>)</c> or <c>:</c>.
        /// </summary>
        public int ParsePerlFlags(int i)
        {
            string t = _s.Substring(i);
            bool startsWithP = t.Length > 4 && t[2] == 'P' && t[3] == '<';
            bool startsWithName = t.Length > 3 && t[2] == '<';
            if (startsWithP || startsWithName)
            {
                int nameStart = startsWithP ? 4 : 3;
                int end = t.IndexOf('>');
                if (end < 0)
                {
                    throw new SyntaxError("invalid named capture: " + t);
                }
                string name = end > nameStart ? t.Substring(nameStart, end - nameStart) : "";
                if (name.Length == 0 || !name.All(c => c == '_' || IsAsciiAlnum(c)))
                {
                    throw new SyntaxError("invalid named capture: " + t.Substring(0, end + 1));
                }
                _stack.Add(new Node(NodeOp.LParen));
                return i + end + 1;
            }
            int j = i + 2;
            bool negated = false;
            bool sawFlag = false;
            while (j < _n)
            {
                char c = _s[j];
                j++;
                if (c is 'i' or 'm' or 's' or 'U')
                {
                    sawFlag = true;
                }
                else if (c == '-')
                {
                    if (negated)
                    {
                        break;
                    }
                    negated = true;
                    sawFlag = false;
                }
                else if (c is ':' or ')')
                {
                    if (negated && !sawFlag)
                    {
                        break;
                    }
                    if (c == ':')
                    {
                        _stack.Add(new Node(NodeOp.LParen));
                    }
                    return j;
                }
                else
                {
                    break;
                }
            }
            throw new SyntaxError("invalid or unsupported Perl syntax: " + Slice(i, j));
        }

        /// <summary>
        /// Applies a repetition to the expression on top of the stack (regexp/syntax repeat);
        /// returns the offset after it, a non-greedy <c>?</c> included.
        /// </summary>
        private int Repeat(NodeOp op, int lo, int hi, int before, int after, bool lastRepeat)
        {
            if (after < _n && _s[after] == '?')
            {
                after++;
            }
            if (lastRepeat)
            {
                // Perl does not stack repetitions: a** is an error, and a++ is possessive,
                // which RE2 does not have.
                throw new SyntaxError("invalid nested repetition operator: " + Slice(before, after));
            }
            if (_stack.Count == 0 || _stack[^1].Pseudo)
            {
                throw new SyntaxError("missing argument to repetition operator: " + Slice(before, after));
            }
            var node = new Node(op, lo, hi, new List<Node> { _stack[^1] });
            _stack[^1] = node;
            if (op == NodeOp.Repeat && (lo >= 2 || hi >= 2) && !RepeatIsValid(node, MaxRepeat))
            {
                throw new SyntaxError("invalid repeat count: " + Slice(before, after));
            }
            return after;
        }

        /// <summary>A decimal number at <c>s[i]</c> and the offset after it; null if there is none or it has a leading zero.</summary>
        private (int Value, int Next)? ParseInt(int i)
        {
            if (i >= _n || _s[i] is < '0' or > '9')
            {
                return null;
            }
            if (_n - i >= 2 && _s[i] == '0' && _s[i + 1] is >= '0' and <= '9')
            {
                return null; // a leading zero
            }
            int j = i;
            while (j < _n && _s[j] is >= '0' and <= '9')
            {
                j++;
            }
            int value = 0;
            for (int k = i; k < j; k++)
            {
                if (value >= 100_000_000)
                {
                    value = -1;
                    break;
                }
                value = value * 10 + _s[k] - '0';
            }
            return (value, j);
        }

        /// <summary>
        /// <c>{n}</c>, <c>{n,}</c> or <c>{n,m}</c> at <c>s[i]</c>: (min, max, offset after), max -1
        /// for no maximum; null if it is no count, and so a literal <c>{</c>.
        /// </summary>
        private (int Min, int Max, int Next)? ParseRepeat(int i)
        {
            if (ParseInt(i + 1) is not { } first)
            {
                return null;
            }
            (int lo, int j) = first;
            if (j >= _n)
            {
                return null;
            }
            int hi;
            if (_s[j] != ',')
            {
                hi = lo;
            }
            else
            {
                j++;
                if (j >= _n)
                {
                    return null;
                }
                if (_s[j] == '}')
                {
                    hi = -1;
                }
                else
                {
                    if (ParseInt(j) is not { } second)
                    {
                        return null;
                    }
                    (hi, j) = second;
                    if (hi < 0)
                    {
                        lo = -1;
                    }
                }
            }
            if (j >= _n || _s[j] != '}')
            {
                return null;
            }
            return (lo, hi, j + 1);
        }

        private void CloseGroup()
        {
            var items = new List<Node>();
            while (_stack.Count > 0 && _stack[^1].Op != NodeOp.LParen)
            {
                items.Add(_stack[^1]);
                _stack.RemoveAt(_stack.Count - 1);
            }
            if (_stack.Count == 0)
            {
                throw new SyntaxError("unexpected ): " + _s);
            }
            _stack.RemoveAt(_stack.Count - 1);
            _stack.Add(new Node(NodeOp.Group, subs: items.Where(x => !x.Pseudo).ToList()));
        }

        public void Parse()
        {
            int i = 0;
            bool lastRepeat = false;
            while (i < _n)
            {
                bool repeat = false;
                char c = _s[i];
                switch (c)
                {
                    case '(':
                        if (i + 1 < _n && _s[i + 1] == '?')
                        {
                            i = ParsePerlFlags(i);
                        }
                        else
                        {
                            _stack.Add(new Node(NodeOp.LParen));
                            i++;
                        }
                        break;
                    case '|':
                        _stack.Add(new Node(NodeOp.VBar));
                        i++;
                        break;
                    case ')':
                        CloseGroup();
                        i++;
                        break;
                    case '[':
                        i = ParseClass(i);
                        _stack.Add(new Node(NodeOp.Atom));
                        break;
                    case '*':
                    case '+':
                    case '?':
                        NodeOp op = c == '*' ? NodeOp.Star : c == '+' ? NodeOp.Plus : NodeOp.Quest;
                        i = Repeat(op, 0, 0, i, i + 1, lastRepeat);
                        repeat = true;
                        break;
                    case '{':
                        if (ParseRepeat(i) is not { } count)
                        {
                            _stack.Add(new Node(NodeOp.Atom));
                            i++;
                        }
                        else
                        {
                            (int lo, int hi, int after) = count;
                            if (lo < 0 || lo > MaxRepeat || hi > MaxRepeat || (hi >= 0 && lo > hi))
                            {
                                throw new SyntaxError("invalid repeat count: " + Slice(i, after));
                            }
                            i = Repeat(NodeOp.Repeat, lo, hi, i, after, lastRepeat);
                            repeat = true;
                        }
                        break;
                    case '\\':
                        i = ParseBackslash(i);
                        break;
                    default:
                        _stack.Add(new Node(NodeOp.Atom));
                        i = RuneAt(i).Next;
                        break;
                }
                lastRepeat = repeat;
            }
            if (_stack.Any(node => node.Op == NodeOp.LParen))
            {
                throw new SyntaxError("missing closing ): " + _s);
            }
        }

        private int ParseBackslash(int i)
        {
            if (i + 1 < _n)
            {
                char next = _s[i + 1];
                if (next is 'A' or 'b' or 'B' or 'z')
                {
                    _stack.Add(new Node(NodeOp.Atom));
                    return i + 2;
                }
                if (next == 'C')
                {
                    throw new SyntaxError("invalid escape sequence: \\C");
                }
                if (next == 'Q')
                {
                    int end = _s.IndexOf("\\E", i + 2, StringComparison.Ordinal);
                    int stop = end < 0 ? _n : end;
                    for (int k = i + 2; k < stop; k = RuneAt(k).Next)
                    {
                        _stack.Add(new Node(NodeOp.Atom));
                    }
                    return end < 0 ? _n : end + 2;
                }
            }
            int rest = ParseUnicodeClass(i);
            if (rest >= 0)
            {
                _stack.Add(new Node(NodeOp.Atom));
                return rest;
            }
            if (IsPerlClassAt(i))
            {
                _stack.Add(new Node(NodeOp.Atom));
                return i + 2;
            }
            (_, rest) = ParseEscape(i);
            _stack.Add(new Node(NodeOp.Atom));
            return rest;
        }
    }
}
