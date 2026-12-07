using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;

namespace Nimbus.Core;

/// <summary>
/// The language of Nimbus's own text. It follows the Windows display language (or the choice in Settings → General):
/// English is the default. Text that is not translated stays in English.
/// Everything that appears in a window is translated as the window shows (see <see cref="Translate"/>), so new
/// text only needs an entry in the language table; text that is put together in code uses <see cref="T"/> or <see cref="F"/>.
/// </summary>
internal static class Loc
{
    private static Dictionary<string, string> _map = new();
    private static bool _hooked;

    /// <summary>The language code in use: "en", "pt", "es", ...</summary>
    public static string Current { get; private set; } = "en";
    public static bool Active => Current != "en";

    /// <summary>The languages that are built in: code, the name in that language, and the text table.
    /// To add one, copy LocPtBr.cs to a new file and add a line here (English is the default and needs no table).</summary>
    public static readonly (string Code, string Name, Func<Dictionary<string, string>> Table)[] Languages =
    {
        ("en", "English", null),
        ("pt", "Português (Brasil)", () => LocPtBr.Strings),
        ("es", "Español", () => LocEs.Strings),
        ("fr", "Français", () => LocFr.Strings),
        ("de", "Deutsch", () => LocDe.Strings),
        ("it", "Italiano", () => LocIt.Strings),
        ("ja", "日本語", () => LocJa.Strings),
        ("ko", "한국어", () => LocKo.Strings),
        ("zh", "简体中文", () => LocZh.Strings),
        ("ru", "Русский", () => LocRu.Strings),
        ("hi", "हिन्दी", () => LocHi.Strings),
        ("tr", "Türkçe", () => LocTr.Strings),
        ("nl", "Nederlands", () => LocNl.Strings),
        ("pl", "Polski", () => LocPl.Strings),
        ("id", "Bahasa Indonesia", () => LocId.Strings),
        ("vi", "Tiếng Việt", () => LocVi.Strings),
        ("he", "עברית", () => LocHe.Strings),
    };

    /// <summary>The language that matches Windows' display language, or "en".</summary>
    public static string SystemLanguage()
    {
        var ui = CultureInfo.CurrentUICulture;
        string two = ui.TwoLetterISOLanguageName.ToLowerInvariant();
        foreach (var l in Languages) if (l.Code == two) return two;
        return "en";
    }

    /// <summary>Chooses the language (call once at start, after the settings are loaded).</summary>
    public static void Init()
    {
        string pref = SettingsStore.Current.AppLanguage;
        Set(Languages.Any(l => l.Code == pref) ? pref : SystemLanguage());
    }

