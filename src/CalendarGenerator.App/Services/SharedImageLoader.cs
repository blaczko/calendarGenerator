using System.IO;
using System.Windows.Media.Imaging;

namespace CalendarGenerator.App.Services;

/// <summary>
/// Loads images without locking the source file (UriSource keeps a lock on some Windows builds).
/// </summary>
public static class SharedImageLoader
{
    public static BitmapImage LoadBitmap(string path, int? decodePixelWidth = null)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bi.StreamSource = stream;
        if (decodePixelWidth is > 0)
            bi.DecodePixelWidth = decodePixelWidth.Value;
        bi.EndInit();
        bi.Freeze();
        return bi;
    }
}
