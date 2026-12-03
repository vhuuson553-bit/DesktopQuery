using System.IO;
using System.Net.Http;
using System.Runtime.Intrinsics.X86;

namespace DesktopSearch;

internal enum OcrEngineMode
{
    Auto,
    Neural,
    System
}

internal readonly record struct OcrHardwareProfile(
    int LogicalCores,
    double TotalMemoryGb,
    bool SupportsAvx2,
    bool IsLegacyHardware,
    int RecommendedImgResize,
    int RecommendedThreads)
{
    public string SummaryText => IsLegacyHardware
        ? $"{LogicalCores} 核 · {TotalMemoryGb:F0}GB{(SupportsAvx2 ? "" : " · 无 AVX2")}（节能适配）"
        : $"{LogicalCores} 核 · {TotalMemoryGb:F0}GB（高性能）";
}

internal readonly record struct OcrDownloadProgress(
    int FileIndex,
    int FileCount,
    string CurrentFileName,
    long DownloadedBytes,
    long TotalBytes)
{
    public double Percentage => TotalBytes > 0 ? Math.Clamp(DownloadedBytes * 100.0 / TotalBytes, 0, 100) : 0;
}

// 管理 PP-OCRv5 离线模型（独立存放于 %LocalAppData%\DesktopSearch\ocr-models\v5\，不随安装包重复打包与覆盖）：
// - 支持从旧版安装目录自动无感迁移
// - 支持流式进度下载与原子落盘，失败自动清理临时文件
internal static class OcrModelManager
{
    private sealed record ModelFileSpec(string LocalName, string DownloadUrl, long ApproximateBytes);

    private static readonly ModelFileSpec[] RequiredFiles =
    [
        new(
            "ch_PP-OCRv5_mobile_det.onnx",
            "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/det/ch_PP-OCRv5_det_mobile.onnx",
            4_819_576),
        new(
            "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
            "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/cls/ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
            1_018_508),
        new(
            "ch_PP-OCRv5_rec_mobile.onnx",
            "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile.onnx",
            16_631_306),
        new(
            "ppocrv5_dict.txt",
            "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/paddle/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile/ppocrv5_dict.txt",
            74_012)
    ];

    private static readonly HttpClient DownloadClient = new()
    {
        Timeout = TimeSpan.FromSeconds(180)
    };

    private static readonly object MigrationLock = new();
    private static bool migrationChecked;

