using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using AIKnowledgeBase.App.Services;
using AIKnowledgeBase.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace AIKnowledgeBase.App;

public partial class App : Application
{
    private IServiceProvider? _services;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);

        var config = AppConfig.Load(AppContext.BaseDirectory);
        ThemeService.Apply(this, config.Theme);
        _services = ServiceRegistration.Build(config);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow
            {
                DataContext = _services!.GetRequiredService<MainWindowViewModel>()
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
