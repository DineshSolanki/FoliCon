#nullable enable

using System.Drawing.Imaging;
using System.Xml;
using System.Xml.Linq;
using Svg;

namespace FoliCon.Modules.Overlays;

internal static class IconPackSvgRenderer
{
    private static readonly Regex References = new(@"url\(\s*['""]?([^'""\s)]+)['""]?\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    static IconPackSvgRenderer()
    {
        SvgDocument.DisableDtdProcessing = true;
        SvgDocument.ResolveExternalXmlEntites = ExternalType.None;
        SvgDocument.ResolveExternalImages = ExternalType.None;
        SvgDocument.ResolveExternalElements = ExternalType.None;
    }

    internal static void Render(byte[] bytes, string target)
    {
        var staging = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            var xml = ReadSafeSvg(bytes);
            using var safeReader = xml.CreateReader();
            var svg = SvgDocument.Open<SvgDocument>(safeReader);
            using var bitmap = svg.Draw(256, 256) ?? throw new InvalidDataException("The icon could not be rendered.");
            bitmap.Save(staging, ImageFormat.Png);
            try
            {
                File.Move(staging, target);
            }
            catch (IOException) when (File.Exists(target))
            {
                // A concurrent preview may have already cached this revision.
            }
        }
        catch (Exception ex) when (ex is XmlException or ArgumentException or ExternalException
                                          or InvalidOperationException or NotSupportedException or FormatException)
        {
            throw new InvalidDataException("The icon contains unsupported SVG data.", ex);
        }
        finally
        {
            File.Delete(staging);
        }
    }

    private static XDocument ReadSafeSvg(byte[] bytes)
    {
        using var input = new MemoryStream(bytes);
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreProcessingInstructions = true,
            MaxCharactersInDocument = 4 * 1024 * 1024
        });
        var xml = XDocument.Load(reader);
        if (xml.Root?.Name != XName.Get("svg", "http://www.w3.org/2000/svg"))
        {
            throw new InvalidDataException("Expected an SVG icon.");
        }

        var elements = xml.Descendants().Take(4097).ToArray();
        if (elements.Length > 4096 || elements.Any(element => element.Ancestors().Take(65).Count() > 64))
        {
            throw new InvalidDataException("The SVG icon is too complex.");
        }

        foreach (var element in elements)
        {
            SanitizeElement(element);
        }

        CheckReferenceGraph(xml.Root);
        return xml;
    }

    private static void SanitizeElement(XElement element)
    {
        if (element.Name.LocalName is "script" or "foreignObject" ||
            element.Name.LocalName == "style" &&
            (element.Value.Contains('@') || element.Value.Contains("url(", StringComparison.OrdinalIgnoreCase)))
        {
            element.Remove();
            return;
        }

        foreach (var attribute in element.Attributes().Where(attribute => IsUnsafeAttribute(element, attribute)).ToArray())
        {
            attribute.Remove();
        }
    }

    private static bool IsUnsafeAttribute(XElement element, XAttribute attribute) =>
        attribute.Name.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase) ||
        attribute.Name == XNamespace.Xml + "base" ||
        attribute.Name.LocalName == "href" && !attribute.Value.StartsWith('#') &&
            !(element.Name.LocalName == "image" && IsEmbeddedRaster(attribute.Value)) ||
        References.Matches(attribute.Value).Any(match => !match.Groups[1].Value.StartsWith('#'));

    private static IEnumerable<string> GetReferenceValues(XAttribute attribute)
    {
        var references = References.Matches(attribute.Value).Select(match => match.Groups[1].Value);
        return attribute.Name.LocalName == "href" ? references.Append(attribute.Value) : references;
    }

    private static void CheckReferenceGraph(XElement root)
    {
        var ids = root.DescendantsAndSelf().Where(element => element.Attribute("id") != null)
            .ToLookup(element => element.Attribute("id")!.Value, StringComparer.Ordinal);
        var current = new HashSet<XElement>();
        var costs = new Dictionary<XElement, int>();
        Visit(root, 0);

        void Visit(XElement node, int depth)
        {
            if (depth > 100 || !current.Add(node))
            {
                throw new InvalidDataException("The SVG contains cyclic or deeply nested references.");
            }
            if (!costs.TryGetValue(node, out var cost))
            {
                cost = 1;
                var targets = node.Attributes().SelectMany(GetReferenceValues).Where(id => id.StartsWith('#'))
                    .SelectMany(id => ids[id[1..]]);
                foreach (var target in node.Elements().Concat(targets))
                {
                    Visit(target, depth + 1);
                    cost += costs[target];
                    if (cost > 20_000)
                    {
                        throw new InvalidDataException("The SVG expands to too many elements.");
                    }
                }
                costs[node] = cost;
            }
            current.Remove(node);
        }
    }

    private static bool IsEmbeddedRaster(string value)
    {
        const string png = "data:image/png;base64,";
        const string jpeg = "data:image/jpeg;base64,";
        var jpegPrefix = value.StartsWith(jpeg, StringComparison.OrdinalIgnoreCase) ? jpeg : null;
        var prefix = value.StartsWith(png, StringComparison.OrdinalIgnoreCase) ? png : jpegPrefix;
        if (prefix == null)
        {
            return false;
        }

        using var stream = new MemoryStream(Convert.FromBase64String(value[prefix.Length..]));
        var bitmap = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
        return bitmap.PixelWidth is > 0 and <= 4096 && bitmap.PixelHeight is > 0 and <= 4096;
    }
}
