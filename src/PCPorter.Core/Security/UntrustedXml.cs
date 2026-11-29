using System.Xml;

namespace PCPorter.Core.Security;

/// <summary>
/// Loading an XML file from another PC (a Wi-Fi profile, a scheduled task) into an <see cref="XmlDocument"/>: no DTD, no
/// resolver, an optional size cap, and at most <see cref="MaxDepth"/> levels. Saving a document costs time and memory
/// with the square of its depth (50,000 nested elements: gigabytes), so a deeper one is refused before it is loaded.
/// </summary>
public static class UntrustedXml
{
    /// <summary>Far deeper than any task definition or WLAN profile (under 10 levels).</summary>
    public const int MaxDepth = 64;

    /// <exception cref="XmlException">Not well-formed, a DTD, over the size cap, or nested deeper than <see cref="MaxDepth"/>.</exception>
    public static XmlDocument Load(string xml, bool preserveWhitespace, long maxCharacters = 0) =>
        Load(settings => XmlReader.Create(new StringReader(xml), settings), preserveWhitespace, maxCharacters);

    /// <exception cref="XmlException">Not well-formed, a DTD, over the size cap, or nested deeper than <see cref="MaxDepth"/>.</exception>
    public static XmlDocument Load(byte[] xml, bool preserveWhitespace, long maxCharacters = 0) =>
        Load(settings => XmlReader.Create(new MemoryStream(xml), settings), preserveWhitespace, maxCharacters);

    static XmlDocument Load(Func<XmlReaderSettings, XmlReader> open, bool preserveWhitespace, long maxCharacters)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = maxCharacters };
        using (var check = open(settings))
            while (check.Read())
                if (check.Depth > MaxDepth) throw new XmlException($"The XML is nested deeper than {MaxDepth} levels.");
        var doc = new XmlDocument { XmlResolver = null, PreserveWhitespace = preserveWhitespace };
        using (var reader = open(settings)) doc.Load(reader);
        return doc;
    }
}
