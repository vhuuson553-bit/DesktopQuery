using System.Globalization;

namespace DesktopSearch;

internal static class ChinesePinyin
{
    private const char FirstHan = '\u4E00';
    private const char LastHan = '\u9FA5';
    private const int HanCount = LastHan - FirstHan + 1;

    // 396 个普通话无调音节及其在 zh-CN ICU 拼音排序下严格单调递增的代表字。
    private const string Exemplars =
        "阿哎安肮凹八白扳邦包杯奔崩逼边标憋宾冰拨补擦猜参仓操册层叉拆掺昌抄车郴称吃冲抽出揣川疮吹春戳疵匆凑粗蹿崔村搓" +
        "搭呆丹当刀得灯低掂刁爹丁丢东兜督端堆吨多讹恩儿发帆方飞分丰否夫佛嘎该甘冈皋戈给根庚工勾估瓜乖关光归辊郭哈孩酣" +
        "夯毫貉黑痕亨轰侯乎花怀欢荒灰昏豁讥加尖江交阶巾茎炯纠拘捐撅军咖开刊康考苛肯坑空抠枯夸块宽匡亏坤扩垃来兰郎捞乐" +
        "雷棱哩俩连良撩列拎伶溜龙娄卢峦抡罗驴掠妈埋蛮芒猫么没门萌眯眠苗灭民名谬摸牟母拿乃男囊挠呢馁嫩能妮拈娘鸟捏您宁" +
        "牛农奴暖疟挪女哦沤趴拍潘乓抛呸喷抨批偏飘撇拼乒坡仆七掐千呛悄茄钦青穷丘区圈炔裙然瓤饶惹人扔日戎柔如阮蕊闰若撒" +
        "腮三桑搔色森僧杀筛山伤捎奢申升尸收书刷衰拴双水吮说司松搜嗽酸虽孙唆他胎坍汤涛特疼剔天挑帖厅通偷凸湍推吞托挖歪" +
        "弯汪危温翁挝乌夕虾仙乡消些心星凶休戌轩靴勋丫烟央妖掖一因应哟佣优淤鸳曰晕匝灾咱赃遭则贼怎增扎斋沾张招遮贞争之" +
        "中舟朱抓拽专妆追谆拙孜宗邹租钻嘴尊昨";

