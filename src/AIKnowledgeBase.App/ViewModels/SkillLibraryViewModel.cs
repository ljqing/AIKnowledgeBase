namespace AIKnowledgeBase.App.ViewModels;

using System.Collections.ObjectModel;
using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

/// <summary>
/// 技能页：管理"做事方法"型提示词。启用后的技能会拼进每轮对话的 system prompt，
/// 表格里可随时增删改与启停，改动下一轮对话立即生效。
/// </summary>
public sealed partial class SkillLibraryViewModel : ViewModelBase
{
    private readonly ISkillCatalog _catalog;
    private readonly IAppLogger _log;

    public ObservableCollection<SkillRowViewModel> Skills { get; } = new();

    [ObservableProperty] private string summary = "";
    [ObservableProperty] private bool isEmpty;
    [ObservableProperty] private string message = "";

    // ---- 新建 / 编辑表单 ----
    [ObservableProperty] private string newName = "";
    [ObservableProperty] private string newDescription = "";
    [ObservableProperty] private string newInstruction = "";
    [ObservableProperty] private bool isEditing;

    private Guid _editingId = Guid.Empty;

    /// <summary>表单标题：新建与编辑共用一块区域，按钮文案随之变化。</summary>
    public string FormTitle => IsEditing ? Texts.Get("xaml.0104") : Texts.Get("xaml.0099");

    public string SaveButtonText => IsEditing ? Texts.Get("xaml.0104") : Texts.Get("xaml.0103");

    public SkillLibraryViewModel(ISkillCatalog catalog, IAppLogger? logger = null)
    {
        _catalog = catalog;
        _log = logger ?? NullAppLogger.Instance;
        _ = LoadAsync();
    }

    protected override void OnLanguageChanged()
    {
        OnPropertyChanged(nameof(FormTitle));
        OnPropertyChanged(nameof(SaveButtonText));
        // 上一次操作的反馈是按旧语言拼好的句子，切语言后直接清掉，避免中英混排
        Message = "";
        _ = LoadAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync() => await LoadAsync();

    private async Task LoadAsync()
    {
        try
        {
            var skills = await _catalog.ListAsync();
            var enabled = skills.Count(s => s.Enabled);
            Summary = Texts.Format("xaml.0097", enabled, skills.Count);
            IsEmpty = skills.Count == 0;

            Skills.Clear();
            foreach (var skill in skills)
                Skills.Add(new SkillRowViewModel(skill, OnRowToggled));
        }
        catch (Exception ex)
        {
            Message = Texts.Format("skills.loadFailed", ex.Message);
            _log.Warn("Skills", Message, ex);
        }
    }

    /// <summary>行内勾选启用状态：立即落库，下一轮对话就会带上这条技能。</summary>
    private async void OnRowToggled(SkillRowViewModel row, bool enabled)
    {
        try
        {
            await _catalog.SaveAsync(row.Definition with
            {
                Enabled = enabled,
                UpdatedAt = DateTimeOffset.Now
            });
            Summary = Texts.Format("xaml.0097", Skills.Count(s => s.Enabled), Skills.Count);
        }
        catch (Exception ex)
        {
            Message = Texts.Format("skills.saveFailed", ex.Message);
            _log.Warn("Skills", Message, ex);
        }
    }

    /// <summary>保存表单：编辑态按 Id 覆盖，新建态插入新记录。</summary>
    [RelayCommand]
    private async Task SaveAsync()
    {
        var name = NewName.Trim();
        var instruction = NewInstruction.Trim();
        if (name.Length == 0)
        {
            Message = Texts.Get("skills.nameRequired");
            return;
        }
        if (instruction.Length == 0)
        {
            Message = Texts.Get("skills.instructionRequired");
            return;
        }

        try
        {
            var existing = Skills.FirstOrDefault(s => s.Definition.Id == _editingId);
            var skill = new SkillDefinition
            {
                Id = existing?.Definition.Id ?? Guid.NewGuid(),
                Name = name,
                Description = NewDescription.Trim(),
                Instruction = instruction,
                Enabled = existing?.Enabled ?? true,
                BuiltIn = existing?.Definition.BuiltIn ?? false,
                UpdatedAt = DateTimeOffset.Now
            };
            await _catalog.SaveAsync(skill);
            Message = Texts.Format("skills.saved", skill.Name);
            ResetForm();
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Message = Texts.Format("skills.saveFailed", ex.Message);
            _log.Warn("Skills", Message, ex);
        }
    }

    [RelayCommand]
    private void BeginEdit(SkillRowViewModel row)
    {
        _editingId = row.Definition.Id;
        IsEditing = true;
        NewName = row.Definition.Name;
        NewDescription = row.Definition.Description;
        NewInstruction = row.Definition.Instruction;
        OnPropertyChanged(nameof(FormTitle));
        OnPropertyChanged(nameof(SaveButtonText));
        Message = "";
    }

    [RelayCommand]
    private void CancelEdit()
    {
        ResetForm();
        Message = "";
    }

    [RelayCommand]
    private async Task DeleteAsync(SkillRowViewModel row)
    {
        try
        {
            await _catalog.DeleteAsync(row.Definition.Id);
            Message = Texts.Format("skills.deleted", row.Definition.Name);
            if (_editingId == row.Definition.Id) ResetForm();
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Message = Texts.Format("skills.saveFailed", ex.Message);
            _log.Warn("Skills", Message, ex);
        }
    }

    private void ResetForm()
    {
        _editingId = Guid.Empty;
        IsEditing = false;
        NewName = "";
        NewDescription = "";
        NewInstruction = "";
        OnPropertyChanged(nameof(FormTitle));
        OnPropertyChanged(nameof(SaveButtonText));
    }
}

/// <summary>技能列表一行：名称/描述/要求摘要 + 启用开关 + 编辑/删除。</summary>
public sealed partial class SkillRowViewModel : ObservableObject
{
    private readonly Action<SkillRowViewModel, bool> _onToggle;
    /// <summary>已落库的启用状态：与界面值同步前进，避免二次切换被判定为"未变化"。</summary>
    private bool _persisted;

    public SkillRowViewModel(SkillDefinition definition, Action<SkillRowViewModel, bool> onToggle)
    {
        Definition = definition;
        _onToggle = onToggle;
        enabled = definition.Enabled;
        _persisted = definition.Enabled;
    }

    public SkillDefinition Definition { get; }

    public string Name => Definition.Name;

    public string Description => Definition.Description;

    public string InstructionPreview
        => Definition.Instruction.Replace("\n", " ").Trim();

    public bool BuiltIn => Definition.BuiltIn;

    public string BadgeText => BuiltIn ? Texts.Get("xaml.0109") : "";

    [ObservableProperty] private bool enabled;

    partial void OnEnabledChanged(bool value)
    {
        if (value == _persisted) return;
        _persisted = value;
        _onToggle(this, value);
    }
}