namespace AIKnowledgeBase.Infrastructure.Skills;

using System.Text;
using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Persistence;

/// <summary>
/// 技能目录的 SQLite 实现。技能是"做事方法"而非工具：启用后由 BuildPromptAsync
/// 拼成一段 system prompt 前置说明，模型据此改变输出结构与检查项。
/// 首次运行播种几条内置技能（默认关闭），用户可改可删，不覆盖已存在的数据。
/// </summary>
public sealed class SqliteSkillCatalog : ISkillCatalog
{
    /// <summary>单条技能要求注入时的最大字符数，避免一条长文挤满上下文。</summary>
    private const int MaxInstructionChars = 400;

    private readonly AppDbContext _db;
    private bool _seeded;

    public SqliteSkillCatalog(AppDbContext db) => _db = db;

    public async Task<IReadOnlyList<SkillDefinition>> ListAsync(CancellationToken ct = default)
    {
        await SeedBuiltInsAsync(ct).ConfigureAwait(false);

        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Name, Description, Instruction, Enabled, BuiltIn, UpdatedAt
            FROM Skills
            ORDER BY BuiltIn DESC, UpdatedAt DESC;
            """;
        var list = new List<SkillDefinition>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new SkillDefinition
            {
                Id = Guid.Parse(reader.GetString(0)),
                Name = reader.GetString(1),
                Description = reader.GetString(2),
                Instruction = reader.GetString(3),
                Enabled = reader.GetInt64(4) != 0,
                BuiltIn = reader.GetInt64(5) != 0,
                UpdatedAt = DateTimeOffset.Parse(reader.GetString(6))
            });
        }
        return list;
    }

    public async Task SaveAsync(SkillDefinition skill, CancellationToken ct = default)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Skills (Id, Name, Description, Instruction, Enabled, BuiltIn, UpdatedAt)
            VALUES ($id, $name, $desc, $instruction, $enabled, $builtIn, $updated)
            ON CONFLICT(Id) DO UPDATE SET
              Name = excluded.Name,
              Description = excluded.Description,
              Instruction = excluded.Instruction,
              Enabled = excluded.Enabled,
              UpdatedAt = excluded.UpdatedAt;
            """;
        cmd.Parameters.AddWithValue("$id", skill.Id.ToString());
        cmd.Parameters.AddWithValue("$name", skill.Name);
        cmd.Parameters.AddWithValue("$desc", skill.Description);
        cmd.Parameters.AddWithValue("$instruction", skill.Instruction);
        cmd.Parameters.AddWithValue("$enabled", skill.Enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$builtIn", skill.BuiltIn ? 1 : 0);
        cmd.Parameters.AddWithValue("$updated", skill.UpdatedAt.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "DELETE FROM Skills WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<string> BuildPromptAsync(CancellationToken ct = default)
    {
        var enabled = (await ListAsync(ct).ConfigureAwait(false)).Where(s => s.Enabled).ToList();
        if (enabled.Count == 0) return "";

        var sb = new StringBuilder();
        sb.AppendLine(Texts.Get("skills.prompt.header"));
        foreach (var skill in enabled)
        {
            var instruction = skill.Instruction.Trim();
            if (instruction.Length > MaxInstructionChars)
                instruction = instruction[..MaxInstructionChars] + "…";
            sb.AppendLine(Texts.Format("skills.prompt.item",
                skill.Name, Truncate(skill.Description, 120), instruction));
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>表为空时播种内置技能（默认关闭，避免悄悄改变模型行为）。</summary>
    private async Task SeedBuiltInsAsync(CancellationToken ct)
    {
        if (_seeded) return;

        await using (var count = _db.Connection.CreateCommand())
        {
            count.CommandText = "SELECT COUNT(*) FROM Skills;";
            var total = Convert.ToInt64(await count.ExecuteScalarAsync(ct).ConfigureAwait(false));
            if (total > 0)
            {
                _seeded = true;
                return;
            }
        }

        foreach (var skill in BuiltIns())
            await SaveAsync(skill, ct).ConfigureAwait(false);
        _seeded = true;
    }

    private static IEnumerable<SkillDefinition> BuiltIns() => new[]
    {
        new SkillDefinition
        {
            Name = Texts.Get("skills.builtin.translate.name"),
            Description = Texts.Get("skills.builtin.translate.desc"),
            Instruction = Texts.Get("skills.builtin.translate.instruction"),
            BuiltIn = true
        },
        new SkillDefinition
        {
            Name = Texts.Get("skills.builtin.summary.name"),
            Description = Texts.Get("skills.builtin.summary.desc"),
            Instruction = Texts.Get("skills.builtin.summary.instruction"),
            BuiltIn = true
        },
        new SkillDefinition
        {
            Name = Texts.Get("skills.builtin.code.name"),
            Description = Texts.Get("skills.builtin.code.desc"),
            Instruction = Texts.Get("skills.builtin.code.instruction"),
            BuiltIn = true
        }
    };

    private static string Truncate(string text, int max)
        => string.IsNullOrEmpty(text) || text.Length <= max ? text : text[..max] + "…";
}