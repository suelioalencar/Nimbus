namespace Nimbus.Core;

/// <summary>
/// The short text the menu bar shows for the current input method, kept free of P/Invoke so the tests project can compile it
/// (Native/InputSource reads the state from Windows). Chinese, Japanese and Korean layouts have an input-method editor that switches
/// between the native script and plain letters (Shift on Microsoft Pinyin), so they show that mode; every other layout shows its
/// language code.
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
}
