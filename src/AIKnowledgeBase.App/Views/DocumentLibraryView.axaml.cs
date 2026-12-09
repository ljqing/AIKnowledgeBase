using AIKnowledgeBase.App.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using AIKnowledgeBase.Core;

namespace AIKnowledgeBase.App.Views;

public partial class DocumentLibraryView : UserControl
{
    private static readonly FilePickerFileType SupportedFiles = new(Texts.Get("documentlibraryviewaxaml.0151"))
    {
        Patterns = new[]
        {
            "*.pdf", "*.docx", "*.md", "*.markdown", "*.txt", "*.html", "*.htm",
            "*.png", "*.jpg", "*.jpeg", "*.bmp", "*.tif", "*.tiff", "*.gif", "*.webp"
        }
    };

    public DocumentLibraryView()
    {
        InitializeComponent();
        ImportButton.Click += OnImportClicked;
        AddHandler(DragDrop.DropEvent, OnDrop);
        DragDrop.SetAllowDrop(this, true);
    }

    private DocumentLibraryViewModel? Vm => DataContext as DocumentLibraryViewModel;

    private async void OnImportClicked(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null || Vm is null) return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Texts.Get("documentlibraryviewaxaml.0152"),
            AllowMultiple = true,
            FileTypeFilter = new[] { SupportedFiles }
        });

        var paths = files.Select(f => f.TryGetLocalPath()).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (paths.Count > 0)
            await Vm.ImportFilesAsync(paths!);
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (Vm is null) return;

        var files = e.DataTransfer.TryGetFiles();
        if (files is null) return;

        var paths = files.Select(f => f.TryGetLocalPath()).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (paths.Count > 0)
            await Vm.ImportFilesAsync(paths!);
    }
}
