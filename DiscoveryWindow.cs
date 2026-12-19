using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace BATERABACKUP;

internal sealed class DiscoveryWindow : AppDialog
{
    internal DiscoveryWindow(IReadOnlyList<BackupCandidate> candidates, IEnumerable<string> sources)
        : base("Автопоиск источников", 850, resizable: true)
    {
        Height = 620;
        MinWidth = 540;
        MinHeight = 390;

        var existing = new HashSet<string>(sources, StringComparer.OrdinalIgnoreCase);
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var filter = new TextBox
        {
            Watermark = "Название, тип или путь",
            Margin = new Thickness(0, 0, 0, 12)
        };
        Avalonia.Automation.AutomationProperties.SetName(filter, "Поиск по названию или пути");
        var categories = new[] { "Все типы" }.Concat(candidates.Select(item => item.Kind)
            .Distinct().OrderBy(kind => kind)).ToArray();
        var category = new ComboBox
        {
            ItemsSource = categories, SelectedIndex = 0, MinWidth = 162,
            HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 12)
        };
        Avalonia.Automation.AutomationProperties.SetName(category, "Тип источника");
        var rows = new StackPanel { Spacing = 4 };
        var selectVisible = new Button { Content = "Отметить видимые" };
        var clear = new Button { Content = "Снять выбор" };

        BackupCandidate[] VisibleRows()
        {
            var query = filter.Text?.Trim() ?? "";
            return candidates.Where(item =>
                (category.SelectedIndex == 0 || Equals(category.SelectedItem, item.Kind)) &&
                (item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 item.Kind.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 item.Path.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
        }
        var footer = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var add = new Button
        {
            Content = "Добавить выбранное", IsEnabled = false,
            Background = new SolidColorBrush(Color.Parse("#6337D9")),
            Foreground = Brushes.White,
            FontWeight = FontWeight.SemiBold
        };
        var cancel = new Button { Content = "Закрыть", IsCancel = true };

        void UpdateCount()
        {
            footer.Text = $"Выбрано: {selected.Count} из {candidates.Count}";
            add.IsEnabled = clear.IsEnabled = selected.Count > 0;
        }

        void Render()
        {
            rows.Children.Clear();
            var visible = VisibleRows();
            selectVisible.IsEnabled = visible.Any(item => !existing.Contains(item.Path));
            foreach (var item in visible)
            {
                var alreadyAdded = existing.Contains(item.Path);
                var label = new StackPanel { Spacing = 2 };
                label.Children.Add(new TextBlock
                {
                    Text = $"{item.Name} · {item.Kind}" + (alreadyAdded ? " · уже добавлено" : ""),
                    TextWrapping = TextWrapping.Wrap,
                    FontWeight = FontWeight.SemiBold
                });
                label.Children.Add(new TextBlock
                {
                    Text = item.Path,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(Color.Parse("#B4AAC7"))
                });
                var row = new CheckBox { Content = label, IsEnabled = !alreadyAdded, IsChecked = alreadyAdded || selected.Contains(item.Path) };
                row.IsCheckedChanged += (_, _) =>
                {
                    if (row.IsChecked == true)
                        selected.Add(item.Path);
                    else
                        selected.Remove(item.Path);
                    UpdateCount();
                };
                row.HorizontalAlignment = HorizontalAlignment.Stretch;
                row.Padding = new Thickness(10, 7);
                rows.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.Parse("#1D2038")),
                    CornerRadius = new CornerRadius(8),
                    Child = row
                });
            }
            if (rows.Children.Count == 0)
                rows.Children.Add(new TextBlock { Text = "Подходящих папок не найдено.", Margin = new Thickness(0, 10) });
        }

        filter.TextChanged += (_, _) => Render();
        category.SelectionChanged += (_, _) => Render();
        selectVisible.Click += (_, _) =>
        {
            foreach (var item in VisibleRows())
                if (!existing.Contains(item.Path))
                    selected.Add(item.Path);
            UpdateCount();
            Render();
        };
        clear.Click += (_, _) =>
        {
            selected.Clear();
            UpdateCount();
            Render();
        };
        Opened += (_, _) => filter.Focus();
        cancel.Click += (_, _) => Close();
        add.Click += (_, _) => Close(candidates.Where(item => selected.Contains(item.Path)).Select(item => item.Path).ToArray());

        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto"), Margin = new Thickness(0) };
        var heading = new TextBlock
        {
            Text = "Игры, программы и их данные",
            FontSize = 23,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, 0, 0, 12)
        };
        var scroll = new ScrollViewer { Content = rows, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, add }
        };
        var bottom = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
            Margin = new Thickness(0, 12, 0, 0),
            Children = { footer, buttons }
        };
        Grid.SetColumn(buttons, 1);
        var filters = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10,
            Children = { filter, category } };
        Grid.SetColumn(category, 1);
        var bulk = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 10),
            Children = { selectVisible, clear }
        };
        Grid.SetRow(filters, 1);
        Grid.SetRow(bulk, 2);
        Grid.SetRow(scroll, 3);
        Grid.SetRow(bottom, 4);
        grid.Children.Add(heading);
        grid.Children.Add(filters);
        grid.Children.Add(bulk);
        grid.Children.Add(scroll);
        grid.Children.Add(bottom);
        Body = grid;
        UpdateCount();
        Render();
    }
}



