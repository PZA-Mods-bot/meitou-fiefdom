using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace Fiefdom;

/// <summary>
/// An interpolated text taken apart into its English pattern and its values: <c>$"{name} settled in {town}"</c> becomes the pattern
/// <c>"{1} settled in {2}"</c> and the values <c>[name, town]</c>, which is what the mod's catalogues (locale/&lt;code&gt;/LC_MESSAGES/fiefdom.po)
/// translate. A colour code value (<c>#RRGGBB</c>, the window's <c>HexGold</c> and the rest) stays in the pattern as written, where
/// <see cref="FiefdomText"/> cuts the text into its coloured pieces. Methods taking it (<see cref="FiefdomText.T(TextPattern)"/>,
/// <see cref="TownState.Tell(double, TextPattern)"/>) receive any <c>$"..."</c> text as it is written.
/// </summary>
[InterpolatedStringHandler]
public ref struct TextPattern
{
    readonly StringBuilder _pattern;
    readonly string[] _args;
    int _count;

    public TextPattern(int literalLength, int formattedCount)
    {
        _pattern = new StringBuilder(literalLength + formattedCount * 3);
        _args = formattedCount == 0 ? [] : new string[formattedCount];
        _count = 0;
    }

    public void AppendLiteral(string value) => _pattern.Append(value);

    public void AppendFormatted<T>(T value) => Add(value, null);

    public void AppendFormatted<T>(T value, string? format) => Add(value, format);

    public void AppendFormatted<T>(T value, int alignment) => Add(value, null);

    public void AppendFormatted<T>(T value, int alignment, string? format) => Add(value, format);

    void Add<T>(T value, string? format)
    {
        // Always format with InvariantCulture so stored TownState.News values (part of IStateHashed) are deterministic across OS locales
        // and never emit locale-specific non-breaking space thousands separators that Kenshi bitmap fonts cannot draw.
        string text = value is IFormattable f ? f.ToString(format, CultureInfo.InvariantCulture) : value?.ToString() ?? "";
        if (text.Length == 7 && FiefdomText.IsColour(text, 0))
        {
            _pattern.Append(text);
            return;
        }
        _args[_count++] = text;
        _pattern.Append('{').Append(_count).Append('}');
    }

    /// <summary>The English pattern, values as <c>{1}</c>, <c>{2}</c>..., colour codes as written.</summary>
    public readonly string Pattern => _pattern.ToString();

    /// <summary>The values in order (colour codes not among them).</summary>
    public readonly string[] Args => _count == _args.Length ? _args : _args[.._count];

    /// <summary>The text in English, values filled in (for the log).</summary>
    public readonly string English => FiefdomText.FillEnglish(Pattern, Args);
}

/// <summary>
/// The player's language for Fiefdom's texts. Interface texts translate when drawn (<see cref="T(TextPattern)"/>); town news is saved and
/// hashed as its English pattern and values (<see cref="EncodeNews"/>) and translated only when shown (<see cref="ShowNews"/>), so saves, the
/// state hash and players of another language in multiplayer all see the same stored line. A text with colour codes is translated piece by
/// piece between them, so the catalogue holds plain phrases. In English nothing is looked up.
/// </summary>
public static class FiefdomText
{
    const char NewsMark = '\u001E';
    const char NewsSeparator = '\u001F';
    const char SubMark = '\u001D';

    static int s_english = -1;

    /// <summary>The English texts the mod's catalogue for the game's language holds; only these are looked up (never a name).</summary>
    static HashSet<string> s_known = new(StringComparer.Ordinal);

    /// <summary>Window texts already translated (<see cref="Localize"/>), so a window redrawn every frame looks each text up once.</summary>
    static readonly Dictionary<string, string> s_shown = new(StringComparer.Ordinal);

    static readonly Action<Meitou.Game.Ui.UiNode, string>? SetText = Setter(nameof(Meitou.Game.Ui.UiNode.Text));
    static readonly Action<Meitou.Game.Ui.UiNode, string>? SetTooltip = Setter(nameof(Meitou.Game.Ui.UiNode.Tooltip));

