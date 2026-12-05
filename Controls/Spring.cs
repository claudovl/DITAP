using System;
using System.Diagnostics;
using System.Windows.Media;

namespace DITAP.Controls;

/// <summary>Пружина: даёт «живой» отскок, как у анимаций Apple.</summary>
public sealed class Spring
{
    public double Value, Velocity, Target;
    public double Stiffness = 340, Damping = 27;

    public Spring(double v) { Value = Target = v; }

    public void Step(double dt)
    {
        double force = -Stiffness * (Value - Target) - Damping * Velocity;
        Velocity += force * dt;
        Value += Velocity * dt;
    }

    public bool Settled => Math.Abs(Value - Target) < 0.2 && Math.Abs(Velocity) < 0.2;
    public void Snap() { Value = Target; Velocity = 0; }
}

/// <summary>Крутит набор пружин покадрово, пока они не успокоятся, и вызывает apply() на каждом кадре.</summary>
public sealed class SpringAnimator
{
    private readonly Spring[] _springs;
    private readonly Action _apply;
    private readonly Stopwatch _clock = new();
    private bool _running;

    public SpringAnimator(Action apply, params Spring[] springs)
    {
        _apply = apply;
        _springs = springs;
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _clock.Restart();
        CompositionTarget.Rendering += OnFrame;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        double dt = Math.Min(_clock.Elapsed.TotalSeconds, 1.0 / 30);
        _clock.Restart();

        const int sub = 4; // мелкие шаги — стабильнее при низком FPS
        for (int i = 0; i < sub; i++)
            foreach (var s in _springs) s.Step(dt / sub);

        bool settled = true;
        foreach (var s in _springs) settled &= s.Settled;
        if (settled)
        {
            foreach (var s in _springs) s.Snap();
            CompositionTarget.Rendering -= OnFrame;
            _running = false;
        }

        _apply();
    }
}
