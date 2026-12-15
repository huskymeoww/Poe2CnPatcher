namespace Poe2CnPatcher.Core.Ui;

public enum UiFontPreset
{

    ChinaOfficialMincho = 0,

    InternationalNotoSansSc = 1,

    InternationalOriginalTc = 2,

    CustomFontFile = 3
}

public sealed class UiFontOptions
{

    public static UiFontOptions Default { get; } = new() { Preset = UiFontPreset.ChinaOfficialMincho };

    public UiFontPreset Preset { get; init; } = UiFontPreset.ChinaOfficialMincho;

    public string? CustomFontPath { get; init; }

    public string? CustomFontFamilyName { get; init; }

    public string? CustomFontDisplayName { get; init; }

    public static UiFontOptions ChinaOfficial()
        => new() { Preset = UiFontPreset.ChinaOfficialMincho };

    public static UiFontOptions InternationalSimplified()
        => new() { Preset = UiFontPreset.InternationalNotoSansSc };

    public static UiFontOptions InternationalOriginal()
        => new() { Preset = UiFontPreset.InternationalOriginalTc };

    public static UiFontOptions CustomFile(string fontPath, string? familyName = null, string? displayName = null)
    {
        if (string.IsNullOrWhiteSpace(fontPath))
        {
            throw new ArgumentException("自定义字体路径不能为空。", nameof(fontPath));
        }

        return new UiFontOptions
        {
            Preset = UiFontPreset.CustomFontFile,
            CustomFontPath = Path.GetFullPath(fontPath),
            CustomFontFamilyName = familyName,
            CustomFontDisplayName = displayName
        };
    }

    public string Describe()
    {
        return Preset switch
        {
            UiFontPreset.ChinaOfficialMincho => "国服字体（方正筑紫老明朝）",
            UiFontPreset.InternationalNotoSansSc => "国际服简体字体（思源黑体 Noto Sans SC）",
            UiFontPreset.InternationalOriginalTc => "国际服原版字体（Noto Sans CJK TC）",
            UiFontPreset.CustomFontFile => DescribeCustomFont(),
            _ => "国服字体（方正筑紫老明朝）"
        };
    }

    private string DescribeCustomFont()
    {
        string fileName = string.IsNullOrWhiteSpace(CustomFontPath)
            ? "(未指定文件)"
            : Path.GetFileName(CustomFontPath);

        if (!string.IsNullOrWhiteSpace(CustomFontFamilyName))
        {
            string label = !string.IsNullOrWhiteSpace(CustomFontDisplayName)
                && !string.Equals(CustomFontDisplayName, CustomFontFamilyName, StringComparison.OrdinalIgnoreCase)
                ? $"{CustomFontDisplayName} / {CustomFontFamilyName}"
                : CustomFontFamilyName;
            return $"自定义字体（{label} | {fileName}）";
        }

        return $"自定义字体（{fileName}）";
    }
}