    static Action<Meitou.Game.Ui.UiNode, string>? Setter(string property)
    {
        try
        {
            var set = typeof(Meitou.Game.Ui.UiNode).GetProperty(property)?.SetMethod;
            return set is null ? null : (Action<Meitou.Game.Ui.UiNode, string>)Delegate.CreateDelegate(typeof(Action<Meitou.Game.Ui.UiNode, string>), set);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads which English texts the mod's catalogue for the game's language holds (locale/&lt;code&gt;/LC_MESSAGES/fiefdom.po in the mod's
    /// folder, the same code or the same language part), once at start after <c>AddTranslations</c>.
    /// </summary>
    public static void Load(Meitou.Modding.ModContext context, string domain)
    {
        s_shown.Clear();
        s_cut.Clear();
        s_known = new HashSet<string>(StringComparer.Ordinal);
        s_english = context.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        if (s_english == 1) return;
        string locale = Path.Combine(context.Folder, "locale");
        if (!Directory.Exists(locale)) return;
        string language = context.Language, part = language.Split('_')[0];
        string? dir = Directory.GetDirectories(locale).Select(Path.GetFileName).FirstOrDefault(d => string.Equals(d, language, StringComparison.OrdinalIgnoreCase))
            ?? Directory.GetDirectories(locale).Select(Path.GetFileName).FirstOrDefault(d => string.Equals(d!.Split('_')[0], part, StringComparison.OrdinalIgnoreCase));
        string file = dir is null ? "" : Path.Combine(locale, dir, "LC_MESSAGES", domain + ".po");
        if (!File.Exists(file)) return;
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in File.ReadLines(file))
        {
            if (!line.StartsWith("msgid \"", StringComparison.Ordinal) || !line.EndsWith('"')) continue;
            string id = Unquote(line.AsSpan(7, line.Length - 8));
            if (id.Length > 0) known.Add(id);
        }
        s_known = known;
    }

    static string Unquote(ReadOnlySpan<char> s)
    {
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != '\\' || i + 1 >= s.Length) { sb.Append(s[i]); continue; }
            char c = s[++i];
            sb.Append(c switch { 'n' => '\n', 't' => '\t', _ => c });
        }
        return sb.ToString();
    }

    /// <summary>
    /// Translates every label and tooltip of a built window (text boxes left as typed), piece by piece between colour codes, so texts put
    /// together from words and colours, or picked from tables, show in the player's language too. Does nothing in English.
    /// </summary>
    public static Meitou.Game.Ui.UiNode Localize(Meitou.Game.Ui.UiNode root)
    {
        if (English || s_known.Count == 0 || SetText is null || SetTooltip is null) return root;
        Walk(root);
        return root;
    }

    static void Walk(Meitou.Game.Ui.UiNode node)
    {
        if (node.Tooltip.Length > 0)
        {
            string shown = Shown(node.Tooltip);
            if (!ReferenceEquals(shown, node.Tooltip)) SetTooltip!(node, shown);
        }
        if (node.Kind != Meitou.Game.Ui.UiNodeKind.TextBox && node.Text.Length > 0)
        {
            string shown = Shown(node.Text);
            if (!ReferenceEquals(shown, node.Text))
            {
                SetText!(node, shown);
                Fit(node, shown);
            }
        }
        foreach (var child in node.Children) Walk(child);
    }

    /// <summary>Layout pixels one character width takes at text scale 1, measured on Cyrillic, the widest of the translated scripts.</summary>
    const float ColumnPx = 8.4f;

    static readonly Action<Meitou.Game.Ui.UiNode, float?>? SetScale = ScaleSetter();

    /// <summary>Each of the window's styles: its text scale and the padding its text keeps from the box's sides.</summary>
    static readonly Dictionary<string, (float Scale, float Padding)> s_styles = new(StringComparer.Ordinal);

    /// <summary>Translated texts cut to a number of character widths, so a window redrawn every frame cuts each text once.</summary>
    static readonly Dictionary<(string Text, int Columns), string> s_cut = new();

