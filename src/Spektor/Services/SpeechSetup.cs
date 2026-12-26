using System.IO;
using System.Net;
using System.Net.Http;
using Spektor.Models;

namespace Spektor.Services;

public sealed record ModelDownloadProgress(long BytesReceived, long? TotalBytes)
{
    public double? Fraction => TotalBytes is > 0
        ? Math.Clamp((double)BytesReceived / TotalBytes.Value, 0, 1)
        : null;
}

/// <summary>
/// Paths and download helper for the local speech-caption engine (whisper-server.exe) and its
/// one supported model, ggml-large-v3-turbo-q5_0.bin from ggerganov/whisper.cpp on Hugging Face.
/// </summary>
public static class SpeechSetup
{
    public const string ServerFileName = "whisper-server.exe";
    public const string ModelFileName = "ggml-large-v3-turbo-q5_0.bin";
    public const string ModelDownloadUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3-turbo-q5_0.bin";

    public static string ModelsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Spektor",
        "models");

    public static string DefaultModelPath => Path.Combine(ModelsDirectory, ModelFileName);

    public static string DefaultServerPath => Path.Combine(BinaryLocator.BinDirectory, ServerFileName);

    /// <summary>Configured whisper-server.exe, or bin\whisper-server.exe next to Spektor.exe.</summary>
    public static string ResolveServerPath(AppSettings settings)
    {
        var configured = ExpandPath(settings.WhisperServerPath);
        if (configured.Length == 0)
        {
            return DefaultServerPath;
        }

        try
        {
            if (Directory.Exists(configured))
            {
                return Path.Combine(configured, ServerFileName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }

        return configured;
    }

    /// <summary>Configured model file, or %LOCALAPPDATA%\Spektor\models\ggml-large-v3-turbo-q5_0.bin.</summary>
    public static string ResolveModelPath(AppSettings settings)
    {
        var configured = ExpandPath(settings.WhisperModelPath);
        return configured.Length > 0 ? configured : DefaultModelPath;
    }

    public static bool IsServerPresent(AppSettings settings) => File.Exists(ResolveServerPath(settings));

    public static bool IsModelPresent(AppSettings settings) => File.Exists(ResolveModelPath(settings));

    /// <summary>Downloads the model to <paramref name="destinationPath"/> through a .part file.</summary>
    public static async Task DownloadModelAsync(
        string destinationPath,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(destinationPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new IOException("Choose a full file path for the model.");
        }

        Directory.CreateDirectory(directory);
        var tempPath = destinationPath + ".part";

        using var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10
        };
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Get, ModelDownloadUrl);
        request.Headers.TryAddWithoutValidation("User-Agent", "Spektor/1.0");

        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new IOException($"Hugging Face answered HTTP {(int)response.StatusCode}.");
            }

            var total = response.Content.Headers.ContentLength;
            progress?.Report(new ModelDownloadProgress(0, total));

            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var target = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true))
            {
                var buffer = new byte[131072];
                long received = 0;
                long lastReport = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    received += read;
                    if (received - lastReport >= 2_000_000 || (total is > 0 && received >= total.Value))
                    {
                        lastReport = received;
                        progress?.Report(new ModelDownloadProgress(received, total));
                    }
                }

                await target.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (received < 1_000_000)
                {
                    throw new IOException("The downloaded model file is too small to be valid.");
                }

                if (total is > 0 && received != total.Value)
                {
                    throw new IOException("The model download was incomplete. Try again.");
                }

                progress?.Report(new ModelDownloadProgress(received, total ?? received));
            }

            File.Move(tempPath, destinationPath, overwrite: true);
        }
        catch (HttpRequestException ex)
        {
            TryDelete(tempPath);
            throw new IOException("Could not reach Hugging Face. Check your internet connection and try again.", ex);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryDelete(tempPath);
            throw new IOException("The model download timed out. Try again.");
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    private static string ExpandPath(string? path)
    {
        var trimmed = (path ?? "").Trim().Trim('"').Trim();
        if (trimmed.Length == 0)
        {
            return "";
        }

        try
        {
            return Environment.ExpandEnvironmentVariables(trimmed);
        }
        catch (ArgumentException)
        {
            return trimmed;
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
}
