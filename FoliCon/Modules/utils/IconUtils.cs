#nullable enable
using FoliCon.Modules.Connectors;
using FoliCon.Modules.Media;

namespace FoliCon.Modules.utils;

[Localizable(false)]
public static class IconUtils
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private const string imageName = "folicon";

    public static string GetImageName() => imageName;

    public readonly record struct AppearanceOptions(bool ShowRating, bool UsePosterMockup);

    public static async Task<int> MakeIco(string iconMode, string selectedFolder, List<PickedListItem> pickedListDataTable,
         AppearanceOptions appearance, IProgress<ProgressBarData> progressCallback, bool forceOverwrite, IProgress<string>? metadataWriteFailures = null)
     {
         Logger.Debug(
             "Creating Icons from PNG, Icon Mode: {IconMode}, Selected Folder: {SelectedFolder}, isRatingVisible: {IsRatingVisible}, isMockupVisible: {IsMockupVisible}, ForceOverwrite: {ForceOverwrite}",
             iconMode, selectedFolder, appearance.ShowRating, appearance.UsePosterMockup, forceOverwrite);
         var iconProcessedCount = 0;
         var ratingVisibility = appearance.ShowRating ? "visible" : "hidden";
         var mockupVisibility = appearance.UsePosterMockup ? "visible" : "hidden";
         var max = pickedListDataTable.Count;
         var extractionProgress = new ProgressBarData(0, max, Lang.CreatingIconWithCount.Format(0, max));
         progressCallback.Report(extractionProgress);

         var lockObj = new object();
         var activeOverlay = GlobalVariables.GetActiveOverlay();
         await Parallel.ForEachAsync(pickedListDataTable, async (item, _) =>
         {
             var parent = Directory.GetParent(item.Folder);
             var parentFolder = parent != null ? parent.FullName : selectedFolder;
             var folderName = item.FolderName;
             var targetFile = $@"{parentFolder}\{folderName}\{imageName}.ico";
             var pngFilePath = $@"{parentFolder}\{folderName}\{imageName}.png";

             if (item.MediaReference?.Kind != IconPackConnector.Kind)
             {
                 TryDeleteExistingIco(targetFile, forceOverwrite);
             }

             var created = await TryCreateIconFromPng(pngFilePath, targetFile, forceOverwrite, item,
                 iconMode, ratingVisibility, mockupVisibility, activeOverlay);

             ApplyFolderIcon(targetFile, folderName, parentFolder);
             if (created && item.MediaReference is { } reference &&
                 !ConnectorFolderMetadata.TrySave(item.Folder, reference))
             {
                 metadataWriteFailures?.Report(item.Folder);
             }

             lock (lockObj)
             {
                 iconProcessedCount += created ? 1 : 0;
                 extractionProgress.Value = iconProcessedCount;
                 extractionProgress.Text = Lang.CreatingIconWithCount.Format(iconProcessedCount, max);
                 progressCallback.Report(extractionProgress);
             }
         });

         extractionProgress.Text = Lang.RefreshingFolder;
         progressCallback.Report(extractionProgress);
         FileUtils.ApplyChanges(selectedFolder);
         SHChangeNotify(SHCNE.SHCNE_UPDATEITEM, SHCNF.SHCNF_PATHW, selectedFolder);
         return iconProcessedCount;
     }

    private static void TryDeleteExistingIco(string targetFile, bool forceOverwrite)
    {
        if (!forceOverwrite || !FileUtils.FileExists(targetFile))
        {
            return;
        }
        try
        {
            File.Delete(targetFile);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to delete existing ICO: {TargetFile}", targetFile);
        }
    }

    private static async Task<bool> TryCreateIconFromPng(string pngFilePath, string targetFile, bool forceOverwrite,
        PickedListItem item, string iconMode, string ratingVisibility, string mockupVisibility, PosterOverlayDefinition? overlayDefinition)
    {
        if (!FileUtils.FileExists(pngFilePath) || (FileUtils.FileExists(targetFile) && !forceOverwrite))
        {
            return false;
        }

        if (item.MediaReference?.Kind == IconPackConnector.Kind)
        {
            using var bitmap = new Bitmap(pngFilePath);
            var staging = $"{targetFile}.{Guid.NewGuid():N}.tmp";
            try
            {
                PngToIcoService.Convert(bitmap, staging);
                if (File.Exists(targetFile))
                {
                    File.Replace(staging, targetFile, null);
                }
                else
                {
                    File.Move(staging, targetFile);
                }
            }
            finally
            {
                File.Delete(staging);
            }
        }
        else if (!await BuildFolderIco(new IconProperties(iconMode, pngFilePath, item.Rating,
                     ratingVisibility, mockupVisibility, item.Title), overlayDefinition))
        {
            return false;
        }

        Logger.Info("Icon Created for Folder: {Folder}", item.FolderName);
        Logger.Debug("Deleting PNG File: {PngFilePath}", pngFilePath);
        File.Delete(pngFilePath);
        return true;
    }

    private static void ApplyFolderIcon(string targetFile, string folderName, string parentFolder)
    {
        if (!FileUtils.FileExists(targetFile))
        {
            return;
        }
        FileUtils.HideFile(targetFile);
        FileUtils.SetFolderIcon($"{imageName}.ico", $@"{parentFolder}\{folderName}");
    }

    /// <summary>
    /// Converts From PNG to ICO
    /// </summary>
    /// <param name="iconMode">Icon Mode to generate Icon.</param>
    /// <param name="filmFolderPath"> Path where to save and where PNG is Downloaded</param>
    /// <param name="rating"> if Wants to Include rating on Icon</param>
    /// <param name="ratingVisibility">Show rating or NOT</param>
    /// <param name="mockupVisibility">Is Cover Mockup visible. </param>
    /// <param name="mediaTitle">Title of the media.</param>
    private static async Task<bool> BuildFolderIco(IconProperties iconProperties, PosterOverlayDefinition? overlayDefinition)
    {
        Logger.Debug("Converting From PNG to ICO, {IconProperties}", iconProperties);
        var filmFolderPath = iconProperties.FilmFolderPath;
        if (!FileUtils.FileExists(filmFolderPath))
        {
            Logger.Warn("PNG File Not Found: {FilmFolderPath}", filmFolderPath);
            return false;
        }

        var ratingVisibility = string.IsNullOrEmpty(iconProperties.Rating) ? "Hidden" : iconProperties.RatingVisibility;
        var rating = iconProperties.Rating;
        if (!string.IsNullOrEmpty(iconProperties.Rating) && iconProperties.Rating != "10" && !iconProperties.Rating.Contains('.'))
        {
            rating = $"{iconProperties.Rating}.0";
        }

        Bitmap icon;
        if (iconProperties.IconMode == "Professional")
        {
            icon = new ProIcon(filmFolderPath).RenderToBitmap();
        }
        else
        {
            var mockupVisibility = iconProperties.MockupVisibility;
            var mediaTitle = iconProperties.MediaTitle;
            // Use dedicated STA renderer to avoid WPF PackagePart race conditions
            // while still maintaining parallel processing through async queueing
            if (overlayDefinition == null)
            {
                Logger.Warn("No overlay definition provided for {FilmFolderPath}. Skipping icon creation.", filmFolderPath);
                return false;
            }

            icon = await StaRenderer.Default.EnqueueRender(() =>
                new DynamicPosterIcon(overlayDefinition, new PosterIcon(filmFolderPath, rating, ratingVisibility, mockupVisibility, mediaTitle))
                    .RenderToBitmap());
        }
        Logger.Info("Converting PNG to ICO for Folder: {FilmFolderPath}", filmFolderPath);
        PngToIcoService.Convert(icon, filmFolderPath.Replace("png", "ico"));
        icon.Dispose();
        Logger.Debug("Icon Created for Folder: {Folder}", filmFolderPath);
        return true;
    }
}
