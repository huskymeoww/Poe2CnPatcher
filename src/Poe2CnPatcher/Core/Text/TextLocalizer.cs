using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenccNetLib;

namespace Poe2CnPatcher.Core.Text;

public sealed partial class TextLocalizer
{
    private readonly Opencc _opencc;
    private readonly Dictionary<string, string> _keywordToCnLabel = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _keywordPairToCnLabel = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string From, string To)> _preRules = [];
    private readonly List<(string From, string To)> _postRules = [];

    public int KeywordRuleCount => _keywordToCnLabel.Count + _keywordPairToCnLabel.Count;

    public int PreRuleCount => _preRules.Count;

    public int PostRuleCount => _postRules.Count;

    public TextLocalizer(
        IReadOnlyDictionary<string, string>? autoPhraseGlossary = null,
        string? customGlossaryPath = null,
        IReadOnlyDictionary<string, string>? keywordToCnLabel = null,
        IReadOnlyDictionary<string, string>? keywordPairToCnLabel = null)
    {
        _opencc = new Opencc("t2s");

        if (keywordToCnLabel != null)
        {
            foreach ((string kw, string label) in keywordToCnLabel)
            {
                if (!string.IsNullOrWhiteSpace(kw) && !string.IsNullOrWhiteSpace(label))
                {
                    _keywordToCnLabel[kw] = label;
                }
            }
        }

        if (keywordPairToCnLabel != null)
        {
            foreach ((string pairKey, string label) in keywordPairToCnLabel)
            {
                if (!string.IsNullOrWhiteSpace(pairKey) && !string.IsNullOrWhiteSpace(label))
                {
                    _keywordPairToCnLabel[pairKey] = label;
                }
            }
        }

        Dictionary<string, string> preMap = new(StringComparer.Ordinal);
        Dictionary<string, string> postMap = new(StringComparer.Ordinal);

        foreach ((string k, string v) in GetBuiltinTwToCnTerms())
        {
            preMap[k] = v;
        }
        foreach ((string k, string v) in GetBuiltinPostSimplifiedFixes())
        {
            postMap[k] = v;
        }

        if (autoPhraseGlossary != null)
        {
            foreach ((string tw, string sc) in autoPhraseGlossary)
            {
                if (tw.Length >= 3 && !string.IsNullOrWhiteSpace(sc) && !string.Equals(tw, sc, StringComparison.Ordinal))
                {
                    preMap[tw] = sc;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(customGlossaryPath) && File.Exists(customGlossaryPath))
        {
            string json = File.ReadAllText(customGlossaryPath, Encoding.UTF8);
            Dictionary<string, string>? custom = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (custom != null)
            {
                foreach ((string k, string v) in custom)
                {
                    if (!string.IsNullOrEmpty(k))
                    {
                        preMap[k] = v;
                    }
                }
            }
        }

        _preRules.AddRange(preMap.OrderByDescending(kv => kv.Key.Length).Select(kv => (kv.Key, kv.Value)));
        _postRules.AddRange(postMap.OrderByDescending(kv => kv.Key.Length).Select(kv => (kv.Key, kv.Value)));
    }

    public string ConvertGameText(string input)
    {
        if (string.IsNullOrEmpty(input) || !ContainsCjk(input))
        {
            return input;
        }

        StringBuilder sb = new(input.Length);
        int lastIndex = 0;

        foreach (Match m in ProtectedTokenRegex().Matches(input))
        {
            if (m.Index > lastIndex)
            {
                sb.Append(ConvertPlainSegment(input[lastIndex..m.Index]));
            }

            if (m.Groups["kw"].Success && m.Groups["disp"].Success)
            {
                string kw = m.Groups["kw"].Value;
                string origDisp = m.Groups["disp"].Value;
                string trimmedDisp = origDisp.Trim();
                string pairKey = string.Concat(kw.Trim(), "\u001F", trimmedDisp);
                string localizedDisp;

                if (_keywordPairToCnLabel.TryGetValue(pairKey, out string? exactPairLabel))
                {
                    localizedDisp = exactPairLabel;
                }
                else if (_keywordToCnLabel.TryGetValue(kw, out string? officialLabel)
                         && trimmedDisp.Length <= officialLabel.Length + 2
                         && !HasNegationPrefixConflict(trimmedDisp, officialLabel))
                {
                    localizedDisp = officialLabel;
                }
                else
                {
                    localizedDisp = ConvertPlainSegment(origDisp);
                }

                sb.Append('[');
                sb.Append(kw);
                sb.Append('|');
                sb.Append(localizedDisp);
                sb.Append(']');
            }
            else
            {
                sb.Append(m.Value);
            }

            lastIndex = m.Index + m.Length;
        }

        if (lastIndex < input.Length)
        {
            sb.Append(ConvertPlainSegment(input[lastIndex..]));
        }

        return sb.ToString();
    }

    private string ConvertPlainSegment(string segment)
    {
        if (string.IsNullOrEmpty(segment) || !ContainsCjk(segment))
        {
            return segment;
        }

        string text = segment;

        foreach (var (from, to) in _preRules)
        {
            if (text.Contains(from, StringComparison.Ordinal))
            {
                text = text.Replace(from, to, StringComparison.Ordinal);
            }
        }

        text = _opencc.Convert(text);

        foreach (var (from, to) in _postRules)
        {
            if (text.Contains(from, StringComparison.Ordinal))
            {
                text = text.Replace(from, to, StringComparison.Ordinal);
            }
        }

        return text;
    }

    private static bool HasNegationPrefixConflict(string origDisp, string candidateLabel)
    {
        bool origNeg = origDisp.Length > 0 && origDisp[0] is '非' or '未' or '无' or '無' or '不';
        bool candNeg = candidateLabel.Length > 0 && candidateLabel[0] is '非' or '未' or '无' or '無' or '不';
        return origNeg && !candNeg;
    }

    private static bool ContainsCjk(string s)
    {
        foreach (char c in s)
        {
            if ((c >= 0x4E00 && c <= 0x9FFF) || (c >= 0x3400 && c <= 0x4DBF) || (c >= 0xF900 && c <= 0xFAFF))
            {
                return true;
            }
        }
        return false;
    }

    [GeneratedRegex(@"\[(?<kw>[A-Za-z0-9_.\-:]+)\|(?<disp>[^\]]*)\]|</?[A-Za-z0-9_]+(?:=[^>]*)?>|\{\d+(?::[^}]*)?\}", RegexOptions.CultureInvariant)]
    private static partial Regex ProtectedTokenRegex();

    private static IEnumerable<(string Tw, string Cn)> GetBuiltinTwToCnTerms() =>
    [
        ("流亡黯道2", "流放之路：降临"),
        ("流亡黯道 2", "流放之路：降临"),
        ("流亡黯道", "流放之路"),
        ("流亡者", "流放者"),
        ("藏身處", "藏身处"),
        ("倉庫頁", "仓库页"),
        ("公會倉庫", "公会仓库"),
        ("市集", "市集"),
        ("組隊", "组队"),
        ("設定", "设置"),
        ("預設", "默认"),
        ("確認", "确认"),
        ("登入", "登录"),
        ("登出", "登出"),
        ("帳號", "账号"),
        ("帳戶", "账号"),
        ("伺服器", "服务器"),
        ("延遲", "延迟"),
        ("幀率", "帧率"),
        ("解析度", "分辨率"),
        ("垂直同步", "垂直同步"),
        ("鍵盤", "键盘"),
        ("滑鼠", "鼠标"),
        ("控制器", "手柄"),
        ("搖桿", "手柄"),
        ("螢幕", "屏幕"),
        ("熒幕", "屏幕"),
        ("顯示卡", "显卡"),
        ("記憶體", "内存"),
        ("硬體", "硬件"),
        ("軟體", "软件"),
        ("介面", "界面"),
        ("選單", "菜单"),
        ("清單", "列表"),
        ("搜尋", "搜索"),
        ("訊息", "消息"),
        ("資訊", "信息"),
        ("網路", "网络"),
        ("連線", "连接"),
        ("斷線", "断线"),
        ("資料夾", "文件夹"),
        ("檔案", "文件"),
        ("視窗", "窗口"),
        ("全螢幕", "全屏"),
        ("無邊框", "无边框"),
        ("停用", "禁用"),
        ("啟用", "启用"),
        ("游標", "光标"),
        ("捲動", "滚动"),
        ("點擊", "点击"),
        ("滑動", "滑动"),

        ("崇高石", "崇高石"),
        ("神聖石", "神圣石"),
        ("混沌石", "混沌石"),
        ("點金石", "点金石"),
        ("富豪石", "富豪石"),
        ("蛻變石", "蜕变石"),
        ("增幅石", "增幅石"),
        ("瓦爾寶珠", "瓦尔宝珠"),
        ("機會石", "机会石"),
        ("無效石", "剥离石"),
        ("卡蘭德的魔鏡", "卡兰德的魔镜"),
        ("知識卷軸", "知识卷轴"),
        ("磨刀石", "磨刀石"),
        ("護甲片", "护甲片"),
        ("工匠石", "工匠石"),
        ("寶石匠的稜鏡", "宝石匠的棱镜"),
        ("玻璃彈珠", "玻璃弹珠"),
        ("奧術師的蝕刻器", "奥术师的蚀刻器"),
        ("神聖祝福", "神圣祝福"),
        ("探險通貨", "探险通货"),
        ("通貨", "通货"),

        ("精魂", "精魂"),
        ("能量護盾", "能量护盾"),
        ("閃避值", "闪避值"),
        ("護甲值", "护甲值"),
        ("暴擊率", "暴击率"),
        ("暴擊傷害加成", "暴击伤害加成"),
        ("暴擊", "暴击"),
        ("命中值", "命中值"),
        ("投射物", "投射物"),
        ("召喚物", "召唤物"),
        ("圖騰", "图腾"),
        ("陷阱", "陷阱"),
        ("地雷", "地雷"),
        ("光環", "光环"),
        ("詛咒", "诅咒"),
        ("印記", "印记"),
        ("戰吼", "战吼"),
        ("輔助寶石", "辅助宝石"),
        ("技能寶石", "技能宝石"),
        ("精魂寶石", "精魂宝石"),
        ("天賦樹", "天赋树"),
        ("核心天賦", "核心天赋"),
        ("昇華", "升华"),
        ("傳奇", "传奇"),
        ("稀有", "稀有"),
        ("魔法", "魔法"),
        ("普通", "普通"),
        ("詞綴", "词缀"),
        ("前綴", "前缀"),
        ("後綴", "后缀"),
        ("基底詞綴", "基底词缀"),
        ("已汙染", "已腐化"),
        ("汙染", "腐化"),
        ("品質", "品质"),
        ("插槽", "插槽"),

        ("點燃", "点燃"),
        ("冰凍", "冰冻"),
        ("冰緩", "冰缓"),
        ("感電", "感电"),
        ("觸電", "触电"),
        ("流血", "流血"),
        ("中毒", "中毒"),
        ("暈眩", "眩晕"),
        ("重度暈眩", "重度眩晕"),
        ("釘身", "钉身"),
        ("破甲", "破甲"),
        ("致盲", "致盲"),
        ("癱瘓", "瘫痪"),
        ("元素異常狀態", "元素异常状态"),
        ("異常狀態", "异常状态"),

        ("異界地圖", "异界地图"),
        ("換界石", "换界石"),
        ("輿圖", "舆图"),
        ("碑牌", "碑牌"),
        ("祭壇", "祭坛"),
        ("裂痕", "裂隙"),
        ("譫妄", "惊悸迷雾"),
        ("探險", "先祖秘藏"),
        ("儀式", "驱灵仪式"),
        ("神廟", "神庙"),
        ("試煉", "试炼"),
        ("絲克瑪的試煉", "丝克玛的试炼"),
        ("混沌試煉", "混沌试炼"),

        ("物件", "物品"),
        ("裝備", "装备"),
        ("藥劑", "药剂"),
        ("護符", "护符"),
        ("戒指", "戒指"),
        ("項鍊", "项链"),
        ("腰帶", "腰带"),
        ("法杖", "法杖"),
        ("長杖", "长杖"),
        ("權杖", "权杖"),
        ("細杖", "细杖"),
        ("十字弓", "战弩"),
        ("弓", "弓"),
        ("箭袋", "箭袋"),
        ("巨錘", "巨锤"),
        ("單手錘", "单手锤"),
        ("雙手錘", "双手锤"),
        ("聚能器", "法器")
    ];

    private static IEnumerable<(string Wrong, string Right)> GetBuiltinPostSimplifiedFixes() =>
    [
        ("预设", "默认"),
        ("滑鼠", "鼠标"),
        ("荧幕", "屏幕"),
        ("萤幕", "屏幕"),
        ("软体", "软件"),
        ("硬体", "硬件"),
        ("资料夹", "文件夹"),
        ("档案", "文件"),
        ("帐户", "账号"),
        ("帐号", "账号"),
        ("讯息", "消息"),
        ("资讯", "信息"),
        ("连线", "连接"),
        ("断线", "断线"),
        ("伺服器", "服务器"),
        ("晕眩", "眩晕"),
        ("暴击机率", "暴击率"),
        ("机率", "几率"),
        ("范本", "模板"),
        ("介面", "界面"),
        ("菜单", "菜单"),
        ("选单", "菜单"),
        ("清单", "列表"),
        ("搜寻", "搜索"),
        ("启用", "启用"),
        ("停用", "禁用"),
        ("已污染", "已腐化"),
        ("技能石", "技能宝石"),
        ("結束", "结束"),
        ("显着", "显著")
    ];
}
