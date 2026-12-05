using System;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DITAP.Services;

/// <summary>
/// «Стекло» как Mica в Windows 11: берём текущие обои, один раз размываем их в маленькую картинку
/// размером с экран (в DIP) и кладём под полупрозрачный фон островка/дока, вырезая нужный кусок.
/// Никаких недокументированных API: работает в обычном прозрачном окне, края сглажены, тень сохраняется.
/// </summary>
public static class WallpaperBackdrop
{
    private const int Downscale = 8;    // размываем уменьшенную копию — быстро и мягко
    private const double BlurRadius = 9; // в пикселях уменьшенной копии (~70 px на экране)

    private static DispatcherTimer? _watch;
    private static DateTime _lastWrite;
    private static string _lastPath = "";

    /// <summary>Размытые обои; размер в DIP = размер основного экрана.</summary>
    public static BitmapSource? Blurred { get; private set; }
    public static event Action? Changed;

    public static void Start()
    {
        Rebuild();

        // смена обоев / темы
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.Desktop or UserPreferenceCategory.General)
                Application.Current?.Dispatcher.InvokeAsync(Rebuild);
        };
        SystemEvents.DisplaySettingsChanged += (_, _) => Application.Current?.Dispatcher.InvokeAsync(Rebuild);

        // слайд-шоу и Windows Spotlight меняют файл без события — проверяем раз в 30 с
        _watch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _watch.Tick += (_, _) =>
        {
            var (path, _) = FindWallpaper();
            if (path != _lastPath || (File.Exists(path) && File.GetLastWriteTimeUtc(path) != _lastWrite)) Rebuild();
        };
        _watch.Start();
    }

    /// <summary>Кисть-кусок размытых обоев. Viewbox обновляйте под положение элемента на экране (в DIP).</summary>
    public static ImageBrush? CreateBrush()
    {
        if (Blurred == null) return null;
        return new ImageBrush(Blurred)
        {
            ViewboxUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.Fill,
            Viewbox = new Rect(0, 0, 10, 10)
        };
    }

    private static void Rebuild()
    {
        try
        {
            double screenW = SystemParameters.PrimaryScreenWidth;
            double screenH = SystemParameters.PrimaryScreenHeight;
            int pw = Math.Max(16, (int)(screenW / Downscale));
            int ph = Math.Max(16, (int)(screenH / Downscale));

            var bg = BackgroundColor();
            var (path, style) = FindWallpaper();
            BitmapSource? img = File.Exists(path) ? LoadImage(path, pw * 2) : null;
            _lastPath = path;
            _lastWrite = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : default;

            // рисуем «экран» в уменьшенном масштабе с запасом по краям (чтобы размытие не темнело у кромки)
            double pad = BlurRadius * 2;
            var content = new DrawingVisual();
            using (var dc = content.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(bg), null, new Rect(-pad, -pad, pw + pad * 2, ph + pad * 2));
                if (img != null)
                {
                    var dest = Place(img.PixelWidth, img.PixelHeight, pw, ph, style, screenW);
                    if (style is "2" or "10" or "22" or "tile") dest.Inflate(pad, pad); // заполняющие режимы — тянем за край
                    dc.DrawImage(img, dest);
                }
            }
            var host = new ContainerVisual { Effect = new BlurEffect { Radius = BlurRadius, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Quality } };
            host.Children.Add(content);

            var rtb = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(host);

            // та же картинка, но с DPI = 96/Downscale → её размер в DIP равен размеру экрана
            int stride = pw * 4;
            var px = new byte[stride * ph];
            rtb.CopyPixels(px, stride, 0);
            var result = BitmapSource.Create(pw, ph, 96.0 / Downscale, 96.0 / Downscale, PixelFormats.Pbgra32, null, px, stride);
            result.Freeze();

            Blurred = result;
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Wallpaper backdrop failed: {ex.Message}");
        }
    }

    /// <summary>Где на «экране» pw×ph лежат обои с учётом режима (заполнение, по размеру, растянуть, по центру).</summary>
    private static Rect Place(int iw, int ih, int pw, int ph, string style, double screenW)
    {
        double sx = (double)pw / iw, sy = (double)ph / ih;
        switch (style)
        {
            case "2": // растянуть
                return new Rect(0, 0, pw, ph);
            case "6": // по размеру
            {
                double k = Math.Min(sx, sy);
                return Centered(iw * k, ih * k, pw, ph);
            }
            case "0": // по центру, исходный размер
            {
                double screenPx = System.Windows.Forms.Screen.PrimaryScreen?.Bounds.Width ?? screenW;
                double k = pw / screenPx; // экранные пиксели → уменьшенная копия
                return Centered(iw * k, ih * k, pw, ph);
            }
            default: // "10" заполнение, "22" расширение, плитка — как заполнение
            {
                double k = Math.Max(sx, sy);
                return Centered(iw * k, ih * k, pw, ph);
            }
        }
    }

    private static Rect Centered(double w, double h, int pw, int ph) => new((pw - w) / 2, (ph - h) / 2, w, h);

    private static (string Path, string Style) FindWallpaper()
    {
        string style = "10";
        string path = "";
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            path = key?.GetValue("WallPaper") as string ?? "";
            style = key?.GetValue("WallpaperStyle") as string ?? "10";
            if (key?.GetValue("TileWallpaper") as string == "1") style = "tile";
        }
        catch { }

        // актуальная картинка (в т.ч. слайд-шоу и Spotlight) всегда лежит здесь
        string transcoded = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Windows\Themes\TranscodedWallpaper");
        if (File.Exists(transcoded)) path = transcoded;

        return (path, style);
    }

    private static Color BackgroundColor()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Colors");
            var parts = (key?.GetValue("Background") as string ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3)
                return Color.FromRgb(byte.Parse(parts[0], CultureInfo.InvariantCulture),
                                     byte.Parse(parts[1], CultureInfo.InvariantCulture),
                                     byte.Parse(parts[2], CultureInfo.InvariantCulture));
        }
        catch { }
        return Color.FromRgb(0x20, 0x24, 0x2C);
    }

    private static BitmapSource? LoadImage(string path, int decodeWidth)
    {
        try
        {
            var ms = new MemoryStream(File.ReadAllBytes(path)); // без блокировки файла
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }
}
