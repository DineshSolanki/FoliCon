#nullable enable
using System.IO;
using System.Xml.Linq;
using FoliCon.Models.Constants;
using FoliCon.Modules.utils;

namespace FoliconTest;

public class ProcessUtilsTests
{
    [Theory]
    [InlineData(@"C:\Program Files\FoliCon\FoliCon.exe", "Movie")]
    [InlineData(@"C:\Program Files\FoliCon\FoliCon.exe", MediaTypes.mtv)]
    [InlineData(@"C:\Tools\FoliCon.exe", "Game")]
    public void BuildContextMenuCommand_QuotesExecutablePathAndMode(string executablePath, string modeName)
    {
        var command = ProcessUtils.BuildContextMenuCommand(executablePath, modeName);

        Assert.Equal($"\"{executablePath}\" --path \"%1\" --mode \"{modeName}\"", command);
        Assert.StartsWith("\"", command);
        Assert.EndsWith("\"", command);
    }

    [Fact]
    public void NLogConfig_DisablesInternalLogFile()
    {
        var configPath = Path.Combine(AppContext.BaseDirectory, "NLog.config");
        Assert.True(File.Exists(configPath), $"Expected NLog.config at {configPath}");

        var doc = XDocument.Load(configPath);
        var root = doc.Root;
        Assert.NotNull(root);

        Assert.Equal("Off", root.Attribute("internalLogLevel")?.Value);
        Assert.Null(root.Attribute("internalLogFile"));
    }
}
