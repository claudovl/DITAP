using System;
using System.Collections.Specialized;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using ManagedShell.Common.Helpers;
using ManagedShell.WindowsTray;
using DITAP.Services;

namespace DITAP.Dock;

/// <summary>
/// Собственное выпадающее окно трея. Значки перехватывает ManagedShell (свой Shell_TrayWnd,
/// сообщения пересылаются Проводнику), а клики мы передаём приложениям как настоящий трей.
/// </summary>
public sealed class TrayFlyout : Window
{
    private readonly NotificationArea _area;
    private readonly WrapPanel _grid;
    private readonly TextBlock _empty;
    private readonly Point _anchorTopCenter; // в DIP: точка над кнопкой «^»
    private const int Columns = 6;
    private const double Cell = 38;

    public TrayFlyout(NotificationArea area, Point anchorTopCenter)
    {
        _area = area;
        _anchorTopCenter = anchorTopCenter;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        var glass = Theme.Glass;
        double flyOpacity = Math.Clamp(App.Settings.Opacity + 0.1, 0.3, 1);
        Foreground = Theme.Brush(Theme.TextFor(glass, flyOpacity));

        _grid = new WrapPanel { MaxWidth = Columns * Cell };
        _empty = new TextBlock { Text = "Нет значков", Opacity = 0.5, FontSize = 12, Margin = new Thickness(12, 6, 12, 6) };

        var panel = new Border
        {
            Background = Theme.Brush(glass, (byte)(flyOpacity * 255)),
            BorderBrush = new LinearGradientBrush(Color.FromArgb(0x40, 255, 255, 255), Color.FromArgb(0x0A, 255, 255, 255), 90),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(8),
            Margin = new Thickness(16), // место под тень
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 4, Direction = 270, Opacity = 0.4 },
            Child = new Grid { Children = { _grid, _empty } }
        };
        Content = panel;

        Rebuild();
        _area.TrayIcons.CollectionChanged += OnIconsChanged;

        Loaded += (_, _) =>
        {
            Left = _anchorTopCenter.X - ActualWidth / 2;
            Top = _anchorTopCenter.Y - ActualHeight + 6;
            panel.RenderTransformOrigin = new Point(0.5, 1);
            var st = new ScaleTransform(0.92, 0.92);
            panel.RenderTransform = st;
            var ease = new BackEase { Amplitude = 0.3, EasingMode = EasingMode.EaseOut };
            st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
            st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)));
            Activate();
        };

        // клик мимо (или открылось меню значка) — закрываемся, как системный трей
        Deactivated += (_, _) => SafeClose();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) SafeClose(); };
        Closed += (_, _) => _area.TrayIcons.CollectionChanged -= OnIconsChanged;
    }

    private bool _closing;
    private void SafeClose()
    {
        if (_closing) return;
        _closing = true;
        Dispatcher.InvokeAsync(Close);
    }

    private void OnIconsChanged(object? sender, NotifyCollectionChangedEventArgs e) => Dispatcher.InvokeAsync(Rebuild);

    private void Rebuild()
    {
        _grid.Children.Clear();
        foreach (var icon in _area.TrayIcons.Where(i => !i.IsHidden))
            _grid.Children.Add(MakeCell(icon));
        _empty.Visibility = _grid.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private FrameworkElement MakeCell(NotifyIcon icon)
    {
        var img = new Image { Width = 20, Height = 20, Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        img.SetBinding(Image.SourceProperty, new Binding(nameof(NotifyIcon.Icon)) { Source = icon });

        var cell = new Border
        {
            Width = Cell,
            Height = Cell,
            CornerRadius = new CornerRadius(9),
            Background = Brushes.Transparent,
            Child = img
        };
        cell.SetBinding(ToolTipProperty, new Binding(nameof(NotifyIcon.Title)) { Source = icon });

        int dbl = System.Windows.Forms.SystemInformation.DoubleClickTime;
        cell.MouseEnter += (_, _) =>
        {
            cell.Background = new SolidColorBrush(Color.FromArgb(0x2A, 255, 255, 255));
            icon.IconMouseEnter(MouseHelper.GetCursorPositionParam());
        };
        cell.MouseLeave += (_, _) =>
        {
            cell.Background = Brushes.Transparent;
            icon.IconMouseLeave(MouseHelper.GetCursorPositionParam());
        };
        cell.MouseMove += (_, _) => icon.IconMouseMove(MouseHelper.GetCursorPositionParam());
        cell.MouseDown += (_, e) =>
        {
            icon.IconMouseDown(e.ChangedButton, MouseHelper.GetCursorPositionParam(), dbl);
            e.Handled = true;
        };
        cell.MouseUp += (_, e) =>
        {
            icon.IconMouseUp(e.ChangedButton, MouseHelper.GetCursorPositionParam(), dbl);
            e.Handled = true;
        };
        return cell;
    }
}
