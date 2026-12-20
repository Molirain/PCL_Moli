using PCL.Core.App.Localization;
using PCL.Core.Utils;
using PCL.Network;
using PCL.Network.Loaders;

namespace PCL;

/// <summary>
/// 直接从 GitHub Releases 检查与下载更新（面向 PCL_Moli 独立仓库，无需额外部署静态清单服务器）。
/// </summary>
public sealed class UpdatesGitHubReleaseModel : IUpdateSource
{
    private const string DigestPrefix = "sha256:";
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);

    private readonly string _owner;
    private readonly string _repo;
    private readonly Lock _cacheLock = new();

    private List<ReleaseRecord>? _cachedReleases;
    private DateTime _cacheTimeUtc = DateTime.MinValue;

    public UpdatesGitHubReleaseModel(string owner, string repo, string sourceName = "GitHub")
    {
        _owner = owner;
        _repo = repo;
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
                    load.output =
                    [
                        new DownloadFile([match.Asset.DownloadUrl], output)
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

    private static string ResolveSha256(ReleaseRecord release, ReleaseAsset targetAsset)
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
            var text = Requester.FetchString(
                sumsAsset.DownloadUrl,
                new RequestParam
                {
                    Retries = 2,
                    UseBrowserUserAgent = true
                });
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
        var json = Requester.FetchJson(
            apiUrl,
            new RequestParam
            {
                Retries = 2,
                UseBrowserUserAgent = true
            });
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
            var body = obj["body"]?.ToString() ?? string.Empty;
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
                        assetObj["digest"]?.ToString()));
                }
            }

            list.Add(new ReleaseRecord(tagName, draft, prerelease, body, assets));
        }

        return list;
    }

    private sealed record ReleaseAsset(string Name, string DownloadUrl, string? Digest);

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
