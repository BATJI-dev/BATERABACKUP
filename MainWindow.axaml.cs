using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Layout;
using Microsoft.Win32;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Platform.Storage;

namespace BATERABACKUP;

public partial class MainWindow : Window
{
    private static readonly FilePickerFileType Bin = new("Резервная копия BATERABACKUP") { Patterns = new[] { "*.bin" } };
    private static readonly FilePickerFileType Playbook = new("AME Playbook") { Patterns = new[] { "*.apbx" } };
    private static readonly FilePickerFileType Zip = new("ZIP-архив") { Patterns = new[] { "*.zip" } };
    public static FuncValueConverter<string, string> SourceName { get; } = new(path =>
        string.IsNullOrEmpty(path) ? "" :
        Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path);

    private readonly ObservableCollection<string> journal = new();
    private readonly ObservableCollection<string> sources = new();
    private readonly SourceListStore sourceStore = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BATERABACKUP", "sources.json"));
    private CancellationTokenSource? activeOperation;
    private bool busy;
    private string? resultFolder;

    public MainWindow()
    {
        InitializeComponent();
        try
        {
            foreach (var path in sourceStore.Load())
                sources.Add(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            SetStatus($"Не удалось загрузить список источников · {error.Message}");
        }

        SourcesList.ItemsSource = sources;
        Refresh();
        Closing += (_, args) =>
        {
            if (busy)
                args.Cancel = true;
        };
    }

    protected override void OnOpened(EventArgs args)
    {
        base.OnOpened(args);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ||
            TryGetPlatformHandle() is not { } platform)
            return;

        const int cornerPreference = 33;
        const int borderColor = 34;
        const uint roundedCorners = 2;
        const uint noBorderColor = 0xFFFFFFFE;
        DwmSetWindowAttribute(platform.Handle, cornerPreference, roundedCorners, sizeof(uint));
        DwmSetWindowAttribute(platform.Handle, borderColor, noBorderColor, sizeof(uint));
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, in uint value, int size);

    protected override void OnPropertyChanged(Avalonia.AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != WindowStateProperty || ResizeGrips is null)
            return;

