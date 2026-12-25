using System.Text;
using System.Text.RegularExpressions;
using Poe2CnPatcher.Core.Text;

namespace Poe2CnPatcher.Core.Csd;

public sealed record CsdMergeStats(
    int TotalDescriptionBlocks,
    int FromExternalCnSource,
    int FromBuiltinSimplifiedChinese,
    int FallbackConvertedFromTc,
    int UnchangedBlocks);

public sealed record OfficialCsdGlossary(
    Dictionary<string, string> KeywordToCnLabel,
    Dictionary<string, string> SafePhraseTwToCn,
    Dictionary<string, string>? KeywordPairToCnLabel = null);

public static partial class CsdLocalizer
{
    private const string LangTraditional = "lang \"Traditional Chinese\"";
    private const string LangSimplified = "lang \"Simplified Chinese\"";

    public static OfficialCsdGlossary ExtractOfficialGlossary(IEnumerable<byte[]> csdFilesBytes)
    {
        Dictionary<string, Dictionary<string, int>> kwVotes = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, Dictionary<string, int>> kwPairVotes = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, Dictionary<string, int>> phraseVotes = new(StringComparer.Ordinal);
        OpenccNetLib.Opencc t2s = new("t2s");

        foreach (byte[] raw in csdFilesBytes)
        {
            (string text, _, _) = DecodeWithMetadata(raw);
            List<CsdBlock> blocks = ParseBlocks(text);

            foreach (CsdBlock block in blocks)
            {
                if (!block.IsDescription) continue;

                if (block.LangSections.TryGetValue(LangSimplified, out List<string>? scLines))
                {
                    List<(string Keyword, string Label)> scTags = ExtractKeywordOccurrencesFromLines(scLines);
                    foreach ((string kw, string scLabel) in scTags)
                    {
                        if (!IsCleanGlossaryTerm(scLabel, minLength: 1)) continue;
                        if (!kwVotes.TryGetValue(kw, out Dictionary<string, int>? counts))
                        {
                            counts = new Dictionary<string, int>(StringComparer.Ordinal);
                            kwVotes[kw] = counts;
                        }
                        counts[scLabel] = counts.TryGetValue(scLabel, out int cur) ? cur + 1 : 1;
                    }

                    if (block.LangSections.TryGetValue(LangTraditional, out List<string>? tcLines))
                    {
                        List<(string Keyword, string Label)> tcTags = ExtractKeywordOccurrencesFromLines(tcLines);

                        Dictionary<string, List<string>> tcByKw = new(StringComparer.OrdinalIgnoreCase);
                        foreach ((string kw, string label) in tcTags)
                        {
                            if (!tcByKw.TryGetValue(kw, out List<string>? list))
                            {
                                list = [];
                                tcByKw[kw] = list;
                            }
                            list.Add(label);
                        }

                        Dictionary<string, List<string>> scByKw = new(StringComparer.OrdinalIgnoreCase);
                        foreach ((string kw, string label) in scTags)
                        {
                            if (!scByKw.TryGetValue(kw, out List<string>? list))
                            {
                                list = [];
                                scByKw[kw] = list;
                            }
                            list.Add(label);
                        }

                        foreach ((string kw, List<string> tcList) in tcByKw)
                        {
                            if (!scByKw.TryGetValue(kw, out List<string>? scList) || tcList.Count != scList.Count)
                            {
                                continue;
                            }

                            for (int idx = 0; idx < tcList.Count; idx++)
                            {
                                string tcLabel = tcList[idx];
                                string scLabel = scList[idx];
                                if (!IsCleanGlossaryTerm(tcLabel, minLength: 1) || !IsCleanGlossaryTerm(scLabel, minLength: 1))
                                {
                                    continue;
                                }

                                string pairKey = BuildKeywordPairKey(kw, tcLabel);
                                if (!kwPairVotes.TryGetValue(pairKey, out Dictionary<string, int>? pairCounts))
                                {
                                    pairCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                                    kwPairVotes[pairKey] = pairCounts;
                                }
                                pairCounts[scLabel] = pairCounts.TryGetValue(scLabel, out int pCur) ? pCur + 1 : 1;

                                if (tcLabel.Length < 3 || scLabel.Length < 2) continue;
                                if (string.Equals(tcLabel, scLabel, StringComparison.Ordinal)) continue;

                                string tcSimple = t2s.Convert(tcLabel);
                                if (scLabel.Contains(tcSimple, StringComparison.Ordinal) || tcSimple.Contains(scLabel, StringComparison.Ordinal))
                                {
                                    continue;
                                }

                                if (!phraseVotes.TryGetValue(tcLabel, out Dictionary<string, int>? pCounts))
                                {
                                    pCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                                    phraseVotes[tcLabel] = pCounts;
                                }
                                pCounts[scLabel] = pCounts.TryGetValue(scLabel, out int cur) ? cur + 1 : 1;
                            }
                        }
                    }
                }
            }
        }

        Dictionary<string, string> keywordMap = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string kw, Dictionary<string, int> counts) in kwVotes)
        {
            List<KeyValuePair<string, int>> ordered = counts.OrderByDescending(kv => kv.Value).ToList();
            if (ordered.Count == 0) continue;

            int totalVotes = ordered.Sum(kv => kv.Value);
            string topLabel = ordered[0].Key;
            int topVotes = ordered[0].Value;

            if (ordered.Count == 1)
            {
                keywordMap[kw] = topLabel;
                continue;
            }

            bool hasCompetingMeaning = false;
            for (int i = 1; i < ordered.Count; i++)
            {
                string alt = ordered[i].Key;
                int altVotes = ordered[i].Value;
                if (altVotes >= 2 || altVotes * 20 >= totalVotes || HasPolarityConflict(topLabel, alt))
                {
                    hasCompetingMeaning = true;
                    break;
                }
            }

            if (!hasCompetingMeaning && topVotes * 100 >= totalVotes * 95)
            {
                keywordMap[kw] = topLabel;
            }
        }

        Dictionary<string, string> keywordPairMap = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string pairKey, Dictionary<string, int> counts) in kwPairVotes)
        {
            List<KeyValuePair<string, int>> ordered = counts.OrderByDescending(kv => kv.Value).ToList();
            if (ordered.Count == 0) continue;
            int totalVotes = ordered.Sum(kv => kv.Value);
            if (ordered[0].Value * 100 >= totalVotes * 70)
            {
                keywordPairMap[pairKey] = ordered[0].Key;
            }
        }

        Dictionary<string, string> safePhraseMap = new(StringComparer.Ordinal);
        foreach ((string tw, Dictionary<string, int> counts) in phraseVotes)
        {
            safePhraseMap[tw] = counts.OrderByDescending(kv => kv.Value).First().Key;
        }

        return new OfficialCsdGlossary(keywordMap, safePhraseMap, keywordPairMap);
    }

    public static string BuildKeywordPairKey(string keyword, string tcDisplayLabel)
        => string.Concat(keyword.Trim(), "\u001F", tcDisplayLabel.Trim());

    private static bool HasPolarityConflict(string a, string b)
    {
        bool aNeg = StartsWithNegation(a);
        bool bNeg = StartsWithNegation(b);
        return aNeg != bNeg;
    }

    private static bool StartsWithNegation(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        char c = s[0];
        return c is '非' or '未' or '无' or '無' or '不';
    }

    public static (byte[] PatchedBytes, CsdMergeStats Stats) LocalizeToTraditionalSlot(
        byte[] targetIntlBytes,
        byte[]? cnSourceBytes,
        TextLocalizer fallbackLocalizer)
    {
        (string intlText, Encoding encoding, string lineEnding) = DecodeWithMetadata(targetIntlBytes);

        Dictionary<string, List<string>>? cnScByStatKey = null;
        if (cnSourceBytes != null)
        {
            (string cnText, _, _) = DecodeWithMetadata(cnSourceBytes);
            List<CsdBlock> cnBlocks = ParseBlocks(cnText);
            cnScByStatKey = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (CsdBlock cb in cnBlocks)
            {
                if (cb.IsDescription
                    && !string.IsNullOrEmpty(cb.StatKey)
                    && cb.LangSections.TryGetValue(LangSimplified, out List<string>? scLines)
                    && scLines.Count > 0)
                {
                    cnScByStatKey[cb.StatKey] = scLines;
                }
            }
        }

        List<CsdBlock> blocks = ParseBlocks(intlText);
        List<string> outputLines = new(intlText.Length / 32);

        int descCount = 0;
        int fromCn = 0;
        int fromBuiltinSc = 0;
        int fromFallback = 0;
        int unchanged = 0;

        foreach (CsdBlock block in blocks)
        {
            if (!block.IsDescription)
            {
                outputLines.AddRange(block.RawLines);
                continue;
            }

            descCount++;

            List<string>? targetScBody = null;
            if (cnScByStatKey != null
                && !string.IsNullOrEmpty(block.StatKey)
                && cnScByStatKey.TryGetValue(block.StatKey, out List<string>? extSc))
            {
                targetScBody = extSc;
                fromCn++;
            }
            else if (block.LangSections.TryGetValue(LangSimplified, out List<string>? builtinSc) && builtinSc.Count > 0)
            {
                targetScBody = builtinSc;
                fromBuiltinSc++;
            }
            else if (block.LangSections.TryGetValue(LangTraditional, out List<string>? origTc) && origTc.Count > 0)
            {
                targetScBody = ConvertCsdRuleLines(origTc, fallbackLocalizer);
                fromFallback++;
            }
            else
            {
                unchanged++;
                outputLines.AddRange(block.RawLines);
                continue;
            }

            RebuildDescriptionBlock(block, targetScBody, outputLines);
        }

        string rebuilt = string.Join(lineEnding, outputLines);
        byte[] encoded = EncodeWithMetadata(rebuilt, encoding);
        return (encoded, new CsdMergeStats(descCount, fromCn, fromBuiltinSc, fromFallback, unchanged));
    }

    private static void RebuildDescriptionBlock(CsdBlock block, List<string> newTcBody, List<string> output)
    {
        bool replacedExistingTc = false;
        int i = 0;
        string langIndent = "\t";

        while (i < block.RawLines.Count)
        {
            string line = block.RawLines[i];
            string trimmed = line.Trim();

            if (IsLangHeader(trimmed))
            {
                int firstNonWs = 0;
                while (firstNonWs < line.Length && (line[firstNonWs] == '\t' || line[firstNonWs] == ' '))
                {
                    firstNonWs++;
                }
                if (firstNonWs > 0)
                {
                    langIndent = line[..firstNonWs];
                }

                if (trimmed.Equals(LangTraditional, StringComparison.Ordinal))
                {
                    output.Add(line);
                    output.AddRange(newTcBody);
                    replacedExistingTc = true;

                    i++;
                    while (i < block.RawLines.Count && !IsLangHeader(block.RawLines[i].Trim()))
                    {
                        if (i == block.RawLines.Count - 1 && string.IsNullOrWhiteSpace(block.RawLines[i]))
                        {
                            output.Add(block.RawLines[i]);
                        }
                        i++;
                    }
                    continue;
                }
            }

            output.Add(line);
            i++;
        }

        if (!replacedExistingTc)
        {
            int insertPos = output.Count;
            while (insertPos > 0 && string.IsNullOrWhiteSpace(output[insertPos - 1]))
            {
                insertPos--;
            }

            List<string> addition = new(newTcBody.Count + 1)
            {
                langIndent + LangTraditional
            };
            addition.AddRange(newTcBody);
            output.InsertRange(insertPos, addition);
        }
    }

    private static List<string> ConvertCsdRuleLines(List<string> lines, TextLocalizer localizer)
    {
        List<string> converted = new(lines.Count);
        foreach (string line in lines)
        {
            string replaced = QuotedStringRegex().Replace(line, m =>
            {
                string inner = m.Groups[1].Value;
                string localized = localizer.ConvertGameText(inner);
                return "\"" + localized + "\"";
            });
            converted.Add(replaced);
        }
        return converted;
    }

    private static bool IsCleanGlossaryTerm(string term, int minLength)
    {
        if (term.Length < minLength || term.Length > 16) return false;
        bool hasCjk = false;
        foreach (char c in term)
        {
            if (c is '[' or ']' or '|' or '{' or '}' or '<' or '>' or '\'' or '"' or '\\' or '%' or '\n' or '\r' or '\t')
            {
                return false;
            }
            if (c >= '0' && c <= '9')
            {
                return false;
            }
            if (c >= 0x4E00 && c <= 0x9FFF)
            {
                hasCjk = true;
            }
        }
        return hasCjk;
    }

    private static List<(string Keyword, string Label)> ExtractKeywordOccurrencesFromLines(List<string> lines)
    {
        List<(string Keyword, string Label)> list = [];
        foreach (string line in lines)
        {
            foreach (Match qm in QuotedStringRegex().Matches(line))
            {
                string inner = qm.Groups[1].Value;
                foreach (Match km in KeywordTagRegex().Matches(inner))
                {
                    string kw = km.Groups[1].Value.Trim();
                    string label = km.Groups[2].Value.Trim();
                    if (!string.IsNullOrEmpty(kw) && !string.IsNullOrEmpty(label))
                    {
                        list.Add((kw, label));
                    }
                }
            }
        }
        return list;
    }

    private sealed class CsdBlock
    {
        public bool IsDescription { get; init; }
        public string StatKey { get; set; } = string.Empty;
        public List<string> RawLines { get; } = [];
        public Dictionary<string, List<string>> LangSections { get; } = new(StringComparer.Ordinal);
    }

    private static List<CsdBlock> ParseBlocks(string text)
    {
        string[] lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].EndsWith('\r'))
            {
                lines[i] = lines[i][..^1];
            }
        }

        List<CsdBlock> blocks = [];
        CsdBlock current = new() { IsDescription = false };
        string? currentLang = null;

        foreach (string line in lines)
        {
            string trimmed = line.Trim();
            bool isTopLevel = line.Length > 0 && line[0] != '\t' && line[0] != ' ';

            if (isTopLevel && (trimmed == "description" || trimmed.StartsWith("description ", StringComparison.Ordinal)))
            {
                if (current.RawLines.Count > 0)
                {
                    blocks.Add(current);
                }
                current = new CsdBlock { IsDescription = true };
                currentLang = null;
                current.RawLines.Add(line);
                continue;
            }

            if (isTopLevel && current.IsDescription && !string.IsNullOrWhiteSpace(line) && !IsDescriptionBodyLine(trimmed))
            {
                blocks.Add(current);
                current = new CsdBlock { IsDescription = false };
                currentLang = null;
                current.RawLines.Add(line);
                continue;
            }

            current.RawLines.Add(line);

            if (!current.IsDescription)
            {
                continue;
            }

            if (string.IsNullOrEmpty(current.StatKey) && !string.IsNullOrWhiteSpace(trimmed))
            {
                current.StatKey = Regex.Replace(trimmed, @"\s+", " ");
            }
            else if (IsLangHeader(trimmed))
            {
                currentLang = trimmed;
                if (!current.LangSections.ContainsKey(currentLang))
                {
                    current.LangSections[currentLang] = [];
                }
            }
            else if (currentLang != null)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    current.LangSections[currentLang].Add(line);
                }
            }
        }

        if (current.RawLines.Count > 0)
        {
            blocks.Add(current);
        }

        return blocks;
    }

    private static bool IsLangHeader(string trimmed)
        => trimmed.StartsWith("lang \"", StringComparison.Ordinal) && trimmed.EndsWith('"');

    private static bool IsDescriptionBodyLine(string trimmed)
        => trimmed.Length > 0
           && (char.IsAsciiDigit(trimmed[0])
               || trimmed[0] is '#' or '"' or '!' or '-'
               || IsLangHeader(trimmed));

    public static (string Text, Encoding Encoding, string LineEnding) DecodeWithMetadata(byte[] bytes)
    {
        Encoding encoding;
        string text;

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            encoding = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
            text = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }
        else if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
            text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }
        else
        {
            encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            text = Encoding.UTF8.GetString(bytes);
        }

        string lineEnding = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return (text, encoding, lineEnding);
    }

    private static byte[] EncodeWithMetadata(string text, Encoding encoding)
    {
        byte[] preamble = encoding.GetPreamble();
        byte[] body = encoding.GetBytes(text);
        if (preamble.Length == 0) return body;

        byte[] result = new byte[preamble.Length + body.Length];
        preamble.CopyTo(result, 0);
        body.CopyTo(result, preamble.Length);
        return result;
    }

    [GeneratedRegex("\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedStringRegex();

    [GeneratedRegex(@"\[([A-Za-z0-9_.\-:]+)\|([^\]]+)\]", RegexOptions.CultureInvariant)]
    private static partial Regex KeywordTagRegex();
}
