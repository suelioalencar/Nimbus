using Nimbus.Core;
using Xunit;

namespace Nimbus.Tests;

/// <summary>The text of the menu bar's input-method chip.</summary>
public class InputSourceLabelTests
{
    [Theory]
    [InlineData(InputSourceLabel.LangChinese, true, "中")]
    [InlineData(InputSourceLabel.LangChinese, false, "英")]
    [InlineData(InputSourceLabel.LangJapanese, true, "あ")]
    [InlineData(InputSourceLabel.LangJapanese, false, "A")]
    [InlineData(InputSourceLabel.LangKorean, true, "한")]
    [InlineData(InputSourceLabel.LangKorean, false, "A")]
    public void Ime_languages_show_their_mode(int language, bool native, string expected) =>
        Assert.Equal(expected, InputSourceLabel.For(language, native, "xx"));

    [Theory]
    [InlineData(0x09, "en", "EN")]
    [InlineData(0x07, "de", "DE")]
    [InlineData(0x0C, "fr", "FR")]
    public void Other_layouts_show_their_language_code(int language, string code, string expected) =>
        Assert.Equal(expected, InputSourceLabel.For(language, true, code));

    [Fact]
    public void Native_mode_is_ignored_for_layouts_without_an_ime() =>
        Assert.Equal("EN", InputSourceLabel.For(0x09, false, "en"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void A_missing_code_shows_a_question_mark(string code) => Assert.Equal("?", InputSourceLabel.For(0x09, true, code));

    [Theory]
    [InlineData(0x04, true)]
    [InlineData(0x11, true)]
    [InlineData(0x12, true)]
    [InlineData(0x09, false)]
    [InlineData(0x07, false)]
    public void Only_cjk_layouts_have_a_mode_switch(int language, bool expected) => Assert.Equal(expected, InputSourceLabel.HasModeSwitch(language));

    [Theory]
    [InlineData("Microsoft Pinyin", true, true, false, "拼")]
    [InlineData("Microsoft Pinyin", false, true, false, "拼A")]
    [InlineData("小狼毫", true, true, false, "狼")]
    [InlineData("小狼毫", false, true, false, "狼A")]
    [InlineData("搜狗拼音输入法", true, true, false, "搜")]
    [InlineData("Baidu Pinyin", true, true, false, "百")]
    [InlineData("Microsoft Pinyin", true, false, false, "中")]
    [InlineData("Microsoft Pinyin", false, false, false, "英")]
    [InlineData("小狼毫", true, true, true, "⇪狼")]
    [InlineData("小狼毫", false, true, true, "⇪狼A")]
    public void Chinese_profiles_disambiguate_when_multiple_installed(string name, bool native, bool multiple, bool caps, string expected) =>
        Assert.Equal(expected, InputSourceLabel.ForProfile(InputSourceLabel.LangChinese, 0x0804, native, "zh", name, multiple, caps));

    [Theory]
    [InlineData(0x0409, true, false, "US")]
    [InlineData(0x0809, true, false, "UK")]
    [InlineData(0x0409, false, false, "EN")]
    [InlineData(0x0409, true, true, "⇪US")]
    public void English_layouts_disambiguate_by_region_when_multiple_installed(int langId, bool multiple, bool caps, string expected) =>
        Assert.Equal(expected, InputSourceLabel.ForProfile(0x09, langId, false, "en", "", multiple, caps));
}