    private static readonly string[] SyllableList =
        ("A,AI,AN,ANG,AO,BA,BAI,BAN,BANG,BAO,BEI,BEN,BENG,BI,BIAN,BIAO,BIE,BIN,BING,BO,BU," +
         "CA,CAI,CAN,CANG,CAO,CE,CENG,CHA,CHAI,CHAN,CHANG,CHAO,CHE,CHEN,CHENG,CHI,CHONG,CHOU,CHU,CHUAI,CHUAN,CHUANG,CHUI,CHUN,CHUO,CI,CONG,COU,CU,CUAN,CUI,CUN,CUO," +
         "DA,DAI,DAN,DANG,DAO,DE,DENG,DI,DIAN,DIAO,DIE,DING,DIU,DONG,DOU,DU,DUAN,DUI,DUN,DUO,E,EN,ER," +
         "FA,FAN,FANG,FEI,FEN,FENG,FOU,FU,FO,GA,GAI,GAN,GANG,GAO,GE,GEI,GEN,GENG,GONG,GOU,GU,GUA,GUAI,GUAN,GUANG,GUI,GUN,GUO," +
         "HA,HAI,HAN,HANG,HAO,HE,HEI,HEN,HENG,HONG,HOU,HU,HUA,HUAI,HUAN,HUANG,HUI,HUN,HUO," +
         "JI,JIA,JIAN,JIANG,JIAO,JIE,JIN,JING,JIONG,JIU,JU,JUAN,JUE,JUN,KA,KAI,KAN,KANG,KAO,KE,KEN,KENG,KONG,KOU,KU,KUA,KUAI,KUAN,KUANG,KUI,KUN,KUO," +
         "LA,LAI,LAN,LANG,LAO,LE,LEI,LENG,LI,LIA,LIAN,LIANG,LIAO,LIE,LIN,LING,LIU,LONG,LOU,LU,LUAN,LUN,LUO,LV,LUE," +
         "MA,MAI,MAN,MANG,MAO,ME,MEI,MEN,MENG,MI,MIAN,MIAO,MIE,MIN,MING,MIU,MO,MOU,MU," +
         "NA,NAI,NAN,NANG,NAO,NE,NEI,NEN,NENG,NI,NIAN,NIANG,NIAO,NIE,NIN,NING,NIU,NONG,NU,NUAN,NUE,NUO,NV,O,OU," +
         "PA,PAI,PAN,PANG,PAO,PEI,PEN,PENG,PI,PIAN,PIAO,PIE,PIN,PING,PO,PU," +
         "QI,QIA,QIAN,QIANG,QIAO,QIE,QIN,QING,QIONG,QIU,QU,QUAN,QUE,QUN," +
         "RAN,RANG,RAO,RE,REN,RENG,RI,RONG,ROU,RU,RUAN,RUI,RUN,RUO," +
         "SA,SAI,SAN,SANG,SAO,SE,SEN,SENG,SHA,SHAI,SHAN,SHANG,SHAO,SHE,SHEN,SHENG,SHI,SHOU,SHU,SHUA,SHUAI,SHUAN,SHUANG,SHUI,SHUN,SHUO,SI,SONG,SOU,SU,SUAN,SUI,SUN,SUO," +
         "TA,TAI,TAN,TANG,TAO,TE,TENG,TI,TIAN,TIAO,TIE,TING,TONG,TOU,TU,TUAN,TUI,TUN,TUO," +
         "WA,WAI,WAN,WANG,WEI,WEN,WENG,WO,WU,XI,XIA,XIAN,XIANG,XIAO,XIE,XIN,XING,XIONG,XIU,XU,XUAN,XUE,XUN," +
         "YA,YAN,YANG,YAO,YE,YI,YIN,YING,YO,YONG,YOU,YU,YUAN,YUE,YUN," +
         "ZA,ZAI,ZAN,ZANG,ZAO,ZE,ZEI,ZEN,ZENG,ZHA,ZHAI,ZHAN,ZHANG,ZHAO,ZHE,ZHEN,ZHENG,ZHI,ZHONG,ZHOU,ZHU,ZHUA,ZHUAI,ZHUAN,ZHUANG,ZHUI,ZHUN,ZHUO,ZI,ZONG,ZOU,ZU,ZUAN,ZUI,ZUN,ZUO")
        .Split(',');

    // 高频办公文件名多音字补充读音
    private static readonly Dictionary<char, string[]> Polyphones = new()
    {
        ['重'] = ["ZHONG", "CHONG"],
        ['长'] = ["CHANG", "ZHANG"],
        ['行'] = ["XING", "HANG"],
        ['会'] = ["HUI", "KUAI"],
        ['调'] = ["DIAO", "TIAO"],
        ['参'] = ["CAN", "SHEN", "CEN"],
        ['单'] = ["DAN", "SHAN", "CHAN"],
        ['厦'] = ["XIA", "SHA"],
        ['藏'] = ["CANG", "ZANG"],
        ['朝'] = ["CHAO", "ZHAO"],
        ['省'] = ["SHENG", "XING"],
        ['率'] = ["LV", "LU", "SHUAI"],
        ['乐'] = ["LE", "YUE"],
        ['都'] = ["DU", "DOU"],
        ['区'] = ["QU", "OU"],
        ['查'] = ["CHA", "ZHA"],
        ['曾'] = ["ZENG", "CENG"],
        ['解'] = ["JIE", "XIE"],
        ['仇'] = ["CHOU", "QIU"],
        ['秘'] = ["MI", "BI"],
        ['传'] = ["CHUAN", "ZHUAN"],
        ['弹'] = ["DAN", "TAN"],
        ['强'] = ["QIANG", "JIANG"],
        ['宿'] = ["SU", "XIU"],
        ['校'] = ["XIAO", "JIAO"],
        ['属'] = ["SHU", "ZHU"],
        ['便'] = ["BIAN", "PIAN"],
        ['系'] = ["XI", "JI"],
        ['觉'] = ["JUE", "JIAO"],
        ['还'] = ["HAI", "HUAN"],
        ['给'] = ["GEI", "JI"],
        ['奇'] = ["QI", "JI"],
        ['卡'] = ["KA", "QIA"],
        ['模'] = ["MO", "MU"],
        ['柏'] = ["BAI", "BO"],
        ['朴'] = ["PU", "PIAO"],
        ['薄'] = ["BAO", "BO"],
        ['提'] = ["TI", "DI"],
        ['折'] = ["ZHE", "SHE"],
        ['稽'] = ["JI", "QI"]
    };

