using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;

namespace IHaveApple.Services;

public sealed record UpdateCheckResult(bool HasUpdate, string LatestTag, string ReleaseNotes, string DownloadUrl, long AssetSize, string? Error = null);

/// <summary>
/// GitHub Releases 零限流检查更新与静默安装（支持 official 与 ghfast 镜像）。
/// </summary>
public sealed partial class UpdaterService : IDisposable
{
    private const string Repo = "LemonYangZW/IHaveApple";
    private const string GithubBase = $"https://github.com/{Repo}";
    private const string RawBase = $"https://raw.githubusercontent.com/{Repo}";

    private readonly HttpClient _noRedirectClient;
    private readonly HttpClient _http;
    private CancellationTokenSource? _downloadCts;

    public string CurrentVersion { get; }

    public UpdaterService()
    {
        CurrentVersion = ReadCurrentVersion();

        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        _noRedirectClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        _noRedirectClient.DefaultRequestHeaders.UserAgent.ParseAdd("IHaveApple-Updater");

        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("IHaveApple-Updater");
    }

    public async Task<UpdateCheckResult> CheckAsync(string channel, CancellationToken ct = default)
    {
        try
        {
            var latestUrl = ApplyMirror(channel, $"{GithubBase}/releases/latest");
            using var resp = await _noRedirectClient.GetAsync(latestUrl, ct);
            var location = resp.Headers.Location?.ToString() ?? "";
            var match = TagRegex().Match(location);
            if (!match.Success)
                return new UpdateCheckResult(false, "", "", "", 0, "无法识别最新版本号");

            var tag = Uri.UnescapeDataString(match.Groups[1].Value);
            var hasUpdate = IsNewer(tag, CurrentVersion);
            var installerUrl = $"{GithubBase}/releases/download/{tag}/IHaveApple-Setup-{tag}-win64.exe";
            long size = 0;

            if (hasUpdate)
            {
                using var headReq = new HttpRequestMessage(HttpMethod.Head, ApplyMirror(channel, installerUrl));
                using var headResp = await _http.SendAsync(headReq, ct);
                if (headResp.StatusCode == HttpStatusCode.NotFound)
                    return new UpdateCheckResult(false, tag, "", installerUrl, 0, "新版安装包正在上传中");
                size = headResp.Content.Headers.ContentLength ?? 0;
            }

            var notes = "";
            try
            {
                notes = await _http.GetStringAsync(ApplyMirror(channel, $"{RawBase}/{tag}/.github/release-notes.md"), ct);
            }
            catch { }

            return new UpdateCheckResult(hasUpdate, tag, notes, installerUrl, size);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(false, "", "", "", 0, ex.Message);
        }
    }

    public async Task<string> DownloadAndLaunchInstallerAsync(string channel, string rawDownloadUrl, IProgress<double>? progress, CancellationToken ct = default)
    {
        _downloadCts?.Cancel();
        _downloadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _downloadCts.Token;

        var url = ApplyMirror(channel, rawDownloadUrl);
        var fileName = Path.GetFileName(new Uri(rawDownloadUrl).AbsolutePath);
        var dest = Path.Combine(Path.GetTempPath(), fileName);

        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        resp.EnsureSuccessStatusCode();

        var total = resp.Content.Headers.ContentLength ?? -1L;
        await using var src = await resp.Content.ReadAsStreamAsync(token);
        await using var dst = File.Create(dest);

        var buf = new byte[256 * 1024];
        long readTotal = 0;
        int n;
        while ((n = await src.ReadAsync(buf, token)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, n), token);
            readTotal += n;
            if (total > 0) progress?.Report((double)readTotal / total);
        }
        await dst.FlushAsync(token);
        dst.Close();

        Process.Start(new ProcessStartInfo
        {
            FileName = dest,
            Arguments = "/SILENT /relaunch=1",
            UseShellExecute = true
        });
        return dest;
    }

    public void CancelDownload() => _downloadCts?.Cancel();

    private static string ApplyMirror(string channel, string url)
        => string.Equals(channel, "ghfast", StringComparison.OrdinalIgnoreCase) ? "https://ghfast.top/" + url : url;

    private static string ReadCurrentVersion()
    {
        var env = Environment.GetEnvironmentVariable("IHAVEAPPLE_VERSION");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();

        var versionFile = Path.Combine(AppContext.BaseDirectory, "version.txt");
        if (File.Exists(versionFile))
        {
            var text = File.ReadAllText(versionFile).Trim();
            if (!string.IsNullOrEmpty(text)) return text;
        }
        return "dev";
    }

    public static bool IsNewer(string remoteTag, string localVersion)
    {
        if (string.Equals(localVersion, "dev", StringComparison.OrdinalIgnoreCase)) return false;
        var a = ParseSemVer(remoteTag);
        var b = ParseSemVer(localVersion);
        return a.CompareTo(b) > 0;
    }

    private static Version ParseSemVer(string raw)
    {
        var clean = raw.Trim().TrimStart('v', 'V').Split('-')[0];
        return Version.TryParse(clean, out var v) ? v : new Version(0, 0, 0);
    }

    [GeneratedRegex(@"/releases/tag/([^/?#]+)$")]
    private static partial Regex TagRegex();

    public void Dispose()
    {
        _downloadCts?.Cancel();
        _downloadCts?.Dispose();
        _noRedirectClient.Dispose();
        _http.Dispose();
    }
}
