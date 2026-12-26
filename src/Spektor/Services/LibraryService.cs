using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Spektor.Models;

namespace Spektor.Services;

/// <summary>One video file found in the capture folder. No media data is loaded for it.</summary>
public sealed record CaptureClip(string FilePath, string FileName, DateTime ModifiedUtc, long SizeBytes);

/// <summary>
/// Finds capture clips in a folder and builds one cached thumbnail for each clip.
/// Thumbnails come from ffmpeg when it is available, otherwise from the Windows shell
/// thumbnail provider. Only the small JPEG/PNG preview is kept on disk, never the video.
/// </summary>
public static class LibraryService
{
    private static readonly string[] VideoExtensions =
    {
        ".mp4", ".mkv", ".webm", ".mov", ".m4v", ".avi", ".wmv", ".flv", ".ts", ".m2ts", ".mpg", ".mpeg"
    };

    public static string DefaultCaptureFolder()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var captures = Path.Combine(profile, "Videos", "Captures");
        if (Directory.Exists(captures))
        {
            return captures;
        }

        var videos = Path.Combine(profile, "Videos");
        return Directory.Exists(videos) ? videos : captures;
    }

    public static string ResolveCaptureFolder(AppSettings settings)
    {
        var configured = (settings.CaptureFolder ?? "").Trim().Trim('"');
        if (configured.Length == 0)
        {
            return DefaultCaptureFolder();
        }

        try
        {
            return Environment.ExpandEnvironmentVariables(configured);
        }
        catch (ArgumentException)
        {
            return configured;
        }
    }

    public static bool IsVideoFile(string path) =>
        VideoExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<CaptureClip> Scan(string folder)
    {
        var clips = new List<CaptureClip>();
        try
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                return clips;
            }

            foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
            {
                if (!IsVideoFile(file.FullName))
                {
                    continue;
                }

                clips.Add(new CaptureClip(file.FullName, file.Name, file.LastWriteTimeUtc, file.Length));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
        }

        return clips
            .OrderByDescending(clip => clip.ModifiedUtc)
            .ThenBy(clip => clip.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string CacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Spektor",
        "thumbnails");

    public static async Task<BitmapSource?> LoadThumbnailAsync(CaptureClip clip, BinaryResolution binaries, CancellationToken cancellationToken)
    {
        var key = CacheKey(clip);
        var ffmpegPath = Path.Combine(CacheDirectory, key + ".jpg");
        var shellPath = Path.Combine(CacheDirectory, key + ".png");

        try
        {
            if (File.Exists(ffmpegPath) && LoadBitmap(ffmpegPath) is { } cachedFfmpeg)
            {
                return cachedFfmpeg;
            }

            if (File.Exists(shellPath) && LoadBitmap(shellPath) is { } cachedShell)
            {
                return cachedShell;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
        }

        try
        {
            Directory.CreateDirectory(CacheDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (binaries.HasFfmpeg)
        {
            try
            {
                if (await TryFfmpegThumbnailAsync(binaries.FfmpegPath!, clip.FilePath, ffmpegPath, cancellationToken).ConfigureAwait(true))
                {
                    if (File.Exists(ffmpegPath) && LoadBitmap(ffmpegPath) is { } made)
                    {
                        return made;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var shell = TryShellThumbnail(clip.FilePath);
            if (shell is not null)
            {
                TrySavePng(shell, shellPath);
                return shell;
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or IOException or UnauthorizedAccessException or NotSupportedException or ExternalException)
        {
        }

        // No ffmpeg configured and the shell has no thumbnail provider for this file type.
        return null;
    }

    private static string CacheKey(CaptureClip clip)
    {
        var raw = $"{clip.FilePath}|{clip.ModifiedUtc.Ticks}|{clip.SizeBytes}";
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static BitmapImage? LoadBitmap(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.DecodePixelWidth = 320;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static void TrySavePng(BitmapSource bitmap, string path)
    {
        var temp = path + ".part";
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                encoder.Save(stream);
            }

            if (File.Exists(path))
            {
                File.Delete(temp);
            }
            else
            {
                File.Move(temp, path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            TryDelete(temp);
        }
    }

    private static async Task<bool> TryFfmpegThumbnailAsync(string ffmpegPath, string inputPath, string destination, CancellationToken cancellationToken)
    {
        if (await RunFfmpegAsync(ffmpegPath, inputPath, destination, "1", cancellationToken).ConfigureAwait(true))
        {
            return true;
        }

        return await RunFfmpegAsync(ffmpegPath, inputPath, destination, "0", cancellationToken).ConfigureAwait(true);
    }

    private static async Task<bool> RunFfmpegAsync(string ffmpegPath, string inputPath, string destination, string seekSeconds, CancellationToken cancellationToken)
    {
        var temp = destination + ".part.jpg";
        TryDelete(temp);
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(ffmpegPath) ?? AppContext.BaseDirectory
        };
        foreach (var arg in new[]
                 {
                     "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                     "-ss", seekSeconds,
                     "-i", inputPath,
                     "-frames:v", "1",
                     "-vf", "scale=320:-2",
                     "-q:v", "5",
                     temp
                 })
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }

        JobObjectManager.Shared.Register(process);
        _ = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        _ = process.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            using (cancellationToken.Register(() => TryKill(process)))
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            TryDelete(temp);
            throw;
        }

        if (process.ExitCode != 0 || !File.Exists(temp) || new FileInfo(temp).Length == 0)
        {
            TryDelete(temp);
            return false;
        }

        try
        {
            if (File.Exists(destination))
            {
                File.Delete(temp);
            }
            else
            {
                File.Move(temp, destination);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(temp);
            return false;
        }
    }

    private static BitmapSource? TryShellThumbnail(string path)
    {
        IShellItemImageFactory? factory = null;
        IntPtr hBitmap = IntPtr.Zero;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory);
            if (factory is null)
            {
                return null;
            }

            var size = new NativeSize { Width = 320, Height = 180 };
            var result = factory.GetImage(ref size, SiigbfThumbnailOnly | SiigbfBiggerSizeOk, out hBitmap);
            if (result != 0 || hBitmap == IntPtr.Zero)
            {
                return null;
            }

            var source = Imaging.CreateBitmapSourceFromHBitmap(hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        finally
        {
            if (hBitmap != IntPtr.Zero)
            {
                DeleteObject(hBitmap);
            }

            if (factory is not null)
            {
                Marshal.ReleaseComObject(factory);
            }
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private const int SiigbfBiggerSizeOk = 0x00000001;
    private const int SiigbfThumbnailOnly = 0x00000008;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize
    {
        public int Width;
        public int Height;
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(ref NativeSize size, int flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(
        string path,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? item);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);
}
