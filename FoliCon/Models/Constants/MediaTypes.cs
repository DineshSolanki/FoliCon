namespace FoliCon.Models.Constants;

[Localizable(false)]
public static class MediaTypes
{
    public const string game = "Game";
    public const string movie = "Movie";
    public const string collection = "Collection";
    public const string tv = "TV";
    public const string mtv = "Auto (Movies & TV Shows)";
    public static string comic { get; } = "comic";
    public static string comicVolume { get; } = "comic-volume";
    public static string comicPublisher { get; } = "comic-publisher";
}
