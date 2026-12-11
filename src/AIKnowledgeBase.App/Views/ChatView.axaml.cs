namespace AIKnowledgeBase.App.Views;

using System.Collections.Specialized;
using System.ComponentModel;
using AIKnowledgeBase.App.ViewModels;
using AIKnowledgeBase.Core.Models;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using AIKnowledgeBase.Core;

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
        // 会话列表与消息气泡是代码里手工拼的，纯 C# 文本不参与绑定刷新，语言切换后要整体重建
        Texts.CultureChanged += OnCultureChanged;
    }

    private void OnCultureChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() =>
            {
                RebuildConversationList();
                RebuildMessageList();
            });
            return;
        }
        RebuildConversationList();
        RebuildMessageList();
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
                Text = item.DisplayTitle,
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
            var thinking = MakeThinkingIndicator();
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
                // 等待首个 token 时显示思考动画；一旦开始流式输出或已完成即隐藏
                thinking.IsVisible = bubble.IsPending && string.IsNullOrWhiteSpace(bubble.Content);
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
                    sourceBlock.Text = Texts.Get("chatviewaxaml.0138") + bubble.Sources;
                    sourceBlock.IsVisible = !string.IsNullOrWhiteSpace(bubble.Sources);
                }
                if (args.PropertyName is nameof(ChatBubbleViewModel.Content) or
                    nameof(ChatBubbleViewModel.IsPending) or
                    nameof(ChatBubbleViewModel.Sources) or
                    nameof(ChatBubbleViewModel.IsTraceExpanded))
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
                    Opacity = 0,
                    Transitions = MakeFadeTransitions(),
                    Child = contentHost
                };
                bubbleBorder.AttachedToVisualTree += (_, _) => bubbleBorder.Opacity = 1;
                Grid.SetColumn(bubbleBorder, 1);
                grid.Children.Add(bubbleBorder);

                var avatar = MakeAvatar(Texts.Get("chatviewaxaml.0139"), "BackgroundSidebarBrush", "TextSecondaryBrush");
                Grid.SetColumn(avatar, 0);
                avatar.HorizontalAlignment = HorizontalAlignment.Right;
                grid.Children.Add(avatar);
            }
            else
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
                grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
                var avatar = MakeAvatar(Texts.Get("chatviewaxaml.0140"), "BrandSoftBrush", "BrandBrush");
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
                    Opacity = 0,
                    Transitions = MakeFadeTransitions(),
                    Child = contentHost
                };
                bubbleBorder.AttachedToVisualTree += (_, _) => bubbleBorder.Opacity = 1;

                // Star 列 + MaxWidth 时若用默认 Stretch，Avalonia 会把内容居中，
                // 侧边栏折叠后 Star 列变宽，气泡反而被推离头像。显式左对齐让它贴边。
                var answerPanel = new StackPanel
                {
                    Spacing = 4, MaxWidth = 760,
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                answerPanel.Children.Add(thinking);
                answerPanel.Children.Add(bubbleBorder);
                sourceBlock = new TextBlock
                {
                    Text = Texts.Get("chatviewaxaml.0141") + bubble.Sources,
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

    /// <summary>消息气泡出现时的淡入过渡。</summary>
    private static Transitions MakeFadeTransitions() => new()
    {
        new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(260) }
    };

    /// <summary>三个依次点亮的圆点，作为"思考中"的过渡动画。</summary>
    private static StackPanel MakeThinkingIndicator()
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            Margin = new Thickness(2, 2, 0, 0)
        };
        var brush = (IBrush?)Application.Current?.FindResource("BrandBrush")
                    ?? new SolidColorBrush(Colors.Gray);
        var dots = new List<Ellipse>();
        for (var i = 0; i < 3; i++)
        {
            var dot = new Ellipse { Width = 6, Height = 6, Fill = brush, Opacity = 0.25 };
            dots.Add(dot);
            panel.Children.Add(dot);
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(170) };
        var tick = 0;
        timer.Tick += (_, _) =>
        {
            for (var i = 0; i < dots.Count; i++)
                dots[i].Opacity = tick % dots.Count == i ? 1.0 : 0.25;
            tick++;
        };
        panel.AttachedToVisualTree += (_, _) => timer.Start();
        panel.DetachedFromVisualTree += (_, _) => timer.Stop();
        return panel;
    }

    /// <summary>
    /// 构建 Agent 轨迹视图：所有非回答步骤收在一个可折叠的「思考过程」里，
    /// 运行中展开、出答案后自动收起；最终 Answer 用 Markdown 常显。
    /// </summary>
    private static Control BuildTraceView(ChatBubbleViewModel bubble, IBrush foreground)
    {
        var root = new StackPanel { Spacing = 8 };
        var stepCards = new StackPanel { Spacing = 8 };
        var stepCount = 0;
        var streaming = false;

        foreach (var step in bubble.Steps)
        {
            if (step.Kind == AgentStepKind.Answer && !string.IsNullOrWhiteSpace(bubble.Content))
                continue; // 答案统一在轨迹末尾用 Markdown 渲染，避免重复

            if (step.IsStreaming) streaming = true;
            stepCount++;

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
                    Text = Texts.Format("chatviewaxaml.0142", step.Round), FontSize = 9,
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
                // 思考正文单独可折叠，点击标题切换（不冒泡到外层思考过程壳）
                body.IsVisible = step.IsExpanded;
                header.Cursor = new Cursor(StandardCursorType.Hand);
                header.Background = new SolidColorBrush(Colors.Transparent);
                var toggle = new StackPanel { Spacing = 6 };
                toggle.Children.Add(header);
                toggle.Children.Add(body);
                // 只点标题切换，避免选中正文文字时误收起
                header.Tapped += (_, e) =>
                {
                    step.IsExpanded = !step.IsExpanded;
                    e.Handled = true;
                };
                card.Child = toggle;
            }
            else
            {
                var panel = new StackPanel { Spacing = 5 };
                panel.Children.Add(header);
                panel.Children.Add(body);
                card.Child = panel;
            }
            stepCards.Children.Add(card);
        }

        if (stepCount > 0)
            root.Children.Add(BuildTraceShell(bubble, stepCards, stepCount, streaming));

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

    /// <summary>
    /// 「思考过程」外壳：一行可点的标题（箭头 + 步骤数），下面是步骤卡片；
    /// 折叠时只留标题行。
    /// </summary>
    private static Control BuildTraceShell(ChatBubbleViewModel bubble, StackPanel stepCards,
        int stepCount, bool streaming)
    {
        var muted = (IBrush?)Application.Current?.FindResource("TextMutedBrush")
                    ?? new SolidColorBrush(Colors.DimGray);

        var chevron = new TextBlock
        {
            Text = bubble.IsTraceExpanded ? "▾" : "▸",
            FontSize = 10, Foreground = muted,
            VerticalAlignment = VerticalAlignment.Center
        };
        var title = new TextBlock
        {
            Text = Texts.Format("chatviewaxaml.0151", stepCount) + (streaming ? " …" : ""),
            FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = muted,
            VerticalAlignment = VerticalAlignment.Center
        };
        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5,
            // 透明底让整行都可点（无背景的面板不参与命中测试）
            Background = new SolidColorBrush(Colors.Transparent),
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        header.Children.Add(chevron);
        header.Children.Add(title);

        var shell = new StackPanel { Spacing = 6 };
        shell.Children.Add(header);
        stepCards.IsVisible = bubble.IsTraceExpanded;
        shell.Children.Add(stepCards);

        header.Tapped += (_, _) => bubble.IsTraceExpanded = !bubble.IsTraceExpanded;
        return shell;
    }

    private static (string Label, string ColorKey, string BgKey) StepStyle(AgentStepKind kind) => kind switch
    {
        AgentStepKind.Thought => (Texts.Get("chatviewaxaml.0143"), "TextSecondaryBrush", "BackgroundSurfaceBrush"),
        AgentStepKind.Action => (Texts.Get("chatviewaxaml.0144"), "BrandBrush", "BrandSoftBrush"),
        AgentStepKind.Observation => (Texts.Get("chatviewaxaml.0145"), "SuccessBrush", "BackgroundSurfaceBrush"),
        AgentStepKind.Plan => (Texts.Get("chatviewaxaml.0146"), "AccentBrush", "AccentSoftBrush"),
        AgentStepKind.Step => (Texts.Get("chatviewaxaml.0147"), "TextPrimaryBrush", "BackgroundSurfaceBrush"),
        AgentStepKind.Answer => (Texts.Get("chatviewaxaml.0148"), "BrandBrush", "BrandSoftBrush"),
        AgentStepKind.Error => (Texts.Get("chatviewaxaml.0149"), "AccentBrush", "AccentSoftBrush"),
        _ => (Texts.Get("chatviewaxaml.0150"), "TextSecondaryBrush", "BackgroundSurfaceBrush")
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
