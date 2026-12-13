using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace MovieTime.Core.Streaming;

public static partial class OnlineManifestInspector
{
    public sealed record Result(IReadOnlyList<OnlineQuality> Qualities, bool? IsLive);

    public static Result Inspect(string text, OnlineMediaKind kind, Uri baseUri)
    {
        if (text.Length > 262144) throw new OnlineStreamException(OnlineStreamError.Manifest);
        return kind == OnlineMediaKind.Hls ? InspectHls(text, baseUri) : InspectDash(text, baseUri);
    }

    private static Result InspectHls(string text, Uri baseUri)
    {
        var lines = text.TrimStart('\uFEFF').Split('\n').Select(line => line.Trim()).ToArray();
        if (lines.Length == 0 || lines[0] != "#EXTM3U")
            throw new OnlineStreamException(OnlineStreamError.Manifest);
        var qualities = new List<OnlineQuality>();
        string? variant = null;
        var master = false;
        var ended = false;
        var media = false;
        foreach (var line in lines.Skip(1))
        {
            if (line.Length == 0) continue;
            if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal) || line.StartsWith("#EXT-X-SESSION-KEY:", StringComparison.Ordinal))
            {
                if (!line.Equals("#EXT-X-KEY:METHOD=NONE", StringComparison.Ordinal))
                    throw new OnlineStreamException(OnlineStreamError.Protected);
            }
            if (line.StartsWith("#EXT-X-DEFINE:", StringComparison.Ordinal))
                throw new OnlineStreamException(OnlineStreamError.Manifest);
            if (line.StartsWith('#'))
            {
                foreach (Match match in UriAttribute().Matches(line))
                    CheckReference(baseUri, match.Groups[1].Value);
                if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)) { master = true; variant = line; }
                if (line == "#EXT-X-ENDLIST") ended = true;
                if (line.StartsWith("#EXTINF:", StringComparison.Ordinal) || line.StartsWith("#EXT-X-PART:", StringComparison.Ordinal)) media = true;
                continue;
            }
            CheckReference(baseUri, line);
            if (variant != null)
            {
                var height = ParseInt(Resolution().Match(variant).Groups[1].Value);
                var bitrate = ParseLong(Bandwidth().Match(variant).Groups[1].Value);
                if (qualities.Count < 64 && (height != null || bitrate != null))
                    qualities.Add(new OnlineQuality(height is > 0 ? $"{height}p" : "Variant", height, bitrate));
                variant = null;
            }
        }
        if ((!master && !media) || variant != null)
            throw new OnlineStreamException(OnlineStreamError.Manifest);
        return new Result(qualities.Distinct().ToArray(), master ? null : !ended);
    }

    private static Result InspectDash(string text, Uri baseUri)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 262144
            });
            var root = XDocument.Load(reader).Root;
            if (root == null || root.Name.LocalName != "MPD" || !root.Elements().Any(e => e.Name.LocalName == "Period"))
                throw new OnlineStreamException(OnlineStreamError.Manifest);
            foreach (var element in root.DescendantsAndSelf())
            {
                if (element.Name.LocalName == "ContentProtection") throw new OnlineStreamException(OnlineStreamError.Protected);
                if (element.Attributes().Any(a => a.Name == XNamespace.Xml + "base" || a.Name.NamespaceName == "http://www.w3.org/1999/xlink"))
                    throw new OnlineStreamException(OnlineStreamError.Manifest);
                if (element.Name.LocalName is "BaseURL" or "Location") CheckReference(baseUri, element.Value.Trim());
                foreach (var attribute in element.Attributes().Where(a => a.Name.LocalName is "media" or "initialization" or "sourceURL" or "index"))
                    CheckReference(baseUri, attribute.Value);
            }
            var qualities = root.Descendants().Where(e => e.Name.LocalName == "Representation")
                .Select(e => new { Height = ParseInt((string?)e.Attribute("height")), Bits = ParseLong((string?)e.Attribute("bandwidth")) })
                .Where(v => v.Height != null).Take(64).Select(v => new OnlineQuality($"{v.Height}p", v.Height, v.Bits)).Distinct().ToArray();
            return new Result(qualities, (string?)root.Attribute("type") == "dynamic");
        }
        catch (XmlException)
        {
            throw new OnlineStreamException(OnlineStreamError.Manifest);
        }
    }

    private static void CheckReference(Uri baseUri, string reference)
    {
        if (reference.Contains('\\') || reference.Any(char.IsControl) || !Uri.TryCreate(baseUri, reference, out var uri) ||
            !OnlineAddressPolicy.IsWebAddress(uri) || (baseUri.Scheme == "https" && uri.Scheme != "https"))
            throw new OnlineStreamException(OnlineStreamError.RestrictedAddress);
    }

    private static int? ParseInt(string? value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
    private static long? ParseLong(string? value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;

    [GeneratedRegex("(?:[:,])(?:[A-Z0-9-]*URI)=\"([^\"]+)\"", RegexOptions.CultureInvariant)] private static partial Regex UriAttribute();
    [GeneratedRegex(@"[:,]RESOLUTION=\d+x(\d+)", RegexOptions.CultureInvariant)] private static partial Regex Resolution();
    [GeneratedRegex(@"[:,]BANDWIDTH=(\d+)", RegexOptions.CultureInvariant)] private static partial Regex Bandwidth();
}