    /// <summary>Switches the language. Text that is already on screen changes only where it is built again.</summary>
    public static void Set(string code)
    {
        var lang = Languages.FirstOrDefault(l => l.Code == code);
        if (lang.Code == null) code = "en";
        Current = code;
        _map = lang.Table?.Invoke() ?? new();
        if (!_hooked)
        {
            _hooked = true;
            EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) => Translate(s as FrameworkElement)), true);
            EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler((s, _) => TranslateTree(s as DependencyObject)), true);
        }
    }

    private static readonly Regex Number = new(@"\d+", RegexOptions.Compiled);
    private static readonly Regex HebrewLetter = new("[\u05D0-\u05EA]", RegexOptions.Compiled);

    /// <summary>The text in the chosen language, or the same text when there is no translation.</summary>
    public static string T(string s)
    {
        if (!Active || string.IsNullOrEmpty(s)) return s;
        if (_map.TryGetValue(s, out var v)) return v;

        string trimmed = s.Trim();
        if (trimmed.Length > 0 && trimmed != s && _map.TryGetValue(trimmed, out v)) return s.Replace(trimmed, v);

        // Text with one number in it ("Switch to window 3", "5m ago"): the table has it with {0} in place of the number.
        var m = Number.Match(s);
        if (m.Success && !Number.IsMatch(s, m.Index + m.Length))
        {
            string key = s[..m.Index] + "{0}" + s[(m.Index + m.Length)..];
            if (_map.TryGetValue(key, out v)) return string.Format(CultureInfo.CurrentCulture, v, m.Value);
        }
        return s;
    }

    /// <summary>Like string.Format, with the pattern translated first.</summary>
    public static string F(string pattern, params object[] args) => string.Format(CultureInfo.CurrentCulture, T(pattern), args);

    /// <summary>Translates the text of one element (a window title, a label, a button, a menu item, a tool tip).</summary>
    public static void Translate(FrameworkElement fe)
    {
        if (fe == null || !Active) return;
        if (fe is Window) { TranslateTree(fe); return; }
        TranslateOne(fe);
    }

    /// <summary>Translates an element and everything inside it (for content that is built after its window opened).</summary>
    public static void TranslateTree(DependencyObject d)
    {
        if (!Active) return;
        if (d is FrameworkElement fe) TranslateOne(fe);
        else if (d is FrameworkContentElement fce && fce.ToolTip is string ft) fce.ToolTip = T(ft);
        if (d is ItemsControl ic && d is ContextMenu or MenuItem)
            foreach (var item in ic.Items)
                if (item is DependencyObject child) TranslateTree(child);
        try
        {
            if (d is System.Windows.Media.Visual)
                for (int i = 0, n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(d); i < n; i++)
                    TranslateTree(System.Windows.Media.VisualTreeHelper.GetChild(d, i));
            foreach (object child in LogicalTreeHelper.GetChildren(d))
                if (child is DependencyObject c && c is not System.Windows.Media.Visual) TranslateTree(c);
        }
        catch { }
    }

    private static void TranslateOne(FrameworkElement fe)
    {
        try
        {
            switch (fe)
            {
                case Window w: w.Title = T(w.Title); break;
                case TextBlock tb: TranslateBlock(tb); break;
                case HeaderedItemsControl h when h.Header is string hs: h.Header = T(hs); break;
                case HeaderedContentControl hc when hc.Header is string hcs: hc.Header = T(hcs); break;
                case ContentControl cc when cc.Content is string cs: cc.Content = T(cs); break;
            }
            if (fe is System.Windows.Controls.Primitives.ToggleButton tbBtn && tbBtn.Tag is string tag && tag.Length > 1)
                tbBtn.Tag = T(tag);
            if (fe.ToolTip is string tip) fe.ToolTip = T(tip);
        }
        catch { }
    }

    private static void TranslateBlock(TextBlock tb)
    {
        if (BindingOperations.IsDataBound(tb, TextBlock.TextProperty)) return;
        bool hebrew;
        if (tb.Inlines.Count <= 1 && (tb.Inlines.FirstInline == null || tb.Inlines.FirstInline is Run))
        {
            string text = tb.Text;
            string t = T(text);
            if (!ReferenceEquals(t, text) && t != text) tb.Text = t;
            hebrew = Current == "he" && HebrewLetter.IsMatch(t);
        }
        else
            hebrew = TranslateInlines(tb.Inlines);

        // Set the paragraph direction without mirroring the surrounding controls.
        if (hebrew)
            tb.SetCurrentValue(FrameworkElement.FlowDirectionProperty, FlowDirection.RightToLeft);
    }

    private static bool TranslateInlines(InlineCollection inlines)
    {
        bool hebrew = false;
        // Changing a Run's text can invalidate a WPF text-container enumerator.
        for (Inline inline = inlines.FirstInline; inline != null; inline = inline.NextInline)
        {
            if (inline is Run r)
            {
                string t = T(r.Text);
                if (t != r.Text) r.Text = t;
                hebrew |= Current == "he" && HebrewLetter.IsMatch(t);
            }
            else if (inline is Span s)
                hebrew |= TranslateInlines(s.Inlines);
        }
        return hebrew;
    }
}
