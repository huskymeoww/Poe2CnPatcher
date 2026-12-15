using System.Text;
using System.Xml.Linq;

namespace Poe2CnPatcher.Core.Ui;

public sealed record UiFontPatchPlan(
    byte[]? PatchedUiXmlBytes,
    string? CustomFontSlotPath,
    byte[]? CustomFontBytes,
    string AppliedDescription);

public static class UiSettingsLocalizer
{

    public const string NotoSansScRegularAssetLower = "art/2dart/fonts/notosanssc-regular.ttf";

    public const string NotoSansScSemiBoldAssetLower = "art/2dart/fonts/notosanssc-semibold.ttf";

    public static readonly (string NormalizedLowerPath, string XmlValuePath)[] CustomFontSlotCandidates =
    [
        ("art/2dart/fonts/fzfwzhuziaoldmincho-d.ttf", "Art/2DArt/Fonts/FZFWZhuZiAOldMincho-D.ttf"),
        ("art/2dart/fonts/fzfwzhuziaoldmincho-e.ttf", "Art/2DArt/Fonts/FZFWZhuZiAOldMincho-E.ttf"),
        (NotoSansScRegularAssetLower, "Art/2DArt/Fonts/NotoSansSC-Regular.ttf"),
        (NotoSansScSemiBoldAssetLower, "Art/2DArt/Fonts/NotoSansSC-SemiBold.ttf")
    ];

