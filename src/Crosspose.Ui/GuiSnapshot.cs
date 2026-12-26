using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;

namespace Crosspose.Ui;

/// <summary>
/// <c>--screenshot &lt;file.png&gt; [--screenshot-delay &lt;seconds&gt;]</c>: the main window opens off-screen without
/// taking focus, is rendered to a PNG once it has loaded its data, and the app exits. For documentation images.
/// </summary>
public static class GuiSnapshot
{
    public static string? Path { get; private set; }
    public static TimeSpan Delay { get; private set; } = TimeSpan.FromSeconds(8);
    public static bool IsActive => Path is not null;

    /// <summary>A window to capture instead of the main window, such as a details window the app opened for the snapshot.</summary>
    public static Window? Target { get; set; }

    public static void Attach(Application app, IReadOnlyList<string> args, ILogger? logger = null)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (args[i].Equals("--screenshot", StringComparison.OrdinalIgnoreCase)) Path = System.IO.Path.GetFullPath(args[i + 1]);
            if (args[i].Equals("--screenshot-delay", StringComparison.OrdinalIgnoreCase) && double.TryParse(args[i + 1], System.Globalization.CultureInfo.InvariantCulture, out var seconds))
                Delay = TimeSpan.FromSeconds(seconds);
        }
        if (Path is null) return;

        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            if (sender is not Window window || window != app.MainWindow) return;
            var timer = new DispatcherTimer { Interval = Delay };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                try
                {
                    Save(Target ?? window, Path);
                    logger?.LogInformation("Saved screenshot {Path}", Path);
                    app.Shutdown(0);
                }
                catch (Exception ex)
                {
                    logger?.LogError(ex, "event=gui.screenshot_failed path={Path}", Path);
                    app.Shutdown(1);
                }
            };
            timer.Start();
        }));
    }

    /// <summary>Keeps a snapshot window out of the user's way: no focus, no taskbar button, outside the visible desktop.</summary>
    public static void Hide(Window window)
    {
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -32000;
        window.Top = -32000;
    }

    public static void Save(FrameworkElement element, string path)
    {
        var content = element is Window { Content: FrameworkElement inner } ? inner : element;
        var width = (int)Math.Ceiling(content.ActualWidth);
        var height = (int)Math.Ceiling(content.ActualHeight);
        if (width <= 0 || height <= 0) throw new InvalidOperationException($"Nothing rendered to capture ({width}x{height}).");
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var dc = background.RenderOpen())
        {
            var brush = (element as Window)?.Background ?? Brushes.White;
            dc.DrawRectangle(brush, null, new Rect(0, 0, width, height));
        }
        bitmap.Render(background);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
