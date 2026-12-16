using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FloatingMediaController.Interop;

namespace FloatingMediaController.Services;

/// <summary>Loads and caches row icons. Call from the UI thread.</summary>
internal static class IconService
{
    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ImageSource, object> Failed = new();

    /// <summary>Is there really a picture to show? One from the web may still be on its way, or have failed.</summary>
    public static bool IsLoaded(ImageSource? image) =>
        image is not null && !Failed.TryGetValue(image, out _) && image is not BitmapSource { IsFrozen: false, IsDownloading: true };

    public static ImageSource? FromExe(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath))
        {
            return null;
        }

        var key = "exe:" + exePath;
        if (Cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        ImageSource? result = null;
        try
        {
            var info = new NativeMethods.SHFILEINFO();
            var ok = NativeMethods.SHGetFileInfo(exePath, 0, ref info, (uint)Marshal.SizeOf<NativeMethods.SHFILEINFO>(), NativeMethods.SHGFI_ICON | NativeMethods.SHGFI_LARGEICON);
            if (ok != IntPtr.Zero && info.hIcon != IntPtr.Zero)
            {
                try
                {
                    var source = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    source.Freeze();
                    result = source;
                }
                finally
                {
                    NativeMethods.DestroyIcon(info.hIcon);
                }
            }
        }
        catch
        {
            result = null;
        }

        Cache[key] = result;
        return result;
    }

    public static async Task<ImageSource?> FromPackagedAppAsync(string appUserModelId)
    {
        var key = "pkg:" + appUserModelId;
        if (Cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        ImageSource? result = null;
        try
        {
            var info = global::Windows.ApplicationModel.AppInfo.GetFromAppUserModelId(appUserModelId);
            var logo = info.DisplayInfo.GetLogo(new global::Windows.Foundation.Size(64, 64));
            using var stream = await logo.OpenReadAsync();
            using var managed = stream.AsStreamForRead();
            using var buffer = new MemoryStream();
            await managed.CopyToAsync(buffer);
            result = FromBytes(buffer.ToArray(), 48);
        }
        catch
        {
            result = null;
        }

        Cache[key] = result;
        return result;
    }

    /// <summary>Favicons (32 px) and artwork (larger) from http(s) or inline data: URLs.</summary>
    public static ImageSource? FromUrl(string? url, int decodeWidth = 32)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var key = "url" + decodeWidth + ":" + url;
        if (Cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        ImageSource? result = null;
        try
        {
            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var marker = url.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
                if (marker > 0 && !url.Contains("svg", StringComparison.OrdinalIgnoreCase))
                {
                    result = FromBytes(Convert.FromBase64String(url[(marker + 8)..]), decodeWidth);
                }
            }
            else if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
                     !uri.AbsolutePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            {
                // Downloads asynchronously; WPF renders it when ready.
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.UriSource = uri;
                bitmap.DecodePixelWidth = decodeWidth;
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bitmap.DownloadFailed += (_, _) => Failed.AddOrUpdate(bitmap, true);
                bitmap.DecodeFailed += (_, _) => Failed.AddOrUpdate(bitmap, true);
                bitmap.EndInit();
                result = bitmap;
            }
        }
        catch
        {
            result = null;
        }

        // Keep the favicon cache small.
        if (Cache.Count > 256)
        {
            Cache.Clear();
        }

        Cache[key] = result;
        return result;
    }

    public static ImageSource? FromBytes(byte[]? bytes, int decodeWidth)
    {
        if (bytes is null || bytes.Length == 0)
        {
            return null;
        }

        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.DecodePixelWidth = decodeWidth;
            bitmap.StreamSource = new MemoryStream(bytes);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }
}
