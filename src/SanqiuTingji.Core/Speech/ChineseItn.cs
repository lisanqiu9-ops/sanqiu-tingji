using System.Text;
using System.Text.RegularExpressions;

namespace SanqiuTingji.Speech;

/// Lightweight, dependency-free Chinese Inverse Text Normalization (ITN) for local ASR output:
/// 1) Fixes known over-normalization quirks (e.g. "周4" -> "周四", "星期3" -> "星期三").
/// 2) Normalizes spoken Chinese percentages, decimals, version numbers, four-digit years, negatives,
///    and measured/engineering/power-grid quantities while protecting idioms and fixed collocations.
public static class ChineseItn
{
    private static readonly Regex WeekdayDigitFix = new(
        @"(周|星期|礼拜)([1-6])(?![0-9])",
        RegexOptions.Compiled);

    private static readonly string[] ProtectedWords =
    [
        "十分", "十足", "十字", "十全", "十拿九稳", "十万火急", "十之八九",
        "千万", "千方百计", "千秋", "千里", "成千上万",
        "万一", "万能", "万物", "万岁", "万分", "万事", "万无一失",
        "百度", "百科", "百姓", "百货", "百发百中",
        "一般", "一定", "一起", "一直", "一样", "一些", "一下", "一边", "一切", "一致",
        "一共", "一概", "一律", "一再", "一贯", "一味", "一经", "一旦", "一连", "一并",
        "一齐", "一向", "一时", "一早", "一旁", "一头", "一身", "一手", "一口", "一刀切",
        "一辈子", "一会儿", "一下子", "一方面", "一心一意", "一举两得", "一五一十",
        "一清二楚", "一模一样", "一帆风顺", "一马当先", "一目了然", "一步到位", "一蹴而就",
        "二氧化碳", "一氧化碳", "三心二意", "三言两语", "三思", "三番两次",
        "四面八方", "四通八达", "五颜六色", "五花八门", "七上八下", "八九不离十", "九牛一毛",
        "星期一", "星期二", "星期三", "星期四", "星期五", "星期六",
        "周一", "周二", "周三", "周四", "周五", "周六",
        "礼拜一", "礼拜二", "礼拜三", "礼拜四", "礼拜五", "礼拜六",
        "初一", "初二", "初三", "初四", "初五", "初六", "初七", "初八", "初九", "初十",
        "大一", "大二", "大三", "大四", "高一", "高二", "高三", "研一", "研二", "研三",
        "零散", "零件", "零食", "零钱", "零碎", "零星", "清零", "归零",
        "两旁", "两侧", "两边", "两头", "两手", "两者", "两全", "两难", "两极",
        "两点", "一点", "有点", "差点", "早点", "晚点", "快点", "慢点", "重点", "亮点",
        "特点", "优点", "缺点", "差点儿", "一点儿", "一点点", "三秋",
    ];

    private static readonly string[] TimePrefixes =
    [
        "早上", "上午", "中午", "下午", "晚上", "凌晨", "傍晚", "夜里", "半夜",
        "今早", "今晚", "明早", "明晚", "昨早", "昨晚", "每天", "今天", "明天", "昨天", "后天", "前天", "大约",
    ];

    // Ordered longest-first so compound units (e.g. "千瓦时", "万千瓦", "千伏安") match before shorter prefixes.
    private static readonly string[] MeasuredUnits =
    [
        "千瓦时", "万千瓦", "兆伏安", "千伏安", "平方公里", "平方米", "立方米", "摄氏度",
        "千伏", "兆瓦", "吉瓦", "千瓦", "安培", "赫兹", "千赫", "兆赫", "毫秒", "微秒", "纳秒",
        "分钟", "小时", "毫米", "厘米", "公里", "千米", "千克", "公斤", "毫升", "牛米", "勒克斯",
        "万元", "亿元", "元", "块", "米", "克", "斤", "吨", "升", "度", "伏", "瓦", "安",
        "倍", "折", "层", "楼", "页", "章", "节", "条", "项", "版", "代", "级", "档", "帧", "核",
        "次", "遍", "轮", "天", "周", "月", "年", "号", "日", "秒", "台", "套", "座", "个", "位", "份",
        "kWh", "MWh", "MW", "GW", "kW", "kV", "kVA", "MVA", "KB", "MB", "GB", "TB", "Hz", "kHz", "MHz", "GHz", "ms", "dB",
    ];

