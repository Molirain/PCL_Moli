using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCL.Core.IO.Net;
using PCL.Core.IO.Net.Http;
using PCL.Core.Utils;
using PCL.Network;
using PCL.Network.Loaders;

namespace PCL;

/// <summary>
/// 直接从 GitHub Releases 检查与下载更新（面向 PCL_Moli 独立仓库，兼容公开仓库与带只读 Token 的私有仓库）。
/// </summary>
public sealed class UpdatesGitHubReleaseModel : IUpdateSource
{
    private const string DigestPrefix = "sha256:";
    private const string GitHubApiVersion = "2022-11-28";
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);

    private readonly string _owner;
    private readonly string _repo;
    private readonly string _token;
    private readonly Lock _cacheLock = new();

    private List<ReleaseRecord>? _cachedReleases;
    private DateTime _cacheTimeUtc = DateTime.MinValue;

    public UpdatesGitHubReleaseModel(
        string owner,
        string repo,
        string? token = null,
        string sourceName = "GitHub")
    {
        _owner = owner;
        _repo = repo;
        _token = string.IsNullOrWhiteSpace(token) ? Secrets.MoliUpdateToken : token.Trim();
        SourceName = sourceName;
    }

    public string SourceName { get; set; }

    public bool IsAvailable()
    {
        return !string.IsNullOrWhiteSpace(_owner) && !string.IsNullOrWhiteSpace(_repo);
    }

    public bool RefreshCache()
    {
        var releases = FetchReleases();
        lock (_cacheLock)
        {
            _cachedReleases = releases;
            _cacheTimeUtc = DateTime.UtcNow;
        }

        return true;
    }

    public VersionDataModel GetLatestVersion(UpdateSourceChannel channel, UpdateArch arch)
    {
        var match = ResolveLatestMatch(channel, arch)
            ?? throw new InvalidOperationException($"未在 {_owner}/{_repo} 找到适配 {arch} 的发布版本");

        var sha256 = ResolveSha256(match.Release, match.Asset);
        return new VersionDataModel
        {
            VersionName = match.Version.ToString(),
            VersionCode = 0,
            Sha256 = sha256,
            Source = SourceName,
            Changelog = match.Release.Body
        };
    }

    public bool IsLatest(
        UpdateSourceChannel channel,
        UpdateArch arch,
        SemVer currentVersion,
        int currentVersionCode)
    {
        var match = ResolveLatestMatch(channel, arch);
        if (match is null)
            return true;

        return currentVersion >= match.Version;
    }

    public VersionAnnouncementDataModel GetAnnouncementList()
    {
        return new VersionAnnouncementDataModel { Content = [] };
    }

    public List<Loading.LoaderBase> GetDownloadLoader(
        UpdateSourceChannel channel,
        UpdateArch arch,
        string output)
    {
        return
        [
            new Loading.LoaderTask<int, List<DownloadFile>>(
                Lang.Text("Update.Task.GetDownloadInfo"),
                load =>
                {
                    var match = ResolveLatestMatch(channel, arch)
                        ?? throw new Exception($"未在 {_owner}/{_repo} 找到可下载的更新包");
                    var downloadUrl = ResolveAssetDownloadUrl(match.Asset);
                    load.output =
                    [
                        new DownloadFile([downloadUrl], output)
                    ];
                }),
            new LoaderDownload(Lang.Text("Update.Task.DownloadUpdateFile"), [])
            {
                DisplayNameFactory = () => Lang.Text("Update.Task.DownloadUpdateFile")
            }
        ];
    }

    private ReleaseMatch? ResolveLatestMatch(UpdateSourceChannel channel, UpdateArch arch)
    {
        var releases = GetReleases();
        ReleaseMatch? best = null;

        foreach (var release in releases)
        {
            if (release.Draft) continue;
            if (channel == UpdateSourceChannel.Stable && release.Prerelease) continue;

            var rawTag = release.TagName.Trim();
            if (!SemVer.TryParse(rawTag, out var semVer) || semVer is null) continue;

            var asset = FindWindowsZipAsset(release.Assets, arch);
            if (asset is null) continue;

            if (best is null || semVer > best.Version)
                best = new ReleaseMatch(release, asset, semVer);
        }

        return best;
    }

    private static ReleaseAsset? FindWindowsZipAsset(
        IReadOnlyList<ReleaseAsset> assets,
        UpdateArch arch)
    {
        foreach (var asset in assets)
        {
            var name = asset.Name;
            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            if (!name.Contains("win", StringComparison.OrdinalIgnoreCase)) continue;

            var isArm64 = name.Contains("arm64", StringComparison.OrdinalIgnoreCase);
            if (arch == UpdateArch.Arm64 && isArm64) return asset;
            if (arch == UpdateArch.X64 && !isArm64 && name.Contains("x64", StringComparison.OrdinalIgnoreCase))
                return asset;
        }

        return null;
    }

    private string ResolveSha256(ReleaseRecord release, ReleaseAsset targetAsset)
    {
        if (!string.IsNullOrWhiteSpace(targetAsset.Digest)
            && targetAsset.Digest.StartsWith(DigestPrefix, StringComparison.OrdinalIgnoreCase))
            return targetAsset.Digest[DigestPrefix.Length..].Trim().ToLowerInvariant();

        var sumsAsset = release.Assets.FirstOrDefault(a =>
            a.Name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)
            || a.Name.Equals(targetAsset.Name + ".sha256", StringComparison.OrdinalIgnoreCase));
        if (sumsAsset is null) return string.Empty;

        try
        {
            var text = DownloadAssetString(sumsAsset);
            foreach (var rawLine in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0 || parts[0].Length != 64) continue;
                if (parts.Length == 1
                    || parts[^1].TrimStart('*').Equals(targetAsset.Name, StringComparison.OrdinalIgnoreCase))
                    return parts[0].ToLowerInvariant();
            }
        }
        catch (Exception ex)
        {
            LauncherCommon.Log(ex, "[Update] 读取 SHA256SUMS 校验文件失败");
        }

        return string.Empty;
    }

    private string DownloadAssetString(ReleaseAsset asset)
    {
        var useApi = !string.IsNullOrWhiteSpace(_token) && !string.IsNullOrWhiteSpace(asset.ApiUrl);
        var url = useApi ? asset.ApiUrl! : asset.DownloadUrl;
        using var request = CreateGitHubRequest(url, useApi ? "application/octet-stream" : "*/*", useApi);
        using var response = NetworkService.GetClient()
            .SendAsync(request, HttpCompletionOption.ResponseContentRead)
            .GetAwaiter()
            .GetResult();
        response.EnsureSuccessStatusCode();
        return response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
    }

    private string ResolveAssetDownloadUrl(ReleaseAsset asset)
    {
        if (string.IsNullOrWhiteSpace(_token) || string.IsNullOrWhiteSpace(asset.ApiUrl))
            return asset.DownloadUrl;

        // 私有仓库不能直接用 browser_download_url，需要通过 GitHub API asset endpoint
        // 带只读 Token 获取 302 临时签名直链，再交给 LoaderDownload 多线程下载。
        using var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = HttpProxyManager.Instance,
            AllowAutoRedirect = false,
            UseCookies = false
        };
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        using var request = CreateGitHubRequest(asset.ApiUrl, "application/octet-stream", includeAuth: true);
        using var response = client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
            .GetAwaiter()
            .GetResult();

        if (response.StatusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect)
        {
            var location = response.Headers.Location;
            if (location is not null)
            {
                return location.IsAbsoluteUri
                    ? location.AbsoluteUri
                    : new Uri(new Uri(asset.ApiUrl), location).AbsoluteUri;
            }
        }

        throw new HttpRequestException(
            $"无法从私有仓库解析更新包下载直链（HTTP {(int)response.StatusCode} {response.StatusCode}）");
    }

    private List<ReleaseRecord> GetReleases()
    {
        lock (_cacheLock)
        {
            if (_cachedReleases is not null && DateTime.UtcNow - _cacheTimeUtc < CacheLifetime)
                return _cachedReleases;
        }

        var fresh = FetchReleases();
        lock (_cacheLock)
        {
            _cachedReleases = fresh;
            _cacheTimeUtc = DateTime.UtcNow;
        }

        return fresh;
    }

    private List<ReleaseRecord> FetchReleases()
    {
        var apiUrl = $"https://api.github.com/repos/{_owner}/{_repo}/releases?per_page=20";
        using var request = CreateGitHubRequest(
            apiUrl,
            "application/vnd.github+json",
            includeAuth: !string.IsNullOrWhiteSpace(_token));
        using var response = NetworkService.GetClient()
            .SendAsync(request, HttpCompletionOption.ResponseContentRead)
            .GetAwaiter()
            .GetResult();
        response.EnsureSuccessStatusCode();
        var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        var json = LauncherCommon.GetJson(body);
        if (json is not JsonArray array)
            throw new InvalidOperationException("GitHub Releases API 返回格式异常");

        var list = new List<ReleaseRecord>();
        foreach (var node in array)
        {
            if (node is not JsonObject obj) continue;
            var tagName = obj["tag_name"]?.ToString();
            if (string.IsNullOrWhiteSpace(tagName)) continue;

            var draft = obj["draft"]?.GetValue<bool>() ?? false;
            var prerelease = obj["prerelease"]?.GetValue<bool>() ?? false;
            var releaseBody = obj["body"]?.ToString() ?? string.Empty;
            var assets = new List<ReleaseAsset>();

            if (obj["assets"] is JsonArray assetArray)
            {
                foreach (var assetNode in assetArray)
                {
                    if (assetNode is not JsonObject assetObj) continue;
                    var name = assetObj["name"]?.ToString();
                    var downloadUrl = assetObj["browser_download_url"]?.ToString();
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(downloadUrl))
                        continue;
                    assets.Add(new ReleaseAsset(
                        name,
                        downloadUrl,
                        assetObj["url"]?.ToString(),
                        assetObj["digest"]?.ToString()));
                }
            }

            list.Add(new ReleaseRecord(tagName, draft, prerelease, releaseBody, assets));
        }

        return list;
    }

    private HttpRequestMessage CreateGitHubRequest(string url, string accept, bool includeAuth)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        request.Headers.UserAgent.Clear();
        request.Headers.TryAddWithoutValidation("User-Agent", $"PCL_Moli/{Basics.VersionName}");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", GitHubApiVersion);
        if (includeAuth && !string.IsNullOrWhiteSpace(_token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        return request;
    }

    private sealed record ReleaseAsset(
        string Name,
        string DownloadUrl,
        string? ApiUrl,
        string? Digest);

    private sealed record ReleaseRecord(
        string TagName,
        bool Draft,
        bool Prerelease,
        string Body,
        List<ReleaseAsset> Assets);

    private sealed record ReleaseMatch(
        ReleaseRecord Release,
        ReleaseAsset Asset,
        SemVer Version);
}
