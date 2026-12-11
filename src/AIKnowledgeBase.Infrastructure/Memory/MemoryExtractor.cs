namespace AIKnowledgeBase.Infrastructure.Memory;

using System.Text;
using System.Text.RegularExpressions;

/// <summary>从用户表述中抽取出的记忆候选。</summary>
public sealed record MemoryCandidate(string Content, string KnowledgeType, double Importance);

/// <summary>
/// 规则化的记忆抽取器：只认几类高置信表述（自我介绍、身份职业、居住地、偏好、显式"记住…"、长期规则），
/// 命中就把那一小句写入语义记忆。
/// 设计取向是"宁缺毋滥"——规则漏掉的只是少记一条，误记则会长期污染每轮提示词。
/// 之前语义记忆在整个应用里没有任何写入入口，只有手动整合才会产生，等于四层记忆缺了一层。
/// </summary>
public static class MemoryExtractor
{
    public const string Factual = "factual";
    public const string Preference = "preference";
    public const string Rule = "rule";

    /// <summary>最多抽取条数，避免一段长输入刷出大量记忆。</summary>
    private const int MaxCandidates = 3;
    private const int MaxContentLength = 80;

    private static readonly string[] RoleWords =
    {
        "程序员", "开发者", "工程师", "设计师", "产品经理", "架构师", "学生", "教师", "老师",
        "医生", "律师", "会计", "销售", "运营", "经理", "主管", "测试", "运维", "分析师",
        "自由职业者", "创业者", "研究员", "编辑", "翻译"
    };

    private static readonly Regex SelfIntro = new(
        @"我(?:叫|的名字(?:是|叫)?|全名(?:是|叫)?)\s*(?<v>[^\s，。！？,.!?]{1,12})",
        RegexOptions.Compiled);

    private static readonly Regex SelfRole = new(
        @"我(?:是|是一名|是个|是一个|做)\s*(?<v>[^，。！？,.!?\s]{0,8}?(?:" +
        string.Join("|", RoleWords) + "))",
        RegexOptions.Compiled);

    private static readonly Regex Residence = new(
        @"我(?:住在|居住在|生活在|老家在|来自)\s*(?<v>[^\s，。！？,.!?]{2,10})",
        RegexOptions.Compiled);

    private static readonly Regex PreferenceExpr = new(
        @"我(?:更?喜欢|偏爱|偏好|习惯|不喜欢|讨厌|受不了|希望|要求|一般用|常用|一直用)(?<v>[^。！？!?\n]{1,30})",
        RegexOptions.Compiled);

    private static readonly Regex ExplicitRemember = new(
        @"(?:请|帮我|你要)?记住[：:,，]?\s*(?<v>[^。！？!?\n]{2,60})",
        RegexOptions.Compiled);

    private static readonly Regex LongTermRule = new(
        @"以后(?:都|请|一律)?(?:用|按|要|不要|别)(?<v>[^。！？!?\n]{1,40})",
        RegexOptions.Compiled);

    /// <summary>从一条用户消息中抽取记忆候选（按出现顺序，最多 3 条）。</summary>
    public static IReadOnlyList<MemoryCandidate> Extract(string? userText)
    {
        if (string.IsNullOrWhiteSpace(userText)) return Array.Empty<MemoryCandidate>();

        var results = new List<MemoryCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string content, string kind, double importance)
        {
            var text = Normalize(content);
            if (text.Length > MaxContentLength) text = text[..MaxContentLength].TrimEnd();
            if (text.Length < 2) return;
            if (!seen.Add(text)) return;
            results.Add(new MemoryCandidate(text, kind, importance));
        }

        foreach (var clause in SplitClauses(userText))
        {
            // 一句话里常常"陈述 + 追问"混在一起（"我是一名程序员，现在失业，能做些什么"）。
            // 整句按疑问句丢掉会把前面的自我介绍一起扔了，所以先切句、再切逗号碎片，
            // 只让真正带疑问的碎片被过滤。
            foreach (var fragment in SplitFragments(clause))
            {
                if (IsQuestion(fragment)) continue;

                // 每条记忆只保留命中的那一小句（"我叫李雷"），而不是整段输入：
                // 一条记忆越原子，后面的召回越准，也不会被同一句里的其它信息干扰。
                var m = ExplicitRemember.Match(fragment);
                if (m.Success)
                {
                    Add(m.Value, PreferenceExpr.IsMatch(m.Value) ? Preference : Factual, 0.9);
                    continue;
                }

                m = LongTermRule.Match(fragment);
                if (m.Success)
                    Add(m.Value, Rule, 0.9);

                m = SelfIntro.Match(fragment);
                if (m.Success && IsPlausibleName(m.Groups["v"].Value))
                    Add(m.Value, Factual, 0.9);

                m = SelfRole.Match(fragment);
                if (m.Success)
                    Add(m.Value, Factual, 0.85);

                m = Residence.Match(fragment);
                if (m.Success)
                    Add(m.Value, Factual, 0.8);

                m = PreferenceExpr.Match(fragment);
                if (m.Success && !IsTransient(fragment))
                    Add(m.Value, Preference, 0.85);
            }
        }

        return results.Count <= MaxCandidates ? results : results.Take(MaxCandidates).ToList();
    }

    /// <summary>按句末标点切句；逗号不在这里切，留给 <see cref="SplitFragments"/> 处理。</summary>
    private static IEnumerable<string> SplitClauses(string text)
        => text.Split(new[] { '。', '！', '？', '!', '?', '；', ';', '\n', '\r' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// 句内按逗号切成碎片。"我是程序员，平时用 C#" 切成两片后，前一片仍能抽出职业，
    /// 后一片没有主语自然什么都抽不到，不会连带把前一片的疑问标记传染过来。
    /// </summary>
    private static IEnumerable<string> SplitFragments(string clause)
        => clause.Split(new[] { '，', ',', '、' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>疑问句不当作事实抽取，否则"你知道我喜欢什么吗"会被记成偏好。</summary>
    private static bool IsQuestion(string clause)
    {
        if (clause.Contains('?') || clause.Contains('？')) return true;
        foreach (var marker in new[] { "吗", "呢", "什么", "怎么", "为什么", "是否", "哪些", "多少" })
            if (clause.Contains(marker, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>一次性的临时态度不该变成长期偏好（"我今天不太喜欢这个方案"）。</summary>
    private static bool IsTransient(string clause)
    {
        foreach (var marker in new[] { "今天", "昨天", "刚才", "这次", "这回", "现在", "暂时", "目前" })
            if (clause.Contains(marker, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>"我叫…"后面既可能接名字，也可能接"我叫人去修电脑"，用动词/虚词黑名单把后者挡掉。</summary>
    private static bool IsPlausibleName(string value)
    {
        if (value.Length is < 1 or > 6) return false;
        foreach (var c in "人去来他她它把给让说做看想要不没有的了着过和与在从为")
            if (value.Contains(c)) return false;
        return true;
    }

    private static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        var lastWasSpace = false;
        foreach (var c in text.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                if (!lastWasSpace) sb.Append(' ');
                lastWasSpace = true;
            }
            else
            {
                sb.Append(c);
                lastWasSpace = false;
            }
        }
        return sb.ToString().Trim().TrimEnd('。', '，', ',', '；', ';', '！', '!', '？', '?');
    }
}