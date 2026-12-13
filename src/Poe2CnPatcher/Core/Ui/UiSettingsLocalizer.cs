using System.Text;
using System.Xml.Linq;

namespace Poe2CnPatcher.Core.Ui;

public static class UiSettingsLocalizer
{
    public static byte[] BuildSimplifiedUiSettings(
        byte[] traditionalXmlBytes,
        byte[] tencentXmlBytes,
        Func<string, bool> assetExistsPredicate)
    {
        (string tcText, Encoding encoding) = DecodeXml(traditionalXmlBytes);
        (string cnText, _) = DecodeXml(tencentXmlBytes);

        XDocument tcDoc = XDocument.Parse(tcText, LoadOptions.PreserveWhitespace);
        XDocument cnDoc = XDocument.Parse(cnText, LoadOptions.PreserveWhitespace);

        XElement tcRoot = tcDoc.Root ?? throw new InvalidDataException("uisettings.traditional chinese.xml 缺少根节点。");
        XElement cnRoot = cnDoc.Root ?? throw new InvalidDataException("uisettings.tencent.xml 缺少根节点。");

        foreach (XElement el in tcRoot.Descendants())
        {
            XAttribute? typefaceAttr = el.Attribute("typeface");
            if (typefaceAttr != null && typefaceAttr.Value.Contains("Noto Sans CJK TC", StringComparison.OrdinalIgnoreCase))
            {
                bool isBold = string.Equals(el.Attribute("weight")?.Value, "700", StringComparison.Ordinal)
                           || string.Equals(el.Attribute("bold")?.Value, "true", StringComparison.OrdinalIgnoreCase);
                typefaceAttr.Value = isBold ? "FZFWZhuZiAOldMinchoE_POE2 E" : "FZFWZhuZiAOldMinchoD_POE2 D";
            }
        }

        List<XElement> fontInstallNodes = [];
        foreach (XElement node in cnRoot.Elements())
        {
            string tag = node.Name.LocalName;
            if (tag == "InstalledFont")
            {
                string? fontPath = node.Attribute("value")?.Value;
                if (!string.IsNullOrWhiteSpace(fontPath))
                {
                    string normalized = fontPath.Replace('\\', '/').ToLowerInvariant();
                    if (!assetExistsPredicate(normalized))
                    {
                        continue;
                    }
                }
                fontInstallNodes.Add(new XElement(node));
            }
            else if (tag == "FallbackFont")
            {
                fontInstallNodes.Add(new XElement(node));
            }
        }

        tcRoot.Elements("InstalledFont").Remove();
        tcRoot.Elements("FallbackFont").Remove();
        if (fontInstallNodes.Count > 0)
        {
            tcRoot.AddFirst(fontInstallNodes);
        }

        foreach (XElement cnChild in cnRoot.Elements())
        {
            string tag = cnChild.Name.LocalName;
            string? id = cnChild.Attribute("id")?.Value;
            if (string.IsNullOrEmpty(id))
            {
                continue;
            }

            if (tag is "InstalledFont" or "FallbackFont" or "ImageIdList")
            {
                continue;
            }

            if (id.StartsWith("WeGame", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            XElement? existing = tcRoot.Elements(cnChild.Name)
                .FirstOrDefault(e => string.Equals(e.Attribute("id")?.Value, id, StringComparison.Ordinal));
            if (existing != null)
            {
                existing.ReplaceWith(new XElement(cnChild));
            }
            else
            {
                tcRoot.Add(new XElement(cnChild));
            }
        }

        using MemoryStream ms = new();
        using (StreamWriter sw = new(ms, encoding, leaveOpen: true))
        {
            tcDoc.Save(sw);
        }
        return ms.ToArray();
    }

    private static (string Text, Encoding Encoding) DecodeXml(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return (Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), new UnicodeEncoding(false, true));
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return (Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3), new UTF8Encoding(true));
        }

        return (Encoding.UTF8.GetString(bytes), new UTF8Encoding(false));
    }
}
