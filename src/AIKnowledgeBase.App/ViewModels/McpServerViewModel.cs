namespace AIKnowledgeBase.App.ViewModels;

using System.Collections.ObjectModel;
using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Mcp;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

/// <summary>
/// MCP 页：登记本地 MCP 服务器（stdio 子进程），连接后把它的工具注册成对话可用工具。
/// 连接状态与工具列表都来自 <see cref="McpRuntime"/>，本页只负责展示与触发。
/// </summary>
public sealed partial class McpServerViewModel : ViewModelBase
{
    private readonly IMcpServerStore _store;
    private readonly McpRuntime _runtime;
    private readonly IAppLogger _log;

    public ObservableCollection<McpServerRowViewModel> Servers { get; } = new();

    [ObservableProperty] private string summary = "";
    [ObservableProperty] private bool isEmpty;
    [ObservableProperty] private string message = "";

    // ---- 新增表单 ----
    [ObservableProperty] private string newName = "";
    [ObservableProperty] private string newCommand = "";
    [ObservableProperty] private string newArguments = "";

    public McpServerViewModel(IMcpServerStore store, McpRuntime runtime, IAppLogger? logger = null)
    {
        _store = store;
        _runtime = runtime;
        _log = logger ?? NullAppLogger.Instance;
        _runtime.Changed += OnRuntimeChanged;
        _ = LoadAsync();
    }

    /// <summary>运行时连接/断开后刷新行状态；回调可能来自后台线程，统一切回 UI 线程。</summary>
    private void OnRuntimeChanged()
        => Dispatcher.UIThread.Post(() => _ = LoadAsync());

    protected override void OnLanguageChanged()
    {
        // 连接结果提示是按旧语言拼好的句子，切语言后清掉，避免中英混排
        Message = "";
        _ = LoadAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync() => await LoadAsync();

    private async Task LoadAsync()
    {
        try
        {
            var servers = await _store.ListAsync();
            var connected = servers.Count(s => _runtime.Get(s.Id) is not null);
            var tools = servers.Sum(s => _runtime.Get(s.Id)?.Tools.Count ?? 0);
            Summary = Texts.Format("xaml.0110", connected, tools);
            IsEmpty = servers.Count == 0;

            Servers.Clear();
            foreach (var server in servers)
                Servers.Add(BuildRow(server));
        }
        catch (Exception ex)
        {
            Message = Texts.Format("mcp.connectFailed", ex.Message);
            _log.Warn("Mcp", Message, ex);
        }
    }

    private McpServerRowViewModel BuildRow(McpServerDefinition server)
    {
        var connection = _runtime.Get(server.Id);
        var row = new McpServerRowViewModel(server, OnRowToggled)
        {
            IsConnected = connection is not null && connection.IsAlive,
            ToolCount = connection?.Tools.Count ?? 0
        };
        row.ToolsText = connection is null
            ? ""
            : Texts.Format("xaml.0122", string.Join("、", connection.Tools.Select(t => t.Name)));
        row.StatusText = row.IsConnected
            ? Texts.Format("xaml.0118", row.ToolCount)
            : Texts.Get("xaml.0119");
        return row;
    }

    private async void OnRowToggled(McpServerRowViewModel row, bool enabled)
    {
        try
        {
            await _store.SaveAsync(row.Definition with
            {
                Enabled = enabled,
                UpdatedAt = DateTimeOffset.Now
            });
            // 关掉开关就不该继续占着子进程
            if (!enabled) await _runtime.DisconnectAsync(row.Definition.Id);
        }
        catch (Exception ex)
        {
            Message = Texts.Format("mcp.saveFailed", ex.Message);
            _log.Warn("Mcp", Message, ex);
        }
    }

    [RelayCommand]
    private async Task AddAsync()
    {
        var name = NewName.Trim();
        var command = NewCommand.Trim();
        if (name.Length == 0)
        {
            Message = Texts.Get("mcp.nameRequired");
            return;
        }
        if (command.Length == 0)
        {
            Message = Texts.Get("mcp.commandRequired");
            return;
        }

        try
        {
            await _store.SaveAsync(new McpServerDefinition
            {
                Name = name,
                Command = command,
                Arguments = NewArguments.Trim(),
                Enabled = true,
                UpdatedAt = DateTimeOffset.Now
            });
            Message = "";
            NewName = "";
            NewCommand = "";
            NewArguments = "";
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Message = Texts.Format("mcp.saveFailed", ex.Message);
            _log.Warn("Mcp", Message, ex);
        }
    }

    /// <summary>连接：拉起子进程、握手、发现工具并注册进工具管理器。</summary>
    [RelayCommand]
    private async Task ConnectAsync(McpServerRowViewModel row)
    {
        if (row.IsBusy) return;
        row.IsBusy = true;
        row.StatusText = Texts.Get("xaml.0120");
        try
        {
            var connection = await _runtime.ConnectAsync(row.Definition);
            Message = Texts.Format("mcp.connected", row.Definition.Name, connection.Tools.Count);
        }
        catch (Exception ex)
        {
            Message = Texts.Format("mcp.connectFailed", ex.Message);
            _log.Warn("Mcp", Texts.Format("mcp.connectFailed", row.Definition.Name), ex);
        }
        finally
        {
            row.IsBusy = false;
            await LoadAsync();
        }
    }

    [RelayCommand]
    private async Task DisconnectAsync(McpServerRowViewModel row)
    {
        await _runtime.DisconnectAsync(row.Definition.Id);
        Message = Texts.Format("mcp.disconnected", row.Definition.Name);
        await LoadAsync();
    }

    [RelayCommand]
    private async Task DeleteAsync(McpServerRowViewModel row)
    {
        try
        {
            await _runtime.DisconnectAsync(row.Definition.Id);
            await _store.DeleteAsync(row.Definition.Id);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Message = Texts.Format("mcp.saveFailed", ex.Message);
            _log.Warn("Mcp", Message, ex);
        }
    }
}

/// <summary>MCP 服务器列表一行：命令、启用开关、连接状态、工具清单与操作按钮。</summary>
public sealed partial class McpServerRowViewModel : ObservableObject
{
    private readonly Action<McpServerRowViewModel, bool> _onToggle;
    private bool _persisted;

    public McpServerRowViewModel(McpServerDefinition definition, Action<McpServerRowViewModel, bool> onToggle)
    {
        Definition = definition;
        _onToggle = onToggle;
        enabled = definition.Enabled;
        _persisted = definition.Enabled;
    }

    public McpServerDefinition Definition { get; }

    public string Name => Definition.Name;

    public string CommandLine => string.IsNullOrWhiteSpace(Definition.Arguments)
        ? Definition.Command
        : Definition.Command + " " + Definition.Arguments;

    [ObservableProperty] private bool enabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConnect))]
    [NotifyPropertyChangedFor(nameof(CanDisconnect))]
    private bool isConnected;

    [ObservableProperty] private bool isBusy;

    [ObservableProperty] private string statusText = "";

    [ObservableProperty] private string toolsText = "";

    [ObservableProperty] private int toolCount;

    public bool CanConnect => !IsConnected;

    public bool CanDisconnect => IsConnected;

    public bool HasTools => !string.IsNullOrEmpty(ToolsText);

    partial void OnToolsTextChanged(string value) => OnPropertyChanged(nameof(HasTools));

    partial void OnEnabledChanged(bool value)
    {
        if (value == _persisted) return;
        _persisted = value;
        _onToggle(this, value);
    }
}