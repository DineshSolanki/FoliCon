namespace FoliCon.Modules.Connectors;

internal static class ConnectorFolderMetadata
{
    private const string currentVersion = "1";
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    public static (bool Exists, MediaReference Reference) Read(string folder)
    {
        var path = Path.Combine(folder, GlobalVariables.mediaInfoFile);
        if (!File.Exists(path))
        {
            return (false, null);
        }

        var version = InIHelper.ReadValue("ConnectorSchemaVersion", null, path);
        var (legacyId, legacyKind) = FileUtils.ReadMediaInfo(folder);
        if (string.IsNullOrEmpty(version))
        {
            // Empty sidecars have historically been treated as folders without a saved selection.
            if (string.IsNullOrWhiteSpace(legacyId))
            {
                return (false, null);
            }

            var connectorId = ConnectorRegistry.GetBuiltInId(legacyKind);
            return (true, connectorId == null ? null : new MediaReference(connectorId, legacyKind, legacyId));
        }

        if (version != currentVersion)
        {
            return (true, null);
        }

        var id = InIHelper.ReadValue("ConnectorId", null, path);
        var kind = InIHelper.ReadValue("MediaType", null, path);
        var itemId = InIHelper.ReadValue("ItemId", null, path);
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(itemId))
        {
            return (true, null);
        }

        var season = InIHelper.ReadValue("Season", null, path);
        return (true, new MediaReference(id, kind, itemId,
            int.TryParse(season, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : null));
    }

    public static bool TrySave(string folder, MediaReference reference)
    {
        var path = Path.Combine(folder, GlobalVariables.mediaInfoFile);
        var stagingPath = Path.Combine(folder, $"{GlobalVariables.mediaInfoFile}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(stagingPath, System.Text.Encoding.Unicode.GetPreamble());
            WriteField("ConnectorSchemaVersion", currentVersion, stagingPath);
            WriteField("ConnectorId", reference.ConnectorId, stagingPath);
            WriteField("MediaType", reference.Kind, stagingPath);
            WriteField("ItemId", reference.ItemId, stagingPath);
            if (ConnectorRegistry.GetBuiltInId(reference.Kind) == reference.ConnectorId)
            {
                WriteField("ID", reference.ItemId, stagingPath);
            }

            if (reference.Season is { } season)
            {
                WriteField("Season", season.ToString(CultureInfo.InvariantCulture), stagingPath);
            }

            FileUtils.HideFile(stagingPath);
            if (File.Exists(path))
            {
                File.Replace(stagingPath, path, null);
            }
            else
            {
                File.Move(stagingPath, path);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn(ex, "The icon was created, but media metadata could not be saved at {Path}", path);
            return false;
        }
        finally
        {
            try
            {
                File.Delete(stagingPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warn(ex, "Could not remove staged media metadata at {Path}", stagingPath);
            }
        }
    }

    private static void WriteField(string name, string value, string path)
    {
        var serialized = name == "ItemId" ? string.Concat('"', value, '"') : value;
        InIHelper.AddValue(name, serialized, null, path);
        if (InIHelper.ReadValue(name, null, path) != value)
        {
            throw new IOException($"Could not write media metadata field '{name}'.");
        }
    }
}