    private static readonly Lazy<ushort[]> Table = new(BuildTable, isThreadSafe: true);

    private static ushort[] BuildTable()
    {
        var compare = CultureInfo.GetCultureInfo("zh-CN").CompareInfo;
        var count = Exemplars.Length;
        var pairs = new (ulong Key, ushort Index)[count];
        for (var i = 0; i < count; i++)
            pairs[i] = (PrimarySortWeight(compare, Exemplars[i]), (ushort)i);
        Array.Sort(pairs, static (a, b) => a.Key.CompareTo(b.Key));

        var keys = new ulong[count];
        var indices = new ushort[count];
        for (var i = 0; i < count; i++)
        {
            keys[i] = pairs[i].Key;
            indices[i] = pairs[i].Index;
        }

        var map = new ushort[HanCount];
        Span<char> single = stackalloc char[1];
        for (var code = 0; code < HanCount; code++)
        {
            single[0] = (char)(FirstHan + code);
            var weight = PrimarySortWeight(compare, single[0]);
            var pos = Array.BinarySearch(keys, weight);
            if (pos < 0)
                pos = Math.Max(0, ~pos - 1);
            map[code] = indices[pos];
        }
        return map;
    }

    private static ulong PrimarySortWeight(CompareInfo compare, char c)
    {
        var data = compare.GetSortKey(c.ToString(), CompareOptions.None).KeyData;
        ulong value = 0;
        var shift = 56;
        for (var i = 0; i < data.Length && data[i] != 1 && shift >= 0; i++, shift -= 8)
            value |= (ulong)data[i] << shift;
        return value;
    }

    public static bool IsChinese(char c) => c is >= FirstHan and <= LastHan;

    public static bool ContainsChinese(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
            if (IsChinese(c))
                return true;
        return false;
    }

    // 至少 2 个 ASCII 字符、含字母且仅由字母和数字组成时才启用拼音匹配，避免单字母或符号误伤。
    public static bool IsAsciiPinyinCandidate(ReadOnlySpan<char> term)
    {
        if (term.Length < 2)
            return false;
        var hasLetter = false;
        foreach (var c in term)
        {
            if (char.IsAsciiLetter(c))
                hasLetter = true;
            else if (!char.IsAsciiDigit(c))
                return false;
        }
        return hasLetter;
    }

    public static string[] GetReadings(char c)
    {
        if (!IsChinese(c))
            return [];
        if (Polyphones.TryGetValue(c, out var poly))
            return poly;
        var primary = SyllableList[Table.Value[c - FirstHan]];
        return primary switch
        {
            "LV" => ["LV", "LU"],
            "NV" => ["NV", "NU"],
            "LUE" => ["LUE", "LVE"],
            "NUE" => ["NUE", "NVE"],
            _ => [primary]
        };
    }

    // 将中文文件名的全拼、声母首字母以及多音字邻接二元组编码进 FTS5 键集合。
    public static void AddIndexKeys(string foldedName, HashSet<ulong> keys, Func<uint, uint, ulong> makePair)
    {
        string[]? prevTokens = null;
        for (var i = 0; i < foldedName.Length; i++)
        {
            var c = foldedName[i];
            string[]? currentTokens;
            if (IsChinese(c))
            {
                currentTokens = GetReadings(c);
                foreach (var syl in currentTokens)
                {
                    for (var j = 0; j < syl.Length; j++)
                    {
                        keys.Add(syl[j]);
                        if (j > 0)
                            keys.Add(makePair(syl[j - 1], syl[j]));
                    }
                }
            }
            else if (char.IsAsciiLetterOrDigit(c))
            {
                var upper = char.ToUpperInvariant(c);
                currentTokens = [upper.ToString()];
            }
            else
            {
                prevTokens = null;
                continue;
            }

            if (prevTokens is not null)
            {
                foreach (var prev in prevTokens)
                {
                    foreach (var curr in currentTokens)
                    {
                        // 声母接声母/下一字首字母（如 wx、xmbg）
                        keys.Add(makePair(prev[0], curr[0]));
                        // 全拼尾字母接下一字首字母（如 weixin、xiangmu、weixin2026）
                        keys.Add(makePair(prev[^1], curr[0]));
                    }
                }
            }
            prevTokens = currentTokens;
        }
    }

