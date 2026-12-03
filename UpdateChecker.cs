using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;

namespace DesktopSearch;

internal sealed record AppUpdateInfo(
    Version LatestVersion,
    string VersionText,
    string DownloadUrl,
    string ReleaseNotes);

// 软件内轻量版本检测与一键静默无痛更新器：
// - 支持标准自定义 JSON 清单（{ "version": "1.41.0", "url": "https://.../DesktopQuery-Setup-1.41.0.exe", "notes": "..." }）
//   以及 GitHub / Gitee Releases API JSON
// - 下载后自动调用 /VERYSILENT /SUPPRESSMSGBOXES /NORESTART 原地覆盖升级，完整保留收藏夹/索引/OCR 模型
internal static class UpdateChecker
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v is null ? new Version(1, 0, 0) : new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    public static string CurrentVersionText => $"{CurrentVersion.Major}.{CurrentVersion.Minor}.{CurrentVersion.Build}";

    public static async Task<(bool Ok, AppUpdateInfo? Update, string Message)> CheckAsync(string? feedUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(feedUrl))
            return (false, null, $"当前版本 v{CurrentVersionText}。请先在设置中填写更新清单地址（JSON 或 GitHub/Gitee Release API）。");

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, feedUrl.Trim());
            req.Headers.UserAgent.ParseAdd($"DesktopQuery/{CurrentVersionText}");
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return (false, null, $"检查更新失败：服务器返回 {(int)resp.StatusCode}。");

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string? verStr = null;
            string? dlUrl = null;
            string? notes = null;

            if (root.TryGetProperty("version", out var vEl) && vEl.ValueKind == JsonValueKind.String)
            {
                verStr = vEl.GetString();
                if (root.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String)
                    dlUrl = uEl.GetString();
                if (root.TryGetProperty("notes", out var nEl) && nEl.ValueKind == JsonValueKind.String)
                    notes = nEl.GetString();
            }
            else if (root.TryGetProperty("tag_name", out var tagEl) && tagEl.ValueKind == JsonValueKind.String)
            {
                verStr = tagEl.GetString();
                if (root.TryGetProperty("body", out var bodyEl) && bodyEl.ValueKind == JsonValueKind.String)
                    notes = bodyEl.GetString();
                if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assetsEl.EnumerateArray())
                    {
                        var name = asset.TryGetProperty("name", out var aName) ? aName.GetString() ?? "" : "";
                        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                            asset.TryGetProperty("browser_download_url", out var aUrl))
                        {
                            dlUrl = aUrl.GetString();
                            break;
                        }
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(verStr) || !TryParseSemVer(verStr, out var latest))
                return (false, null, "更新清单格式无效，未找到有效版本号。");

            if (latest <= CurrentVersion)
                return (true, null, $"当前已是最新版本（v{CurrentVersionText}）。");

            if (string.IsNullOrWhiteSpace(dlUrl))
                return (false, null, $"发现新版本 v{latest}，但更新清单中未包含安装包下载地址。");

            return (true, new AppUpdateInfo(latest, $"{latest.Major}.{latest.Minor}.{latest.Build}", dlUrl, notes ?? ""), $"发现新版本 v{latest}");
        }
        catch (OperationCanceledException)
        {
            return (false, null, "已取消检查更新。");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or UriFormatException)
        {
            return (false, null, $"检查更新失败：{error.Message}");
        }
    }

    public static async Task<(bool Ok, string Message)> DownloadAndLaunchSilentInstallerAsync(AppUpdateInfo update, CancellationToken ct = default)
    {
        try
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "DesktopQueryUpdate");
            Directory.CreateDirectory(tempDir);
            var installerPath = Path.Combine(tempDir, $"DesktopQuery-Setup-{update.VersionText}.exe");

            using var req = new HttpRequestMessage(HttpMethod.Get, update.DownloadUrl);
            req.Headers.UserAgent.ParseAdd($"DesktopQuery/{CurrentVersionText}");
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            await using (var src = await resp.Content.ReadAsStreamAsync(ct))
            await using (var dst = new FileStream(installerPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await src.CopyToAsync(dst, ct);
            }

            Process.Start(new ProcessStartInfo(installerPath)
            {
                Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
                UseShellExecute = true
            });
            return (true, $"已启动 v{update.VersionText} 静默覆盖升级，即将自动重启。");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            return (false, $"下载或启动更新失败：{error.Message}");
        }
    }

    private static bool TryParseSemVer(string raw, out Version version)
    {
        version = new Version(0, 0, 0);
        var clean = raw.Trim().TrimStart('v', 'V');
        var dash = clean.IndexOf('-');
        if (dash >= 0)
            clean = clean[..dash];
        var parts = clean.Split('.');
        if (parts.Length < 2)
            return false;
        if (!int.TryParse(parts[0], out var major) || !int.TryParse(parts[1], out var minor))
            return false;
        var build = parts.Length >= 3 && int.TryParse(parts[2], out var b) ? b : 0;
        version = new Version(major, minor, build);
        return true;
    }
}
