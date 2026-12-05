using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace DITAP.Controls;

/// <summary>Пляшущие полоски «сейчас играет».</summary>
public sealed class Equalizer : StackPanel
{
    private readonly List<Rectangle> _bars = new();
    private readonly Random _rnd = new();
    private bool _isPlaying;
    private double _barHeight = 14;

    public Equalizer()
    {
        Orientation = Orientation.Horizontal;
        VerticalAlignment = VerticalAlignment.Center;
        for (int i = 0; i < 4; i++)
        {
            var bar = new Rectangle
            {
                Width = 3,
                Height = _barHeight,
                RadiusX = 1.5,
                RadiusY = 1.5,
                Margin = new Thickness(1.5, 0, 1.5, 0),
                Fill = Brushes.White,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform(1, 0.25)
            };
            _bars.Add(bar);
            Children.Add(bar);
        }
    }

    public double BarHeight
    {
        get => _barHeight;
        set { _barHeight = value; foreach (var b in _bars) b.Height = value; }
    }

    public Brush BarBrush
    {
        set { foreach (var b in _bars) b.Fill = value; }
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            if (_isPlaying == value) return;
            _isPlaying = value;
            if (value) Start(); else Stop();
        }
    }

    private void Start()
    {
        foreach (var bar in _bars)
        {
            var anim = new DoubleAnimationUsingKeyFrames
            {
                RepeatBehavior = RepeatBehavior.Forever,
                AutoReverse = true
            };
            Timeline.SetDesiredFrameRate(anim, 24); // для полосок глазу хватает, а перерисовок вдвое меньше
            double t = 0;
            for (int k = 0; k < 4; k++)
            {
                t += 0.16 + _rnd.NextDouble() * 0.22;
                anim.KeyFrames.Add(new EasingDoubleKeyFrame(0.25 + _rnd.NextDouble() * 0.75,
                    KeyTime.FromTimeSpan(TimeSpan.FromSeconds(t)),
                    new SineEase { EasingMode = EasingMode.EaseInOut }));
            }
            ((ScaleTransform)bar.RenderTransform).BeginAnimation(ScaleTransform.ScaleYProperty, anim);
        }
    }

    private void Stop()
    {
        foreach (var bar in _bars)
        {
            var st = (ScaleTransform)bar.RenderTransform;
            st.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.25, TimeSpan.FromMilliseconds(250)));
        }
    }
}