    private static readonly HashSet<string> BoldHeadingFontIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "Large",
        "LargeNormal",
        "LargeSC",
        "LargeNormalSC",
        "Title"
    };

    public static byte[] BuildSimplifiedUiSettings(
        byte[] traditionalXmlBytes,
        byte[] tencentXmlBytes,
        Func<string, bool> assetExistsPredicate)
    {
        return BuildChinaMinchoUiSettings(traditionalXmlBytes, tencentXmlBytes, assetExistsPredicate);
    }

    public static UiFontPatchPlan BuildUiFontPatchPlan(
        byte[] traditionalXmlBytes,
        byte[]? tencentXmlBytes,
        Func<string, bool> assetExistsPredicate,
        UiFontOptions? fontOptions)
    {
        UiFontOptions options = fontOptions ?? UiFontOptions.Default;

        switch (options.Preset)
        {
            case UiFontPreset.InternationalOriginalTc:
                return new UiFontPatchPlan(
                    PatchedUiXmlBytes: null,
                    CustomFontSlotPath: null,
                    CustomFontBytes: null,
                    AppliedDescription: "国际服原版字体（保留原版 Noto Sans CJK TC 配置）");

            case UiFontPreset.InternationalNotoSansSc:
            {
                bool hasScRegular = assetExistsPredicate(NotoSansScRegularAssetLower);
                if (!hasScRegular)
                {
                    return new UiFontPatchPlan(
                        PatchedUiXmlBytes: null,
                        CustomFontSlotPath: null,
                        CustomFontBytes: null,
                        AppliedDescription: "国际服简体字体（未检测到 NotoSansSC-Regular.ttf，已保持原版字体）");
                }

                bool hasScSemiBold = assetExistsPredicate(NotoSansScSemiBoldAssetLower);
                byte[] xmlBytes = BuildInternationalSimplifiedUiSettings(traditionalXmlBytes, hasScSemiBold);
                string desc = hasScSemiBold
                    ? "国际服简体字体（思源黑体 Noto Sans SC + SemiBold）"
                    : "国际服简体字体（思源黑体 Noto Sans SC）";
                return new UiFontPatchPlan(
                    PatchedUiXmlBytes: xmlBytes,
                    CustomFontSlotPath: null,
                    CustomFontBytes: null,
                    AppliedDescription: desc);
            }

            case UiFontPreset.CustomFontFile:
            {
                if (string.IsNullOrWhiteSpace(options.CustomFontPath) || !File.Exists(options.CustomFontPath))
                {
                    throw new FileNotFoundException(
                        $"未找到自定义字体文件: {options.CustomFontPath}",
                        options.CustomFontPath);
                }

                byte[] fontBytes = File.ReadAllBytes(options.CustomFontPath);
                FontMetadata metadata = FontMetadataReader.ReadFromBytes(fontBytes);
                string familyName = !string.IsNullOrWhiteSpace(options.CustomFontFamilyName)
                    ? options.CustomFontFamilyName.Trim()
                    : metadata.FamilyName;

                (string slotLowerPath, string slotXmlPath) = SelectCustomFontSlot(assetExistsPredicate);
                byte[] xmlBytes = BuildCustomFontUiSettings(
                    traditionalXmlBytes,
                    familyName,
                    slotXmlPath,
                    slotLowerPath,
                    assetExistsPredicate);

                string label = !string.IsNullOrWhiteSpace(metadata.LocalizedFamilyName)
                    && !string.Equals(metadata.LocalizedFamilyName, familyName, StringComparison.OrdinalIgnoreCase)
                    ? $"{metadata.LocalizedFamilyName} / {familyName}"
                    : familyName;

                return new UiFontPatchPlan(
                    PatchedUiXmlBytes: xmlBytes,
                    CustomFontSlotPath: slotLowerPath,
                    CustomFontBytes: fontBytes,
                    AppliedDescription: $"自定义字体（{label} | {Path.GetFileName(options.CustomFontPath)} -> {slotXmlPath}）");
            }

            case UiFontPreset.ChinaOfficialMincho:
            default:
            {
                if (tencentXmlBytes == null)
                {
                    return new UiFontPatchPlan(
                        PatchedUiXmlBytes: null,
                        CustomFontSlotPath: null,
                        CustomFontBytes: null,
                        AppliedDescription: "国服字体（未找到 uisettings.tencent.xml，已保持原版字体）");
                }

                byte[] xmlBytes = BuildChinaMinchoUiSettings(traditionalXmlBytes, tencentXmlBytes, assetExistsPredicate);
                return new UiFontPatchPlan(
                    PatchedUiXmlBytes: xmlBytes,
                    CustomFontSlotPath: null,
                    CustomFontBytes: null,
                    AppliedDescription: "国服字体（方正筑紫A老明朝 + 国服排版）");
            }
        }
    }

    public static (string NormalizedLowerPath, string XmlValuePath) SelectCustomFontSlot(Func<string, bool> assetExistsPredicate)
    {
        foreach (var candidate in CustomFontSlotCandidates)
        {
            if (assetExistsPredicate(candidate.NormalizedLowerPath))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException(
            "未能在目标客户端的 Art/2DArt/Fonts/ 目录中找到可用的中文字体槽位，无法注入自定义字体。");
    }

    private static byte[] BuildChinaMinchoUiSettings(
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

        return SaveXml(tcDoc, encoding);
    }

    private static byte[] BuildInternationalSimplifiedUiSettings(byte[] traditionalXmlBytes, bool hasSemiBold)
    {
        (string tcText, Encoding encoding) = DecodeXml(traditionalXmlBytes);
        XDocument tcDoc = XDocument.Parse(tcText, LoadOptions.PreserveWhitespace);
        XElement tcRoot = tcDoc.Root ?? throw new InvalidDataException("uisettings.traditional chinese.xml 缺少根节点。");

        const string regularFace = "Noto Sans SC";
        const string semiBoldFace = "Noto Sans SC SemiBold";

        foreach (XElement el in tcRoot.Descendants())
        {
            XAttribute? typefaceAttr = el.Attribute("typeface");
            if (typefaceAttr == null || !typefaceAttr.Value.Contains("Noto Sans CJK TC", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool isExplicitBold = string.Equals(el.Attribute("weight")?.Value, "700", StringComparison.Ordinal)
                               || string.Equals(el.Attribute("bold")?.Value, "true", StringComparison.OrdinalIgnoreCase);
            string? fontId = el.Attribute("id")?.Value;
            bool isHeading = !string.IsNullOrEmpty(fontId) && BoldHeadingFontIds.Contains(fontId);

            if (hasSemiBold && (isExplicitBold || isHeading))
            {
                typefaceAttr.Value = semiBoldFace;

                el.Attribute("weight")?.Remove();
            }
            else
            {
                typefaceAttr.Value = regularFace;
            }
        }

        List<XElement> fontInstallNodes =
        [
            new XElement("InstalledFont",
                new XAttribute("id", "SYHT"),
                new XAttribute("typeface", regularFace),
                new XAttribute("value", "Art/2DArt/Fonts/NotoSansSC-Regular.ttf"))
        ];

        List<string> cjkFallbacks = [regularFace];
        if (hasSemiBold)
        {
            fontInstallNodes.Add(new XElement("InstalledFont",
                new XAttribute("id", "SYHTB"),
                new XAttribute("typeface", semiBoldFace),
                new XAttribute("value", "Art/2DArt/Fonts/NotoSansSC-SemiBold.ttf")));
            cjkFallbacks.Add(semiBoldFace);
        }

        cjkFallbacks.AddRange(["Noto Sans CJK TC", "Fontin Smallcaps", "Microsoft YaHei", "Simsun", "PMinglu", "Gulim", "MS UI Gothic"]);
        fontInstallNodes.Add(new XElement("FallbackFont",
            new XAttribute("id", "CJK"),
            new XAttribute("ranges", "CJK"),
            new XAttribute("fonts", string.Join(',', cjkFallbacks))));

        tcRoot.Elements("InstalledFont").Remove();
        tcRoot.Elements("FallbackFont").Remove();
        tcRoot.AddFirst(fontInstallNodes);

        return SaveXml(tcDoc, encoding);
    }

    private static byte[] BuildCustomFontUiSettings(
        byte[] traditionalXmlBytes,
        string customFamilyName,
        string slotXmlPath,
        string slotLowerPath,
        Func<string, bool> assetExistsPredicate)
    {
        (string tcText, Encoding encoding) = DecodeXml(traditionalXmlBytes);
        XDocument tcDoc = XDocument.Parse(tcText, LoadOptions.PreserveWhitespace);
        XElement tcRoot = tcDoc.Root ?? throw new InvalidDataException("uisettings.traditional chinese.xml 缺少根节点。");

        foreach (XElement el in tcRoot.Descendants())
        {
            XAttribute? typefaceAttr = el.Attribute("typeface");
            if (typefaceAttr != null && typefaceAttr.Value.Contains("Noto Sans CJK TC", StringComparison.OrdinalIgnoreCase))
            {
                typefaceAttr.Value = customFamilyName;
            }
        }

        List<XElement> fontInstallNodes =
        [
            new XElement("InstalledFont",
                new XAttribute("id", "CustomUserFont"),
                new XAttribute("typeface", customFamilyName),
                new XAttribute("value", slotXmlPath))
        ];

        List<string> cjkFallbacks = [];
        string safeFallbackCustom = customFamilyName.Replace(",", string.Empty).Trim();
        if (!string.IsNullOrEmpty(safeFallbackCustom))
        {
            cjkFallbacks.Add(safeFallbackCustom);
        }

        if (!string.Equals(slotLowerPath, NotoSansScRegularAssetLower, StringComparison.OrdinalIgnoreCase)
            && assetExistsPredicate(NotoSansScRegularAssetLower))
        {
            fontInstallNodes.Add(new XElement("InstalledFont",
                new XAttribute("id", "SYHT"),
                new XAttribute("typeface", "Noto Sans SC"),
                new XAttribute("value", "Art/2DArt/Fonts/NotoSansSC-Regular.ttf")));
            cjkFallbacks.Add("Noto Sans SC");
        }

        if (!string.Equals(slotLowerPath, NotoSansScSemiBoldAssetLower, StringComparison.OrdinalIgnoreCase)
            && assetExistsPredicate(NotoSansScSemiBoldAssetLower))
        {
            fontInstallNodes.Add(new XElement("InstalledFont",
                new XAttribute("id", "SYHTB"),
                new XAttribute("typeface", "Noto Sans SC SemiBold"),
                new XAttribute("value", "Art/2DArt/Fonts/NotoSansSC-SemiBold.ttf")));
        }

        foreach (string fallback in new[] { "Noto Sans CJK TC", "Fontin Smallcaps", "Microsoft YaHei", "Simsun", "PMinglu", "Gulim", "MS UI Gothic" })
        {
            if (!cjkFallbacks.Contains(fallback, StringComparer.OrdinalIgnoreCase))
            {
                cjkFallbacks.Add(fallback);
            }
        }

        fontInstallNodes.Add(new XElement("FallbackFont",
            new XAttribute("id", "CJK"),
            new XAttribute("ranges", "CJK"),
            new XAttribute("fonts", string.Join(',', cjkFallbacks))));

        tcRoot.Elements("InstalledFont").Remove();
        tcRoot.Elements("FallbackFont").Remove();
        tcRoot.AddFirst(fontInstallNodes);

        return SaveXml(tcDoc, encoding);
    }

    private static byte[] SaveXml(XDocument doc, Encoding encoding)
    {
        using MemoryStream ms = new();
        using (StreamWriter sw = new(ms, encoding, leaveOpen: true))
        {
            doc.Save(sw);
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
