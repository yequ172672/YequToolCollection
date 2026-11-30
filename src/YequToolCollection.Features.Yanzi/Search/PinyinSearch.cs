using System.Collections.Concurrent;
using System.Text;

namespace YequToolCollection.Features.Yanzi.Search;

internal static class PinyinSearch
{
    // Full syllables for common desktop terms. GB2312 supplies initials for other level-one Han characters.
    private static readonly Dictionary<char, string> Syllables = (
        "微wei 信xin 终zhong 端duan 访fang 达da 备bei 忘wang 录lu 截jie 图tu 屏ping 幕mu " +
        "音yin 乐yue 设she 置zhi 偏pian 好hao 废fei 纸zhi 篓lou 剪jian 切qie 粘zhan 贴tie " +
        "复fu 制zhi 全quan 选xuan 苹ping 果guo 邮you 箱xiang 件jian 腾teng 讯xun 网wang 易yi 云yun " +
        "百bai 度du 阿a 里li 谷gu 歌ge 飞fei 书shu 钉ding 哔bi 哩li 迅xun 雷lei 播bo 放fang 器qi " +
        "浏liu 览lan 计ji 算suan 日ri 历li 照zhao 片pian 地di 息xi 锁suo 定ding 钥yao 匙shi " +
        "串chuan 监jian 视shi 磁ci 盘pan 工gong 具ju 控kong 台tai 下xia 载zai 文wen 稿gao 小xiao " +
        "程cheng 序xu 仓cang 库ku 燕yan 子zi 搜sou 索suo 快kuai 捷jie 面mian 板ban 开kai 启qi " +
        "动dong 中zhong 国guo 测ce 试shi 管guan 理li 电dian 脑nao 资zi 源yuan 闻wen 黄huang")
        .Split(' ').ToDictionary(value => value[0], value => value[1..]);
    private static readonly Encoding Gb2312 = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
    private static readonly ConcurrentDictionary<char, char> Initials = new();
    private static readonly int[] InitialStarts =
    [
        0xB0A1, 0xB0C5, 0xB2C1, 0xB4EE, 0xB6EA, 0xB7A2, 0xB8C1, 0xB9FE,
        0xBBF7, 0xBFA6, 0xC0AC, 0xC2E8, 0xC4C3, 0xC5B6, 0xC5BE, 0xC6DA,
        0xC8BB, 0xC8F6, 0xCBFA, 0xCDDA, 0xCEF4, 0xD1B9, 0xD4D1
    ];

    public static bool Matches(string value, string query)
    {
        if (!value.Any(IsHan) || !query.All(ch => char.IsAsciiLetterOrDigit(ch) || char.IsWhiteSpace(ch)))
            return false;

        var initials = new StringBuilder();
        var full = new StringBuilder();
        foreach (var ch in value)
        {
            if (Syllables.TryGetValue(ch, out var syllable))
            {
                initials.Append(syllable[0]);
                full.Append(syllable);
            }
            else if (IsHan(ch))
            {
                initials.Append(Initials.GetOrAdd(ch, GetGbInitial));
                full.Append(ch);
            }
            else if (char.IsAsciiLetterOrDigit(ch))
            {
                initials.Append(ch);
                full.Append(ch);
            }
        }

        var compact = string.Concat(query.Where(ch => !char.IsWhiteSpace(ch)));
        return compact.Length > 0 && (initials.ToString().Contains(compact, StringComparison.OrdinalIgnoreCase)
            || full.ToString().Contains(compact, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsHan(char ch) => ch is >= '\u3400' and <= '\u9fff';

    private static char GetGbInitial(char ch)
    {
        Span<byte> bytes = stackalloc byte[2];
        if (Gb2312.GetBytes(new ReadOnlySpan<char>(in ch), bytes) != 2 || bytes[1] < 0xA1)
            return ch;

        var code = (bytes[0] << 8) | bytes[1];
        if (code is < 0xB0A1 or > 0xD7F9)
            return ch;

        var index = Array.BinarySearch(InitialStarts, code);
        return "abcdefghjklmnopqrstwxyz"[index < 0 ? ~index - 1 : index];
    }
}
