using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace BATERABACKUP;

internal class AppDialog : Window
{
    private readonly Border body = new() { Padding = new Thickness(18) };

    protected AppDialog(string title, double width, bool resizable)
    {
        Title = title;
        Width = width;
        CanResize = resizable;
        SystemDecorations = SystemDecorations.None;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        RequestedThemeVariant = ThemeVariant.Dark;
        Background = new SolidColorBrush(Color.Parse("#15182B"));
        Foreground = new SolidColorBrush(Color.Parse("#F0ECFF"));

        var titleText = new TextBlock
        {
            Text = title,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(14, 0, 0, 0),
            IsHitTestVisible = false
        };
        var dragArea = new Border { Background = Brushes.Transparent, Child = titleText };
        dragArea.PointerPressed += (_, args) =>
        {
            if (args.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                BeginMoveDrag(args);
        };

        var close = new Button
        {
            Content = "×",
            FontSize = 19,
            Width = 36,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0)
        };
        ToolTip.SetTip(close, "Закрыть окно");
        AutomationProperties.SetName(close, "Закрыть окно");
        close.Click += (_, _) => Close();
        Grid.SetColumn(close, 1);

        var header = new Grid
        {
            Height = 43,
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Background = new SolidColorBrush(Color.Parse("#101223")),
            Children = { dragArea, close }
        };

        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Children = { header, body } };
        Grid.SetRow(body, 1);
        if (resizable)
        {
            var grip = new Border
            {
                Width = 10, Height = 10, Background = Brushes.Transparent,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Cursor = new Cursor(StandardCursorType.BottomRightCorner)
            };
            grip.PointerPressed += (_, args) =>
            {
                if (args.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                    BeginResizeDrag(WindowEdge.SouthEast, args);
            };
            Grid.SetRow(grip, 1);
            grid.Children.Add(grip);
        }

        Content = new Border
        {
            BorderBrush = new SolidColorBrush(Color.Parse("#353058")),
            BorderThickness = new Thickness(1),
            Child = grid
        };
        KeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape)
                return;
            Close();
            args.Handled = true;
        };
    }

    protected Control? Body
    {
        get => body.Child;
        set => body.Child = value;
    }

    internal static AppDialog WithBody(string title, double width, Control content, double? height = null)
    {
        var dialog = new AppDialog(title, width, resizable: false) { Body = content };
        if (height is { } fixedHeight)
            dialog.Height = fixedHeight;
        else
            dialog.SizeToContent = SizeToContent.Height;
        return dialog;
    }
}