    public static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;

        // 1. Repair weekday over-normalization from built-in ASR ITN (e.g. "周4前" -> "周四前").
        var s = WeekdayDigitFix.Replace(text, m => m.Groups[1].Value + DigitToChineseWeekday(m.Groups[2].Value[0]));

        if (!ContainsChineseNumeral(s)) return s;

        var protectedMask = BuildProtectedMask(s);
        var sb = new StringBuilder(s.Length);
        var i = 0;
        var len = s.Length;

        while (i < len)
        {
            if (protectedMask[i])
            {
                sb.Append(s[i++]);
                continue;
            }

            // 2. Percentages & per-mille: 百分之八十五点六 -> 85.6%, 千分之五 -> 5‰
            if (i + 3 < len && ((s[i] == '百' && s[i + 1] == '分' && s[i + 2] == '之')
                             || (s[i] == '千' && s[i + 1] == '分' && s[i + 2] == '之')))
            {
                var sym = s[i] == '百' ? '%' : '‰';
                if (TryParseNumberOrDecimal(s, protectedMask, i + 3, sb, forceSingle: true, out var num, out var end))
                {
                    sb.Append(num).Append(sym);
                    i = end;
                    continue;
                }
            }

            // 3. Negative number: 负三点五 -> -3.5
            if (s[i] == '负' && i + 1 < len && !protectedMask[i + 1] && IsNumeralChar(s[i + 1]))
            {
                if (TryParseNumberOrDecimal(s, protectedMask, i + 1, sb, forceSingle: true, out var num, out var end))
                {
                    sb.Append('-').Append(num);
                    i = end;
                    continue;
                }
            }

            // 4. Four-digit spoken year: 二零二六年 -> 2026年
            if (i + 4 < len && s[i + 4] == '年' && !AnyProtected(protectedMask, i, 4) && AllPureDigits(s, i, 4))
            {
                for (var k = 0; k < 4; k++) sb.Append(PureDigitValue(s[i + k]));
                sb.Append('年');
                i += 5;
                continue;
            }

            // 5. General number / decimal / version / time
            if (IsNumeralChar(s[i]))
            {
                if (TryParseNumberOrDecimal(s, protectedMask, i, sb, forceSingle: false, out var num, out var end))
                {
                    sb.Append(num);
                    i = end;
                    continue;
                }
                // Preserve 2-digit approximators like "三五天", "七八个", "一两个" untouched.
                var run = i;
                while (run < len && !protectedMask[run] && IsPureDigit(s[run])) run++;
                if (run - i == 2 && (run >= len || s[run] != '点'))
                {
                    sb.Append(s, i, 2);
                    i = run;
                    continue;
                }
            }

            sb.Append(s[i++]);
        }