    public static string ModelDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DesktopSearch",
        "ocr-models",
        "v5");

    public static string DetPath => Path.Combine(ModelDirectory, RequiredFiles[0].LocalName);
    public static string ClsPath => Path.Combine(ModelDirectory, RequiredFiles[1].LocalName);
    public static string RecPath => Path.Combine(ModelDirectory, RequiredFiles[2].LocalName);
    public static string DictPath => Path.Combine(ModelDirectory, RequiredFiles[3].LocalName);

    public static long TotalApproximateBytes => RequiredFiles.Sum(f => f.ApproximateBytes);

    public static OcrEngineMode ParseMode(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "neural" => OcrEngineMode.Neural,
        "system" => OcrEngineMode.System,
        _ => OcrEngineMode.Auto
    };

    public static string ToStorageString(OcrEngineMode mode) => mode switch
    {
        OcrEngineMode.Neural => "Neural",
        OcrEngineMode.System => "System",
        _ => "Auto"
    };

    public static OcrHardwareProfile DetectHardwareProfile()
    {
        var cores = Math.Max(1, Environment.ProcessorCount);
        var memBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        var memGb = memBytes > 0 ? memBytes / (1024.0 * 1024.0 * 1024.0) : 8.0;
        var hasAvx2 = Avx2.IsSupported;

        // 无 AVX2、核心 ≤ 4 或总内存 ≤ 8.5GB 视为老电脑/轻量配置，自动启用节能低占用档位
        var isLegacy = !hasAvx2 || cores <= 4 || memGb <= 8.5;
        var imgResize = isLegacy ? 960 : 1440;
        var threads = isLegacy
            ? Math.Clamp(cores - 1, 1, 2)
            : Math.Clamp(cores / 2, 2, 6);

        return new OcrHardwareProfile(cores, memGb, hasAvx2, isLegacy, imgResize, threads);
    }

    public static bool AreModelsInstalled()
    {
        TryMigrateLegacyBundledModels();
        foreach (var spec in RequiredFiles)
        {
            var path = Path.Combine(ModelDirectory, spec.LocalName);
            if (!File.Exists(path) || new FileInfo(path).Length < 1024)
                return false;
        }
        return true;
    }

    public static long GetInstalledModelsSizeBytes()
    {
        long total = 0;
        foreach (var spec in RequiredFiles)
        {
            var path = Path.Combine(ModelDirectory, spec.LocalName);
            if (File.Exists(path))
                total += new FileInfo(path).Length;
        }
        return total;
    }

    public static void DeleteInstalledModels()
    {
        ScreenshotOcr.UnloadCachedEngine();
        foreach (var spec in RequiredFiles)
        {
            var path = Path.Combine(ModelDirectory, spec.LocalName);
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void TryMigrateLegacyBundledModels()
    {
        if (migrationChecked)
            return;
        lock (MigrationLock)
        {
            if (migrationChecked)
                return;
            migrationChecked = true;

            try
            {
                var bundledDir = Path.Combine(AppContext.BaseDirectory, "models", "v5");
                if (!Directory.Exists(bundledDir))
                    return;

                Directory.CreateDirectory(ModelDirectory);
                foreach (var spec in RequiredFiles)
                {
                    var dst = Path.Combine(ModelDirectory, spec.LocalName);
                    if (File.Exists(dst) && new FileInfo(dst).Length >= 1024)
                        continue;
                    var src = Path.Combine(bundledDir, spec.LocalName);
                    if (File.Exists(src) && new FileInfo(src).Length >= 1024)
                        File.Copy(src, dst, overwrite: true);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    public static async Task<(bool Success, string? Error)> DownloadModelsAsync(
        IProgress<OcrDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            Directory.CreateDirectory(ModelDirectory);
            var missing = RequiredFiles
                .Where(spec =>
                {
                    var p = Path.Combine(ModelDirectory, spec.LocalName);
                    return !File.Exists(p) || new FileInfo(p).Length < 1024;
                })
                .ToArray();

            if (missing.Length == 0)
                return (true, null);

            var totalBytes = missing.Sum(f => f.ApproximateBytes);
            long completedBefore = 0;

            for (var i = 0; i < missing.Length; i++)
            {
                var spec = missing[i];
                var targetPath = Path.Combine(ModelDirectory, spec.LocalName);
                var tempPath = targetPath + ".downloading";

                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, spec.DownloadUrl);
                    request.Headers.UserAgent.ParseAdd("DesktopQuery/1.37");
                    using var response = await DownloadClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                    response.EnsureSuccessStatusCode();

                    var contentLen = response.Content.Headers.ContentLength ?? spec.ApproximateBytes;
                    if (contentLen != spec.ApproximateBytes)
                        totalBytes = Math.Max(completedBefore + contentLen, totalBytes - spec.ApproximateBytes + contentLen);

                    await using var netStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                    await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    {
                        var buffer = new byte[65536];
                        long fileRead = 0;
                        int read;
                        while ((read = await netStream.ReadAsync(buffer, cancellationToken)) > 0)
                        {
                            await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                            fileRead += read;
                            progress?.Report(new OcrDownloadProgress(
                                i + 1,
                                missing.Length,
                                spec.LocalName,
                                completedBefore + fileRead,
                                totalBytes));
                        }
                        await fs.FlushAsync(cancellationToken);
                        completedBefore += fileRead;
                    }

                    if (new FileInfo(tempPath).Length < 1024)
                        throw new IOException($"下载文件异常不完整：{spec.LocalName}");

                    File.Move(tempPath, targetPath, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    throw;
                }
            }

            return (true, null);
        }
        catch (OperationCanceledException)
        {
            return (false, "已取消模型下载");
        }
        catch (Exception error)
        {
            return (false, $"下载失败：{error.Message}");
        }
    }
}