    public static bool TryMatch(ReadOnlySpan<char> text, ReadOnlySpan<char> term, out int matchStart, out int matchLength)
    {
        matchStart = -1;
        matchLength = 0;
        if (!IsAsciiPinyinCandidate(term) || !ContainsChinese(text) || term.Length > 64)
            return false;

        Span<char> upperTerm = stackalloc char[term.Length];
        for (var i = 0; i < term.Length; i++)
            upperTerm[i] = char.ToUpperInvariant(term[i]);

        for (var start = 0; start < text.Length; start++)
        {
            var ch = text[start];
            if (!IsChinese(ch) && char.ToUpperInvariant(ch) != upperTerm[0])
                continue;

            var end = MatchFrom(text, start, upperTerm);
            if (end > start)
            {
                // 确保匹配区间内至少包含一个汉字，纯英文子串已由外层 IndexOf 处理
                if (ContainsChinese(text[start..end]))
                {
                    matchStart = start;
                    matchLength = end - start;
                    return true;
                }
            }
        }
        return false;
    }

    private static int MatchFrom(ReadOnlySpan<char> text, int start, ReadOnlySpan<char> upperTerm)
    {
        var maxText = Math.Min(text.Length - start, upperTerm.Length);
        var stateStride = upperTerm.Length + 1;
        var stateCount = (maxText + 1) * stateStride;
        var visited = stateCount <= 2048 ? stackalloc byte[stateCount] : new byte[stateCount];
        visited.Clear();
        return Step(text, start, maxText, upperTerm, 0, 0, stateStride, visited);
    }

    private static int Step(ReadOnlySpan<char> text, int baseIndex, int maxOffset, ReadOnlySpan<char> term,
        int offset, int qi, int stride, Span<byte> visited)
    {
        if (qi == term.Length)
            return baseIndex + offset;
        if (offset >= maxOffset)
            return -1;

        var stateIdx = offset * stride + qi;
        if (visited[stateIdx] != 0)
            return -1;
        visited[stateIdx] = 1;

        var ch = text[baseIndex + offset];
        var remaining = term[qi..];
        if (IsChinese(ch))
        {
            var readings = GetReadings(ch);
            foreach (var syl in readings)
            {
                var sylSpan = syl.AsSpan();
                // 1. 完整音节消费并继续匹配后续字符（如 "weixin" 中的 "wei"）
                if (sylSpan.Length < remaining.Length && remaining.StartsWith(sylSpan, StringComparison.Ordinal))
                {
                    var res = Step(text, baseIndex, maxOffset, term, offset + 1, qi + sylSpan.Length, stride, visited);
                    if (res >= 0)
                        return res;
                }
                // 2. 末尾音节匹配：若已有前置字命中（qi > 0）允许音节前缀（如 "weix"），单字（qi == 0）要求完整音节（如 "da" -> 大，不误伤 dang）
                if (qi > 0 ? sylSpan.StartsWith(remaining, StringComparison.Ordinal) : sylSpan.Equals(remaining, StringComparison.Ordinal))
                {
                    return baseIndex + offset + 1;
                }
                // 3. 声母首字母消费（如 "wx"、"xmbg"）
                if (sylSpan[0] == remaining[0] && remaining.Length > 1)
                {
                    var res = Step(text, baseIndex, maxOffset, term, offset + 1, qi + 1, stride, visited);
                    if (res >= 0)
                        return res;
                }
            }
            return -1;
        }

        if (char.ToUpperInvariant(ch) == remaining[0])
            return Step(text, baseIndex, maxOffset, term, offset + 1, qi + 1, stride, visited);

        return -1;
    }
}
