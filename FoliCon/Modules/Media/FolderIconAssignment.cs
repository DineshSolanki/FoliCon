#nullable enable

namespace FoliCon.Modules.Media;

[SuppressMessage("Sonar", "S3453:Classes should not have only private constructors",
    Justification = "Apply creates the undo operation only after Windows saves the folder icon.")]
internal sealed class FolderIconAssignment
{
    private const FileAttributes ShellFolderFlags = FileAttributes.ReadOnly | FileAttributes.System;
    private readonly string _folder;
    private readonly string _iconPath;
    private readonly IniState _original;
    private readonly IniState _applied;

    private FolderIconAssignment(string folder, string iconPath, IniState original, IniState applied) =>
        (_folder, _iconPath, _original, _applied) = (folder, iconPath, original, applied);

    internal string Folder => _folder;

    internal static FolderIconAssignment Apply(string folder, string pngPath)
    {
        var original = IniState.Read(folder);
        var filename = $"folicon-pack-{Guid.NewGuid():N}.ico";
        var iconPath = Path.Combine(folder, filename);
        var shellStarted = false;
        try
        {
            using var bitmap = new Bitmap(pngPath);
            PngToIcoService.Convert(bitmap, iconPath);
            FileUtils.HideFile(iconPath);
            shellStarted = true;
            FileUtils.SetFolderIconChecked(filename, folder);
            var applied = IniState.Read(folder);
            if (applied.Contents == null)
            {
                throw new IOException("Windows did not save the folder icon settings.");
            }
            FileUtils.ApplyChanges(folder);
            return new FolderIconAssignment(folder, iconPath, original, applied);
        }
        catch
        {
            if (shellStarted)
            {
                original.Restore(folder);
            }
            File.Delete(iconPath);
            throw;
        }
    }

    internal void Undo()
    {
        var current = IniState.Read(_folder);
        if (current.Contents == null || !current.Contents.AsSpan().SequenceEqual(_applied.Contents))
        {
            if (!current.Matches(_original))
            {
                throw new IOException("The folder settings have changed since the icon was applied.");
            }
            _original.RestoreAttributes(_folder);
        }
        else
        {
            _original.Restore(_folder);
        }
        File.Delete(_iconPath);
        FileUtils.ApplyChanges(_folder);
    }

    private sealed record IniState(byte[]? Contents, FileAttributes IniAttributes, FileAttributes FolderFlags)
    {
        private const int MaxSettingsBytes = 1024 * 1024;

        internal static IniState Read(string folder)
        {
            var flags = File.GetAttributes(folder) & ShellFolderFlags;
            var path = Path.Combine(folder, "desktop.ini");
            try
            {
                using var file = File.OpenRead(path);
                if (file.Length > MaxSettingsBytes)
                {
                    throw new IOException("The folder settings file is too large.");
                }
                var bytes = new byte[file.Length];
                file.ReadExactly(bytes);
                return new IniState(bytes, File.GetAttributes(path), flags);
            }
            catch (FileNotFoundException)
            {
                return new IniState(null, 0, flags);
            }
        }

        internal bool Matches(IniState other) =>
            Contents == null ? other.Contents == null :
            other.Contents != null && Contents.AsSpan().SequenceEqual(other.Contents);

        internal void Restore(string folder)
        {
            var path = Path.Combine(folder, "desktop.ini");
            if (Contents == null)
            {
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }
            }
            else
            {
                var staging = Path.Combine(folder, $".folicon-folder-settings-{Guid.NewGuid():N}.tmp");
                try
                {
                    File.WriteAllBytes(staging, Contents);
                    if (File.Exists(path))
                    {
                        var attributes = File.GetAttributes(path);
                        if (attributes.HasFlag(FileAttributes.ReadOnly))
                        {
                            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                        }
                        File.Replace(staging, path, null);
                    }
                    else
                    {
                        File.Move(staging, path);
                    }
                }
                finally
                {
                    File.Delete(staging);
                }
            }
            RestoreAttributes(folder);
        }

        internal void RestoreAttributes(string folder)
        {
            if (Contents != null)
            {
                File.SetAttributes(Path.Combine(folder, "desktop.ini"), IniAttributes);
            }
            File.SetAttributes(folder, (File.GetAttributes(folder) & ~ShellFolderFlags) | FolderFlags);
        }
    }
}