    static Action<Meitou.Game.Ui.UiNode, float?>? ScaleSetter()
    {
        try
        {
            var set = typeof(Meitou.Game.Ui.UiNode).GetProperty(nameof(Meitou.Game.Ui.UiNode.TextScale))?.SetMethod;
            return set is null ? null : (Action<Meitou.Game.Ui.UiNode, float?>)Delegate.CreateDelegate(typeof(Action<Meitou.Game.Ui.UiNode, float?>), set);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Records a style the window registers, so <see cref="Fit"/> knows the size its texts are drawn at.</summary>
    internal static string NoteStyle(string id, Meitou.Game.Ui.UiStyle style)
    {
        s_styles[id] = (style.TextScale, style.TextPadding.Left + style.TextPadding.Right);
        return id;
    }

    /// <summary>
    /// A translated text wider than the box the window sized for its English: drawn smaller, down to four fifths of its size, and past that
    /// cut with "..." and shown whole as the box's tooltip. Only boxes of a set width in pixels holding one line; English is never changed.
    /// </summary>
    static void Fit(Meitou.Game.Ui.UiNode node, string shown)
    {
        if (SetScale is null || node.Kind is not (Meitou.Game.Ui.UiNodeKind.Button or Meitou.Game.Ui.UiNodeKind.Label)) return;
        var width = node.Placement.Width;
        if (width.Fraction != 0 || width.Pixels <= 0 || shown.IndexOf('\n') >= 0) return;
        if (!s_styles.TryGetValue(node.Style, out var style)) return;
        float scale = node.TextScale ?? style.Scale;
        float room = width.Pixels - style.Padding - (node.Kind == Meitou.Game.Ui.UiNodeKind.Button ? 8f : 2f);
        int columns = VisibleColumns(shown);
        if (columns == 0 || room <= 0) return;
        float fits = room / (columns * ColumnPx);
        if (fits >= scale) return;
        float least = scale * 0.8f;
        SetScale(node, Math.Max(least, fits));
        if (fits >= least || HasColour(shown)) return;
        int max = (int)(room / (ColumnPx * least));
        if (max < 4) return;
        if (!s_cut.TryGetValue((shown, max), out string? cut))
        {
            if (s_cut.Count >= 1024) s_cut.Clear();
            int end = 0, n = 0;
            while (end < shown.Length && n + ColumnsOf(shown[end]) <= max - 3) n += ColumnsOf(shown[end++]);
            cut = string.Concat(shown.AsSpan(0, end).TrimEnd(), "...");
            s_cut[(shown, max)] = cut;
        }
        SetText!(node, cut);
        if (node.Tooltip.Length == 0) SetTooltip!(node, shown);
    }

    static int ColumnsOf(char c) => c >= '⺀' ? 2 : 1;

    /// <summary>
    /// How much wider than English a translated text's characters are on average (Cyrillic letters run wider than Latin ones), so wrapped
    /// and cut texts keep inside their boxes; 1 in English.
    /// </summary>
    internal static float Widen => English ? 1f : 1.12f;

    /// <summary>
    /// Layout pixels a translated text needs at <paramref name="scale"/>, colour codes left out; 0 in English, whose boxes are sized as written.
    /// </summary>
    internal static float ShownWidth(string text, float scale) => English ? 0f : VisibleColumns(text) * ColumnPx * scale;

    /// <summary>The character widths <paramref name="text"/> shows, colour codes left out.</summary>
    static int VisibleColumns(string text)
    {
        int n = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (IsColour(text, i)) { i += 6; continue; }
            n += ColumnsOf(text[i]);
        }
        return n;
    }

    static bool HasColour(string text)
    {
        for (int i = text.IndexOf('#'); i >= 0; i = text.IndexOf('#', i + 1))
            if (IsColour(text, i)) return true;
        return false;
    }

    static string Shown(string text)
    {
        if (s_shown.TryGetValue(text, out string? shown)) return shown;
        shown = Fill(text, []);
        if (string.Equals(shown, text, StringComparison.Ordinal)) shown = text;
        if (s_shown.Count >= 8192) s_shown.Clear();
        s_shown[text] = shown;
        return shown;
    }

    /// <summary>Whether the game shows English, where every text is shown as written without a lookup.</summary>
    static bool English
    {
        get
        {
            if (s_english < 0 && FiefdomSystem.Context is { } context)
                s_english = context.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            return s_english != 0;
        }
    }

    /// <summary>Whether <paramref name="text"/> holds a colour code (<c>#RRGGBB</c>) at <paramref name="at"/>.</summary>
    internal static bool IsColour(string text, int at)
    {
        if (at + 7 > text.Length || text[at] != '#') return false;
        for (int i = at + 1; i < at + 7; i++)
            if (!char.IsAsciiHexDigit(text[i])) return false;
        return true;
    }

    /// <summary>
    /// The text in the player's language: each piece between colour codes from the mod's catalogues (whitespace round it kept), each value
    /// that is itself a catalogued text (a word chosen in code, such as "allowed") translated too. Unchanged without a catalogue entry.
    /// </summary>
    public static string T(TextPattern text) => English ? text.English : Fill(text.Pattern, text.Args);

    /// <summary>One text in the player's language, piece by piece between its colour codes.</summary>
    public static string T(string english) =>
        english.Length == 0 ? english : english[0] == SubMark ? ShownValue(english) : English ? english : Fill(english, []);

    /// <summary>
    /// <paramref name="singular"/> or <paramref name="plural"/> for <paramref name="n"/> by the language's plural rule, <c>{1}</c>... filled
    /// from <paramref name="args"/>.
    /// </summary>
    public static string Plural(string singular, string plural, long n, params object?[] args)
    {
        var context = FiefdomSystem.Context;
        if (context is not null && !English) return context.Plural(singular, plural, n, args);
        return FillEnglish(n == 1 ? singular : plural, [.. args.Select(a => a is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : a?.ToString() ?? "")]);
    }

    /// <summary>The pattern with its values put in, untranslated (a value that is itself a <see cref="Sub"/> text in English too).</summary>
    internal static string FillEnglish(string pattern, string[] args)
    {
        if (args.Length == 0) return pattern;
        var sb = new StringBuilder(pattern);
        for (int i = args.Length; i >= 1; i--) sb.Replace("{" + i + "}", Plain(args[i - 1]));
        return sb.ToString();
    }

    /// <summary>
    /// A text kept as its English pattern and values inside one string, for a value of another text that is saved or hashed (a steward's
    /// reason inside a news line): shown in the player's language wherever it is a value of a translated text, and in English by
    /// <see cref="Plain"/>. Each part is stored with its length, so such texts nest.
    /// </summary>
    public static string Sub(TextPattern text)
    {
        string pattern = text.Pattern;
        string[] args = text.Args;
        var sb = new StringBuilder(pattern.Length + 16);
        sb.Append(SubMark).Append(args.Length.ToString(CultureInfo.InvariantCulture)).Append(SubMark);
        Item(sb, pattern);
        foreach (string a in args) Item(sb, a);
        return sb.ToString();
    }

    static void Item(StringBuilder sb, string s) => sb.Append(s.Length.ToString(CultureInfo.InvariantCulture)).Append(SubMark).Append(s);

    static bool TryUnpack(string value, out string pattern, out string[] args)
    {
        pattern = value;
        args = [];
        if (value.Length < 4 || value[0] != SubMark) return false;
        int at = 1;
        if (!ReadInt(value, ref at, out int count) || count < 0 || count > 64) return false;
        var items = new string[count + 1];
        for (int i = 0; i <= count; i++)
        {
            if (!ReadInt(value, ref at, out int length) || length < 0 || at + length > value.Length) return false;
            items[i] = value.Substring(at, length);
            at += length;
        }
        if (at != value.Length) return false;
        pattern = items[0];
        args = items[1..];
        return true;
    }

    static bool ReadInt(string s, ref int at, out int value)
    {
        int end = s.IndexOf(SubMark, at);
        value = 0;
        if (end < 0 || !int.TryParse(s.AsSpan(at, end - at), NumberStyles.None, CultureInfo.InvariantCulture, out value)) return false;
        at = end + 1;
        return true;
    }

    /// <summary>A value in English: a <see cref="Sub"/> text filled in, any other text as it is (for the log and other mods).</summary>
    public static string Plain(string value) => TryUnpack(value, out string pattern, out string[] args) ? FillEnglish(pattern, args) : value;

    /// <summary>A value as shown: a <see cref="Sub"/> text translated, a catalogued text translated, anything else as it is.</summary>
    static string ShownValue(string value)
    {
        if (TryUnpack(value, out string pattern, out string[] args)) return English ? FillEnglish(pattern, args) : Fill(pattern, args);
        return !English && s_known.Contains(value) ? FiefdomSystem.Context!.Tr(value) : value;
    }

    static string Fill(string pattern, string[] args)
    {
        if (FiefdomSystem.Context is null) return FillEnglish(pattern, args);
        int start = 0;
        StringBuilder? sb = null;
        for (int i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '#' && i + 1 < pattern.Length && pattern[i + 1] == '#') { i++; continue; }
            if (!IsColour(pattern, i)) continue;
            sb ??= new StringBuilder(pattern.Length + 16);
            sb.Append(Piece(pattern, start, i, args)).Append(pattern, i, 7);
            start = i + 7;
            i += 6;
        }
        if (sb is null) return Piece(pattern, 0, pattern.Length, args);
        return sb.Append(Piece(pattern, start, pattern.Length, args)).ToString();
    }

