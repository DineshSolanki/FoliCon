namespace FoliCon.Models.Data;

public class ImageToDownload
{
    internal string ArtworkConnectorId { get; init; }
    public Uri RemotePath { get; set; }
    public string LocalPath { get; set; }
}