        ResizeGrips.IsVisible = WindowState == WindowState.Normal;
    }

    private void ResizeGripPressed(object? sender, PointerPressedEventArgs args)
    {
        if (args.Source is not Border { Tag: string tag } ||
            !args.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            !Enum.TryParse<WindowEdge>(tag, out var edge))
            return;

        BeginResizeDrag(edge, args);
        args.Handled = true;
    }

    private void TitleBarPointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (!args.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (args.ClickCount == 2)
            ToggleMaximize();
        else
            BeginMoveDrag(args);

        args.Handled = true;
    }

    private void MinimizeWindow(object? sender, RoutedEventArgs args) => WindowState = WindowState.Minimized;

    private void CloseWindow(object? sender, RoutedEventArgs args) => Close();

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private async void AddFolders(object? sender, RoutedEventArgs args) =>
        await Execute(async () =>
        {
            var picked = await StorageProvider.OpenFolderPickerAsync(new()
            {
                Title = "Выберите папки для резервной копии",
                AllowMultiple = true
            });
            AddSources(picked);
        });

    private async void AddFiles(object? sender, RoutedEventArgs args) =>
        await Execute(async () =>
        {
            var picked = await StorageProvider.OpenFilePickerAsync(new()
            {
                Title = "Выберите файлы для резервной копии",
                AllowMultiple = true
            });
            AddSources(picked);
        });

    private void SourceDragOver(object? sender, DragEventArgs args)
    {
        args.DragEffects = !busy && args.DataTransfer.Contains(DataFormat.File)
            ? DragDropEffects.Copy : DragDropEffects.None;
        args.Handled = true;
    }

    private async void SourceDrop(object? sender, DragEventArgs args)
    {
        args.Handled = true;
        var files = args.DataTransfer.TryGetFiles();
        if (files is { Length: > 0 })
            await Execute(() =>
            {
                AddSources(files);
                return Task.CompletedTask;
            });
    }

    private void AddSources(System.Collections.Generic.IEnumerable<IStorageItem> items)
    {
        var paths = items.Select(item =>
        {
            var localPath = item.TryGetLocalPath()
                ?? throw new IOException("Выбранный источник недоступен как локальный путь.");
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(localPath));
        });
        RememberSources(paths);
    }

    private int RememberSources(System.Collections.Generic.IEnumerable<string> paths)
    {
        var additions = paths.Except(sources, StringComparer.OrdinalIgnoreCase).ToArray();
        if (additions.Length == 0)
            return 0;

        sourceStore.Save(sources.Concat(additions).ToArray());
        foreach (var path in additions)
            sources.Add(path);
        return additions.Length;
    }

    private async void DiscoverSources(object? sender, RoutedEventArgs args) =>
        await Execute(async () =>
        {
            if (!OperatingSystem.IsWindows())
                return;
            System.Collections.Generic.IReadOnlyList<BackupCandidate> candidates = [];
            await Transfer(async (_, token) =>
            {
                SetStatus("Поиск игр, программ и пользовательских данных…");
                candidates = await Task.Run(() =>
                    OperatingSystem.IsWindows() ? SourceDiscovery.Scan(token) : [], token);
            });
            Refresh();
            SetStatus($"Найдено источников: {candidates.Count}");
            var dialog = new DiscoveryWindow(candidates, sources);
            var paths = await dialog.ShowDialog<string[]?>(this);
            if (paths is not null)
                SetStatus($"Добавлено источников: {RememberSources(paths)}");
        });

    private async void RemoveSources(object? sender, RoutedEventArgs args) =>
        await Execute(() =>
        {
            var removed = SourcesList.SelectedItems?.Cast<string>().ToArray() ?? [];
            if (removed.Length == 0)
                return Task.CompletedTask;

            sourceStore.Save(sources.Except(removed, StringComparer.OrdinalIgnoreCase).ToArray());
            foreach (var source in removed)
                sources.Remove(source);
            return Task.CompletedTask;
        });

    private void SourceSelectionChanged(object? sender, SelectionChangedEventArgs args) => Refresh();

    private async void CreateBackup(object? sender, RoutedEventArgs args) =>
        await Execute(async () =>
        {
            var snapshot = sources.ToArray();
            foreach (var source in snapshot)
            {
                if (!File.Exists(source) && !Directory.Exists(source))
                    throw new IOException($"Источник недоступен · {source}");
            }

            var file = await StorageProvider.SaveFilePickerAsync(new()
            {
                Title = "Сохранить резервную копию",
                SuggestedFileName = $"BATERABACKUP-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.bin",
                DefaultExtension = "bin",
                FileTypeChoices = new[] { Bin },
                ShowOverwritePrompt = true
            });

            if (file is null)
                return;
            var destination = file.TryGetLocalPath() ?? throw new IOException("Выберите локальный путь.");
            if (!string.Equals(Path.GetExtension(destination), ".bin", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Укажите расширение .bin для резервной копии.");

            await Transfer(async (progress, token) =>
            {
                await Task.Run(() => BackupArchive.Create(snapshot, destination, progress, token), token);
                resultFolder = Path.GetDirectoryName(destination);
                RecordStatus($"Архив сохранён · {destination}");
            });
        });

    private async void RestoreBackup(object? sender, RoutedEventArgs args) =>
        await Execute(async () =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new()
            {
                Title = "Откройте резервную копию",
                FileTypeFilter = new[] { Bin, Zip }
            });
            if (files.Count == 0)
                return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new()
            {
                Title = "Куда восстановить файлы?"
            });
            if (folders.Count == 0)
                return;
            var archive = files[0].TryGetLocalPath() ?? throw new IOException("Откройте локальный архив.");
            var parent = folders[0].TryGetLocalPath() ?? throw new IOException("Выберите локальную папку.");
            await Transfer(async (progress, token) =>
            {
                var restored = await Task.Run(() => BackupArchive.Restore(archive, parent, progress, token), token);
                resultFolder = restored;
                RecordStatus($"Восстановлено · {restored}");
            });
        });

    private async void SaveWindowsSettings(object? sender, RoutedEventArgs args) =>
        await Execute(async () =>
        {
            WindowsCard.Flyout?.Hide();
            if (!OperatingSystem.IsWindows())
                return;
            var file = await StorageProvider.SaveFilePickerAsync(new()
            {
                Title = "Сохранить настройки Windows",
                SuggestedFileName = $"BATERABACKUP-Windows-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.apbx",
                DefaultExtension = "apbx",
                FileTypeChoices = new[] { Playbook },
                ShowOverwritePrompt = true
            });
            if (file is null)
                return;
            var path = file.TryGetLocalPath() ?? throw new IOException("Выберите локальный путь.");
            await WindowsSettings.SavePlaybook(path, Registry.CurrentUser);
            resultFolder = Path.GetDirectoryName(path);
            RecordStatus($"Настройки сохранены · {path}");
        });

    private async void RestoreWindowsSettings(object? sender, RoutedEventArgs args) =>
        await Execute(async () =>
        {
            WindowsCard.Flyout?.Hide();
            if (!OperatingSystem.IsWindows())
                return;
            var files = await StorageProvider.OpenFilePickerAsync(new()
            {
                Title = "Выберите снимок настроек Windows",
                FileTypeFilter = new[] { Playbook, Bin }
            });
            if (files.Count == 0)
                return;
            var path = files[0].TryGetLocalPath() ?? throw new IOException("Откройте локальный снимок.");
            if (Path.GetExtension(path).Equals(".apbx", StringComparison.OrdinalIgnoreCase))
            {
                if (await ConfirmAction("Восстановление настроек Windows",
                        $"Запустить Playbook «{files[0].Name}» с правами администратора?", "Запустить AME"))
                    await LaunchAme(await PlaybookPackage.Extract(path), string.Empty);
                return;
            }

            if (!await ConfirmAction("Восстановление настроек Windows", $"Применить настройки из «{files[0].Name}» к текущей учётной записи Windows?", "Применить"))
                return;
            var count = WindowsSettings.Restore(path, Registry.CurrentUser);
            RecordStatus($"Применено настроек: {count}. Выйдите из учётной записи Windows и войдите снова.");
        });

    private async void RunAme(object? sender, RoutedEventArgs args) =>
        await Execute(async () =>
        {
            AmeCard.Flyout?.Hide();
            if (!OperatingSystem.IsWindows())
                return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new()
            {
                Title = "Выберите папку распакованного AME Playbook"
            });
            if (folders.Count == 0)
                return;
            var folder = folders[0].TryGetLocalPath() ?? throw new IOException("Выберите локальную папку.");

            if (!await ConfirmAction("Запуск AME Playbook",
                    $"Запустить «{folders[0].Name}» с правами администратора? Сценарий может изменить компоненты Windows. Снимок сохраняет только настройки, перечисленные в разделе «Настройки Windows».",
                    "Сохранить снимок и запустить"))
                return;

            await LaunchAme(folder, AmeOptions.Text ?? string.Empty);
        });

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private async Task LaunchAme(string folder, string options)
    {
        var startInfo = AmePlaybook.Prepare(folder, options);
        var snapshots = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BATERABACKUP", "WindowsSnapshots");
        Directory.CreateDirectory(snapshots);
        var snapshot = Path.Combine(snapshots, $"Before-AME-{DateTime.Now:yyyy-MM-dd_HH-mm-ss-fff}.apbx");
        await WindowsSettings.SavePlaybook(snapshot, Registry.CurrentUser);
        resultFolder = snapshots;
        SetStatus($"Снимок сохранён · {snapshot}");
        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new IOException("Не удалось запустить движок AME.");
            SetStatus("AME выполняется. Следите за выводом в окне движка.");
            await process.WaitForExitAsync();
            RecordStatus($"AME завершился (код {process.ExitCode}). Снимок · {snapshot}");
        }
        catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            SetStatus($"Запуск AME отменён · снимок {snapshot}");
        }
    }

    private Task<bool> ConfirmAction(string title, string message, string action)
    {
        var apply = new Button { Content = action };
        var cancel = new Button { Content = "Отмена", IsCancel = true };
        var layout = new StackPanel
        {
            Spacing = 16,
            Children =
            {
                new TextBlock
                {
                    Text = message,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap
                },
                new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    Spacing = 10,
                    Children = { cancel, apply }
                }
            }
        };
        var dialog = AppDialog.WithBody(title, 450, layout);
        apply.Background = new SolidColorBrush(Color.Parse("#6337D9"));
        apply.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        return dialog.ShowDialog<bool>(this);
    }

    private async Task Execute(Func<Task> action)
    {
        if (busy)
            return;
        busy = true;
        Refresh();
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            RecordStatus("Операция отменена");
        }
        catch (Exception exception)
        {
            RecordStatus($"Ошибка · {exception.Message}");
        }
        finally
        {
            busy = false;
            Refresh();
        }
    }

    private async Task Transfer(Func<IProgress<string>, CancellationToken, Task> action)
    {
        using var operation = new CancellationTokenSource();
        activeOperation = operation;
        resultFolder = null;
        SetStatus("Подготовка…");
        Refresh();

        var progress = new Progress<string>(path =>
        {
            if (activeOperation != operation || operation.IsCancellationRequested)
                return;
            SetStatus($"Обработка · {path}");
        });
        try
        {
            await action(new ThrottledProgress(progress), operation.Token);
        }
        finally
        {
            activeOperation = null;
        }
    }

    private void ShowBackups(object? sender, RoutedEventArgs args) =>
        WorkspaceScroll.Offset = default;

    private void ShowSettings(object? sender, RoutedEventArgs args)
    {
        if (!busy)
            WindowsCard.Flyout?.ShowAt(ParametersButton);
    }

    private async void ShowJournal(object? sender, RoutedEventArgs args)
    {
        var list = new ListBox { ItemsSource = journal, Background = Brushes.Transparent };
        var close = new Button { Content = "Закрыть", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
        var layout = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(close, Dock.Bottom);
        layout.Children.Add(close);
        layout.Children.Add(journal.Count == 0 ? new TextBlock { Text = "В этом сеансе пока нет операций." } : list);
        var dialog = AppDialog.WithBody("Журнал операций", 560, layout, 360);
        close.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }

    private void RecordStatus(string message)
    {
        journal.Insert(0, $"{DateTime.Now:HH:mm:ss}  {message}");
        if (journal.Count > 100)
            journal.RemoveAt(journal.Count - 1);
        SetStatus(message);
    }

    private void SetStatus(string message)
    {
        StatusBar.IsVisible = true;
        StatusText.Text = message;
        ToolTip.SetTip(StatusText, message);
    }

    private void Refresh()
    {
        DiscoverButton.IsEnabled = NavDiscoverButton.IsEnabled = !busy && OperatingSystem.IsWindows();
        AddFolderButton.IsEnabled = AddFileButton.IsEnabled = RestoreButton.IsEnabled = !busy;
        AmeCard.IsEnabled = !busy && OperatingSystem.IsWindows();
        WindowsCard.IsEnabled = ParametersButton.IsEnabled = !busy && OperatingSystem.IsWindows();
        CreateButton.IsEnabled = !busy && sources.Count > 0;
        RemoveButton.IsVisible = !busy && SourcesList.SelectedItems?.Count > 0;
        EmptyText.IsVisible = sources.Count == 0;
        CountText.Text = $"Источников: {sources.Count}";
        CancelButton.IsVisible = ActivityBar.IsVisible = activeOperation is not null;
        CancelButton.IsEnabled = activeOperation?.IsCancellationRequested == false;
        OpenButton.IsVisible = !busy && resultFolder is not null;
    }

    private void CancelOperation(object? sender, RoutedEventArgs args)
    {
        activeOperation?.Cancel();
        SetStatus("Отмена операции…");
        Refresh();
    }

    private async void OpenResult(object? sender, RoutedEventArgs args)
    {
        if (resultFolder is { } path)
            await Execute(async () =>
            {
                if (!await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path)))
                    throw new IOException("Не удалось открыть папку.");
            });
    }

    private sealed class ThrottledProgress(IProgress<string> progress) : IProgress<string>
    {
        private long lastUpdate = -100;

        public void Report(string value)
        {
            var now = Environment.TickCount64;
            if (now - lastUpdate < 80)
                return;
            lastUpdate = now;
            progress.Report(value);
        }
    }
}





















