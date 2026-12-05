using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DITAP.Dock;

public sealed class DockItem
{
    public string Key = "";
    public string? LaunchPath;   // .lnk или .exe
    public string ExeKey = "";   // путь к exe в нижнем регистре — для сопоставления с окнами
    public string Name = "";
    public bool Pinned;
    public ImageSource? Icon;
    public List<AppWindow> Windows = new();
}

/// <summary>Базовая ячейка дока: увеличение при наведении и «подпрыгивание».</summary>
public class DockCell : Grid
{
    protected readonly Grid Body;
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly TranslateTransform _shift = new();

    public string Caption { get; set; } = "";

    public DockCell(double width, double height, double visualSize)
    {
        Width = width;
        Height = height;
        Background = Brushes.Transparent; // чтобы ячейка ловила мышь целиком
        Cursor = Cursors.Hand;

        Body = new Grid
        {
            Width = visualSize,
            Height = visualSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 1)
        };
        var tg = new TransformGroup();
        tg.Children.Add(_scale);
        tg.Children.Add(_shift);
        Body.RenderTransform = tg;
        Children.Add(Body);
    }

    public void SetHover(bool on, double scale = 1.22)
    {
        var anim = new DoubleAnimation(on ? scale : 1.0, TimeSpan.FromMilliseconds(on ? 260 : 200))
        {
            EasingFunction = on ? new BackEase { Amplitude = 0.35, EasingMode = EasingMode.EaseOut }
                                : new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    public void Bounce()
    {
        var a = new DoubleAnimationUsingKeyFrames();
        a.KeyFrames.Add(new EasingDoubleKeyFrame(-16, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(160)),
            new QuadraticEase { EasingMode = EasingMode.EaseOut }));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(560)),
            new BounceEase { Bounces = 2, Bounciness = 2.5, EasingMode = EasingMode.EaseOut }));
        _shift.BeginAnimation(TranslateTransform.YProperty, a);
    }

    public void AppearAnimated()
    {
        var a = new DoubleAnimation(0.2, 1, TimeSpan.FromMilliseconds(380))
        {
            EasingFunction = new BackEase { Amplitude = 0.4, EasingMode = EasingMode.EaseOut }
        };
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, a);
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(250)));
    }
}

/// <summary>Ячейка приложения: иконка + точка «запущено» (шире — если окно активно).</summary>
public sealed class DockSlot : DockCell
{
    private readonly Image _img;
    private readonly Border _fallback;
    private readonly TextBlock _letter;
    private readonly Border _dot;
    private bool _lastRunning, _lastActive;

    public DockItem Item { get; private set; }

    /// <param name="cell">размер ячейки (задаёт высоту и шаг дока)</param>
    /// <param name="icon">размер видимого значка</param>
    public DockSlot(DockItem item, double cell, double icon, double height) : base(cell + 10, height, icon)
    {
        Item = item;

        _img = new Image { Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(_img, BitmapScalingMode.HighQuality);

        _letter = new TextBlock
        {
            FontSize = icon * 0.42,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _fallback = new Border
        {
            CornerRadius = new CornerRadius(icon * 0.24),
            Background = new LinearGradientBrush(Color.FromRgb(0x55, 0x58, 0x6A), Color.FromRgb(0x2A, 0x2B, 0x35), 90),
            Child = _letter
        };
        Body.Children.Add(_fallback);
        Body.Children.Add(_img);

        _dot = new Border
        {
            Width = 4,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 2),
            Opacity = 0,
            IsHitTestVisible = false
        };
        Children.Add(_dot);

        Update(item, false, force: true);
    }

    /// <summary>Цвет точки «запущено» (под цвет текста дока).</summary>
    public void SetDotBrush(Brush brush) => _dot.Background = brush;

    public void Update(DockItem item, bool active, bool force = false)
    {
        bool iconChanged = force || !ReferenceEquals(Item.Icon, item.Icon) || Item.Name != item.Name;
        Item = item;
        Caption = item.Name;

        if (iconChanged)
        {
            _img.Source = item.Icon;
            _img.Visibility = item.Icon == null ? Visibility.Collapsed : Visibility.Visible;
            _fallback.Visibility = item.Icon == null ? Visibility.Visible : Visibility.Collapsed;
            _letter.Text = item.Name.Length > 0 ? item.Name[..1].ToUpperInvariant() : "?";
        }

        bool running = item.Windows.Count > 0;
        if (!force && running == _lastRunning && active == _lastActive) return;
        _lastRunning = running;
        _lastActive = active;

        var dur = TimeSpan.FromMilliseconds(220);
        _dot.BeginAnimation(OpacityProperty, new DoubleAnimation(running ? (active ? 1.0 : 0.5) : 0, dur));
        _dot.BeginAnimation(WidthProperty, new DoubleAnimation(active ? 14 : 4, dur)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }
}
