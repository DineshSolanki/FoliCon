#nullable enable
using System.Globalization;
using FoliCon.Properties.Langs;

namespace FoliconTest;

public class ThemeLocalizationTests
{
    [Theory]
    [InlineData("ar", "الفراشة", "وسائطك. مكتبتك. برؤية جديدة.")]
    [InlineData("es", "La Mariposa", "TUS MEDIOS. TU BIBLIOTECA. REINVENTADOS.")]
    [InlineData("hi", "तितली", "आपका मीडिया। आपकी लाइब्रेरी। नए अंदाज़ में।")]
    [InlineData("ja", "バタフライ", "あなたのメディア。あなたのライブラリ。新しく生まれ変わる。")]
    [InlineData("pt", "A Borboleta", "A SUA MÍDIA. A SUA BIBLIOTECA. REINVENTADAS.")]
    [InlineData("ru", "Бабочка", "ВАШИ МЕДИА. ВАША БИБЛИОТЕКА. ПО-НОВОМУ.")]
    [InlineData("zh", "蝴蝶", "你的媒体。你的媒体库。全新构想。")]
    public void AllLocales_HaveIdiomaticButterflyThemeAndTagline(string cultureCode, string expectedTheme, string expectedTagline)
    {
        var culture = new CultureInfo(cultureCode);
        var themeString = Lang.ResourceManager.GetString(nameof(Lang.ThemeTheButterfly), culture);
        var taglineString = Lang.ResourceManager.GetString(nameof(Lang.AboutTagline), culture);

        Assert.Equal(expectedTheme, themeString);
        Assert.Equal(expectedTagline, taglineString);
    }
}