        return sb.ToString();
    }

    private static bool TryParseNumberOrDecimal(
        string s, bool[] protectedMask, int start, StringBuilder outSoFar, bool forceSingle,
        out string formatted, out int end)
    {
        formatted = "";
        end = start;
        var len = s.Length;
        var cur = start;
        while (cur < len && !protectedMask[cur] && IsNumeralChar(s[cur]))
        {
            // Stop before compound units that start with a Chinese scale character (e.g. "十千伏" -> 10 + 千伏, "三百二十万千瓦" -> 320 + 万千瓦).
            if (cur > start && StartsWithScaleUnit(s, cur)) break;
            cur++;
        }
        if (cur == start) return false;

        var slice = s.AsSpan(start, cur - start);

        // Check decimal or version sequence: <int>点<digits>(点<digits>)*
        var isTimeContext = EndsWithAny(outSoFar, TimePrefixes)
            || (cur + 1 < len && s[cur + 1] is '半' or '刻' or '整' or '钟');
        if (cur < len && s[cur] == '点' && !isTimeContext)
        {
            var fracParts = new List<string>();
            var cursor = cur;
            while (cursor < len && s[cursor] == '点')
            {
                var fStart = cursor + 1;
                var fEnd = fStart;
                while (fEnd < len && !protectedMask[fEnd] && IsPureDigit(s[fEnd]) && s[fEnd] != '两') fEnd++;
                if (fEnd == fStart) break;
                // Avoid turning "九点十五分" into "9.15分" when followed by 分/刻/钟.
                if (fracParts.Count == 0 && fEnd < len && s[fEnd] is '分' or '刻' or '钟') break;
                var part = new char[fEnd - fStart];
                for (var k = 0; k < part.Length; k++) part[k] = (char)('0' + PureDigitValue(s[fStart + k]));
                fracParts.Add(new string(part));
                cursor = fEnd;
            }
            if (fracParts.Count > 0 && TryParseInteger(slice, out var intVal))
            {
                formatted = intVal.ToString() + "." + string.Join('.', fracParts);
                end = cursor;
                return true;
            }
        }

        // Handle clock time like "下午三点二十" -> "下午3点20"
        if (cur < len && s[cur] == '点' && isTimeContext && TryParseInteger(slice, out var hour) && hour <= 24)
        {
            var minStart = cur + 1;
            var minEnd = minStart;
            while (minEnd < len && !protectedMask[minEnd] && IsNumeralChar(s[minEnd])) minEnd++;
            if (minEnd > minStart && TryParseInteger(s.AsSpan(minStart, minEnd - minStart), out var minute) && minute < 60)
            {
                formatted = $"{hour}点{minute:D2}";
                end = minEnd;
                return true;
            }
            formatted = hour.ToString();
            end = cur;
            return true;
        }

        // Single bare Chinese digit without a measured unit is kept as Chinese (e.g. "一个人" vs "10千伏").
        if (slice.Length == 1 && IsPureDigit(slice[0]))
        {
            if (!forceSingle && !StartsWithUnit(s, cur)) return false;
            formatted = PureDigitValue(slice[0]).ToString();
            end = cur;
            return true;
        }

        // Pure multi-digit string (e.g. "二零二六") only converts when >= 3 digits (already handled for years above)
        // or when explicitly forced. Two pure digits like "三五" are approximators and skipped.
        if (AllPureDigits(s, start, slice.Length))
        {
            if (slice.Length <= 2 && !forceSingle) return false;
            var chars = new char[slice.Length];
            for (var k = 0; k < slice.Length; k++) chars[k] = (char)('0' + PureDigitValue(slice[k]));
            formatted = new string(chars);
            end = cur;
            return true;
        }

        // Structured Chinese integer (contains 十/百/千/万/亿): e.g. "三百二十", "十五", "八十五".
        // Avoid converting standalone scale chars like "万" or "千" or "十" without context unless >= 2 chars or unit-followed.
        if (slice.Length == 1 && slice[0] is '十' or '百' or '千' or '万' or '亿')
        {
            if (slice[0] == '十' && (forceSingle || StartsWithUnit(s, cur)))
            {
                formatted = "10";
                end = cur;
                return true;
            }
            return false;
        }

        if (!TryParseInteger(slice, out var value)) return false;
        // Require either >= 10, forced, or followed by a known unit.
        if (value < 10 && !forceSingle && !StartsWithUnit(s, cur)) return false;
        formatted = value.ToString();
        end = cur;
        return true;
    }

    internal static bool TryParseInteger(ReadOnlySpan<char> span, out long result)
    {
        result = 0;
        if (span.Length == 0) return false;
        long total = 0, section = 0, number = 0;
        var hasValue = false;

        foreach (var ch in span)
        {
            if (IsPureDigit(ch))
            {
                number = PureDigitValue(ch);
                hasValue = true;
            }
            else if (ch is '十' or '百' or '千')
            {
                long unit = ch switch { '十' => 10, '百' => 100, _ => 1000 };
                if (!hasValue) number = 1; // e.g. "十五" -> 1*10 + 5
                section += number * unit;
                number = 0;
                hasValue = false;
            }
            else if (ch is '万' or '亿')
            {
                long scale = ch == '万' ? 10_000 : 100_000_000;
                section += number;
                if (section == 0) section = 1;
                total += section * scale;
                section = 0;
                number = 0;
                hasValue = false;
            }
            else
            {
                return false;
            }
        }
        result = total + section + number;
        return true;
    }

    private static bool[] BuildProtectedMask(string s)
    {
        var mask = new bool[s.Length];
        foreach (var w in ProtectedWords)
        {
            var idx = 0;
            while ((idx = s.IndexOf(w, idx, StringComparison.Ordinal)) >= 0)
            {
                for (var k = 0; k < w.Length; k++) mask[idx + k] = true;
                idx += 1;
            }
        }
        return mask;
    }

    private static bool AnyProtected(bool[] mask, int start, int count)
    {
        for (var i = 0; i < count; i++) if (mask[start + i]) return true;
        return false;
    }

    private static readonly string[] ScalePrefixedUnits =
    [
        "千瓦时", "万千瓦", "千伏安", "千伏", "千瓦", "千克", "千米", "千赫", "万元", "亿元",
    ];

    private static bool StartsWithScaleUnit(string s, int index)
    {
        if (index >= s.Length) return false;
        var rem = s.AsSpan(index);
        foreach (var u in ScalePrefixedUnits)
            if (rem.StartsWith(u, StringComparison.Ordinal)) return true;
        return false;
    }

    private static bool StartsWithUnit(string s, int index)
    {
        if (index >= s.Length) return false;
        var rem = s.AsSpan(index);
        foreach (var u in MeasuredUnits)
            if (rem.StartsWith(u, StringComparison.Ordinal)) return true;
        return false;
    }

    private static bool EndsWithAny(StringBuilder sb, string[] suffixes)
    {
        foreach (var suf in suffixes)
        {
            if (sb.Length < suf.Length) continue;
            var match = true;
            for (var i = 0; i < suf.Length; i++)
                if (sb[sb.Length - suf.Length + i] != suf[i]) { match = false; break; }
            if (match) return true;
        }
        return false;
    }

    private static bool ContainsChineseNumeral(string s)
    {
        foreach (var ch in s)
            if (IsNumeralChar(ch)) return true;
        return false;
    }

    private static bool IsNumeralChar(char c) => IsPureDigit(c) || c is '十' or '百' or '千' or '万' or '亿';
    private static bool IsPureDigit(char c) => c is '零' or '〇' or '一' or '二' or '两' or '三' or '四' or '五' or '六' or '七' or '八' or '九';

    private static bool AllPureDigits(string s, int start, int count)
    {
        for (var i = 0; i < count; i++)
            if (!IsPureDigit(s[start + i]) || s[start + i] == '两') return false;
        return true;
    }

    private static int PureDigitValue(char c) => c switch
    {
        '零' or '〇' => 0,
        '一' => 1,
        '二' or '两' => 2,
        '三' => 3,
        '四' => 4,
        '五' => 5,
        '六' => 6,
        '七' => 7,
        '八' => 8,
        '九' => 9,
        _ => 0,
    };

    private static char DigitToChineseWeekday(char d) => d switch
    {
        '1' => '一',
        '2' => '二',
        '3' => '三',
        '4' => '四',
        '5' => '五',
        '6' => '六',
        _ => d,
    };
}
