using System;
using System.Globalization;

namespace Nimbus.Core;

/// <summary>
/// The short text the menu bar shows for the current input method, kept free of P/Invoke so the tests project can compile it
/// (Native/InputSource reads the state from Windows). Chinese, Japanese and Korean layouts have an input-method editor that switches
/// between the native script and plain letters (Shift on Microsoft Pinyin), so they show that mode; every other layout shows its
/// language code. When several input methods share the same language (e.g. Microsoft Pinyin + Weasel/Rime, or US + UK English),
/// the label disambiguates them so the user can tell them apart at a glance.
/// </summary>
public static class InputSourceLabel
{
    public const int LangChinese = 0x04, LangJapanese = 0x11, LangKorean = 0x12;

    /// <summary>Does this language (the low 10 bits of the layout's language id) have a native / letters mode to show?</summary>
    public static bool HasModeSwitch(int primaryLanguage) => primaryLanguage is LangChinese or LangJapanese or LangKorean;

    /// <param name="primaryLanguage">The low 10 bits of the layout's language id.</param>
    /// <param name="native">The IME is in its native mode (Chinese, kana, hangul) and not in plain letters.</param>
    /// <param name="languageCode">Two-letter code of the layout's language ("EN", "DE"), used for the other layouts.</param>
    public static string For(int primaryLanguage, bool native, string languageCode) => primaryLanguage switch
    {
        LangChinese => native ? "中" : "英",
        LangJapanese => native ? "あ" : "A",
        LangKorean => native ? "한" : "A",
        _ => string.IsNullOrWhiteSpace(languageCode) ? "?" : languageCode.ToUpperInvariant(),
    };

    /// <summary>
    /// Formats a smart badge label that distinguishes multiple input methods of the same language
    /// (e.g. "拼"/"拼A" vs "狼"/"狼A", "US" vs "UK") and surfaces Caps Lock with a "⇪" prefix.
    /// </summary>
    public static string ForProfile(
        int primaryLanguage,
        int langId,
        bool native,
        string languageCode,
        string profileName,
        bool multipleInLanguage,
        bool capsLock)
    {
        string core;
        if (multipleInLanguage && primaryLanguage == LangChinese)
        {
            string tag = ChineseImeTag(profileName);
            if (!string.IsNullOrEmpty(tag))
                core = native ? tag : tag + "A";
            else
                core = For(primaryLanguage, native, languageCode);
        }
        else if (multipleInLanguage && !HasModeSwitch(primaryLanguage))
        {
            core = RegionTag(langId) ?? For(primaryLanguage, native, languageCode);
        }
        else
        {
            core = For(primaryLanguage, native, languageCode);
        }

        return capsLock ? "⇪" + core : core;
    }

    internal static string ChineseImeTag(string profileName)
    {
        if (string.IsNullOrWhiteSpace(profileName)) return null;
        string n = profileName.Trim();
        // Check specific vendor / engine names before generic "拼音/Pinyin" (e.g. "搜狗拼音输入法" -> "搜", not "拼").
        if (n.Contains("小狼毫", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Weasel", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Rime", StringComparison.OrdinalIgnoreCase)) return "狼";
        if (n.Contains("搜狗", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Sogou", StringComparison.OrdinalIgnoreCase)) return "搜";
        if (n.Contains("微信", StringComparison.OrdinalIgnoreCase)
            || n.Contains("WeType", StringComparison.OrdinalIgnoreCase)) return "微";
        if (n.Contains("百度", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Baidu", StringComparison.OrdinalIgnoreCase)) return "百";
        if (n.Contains("讯飞", StringComparison.OrdinalIgnoreCase)
            || n.Contains("iFly", StringComparison.OrdinalIgnoreCase)) return "讯";
        if (n.Contains("手心", StringComparison.OrdinalIgnoreCase)) return "手";
        if (n.Contains("五笔", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Wubi", StringComparison.OrdinalIgnoreCase)) return "五";
        if (n.Contains("仓颉", StringComparison.OrdinalIgnoreCase)
            || n.Contains("ChangJie", StringComparison.OrdinalIgnoreCase)) return "仓";
        if (n.Contains("速成", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Quick", StringComparison.OrdinalIgnoreCase)) return "速";
        if (n.Contains("注音", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Bopomofo", StringComparison.OrdinalIgnoreCase)) return "注";
        if (n.Contains("拼音", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Pinyin", StringComparison.OrdinalIgnoreCase)) return "拼";

        // Fall back to the first CJK character of a custom IME name.
        foreach (char c in n)
        {
            if (c >= 0x4E00 && c <= 0x9FFF) return c.ToString();
        }
        return null;
    }

    internal static string RegionTag(int langId)
    {
        if (langId == 0x0809) return "UK"; // en-GB is universally recognised as UK on macOS/Windows keyboards
        try
        {
            var culture = new CultureInfo(langId);
            if (!culture.IsNeutralCulture)
            {
                var region = new RegionInfo(culture.Name);
                if (!string.IsNullOrWhiteSpace(region.TwoLetterISORegionName))
                    return region.TwoLetterISORegionName.ToUpperInvariant();
            }
        }
        catch { }
        return null;
    }
}
