namespace AIKnowledgeBase.Infrastructure.AI;

using System.Text.RegularExpressions;
using AIKnowledgeBase.Core.Models;

/// <summary>
/// 把模型输出的纯文本按标签切分成结构化轨迹。
/// 兼容中英文标签、Markdown 强调符、多余空行、以及模型偶尔把多步写在一轮的情况。
/// </summary>
public static partial class AgentOutputParser
{
    // 行首标签：Thought / Action / Observation / Plan / Step 1 / Answer（含中文与加粗变体）
    [GeneratedRegex(@"^\s*(?:[#>\-\*\s]*)(?:\*\*)?(?<label>Thought|思考|推理|Action|行动|工具|Observation|观察|资料|Plan|计划|规划|Step\s*\d+|步骤\s*\d+|Final\s*Answer|Answer|答案|最终答案)(?:\*\*)?\s*[:：]\s*(?<rest>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex LabelRegex();

    // 无冒号的「Step 1」式标题行
    [GeneratedRegex(@"^\s*(?:[#>\-\*\s]*)(?<label>Step\s*\d+|步骤\s*\d+)\s*[:：.]?\s*(?<rest>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex StepHeadingRegex();

    [GeneratedRegex(@"^\s*(?:search|检索|查询|search_kb|knowledge_search)\s*[\(（]?\s*[""'']?(?<q>.*?)[""'']?\s*[\)）]?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SearchActionRegex();

    [GeneratedRegex(@"^\s*memory\s*[\(（]\s*(?<args>\{.*\}|.*?)\s*[\)）]?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MemoryActionRegex();

    [GeneratedRegex(@"^\s*(?:time|当前时间|获取时间|datetime|clock)\s*[\(（]?\s*(?<args>.*?)\s*[\)）]?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex TimeActionRegex();

    [GeneratedRegex(@"^\s*(?:web_search|websearch|search_web|联网搜索|网络搜索|网页搜索|上网搜索)\s*[\(（]?\s*[""'']?(?<q>.*?)[""'']?\s*[\)）]?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex WebSearchActionRegex();

    // IP 归属地 / 天气查询：要求带括号，避免普通句子（如"IP 地址是…"）被误判为调用
    [GeneratedRegex(@"^\s*(?:ip|ip_lookup|iplookup|查询ip|查ip|ip地址|ip归属地)\s*[\(（]\s*[""'']?(?<args>.*?)[""'']?\s*[\)）]\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex IpActionRegex();

    [GeneratedRegex(@"^\s*(?:weather|天气|查天气|查询天气|weather_search)\s*[\(（]\s*[""'']?(?<q>.*?)[""'']?\s*[\)）]\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex WeatherActionRegex();

    // 通用工具语法：IToolManager 中注册的新工具无需改动解析器即可被调用
    [GeneratedRegex(@"^\s*(?<name>[a-z_][a-z0-9_]*)\s*[\(（]\s*(?<args>.*?)\s*[\)）]\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex GenericActionRegex();

    // Direct 模式下模型偶尔仍会带一个 Answer: 前缀，剥掉后才是干净答案
    [GeneratedRegex(@"^\s*(?:[#>\-\*\s]*)(?:\*\*)?(?:Final\s*Answer|Answer|答案|最终答案)(?:\*\*)?\s*[:：]\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex DirectAnswerLabelRegex();

    /// <summary>
    /// 直接回答模式的解析：不带标签的整段文本就是答案；
    /// 只有明确的 Action: 标签或"整段仅一行工具调用"才视为工具调用，避免误伤回答正文。
    /// </summary>
    public static AgentTurnOutput ParseDirect(string text, int round)
    {
        var output = Parse(text, round);
        if (string.IsNullOrWhiteSpace(text) || output.Answer is not null) return output;

        if (output.Action is null)
        {
            var lines = text.Replace("\r\n", "\n").Split('\n')
                .Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
            if (lines.Length == 1)
                output.Action = ParseAction(lines[0]);
        }

        if (output.Action is null)
            output.Answer = DirectAnswerLabelRegex().Replace(text.Trim(), "").Trim();
        return output;
    }

    /// <summary>文本中是否包含任何显式轨迹标签（Thought / Action / Plan / Step / Answer 等）。</summary>
    public static bool HasTraceLabels(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var rawLine in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            if (LabelRegex().IsMatch(rawLine) || StepHeadingRegex().IsMatch(rawLine))
                return true;
        }
        return false;
    }

    /// <summary>解析一轮完整输出。</summary>
    public static AgentTurnOutput Parse(string text, int round)
    {
        var output = new AgentTurnOutput { RawText = text };
        if (string.IsNullOrWhiteSpace(text)) return output;

        AgentStep? current = null;
        var lineNo = 0;

        void Commit()
        {
            if (current is null) return;
            current.Text = current.Text.Trim();
            current.IsStreaming = false;
            if (current.Text.Length > 0 ||
                current.Kind is AgentStepKind.Action or AgentStepKind.Plan or AgentStepKind.Answer)
                output.Steps.Add(current);
            current = null;
        }

        void Start(AgentStepKind kind, int id, string rest)
        {
            Commit();
            current = new AgentStep
            {
                Id = id, Kind = kind, Round = round, Text = rest, IsStreaming = false
            };
        }

        var nextId = round * 1000 + 1;
        foreach (var rawLine in text.Replace("\r\n", "\n").Split('\n'))
        {
            lineNo++;
            var line = rawLine.TrimEnd();
            if (string.IsNullOrWhiteSpace(line)) continue;

            var labelMatch = LabelRegex().Match(line);
            if (labelMatch.Success)
            {
                var label = labelMatch.Groups["label"].Value;
                var rest = labelMatch.Groups["rest"].Value.Trim();
                var kind = Classify(label);
                if (kind == AgentStepKind.Action && rest.Length == 0)
                    rest = line; // 保留 Action 整行交给动作解析
                Start(kind, nextId++, rest);
                continue;
            }

            var stepMatch = StepHeadingRegex().Match(line);
            if (stepMatch.Success && labelMatch != stepMatch)
            {
                Start(AgentStepKind.Step, nextId++, stepMatch.Groups["rest"].Value.Trim());
                continue;
            }

            // 续行：归属于当前步骤；若尚未出现任何标签，按通用推理处理
            if (current is null)
                current = new AgentStep { Id = nextId++, Kind = AgentStepKind.Thought, Round = round };

            var segment = line.Trim();
            current.Text = current.Text.Length == 0 ? segment : current.Text + "\n" + segment;
        }
        Commit();

        // 抽取动作与最终答案：取最后一个，避免模型重复输出时误判
        foreach (var step in output.Steps)
        {
            if (step.Kind == AgentStepKind.Action)
            {
                var action = ParseAction(step.Text);
                if (action is not null) output.Action = action;
            }
            else if (step.Kind == AgentStepKind.Answer)
            {
                output.Answer = step.Text;
            }
        }
        return output;
    }

    /// <summary>把 Action 行解析成工具调用；非检索动作返回 null。</summary>
    public static AgentAction? ParseAction(string actionText)
    {
        if (string.IsNullOrWhiteSpace(actionText)) return null;
        var cleaned = actionText.Trim();

        // 兼容调用方直接传入带标签前缀的整行（正常解析流程中标签已被剥离）
        var prefixMatch = LabelRegex().Match(cleaned);
        if (prefixMatch.Success &&
            Classify(prefixMatch.Groups["label"].Value) == AgentStepKind.Action)
            cleaned = prefixMatch.Groups["rest"].Value.Trim();

        // 去掉可能的工具名前缀残留，例如「search」单独一行后的内容
        var match = SearchActionRegex().Match(cleaned);
        if (match.Success)
        {
            var query = match.Groups["q"].Value.Trim().Trim('"', '\'', '“', '”', '‘', '’');
            if (query.Length > 0 && !IsNoopQuery(query))
                return new AgentAction("search", query);
        }

        var memoryMatch = MemoryActionRegex().Match(cleaned);
        if (memoryMatch.Success)
        {
            var args = memoryMatch.Groups["args"].Value.Trim().Trim('"', '\'');
            if (args.Length > 0) return new AgentAction("memory", args);
        }

        // 时间工具：time() / time(utc) / time({"timezone":"..."})
        var timeMatch = TimeActionRegex().Match(cleaned);
        if (timeMatch.Success)
        {
            var args = timeMatch.Groups["args"].Value.Trim().Trim('"', '\'');
            // 避免把普通中文句子（如"当前时间是什么"）误判为工具调用
            if (!args.Contains('？') && !args.Contains('?') &&
                !(args.Contains('什') && args.Contains('么')))
                return new AgentAction("time", args);
        }

        // 联网搜索工具
        var webMatch = WebSearchActionRegex().Match(cleaned);
        if (webMatch.Success)
        {
            var query = webMatch.Groups["q"].Value.Trim().Trim('"', '\'', '“', '”', '‘', '’');
            if (query.Length > 0 && !IsNoopQuery(query))
                return new AgentAction("web_search", query);
        }

        // IP 归属地：ip() 查本机，ip(8.8.8.8) 查指定 IP
        var ipMatch = IpActionRegex().Match(cleaned);
        if (ipMatch.Success)
        {
            var args = ipMatch.Groups["args"].Value.Trim().Trim('"', '\'');
            return new AgentAction("ip", args);
        }

        // 城市/地址查询天气
        var weatherMatch = WeatherActionRegex().Match(cleaned);
        if (weatherMatch.Success)
        {
            var query = weatherMatch.Groups["q"].Value.Trim().Trim('"', '\'', '“', '”', '‘', '’');
            if (!IsNoopQuery(query))
                return new AgentAction("weather", query);
        }

        // 兜底：管理器中注册的自定义工具，形如 custom_tool(参数)
        var generic = GenericActionRegex().Match(cleaned);
        if (generic.Success)
        {
            var args = generic.Groups["args"].Value.Trim().Trim('"', '\'');
            if (!IsNoopQuery(args) && !args.Contains('='))
                return new AgentAction(generic.Groups["name"].Value.ToLowerInvariant(), args);
        }
        return null;
    }

    private static bool IsNoopQuery(string query)
        => query is "无" or "无关" or "不需要" or "none" or "N/A" or "不需要检索" or "-";

    private static AgentStepKind Classify(string label)
    {
        if (label.StartsWith("Thought", StringComparison.OrdinalIgnoreCase) ||
            label is "思考" or "推理") return AgentStepKind.Thought;
        if (label.StartsWith("Action", StringComparison.OrdinalIgnoreCase) ||
            label is "行动" or "工具") return AgentStepKind.Action;
        if (label.StartsWith("Observation", StringComparison.OrdinalIgnoreCase) ||
            label is "观察" or "资料") return AgentStepKind.Observation;
        if (label.StartsWith("Plan", StringComparison.OrdinalIgnoreCase) ||
            label is "计划" or "规划") return AgentStepKind.Plan;
        if (label.StartsWith("Step", StringComparison.OrdinalIgnoreCase) ||
            label.StartsWith("步骤", StringComparison.Ordinal)) return AgentStepKind.Step;
        if (label.StartsWith("Answer", StringComparison.OrdinalIgnoreCase) ||
            label.StartsWith("Final", StringComparison.OrdinalIgnoreCase) ||
            label is "答案" or "最终答案") return AgentStepKind.Answer;
        return AgentStepKind.Thought;
    }
}
