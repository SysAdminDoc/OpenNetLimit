using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OpenNetLimit.UI.Services;

/// <summary>
/// Each program's own icon, read from its file once and kept by path. One background thread reads
/// them all, so a slow disk or network share never holds the window up.
/// </summary>
internal static class AppIcons
{
    /// <summary>The pixels to read. The list draws 18 units, which is 36 pixels at 200% and more with bigger text.</summary>
    private const int Size = 48;

    private static readonly ConcurrentDictionary<string, Task<ImageSource?>> Icons = new(StringComparer.OrdinalIgnoreCase);
    private static readonly BlockingCollection<Task> Waiting = StartReading();

    /// <summary>The icon of the program at <paramref name="path"/>, null when it has none or its file can't be read.</summary>
    public static Task<ImageSource?> Of(string path) => Icons.GetOrAdd(path, static path =>
    {
        var read = new Task<ImageSource?>(() => Read(path));
        Waiting.Add(read);
        return read;
    });

    private static BlockingCollection<Task> StartReading()
    {
        var waiting = new BlockingCollection<Task>();
        new Thread(() =>
        {
            foreach (var read in waiting.GetConsumingEnumerable())
                read.RunSynchronously();
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "OpenNetLimit app icons"
        }.Start();
        return waiting;
    }

    private static ImageSource? Read(string path)
    {
        try
        {
            using var icon = System.Drawing.Icon.ExtractIcon(path, 0, Size);
            if (icon is null)
                return null;
            var image = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        catch
        {
            // Whatever is wrong with someone else's file, the list has its own icon to show instead.
            return null;
        }
    }
}
