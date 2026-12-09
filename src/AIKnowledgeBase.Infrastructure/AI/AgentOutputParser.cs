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