    /// <summary>
    /// One piece of a pattern (between colour codes) in the player's language: its placeholders renumbered from 1, looked up without the
    /// whitespace round it, its values translated where catalogued.
    /// </summary>
    static string Piece(string pattern, int from, int to, string[] args)
    {
        var context = FiefdomSystem.Context!;
        int a = from, b = to;
        while (a < b && char.IsWhiteSpace(pattern[a])) a++;
        while (b > a && char.IsWhiteSpace(pattern[b - 1])) b--;
        if (a == b) return pattern[from..to];
        string core = pattern[a..b];
        List<object?>? local = null;
        StringBuilder? renum = null;
        int last = 0;
        for (int i = 0; i < core.Length; i++)
        {
            if (core[i] != '{') continue;
            int close = core.IndexOf('}', i);
            if (close < 0 || !int.TryParse(core.AsSpan(i + 1, close - i - 1), NumberStyles.None, CultureInfo.InvariantCulture, out int n)
                || n < 1 || n > args.Length) continue;
            local ??= [];
            renum ??= new StringBuilder(core.Length);
            renum.Append(core, last, i - last);
            string value = args[n - 1];
            local.Add(ShownValue(value));
            renum.Append('{').Append(local.Count).Append('}');
            last = close + 1;
            i = close;
        }
        string shown;
        if (local is null) shown = s_known.Contains(core) ? context.Tr(core) : core;
        else
        {
            string key = renum!.Append(core, last, core.Length - last).ToString();
            shown = s_known.Contains(key) ? context.Tr(key, [.. local]) : FillEnglish(key, [.. local.Select(o => (string)o!)]);
        }
        return string.Concat(pattern.AsSpan(from, a - from), shown, pattern.AsSpan(b, to - b));
    }

