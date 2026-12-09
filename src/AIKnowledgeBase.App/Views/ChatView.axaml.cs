namespace AIKnowledgeBase.App.Views;

using System.Collections.Specialized;
using System.ComponentModel;
using AIKnowledgeBase.App.ViewModels;
using AIKnowledgeBase.Core.Models;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

public partial class ChatView : UserControl
{
    private ChatViewModel? _vm;
    private readonly List<(ChatBubbleViewModel Bubble, PropertyChangedEventHandler Handler)> _bubbleHandlers = new();
    private readonly List<(ChatBubbleViewModel Bubble, NotifyCollectionChangedEventHandler Handler)> _stepCollectionHandlers = new();
    private readonly HashSet<AgentStepViewModel> _subscribedSteps = new();
    private readonly List<(AgentStepViewModel Step, PropertyChangedEventHandler Handler)> _stepHandlers = new();

    public ChatView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        InputBox.AddHandler(InputElement.KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
    }

    private void OnLoaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        HookViewModel(DataContext as ChatViewModel);
        _ = _vm?.ReloadConversationsAsync();
    }

    private void HookViewModel(ChatViewModel? vm)
    {
        if (ReferenceEquals(_vm, vm)) return;
        if (_vm is not null)
        {
            _vm.Conversations.CollectionChanged -= OnConversationsChanged;
            _vm.ConversationSelectionChanged -= OnSelectionChanged;
            _vm.Messages.CollectionChanged -= OnMessagesChanged;
        }
        _vm = vm;
        if (_vm is not null)
        {
            _vm.Conversations.CollectionChanged += OnConversationsChanged;
            _vm.ConversationSelectionChanged += OnSelectionChanged;
            _vm.Messages.CollectionChanged += OnMessagesChanged;
            RebuildConversationList();
            RebuildMessageList();
        }
    }

    private void OnSelectionChanged() => RebuildConversationList();

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => RebuildMessageList();

    private void OnConversationsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => RebuildConversationList();

    /// <summary>
    /// 手动构建会话按钮。ItemsControl 在本页的嵌套布局下未生成项容器，
    /// 故直接在代码里维护 StackPanel 子项，确保会话列表可见且可点击。
    /// </summary>
    private void RebuildConversationList()
    {
        ConversationList.Children.Clear();
        if (_vm is null) return;

        foreach (var item in _vm.Conversations)
        {
            var border = new Border
            {
                Margin = new Thickness(0, 0, 0, 2),
                Padding = new Thickness(10, 8),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Background = item.IsSelected
                    ? (IBrush?)Application.Current?.FindResource("BrandSoftBrush")
                    : (IBrush?)Application.Current?.FindResource("BackgroundElevatedBrush"),
                BorderBrush = (IBrush?)Application.Current?.FindResource("BorderBrush"),
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            border.Tapped += (_, _) => item.SelectCommand.Execute(null);

            var panel = new StackPanel { Spacing = 3 };
            panel.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = (IBrush?)Application.Current?.FindResource("TextPrimaryBrush")
            });
            var meta = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            meta.Children.Add(new TextBlock
            {
                Text = item.EngineText, FontSize = 10,
                Foreground = (IBrush?)Application.Current?.FindResource("BrandBrush")
            });
            meta.Children.Add(new TextBlock
            {
                Text = item.UpdatedText, FontSize = 10,
                Foreground = (IBrush?)Application.Current?.FindResource("TextMutedBrush")
            });
            panel.Children.Add(meta);
            border.Child = panel;
            ConversationList.Children.Add(border);
        }
    }

    /// <summary>
    /// 手动构建消息气泡，内容用 Markdown 渲染；订阅 Content 变化以支持流式重绘。
    /// </summary>
    private void RebuildMessageList()
    {
        foreach (var (bubble, handler) in _bubbleHandlers)
            bubble.PropertyChanged -= handler;
        _bubbleHandlers.Clear();
        foreach (var (bubble, handler) in _stepCollectionHandlers)
            bubble.Steps.CollectionChanged -= handler;
        _stepCollectionHandlers.Clear();
        foreach (var (step, handler) in _stepHandlers)
            step.PropertyChanged -= handler;
        _stepHandlers.Clear();
        _subscribedSteps.Clear();

        MessageList.Children.Clear();
        if (_vm is null) return;

        foreach (var bubble in _vm.Messages)
        {
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 16), DataContext = bubble };

            // 内容宿主：用 Border 承载，Content 变化时替换其 Child 实现流式重绘
            var contentHost = new Border { Padding = new Thickness(0) };
            var foreground = bubble.IsUser
                ? (IBrush?)Application.Current?.FindResource("BrandForegroundBrush")
                  ?? new SolidColorBrush(Colors.White)
                : bubble.IsError
                    ? (IBrush?)Application.Current?.FindResource("AccentBrush")
                      ?? new SolidColorBrush(Colors.IndianRed)
                    : (IBrush?)Application.Current?.FindResource("TextPrimaryBrush")
                      ?? new SolidColorBrush(Colors.Black);

            void RenderContent()
            {
                if (bubble.Steps.Count > 0)
                    contentHost.Child = BuildTraceView(bubble, foreground);
                else
                    contentHost.Child = MarkdownRenderer.Render(bubble.Content, foreground, 13);
            }
            RenderContent();

            // 用户停留在底部附近时跟随流式内容滚动；主动翻看历史则不打扰
            void RefreshWithFollow()
            {
                void Refresh()
                {
                    var follow = MessagesScroll.Offset.Y + MessagesScroll.Viewport.Height
                                 >= MessagesScroll.Extent.Height - 120;
                    RenderContent();
                    if (follow)
                        Dispatcher.UIThread.Post(() =>
                            MessagesScroll.Offset = MessagesScroll.Offset.WithY(double.MaxValue));
                }
                if (Dispatcher.UIThread.CheckAccess()) Refresh();
                else Dispatcher.UIThread.Post(Refresh);
            }

            // 订阅单个步骤的属性变化，并把新加入的步骤也纳入订阅
            void SubscribeStep(AgentStepViewModel step)
            {
                if (!_subscribedSteps.Add(step)) return;
                PropertyChangedEventHandler h = (_, args) =>
                {
                    if (args.PropertyName is nameof(AgentStepViewModel.Text) or
                        nameof(AgentStepViewModel.IsStreaming) or
                        nameof(AgentStepViewModel.IsExpanded))
                        RefreshWithFollow();
                };
                step.PropertyChanged += h;
                _stepHandlers.Add((step, h));
            }
            foreach (var step in bubble.Steps)
                SubscribeStep(step);

            NotifyCollectionChangedEventHandler stepsHandler = (_, e) =>
            {
                if (e.NewItems is not null)
                    foreach (AgentStepViewModel step in e.NewItems)
                        SubscribeStep(step);
                RefreshWithFollow();
            };
            bubble.Steps.CollectionChanged += stepsHandler;
            _stepCollectionHandlers.Add((bubble, stepsHandler));

            TextBlock? sourceBlock = null;

            PropertyChangedEventHandler handler = (_, args) =>
            {
                if (args.PropertyName == nameof(ChatBubbleViewModel.Sources) && sourceBlock is not null)
                {
                    sourceBlock.Text = "来源：" + bubble.Sources;
                    sourceBlock.IsVisible = !string.IsNullOrWhiteSpace(bubble.Sources);
                }
                if (args.PropertyName is nameof(ChatBubbleViewModel.Content) or
                    nameof(ChatBubbleViewModel.IsPending) or
                    nameof(ChatBubbleViewModel.Sources))
                    RefreshWithFollow();
            };
            bubble.PropertyChanged += handler;
            _bubbleHandlers.Add((bubble, handler));

            if (bubble.IsUser)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
                grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
                var bubbleBorder = new Border
                {
                    Padding = new Thickness(14, 10),
                    CornerRadius = new CornerRadius(8),
                    Background = (IBrush?)Application.Current?.FindResource("BrandBrush"),
                    MaxWidth = 640,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Child = contentHost
                };
                Grid.SetColumn(bubbleBorder, 1);
                grid.Children.Add(bubbleBorder);

                var avatar = MakeAvatar("我", "BackgroundSidebarBrush", "TextSecondaryBrush");
                Grid.SetColumn(avatar, 0);
                avatar.HorizontalAlignment = HorizontalAlignment.Right;
                grid.Children.Add(avatar);
            }
            else
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
                grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
                var avatar = MakeAvatar("知", "BrandSoftBrush", "BrandBrush");
                Grid.SetColumn(avatar, 0);
                grid.Children.Add(avatar);

                var bubbleBorder = new Border
                {
                    Padding = new Thickness(14, 10),
                    CornerRadius = new CornerRadius(8),
                    Background = (IBrush?)Application.Current?.FindResource("BackgroundSurfaceBrush"),
                    BorderBrush = (IBrush?)Application.Current?.FindResource("BorderBrush"),
                    BorderThickness = new Thickness(1),
                    MaxWidth = 760,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = contentHost
                };

                var answerPanel = new StackPanel { Spacing = 4, MaxWidth = 760 };
                answerPanel.Children.Add(bubbleBorder);
                sourceBlock = new TextBlock
                {
                    Text = "来源：" + bubble.Sources,
                    FontSize = 10,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = (IBrush?)Application.Current?.FindResource("TextMutedBrush"),
                    IsVisible = !string.IsNullOrWhiteSpace(bubble.Sources)
                };
                answerPanel.Children.Add(sourceBlock);
                Grid.SetColumn(answerPanel, 1);
                grid.Children.Add(answerPanel);
            }

            MessageList.Children.Add(grid);
        }

        // 消息追加后滚动到底部
        if (_vm.Messages.Count > 0)
            Dispatcher.UIThread.Post(() => MessagesScroll.Offset = MessagesScroll.Offset.WithY(double.MaxValue));
    }

    /// <summary>
    /// 构建 Agent 轨迹视图：每步一张小卡片（类型标签 + 内容），
    /// Thought 默认折叠可展开，最终 Answer 用 Markdown 完整渲染。
    /// </summary>
    private static Control BuildTraceView(ChatBubbleViewModel bubble, IBrush foreground)
    {
        var root = new StackPanel { Spacing = 8 };

        foreach (var step in bubble.Steps)
        {
            if (step.Kind == AgentStepKind.Answer && !string.IsNullOrWhiteSpace(bubble.Content))
                continue; // 答案统一在轨迹末尾用 Markdown 渲染，避免重复

            var (label, labelColor, bgKey) = StepStyle(step.Kind);
            var header = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center
            };
            header.Children.Add(new Border
            {
                Background = (IBrush?)Application.Current?.FindResource(bgKey)
                             ?? new SolidColorBrush(Colors.LightGray),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2),
                Child = new TextBlock
                {
                    Text = label, FontSize = 10, FontWeight = FontWeight.SemiBold,
                    Foreground = (IBrush?)Application.Current?.FindResource(labelColor)
                                 ?? new SolidColorBrush(Colors.DimGray)
                }
            });
            if (step.Round > 0)
                header.Children.Add(new TextBlock
                {
                    Text = $"第 {step.Round} 轮", FontSize = 9,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = (IBrush?)Application.Current?.FindResource("TextMutedBrush")
                });
            if (step.IsStreaming)
                header.Children.Add(new TextBlock
                {
                    Text = "…", FontSize = 11,
                    Foreground = (IBrush?)Application.Current?.FindResource("BrandBrush")
                });

            var body = MarkdownRenderer.Render(step.Text, foreground, 12);
            var card = new Border
            {
                Background = (IBrush?)Application.Current?.FindResource("BackgroundElevatedBrush"),
                BorderBrush = (IBrush?)Application.Current?.FindResource("BorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 7)
            };

            if (step.Kind == AgentStepKind.Thought)
            {
                // 思考过程默认折叠，点击标题展开/收起
                body.IsVisible = step.IsExpanded;
                header.Cursor = new Cursor(StandardCursorType.Hand);
                var toggle = new StackPanel { Spacing = 6 };
                toggle.Children.Add(header);
                toggle.Children.Add(body);
                toggle.Tapped += (_, _) => step.IsExpanded = !step.IsExpanded;
                card.Child = toggle;
            }
            else
            {
                var panel = new StackPanel { Spacing = 5 };
                panel.Children.Add(header);
                panel.Children.Add(body);
                card.Child = panel;
            }
            root.Children.Add(card);
        }

        if (!string.IsNullOrWhiteSpace(bubble.Content))
        {
            root.Children.Add(new Border
            {
                Height = 1, Margin = new Thickness(0, 2, 0, 0),
                Background = (IBrush?)Application.Current?.FindResource("BorderBrush")
            });
            root.Children.Add(MarkdownRenderer.Render(bubble.Content, foreground, 13));
        }
        return root;
    }

    private static (string Label, string ColorKey, string BgKey) StepStyle(AgentStepKind kind) => kind switch
    {
        AgentStepKind.Thought => ("思考", "TextSecondaryBrush", "BackgroundSurfaceBrush"),
        AgentStepKind.Action => ("行动 · 检索", "BrandBrush", "BrandSoftBrush"),
        AgentStepKind.Observation => ("观察 · 资料", "SuccessBrush", "BackgroundSurfaceBrush"),
        AgentStepKind.Plan => ("计划", "AccentBrush", "AccentSoftBrush"),
        AgentStepKind.Step => ("求解步骤", "TextPrimaryBrush", "BackgroundSurfaceBrush"),
        AgentStepKind.Answer => ("答案", "BrandBrush", "BrandSoftBrush"),
        AgentStepKind.Error => ("错误", "AccentBrush", "AccentSoftBrush"),
        _ => ("步骤", "TextSecondaryBrush", "BackgroundSurfaceBrush")
    };

    private static Border MakeAvatar(string text, string bgKey, string fgKey)
    {
        var avatar = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 2, 10, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Background = (IBrush?)Application.Current?.FindResource(bgKey)
        };
        avatar.Child = new TextBlock
        {
            Text = text,
            FontSize = 13,
            FontWeight = FontWeight.Bold,
            Foreground = (IBrush?)Application.Current?.FindResource(fgKey),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        return avatar;
    }

    /// <summary>
    /// Enter 发送，Shift+Enter 换行。用 PreviewKeyDown 在 TextBox 处理前拦截，
    /// 避免 AcceptsReturn 先把回车变成换行；无输入或生成中时吞掉裸 Enter 防止误换行。
    /// </summary>
    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;

        e.Handled = true;
        if (DataContext is ChatViewModel vm && vm.SendCommand.CanExecute(null))
            vm.SendCommand.Execute(null);
    }
}
