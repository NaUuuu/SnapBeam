using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace SnapBeam.Services;

public sealed record UpdateCheckResult(bool HasUpdate, string LatestVersion, string ReleaseUrl, string Message);

public static class UpdateCheckService
{
    public const string CurrentVersion = "1.0.0";

    public static async Task<UpdateCheckResult> CheckLatestReleaseAsync(string githubRepo, string? proxyUrl)
    {
        if (string.IsNullOrWhiteSpace(githubRepo))
            return new UpdateCheckResult(false, CurrentVersion, "", "未配置 GitHub 仓库");

        try
        {
            var handler = new HttpClientHandler();
            if (!string.IsNullOrWhiteSpace(proxyUrl))
            {
                handler.Proxy = new WebProxy(proxyUrl);
                handler.UseProxy = true;
            }

            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("SnapBeam/1.0.0");

            var url = $"https://api.github.com/repos/{githubRepo.Trim()}/releases/latest";
            using var resp = await client.GetAsync(url);
            if (resp.StatusCode == HttpStatusCode.NotFound)
                return new UpdateCheckResult(false, CurrentVersion, $"https://github.com/{githubRepo}", "当前已是最新版本 (暂无 Release)");

            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);

            var tag = doc.RootElement.TryGetProperty("tag_name", out var t) ? (t.GetString() ?? "").TrimStart('v', 'V') : CurrentVersion;
            var htmlUrl = doc.RootElement.TryGetProperty("html_url", out var u) ? (u.GetString() ?? "") : $"https://github.com/{githubRepo}/releases";

            bool hasUpdate = Version.TryParse(tag, out var latestVer) &&
                             Version.TryParse(CurrentVersion, out var curVer) &&
                             latestVer > curVer;

            var msg = hasUpdate ? $"发现新版本 v{tag}" : $"已是最新版本 (v{CurrentVersion})";
            return new UpdateCheckResult(hasUpdate, tag, htmlUrl, msg);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(false, CurrentVersion, "", $"检查更新失败: {ex.Message}");
        }
    }
}