    /// <summary>
    /// A news line as stored: a mark, the day, the English pattern, then the values, each after a separator. With no values the pattern ends
    /// the line, so a check such as <c>News.Exists(n =&gt; n.EndsWith(FixedLine))</c> still finds a fixed line.
    /// </summary>
    public static string EncodeNews(int day, string pattern, string[] args)
    {
        var sb = new StringBuilder(pattern.Length + 16);
        sb.Append(NewsMark).Append(day.ToString(CultureInfo.InvariantCulture)).Append(NewsSeparator).Append(pattern);
        foreach (string a in args) sb.Append(NewsSeparator).Append(a);
        return sb.ToString();
    }

    /// <summary>
    /// A stored news line in the player's language ("Day 12: ..."). A line saved before news was stored as patterns is shown as it was.
    /// </summary>
    public static string ShowNews(string stored)
    {
        if (stored.Length == 0 || stored[0] != NewsMark) return stored;
        string[] parts = stored[1..].Split(NewsSeparator);
        if (parts.Length < 2) return stored;
        string[] args = parts.Length > 2 ? parts[2..] : [];
        string line = English ? FillEnglish(parts[1], args) : Fill(parts[1], args);
        return English ? $"Day {parts[0]}: {line}" : T($"Day {parts[0]}: {line}");
    }
}
