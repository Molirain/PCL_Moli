using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCL.Core.IO;
using PCL.Core.Utils;
using PCL.Core.Utils.OS;

namespace PCL;

public static class UpdateManager
{
    public static bool isUpdateWaitingRestart;

    public static UpdatesWrapperModel remoteServer = new(
        new List<IUpdateSource>
        {
            new UpdatesGitHubReleaseModel("Molirain", "PCL_Moli")
        });

    public static Loading.LoaderCombo<JsonObject>? updateLoader;

    public static Loading.LoaderTask<int, int> serverLoader =
        new(
            Lang.Text("Update.Service.PclCe"),
            _ => LoadOnlineInfo(),
            priority: ThreadPriority.BelowNormal);

    public static bool SupportsInAppUpdate => UpdatePolicies.Current.SupportsInAppUpdate;

    public static bool IsCurrentVersionBeta
    {
        get
        {
            if (LauncherCommon.VersionBaseName.Contains("beta"))
                return true;
            return Config.Update.UpdateChannel == UpdateChannel.Beta;
        }
    }

    public static UpdateEnums.VersionStatus GetVersionStatus()
    {
        try
        {
            if (!IsCurrentVersionBeta || Config.Update.UpdateChannel == UpdateChannel.Beta)
                return remoteServer.IsLatest(
                    IsCurrentVersionBeta
                        ? UpdateSourceChannel.Beta
                        : UpdateSourceChannel.Stable,
                    SystemInfo.IsArm64System
                        ? UpdateArch.Arm64
                        : UpdateArch.X64,
                    SemVer.Parse(LauncherCommon.VersionBaseName),
                    LauncherCommon.VersionCode)
                    ? UpdateEnums.VersionStatus.Latest
                    : UpdateEnums.VersionStatus.NotLatest;

            var isNewerThanStable = remoteServer.IsLatest(
                UpdateSourceChannel.Stable,
                SystemInfo.IsArm64System
                    ? UpdateArch.Arm64
                    : UpdateArch.X64,
                SemVer.Parse(LauncherCommon.VersionBaseName),
                LauncherCommon.VersionCode);
            var isBetaLatest = remoteServer.IsLatest(
                UpdateSourceChannel.Beta,
                SystemInfo.IsArm64System
                    ? UpdateArch.Arm64
                    : UpdateArch.X64,
                SemVer.Parse(LauncherCommon.VersionBaseName),
                LauncherCommon.VersionCode);

            return isNewerThanStable && isBetaLatest
                ? UpdateEnums.VersionStatus.Latest
                : UpdateEnums.VersionStatus.NotLatest;
        }
        catch (Exception ex)
        {
            LauncherCommon.Log(
                ex,
                Lang.Text("Update.Check.Failed"),
                LauncherLogLevel.Hint,
                userSummary: Lang.Text("Update.Check.Failed"));
            return UpdateEnums.VersionStatus.Unknown;
        }
    }

    public static void UpdateStart(
        UpdateEnums.UpdateType type,
        string? receivedKey = null,
        bool forceValidated = false)
    {
        if (!SupportsInAppUpdate && type != UpdateEnums.UpdateType.PromptOnly)
        {
            LauncherCommon.Log("[Update] 当前平台不支持应用内安装，已改为手动下载");
            LauncherCommon.RunInUi(() => UpdateUi.Current?.ShowHint(
                Lang.Text("Update.ManualDownloadRequired")));
            return;
        }

        var dlTargetPath = Path.Combine(
            LauncherPaths.ExecutableDirectory,
            "PCL",
            "PCL_Moli_Update.zip");
        LauncherCommon.RunInNewThread(() =>
        {
            try
            {
                var version = remoteServer.GetLatestVersion(
                    IsCurrentVersionBeta ? UpdateSourceChannel.Beta : UpdateSourceChannel.Stable,
                    SystemInfo.IsArm64System ? UpdateArch.Arm64 : UpdateArch.X64
                );

                Files.WriteAllText($"{LauncherPaths.Temp}MoliUpdateLog.md", version.Changelog);
                LauncherCommon.Log(
                    $"[Update] 远程最新版本: {version.VersionName}, 当前版本: {LauncherCommon.VersionBaseName}");
                if (!(SemVer.Parse(version.VersionName)
                        > SemVer.Parse(LauncherCommon.VersionBaseName)))
                    return;
                if (type == UpdateEnums.UpdateType.PromptOnly)
                {
                    if ((UpdateUi.Current?.ShowMessageBox(
                                Lang.Text(
                                    "Update.Available",
                                    LauncherCommon.VersionBaseName,
                                    version.VersionName),
                                Lang.Text("Update.Title"),
                                Lang.Text("Update.Action"),
                                Lang.Text("Common.Action.Cancel"))
                            ?? 0)
                        == 1)
                        UpdateUi.Current?.NavigateSetupUpdate();
                    return;
                    // 构造步骤加载器
                }

                List<Loading.LoaderBase> loaders =
                [
                    .. remoteServer.GetDownloadLoader(
                        IsCurrentVersionBeta
                            ? UpdateSourceChannel.Beta
                            : UpdateSourceChannel.Stable,
                        SystemInfo.IsArm64System ? UpdateArch.Arm64 : UpdateArch.X64,
                        dlTargetPath),


                    new Loading.LoaderTask<int, int>(
                        Lang.Text("Update.Task.Check"),
                        _ =>
                        {
                            if (string.IsNullOrWhiteSpace(version.Sha256)) return;
                            var curHash = Files.GetFileSha256(dlTargetPath);
                            if (!string.Equals(curHash, version.Sha256, StringComparison.OrdinalIgnoreCase))
                                throw new Exception(
                                    Lang.Text(
                                        "Update.Error.Sha256Mismatch",
                                        version.Sha256,
                                        curHash));
                        })
                ];
                // 下载
                switch (type)
                {
                    case UpdateEnums.UpdateType.UpdateNow:
                        loaders.Add(
                            new Loading.LoaderTask<int, int>(
                                Lang.Text("Update.Task.Install"),
                                _ => UpdateRestart(true)));
                        break;

                    case UpdateEnums.UpdateType.Silent:
                        loaders.Add(
                            new Loading.LoaderTask<int, int>(
                                Lang.Text("Update.Task.Prepare"),
                                _ => isUpdateWaitingRestart = true));
                        break;

                    case UpdateEnums.UpdateType.DownloadAndPrompt:
                        loaders.Add(
                            new Loading.LoaderTask<int, int>(
                                Lang.Text("Update.Task.ShowButton"),
                                _ =>
                                {
                                    isUpdateWaitingRestart = true;
                                    UpdateUi.Current?.ShowUpdateRestartButton(
                                        "Main.Extra.UpdateRestart.ToolTipWithVersion",
                                        LauncherCommon.VersionBaseName,
                                        version.VersionName);
                                })
                            {
                                show = false
                            });
                        break;

                    case UpdateEnums.UpdateType.PromptOnly:
                        break;

                    default:
                        throw new ArgumentOutOfRangeException(nameof(type), type, null);
                }

                loaders.Add(
                    new Loading.LoaderTask<int, int>(
                        Lang.Text("Update.Task.RefreshSettings"),
                        _ =>
                        {
                            UpdateUi.Current?.UpdateSetupButton(
                                "Update.Task.RestartInstall",
                                true);
                        })
                    {
                        show = false
                    });
                // 启动
                updateLoader =
                    new Loading.LoaderCombo<JsonObject>(Lang.Text("Update.Title"), loaders)
                    {
                        DisplayNameFactory = () => Lang.Text("Update.Title")
                    };
                updateLoader.Start();
                if (type == UpdateEnums.UpdateType.UpdateNow)
                {
                    Loading.LoaderTaskbarAdd(updateLoader);
                    UpdateUi.Current?.RefreshDownloadButton();
                }
            }
            catch (Exception ex)
            {
                LauncherCommon.Log(ex, "[Update] 获取启动器更新失败");
                if (type != UpdateEnums.UpdateType.Silent)
                    UpdateUi.Current?.ShowHint(
                        Lang.Text("Update.Error.FetchFailed"),
                        NotificationType.Error);
            }
        });
    }

    public static void UpdateRestart(bool triggerRestartAndByEnd, bool triggerRestart = true)
    {
        try
        {
            var zipPath = Path.Combine(
                LauncherPaths.ExecutableDirectory,
                "PCL",
                "PCL_Moli_Update.zip");
            if (!File.Exists(zipPath))
            {
                LauncherCommon.Log("[System] 更新失败：未找到更新包");
                return;
            }

            var stagingDir = Path.Combine(
                LauncherPaths.ExecutableDirectory,
                "PCL",
                "UpdateStaging");
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, true);
            Directory.CreateDirectory(stagingDir);
            ZipFile.ExtractToDirectory(zipPath, stagingDir, overwriteFiles: true);

            var exeName = Basics.ExecutableName;
            var stagedExe = Path.Combine(stagingDir, exeName);
            if (!File.Exists(stagedExe))
                stagedExe = Path.Combine(stagingDir, "PCL.Launcher.exe");
            if (!File.Exists(stagedExe))
                stagedExe = Directory.GetFiles(stagingDir, "*.exe", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault() ?? string.Empty;
            if (string.IsNullOrEmpty(stagedExe) || !File.Exists(stagedExe))
            {
                LauncherCommon.Log("[System] 更新失败：更新包内未找到可执行文件");
                return;
            }

            var targetExeName = Path.GetFileName(stagedExe);
            // update_dir pid targetDir stagingDir restart exeName zipPath
            var text =
                $"update_dir {Environment.ProcessId} \"{LauncherPaths.ExecutableDirectory}\" \"{stagingDir}\" {(triggerRestart ? "true" : "false")} \"{targetExeName}\" \"{zipPath}\"";
            LauncherCommon.Log("[System] 更新程序启动，参数：" + text);
            Process.Start(
                new ProcessStartInfo(stagedExe)
                {
                    WindowStyle = ProcessWindowStyle.Hidden,
                    CreateNoWindow = true,
                    WorkingDirectory = stagingDir,
                    Arguments = text
                });
            if (triggerRestartAndByEnd)
            {
                UpdateUi.Current?.ExitApplication(true);
                LauncherCommon.Log("[System] 已由于更新强制结束程序");
            }
        }
        catch (Win32Exception ex)
        {
            LauncherCommon.Log(ex, "自动更新时触发 Win32 错误，疑似被拦截");
            UpdateUi.Current?.ShowMessageBox(
                Lang.Text("Update.Error.UpdateBlockedMessage", LauncherPaths.ExecutableDirectory),
                Lang.Text("Update.Error.UpdateBlocked"),
                Lang.Text("Common.Action.Confirm"),
                "",
                "",
                true);
        }
    }

    /// <summary>确保 PathTemp 下的 Latest.exe 是最新正式版的 PCL，它会被用于整合包打包。 如果不是，则下载一个。</summary>
    internal static void DownloadLatestPcl(Loading.LoaderBase? loaderToSyncProgress = null)
    {
        var latestPclPath = Path.Combine(LauncherPaths.Temp, "CE-Latest.exe");
        var latestZipPath = Path.Combine(LauncherPaths.Temp, "Moli-Latest.zip");
        var target = remoteServer.GetLatestVersion(
            UpdateSourceChannel.Stable,
            SystemInfo.IsArm64System ? UpdateArch.Arm64 : UpdateArch.X64);
        if (target is null)
            throw new Exception(Lang.Text("Update.Error.UnableToGetUpdate"));
        if (File.Exists(latestZipPath)
            && File.Exists(latestPclPath)
            && !string.IsNullOrWhiteSpace(target.Sha256)
            && string.Equals(Files.GetFileSha256(latestZipPath), target.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            LauncherCommon.Log("[System] 最新版 PCL_Moli 已存在，跳过下载");
            return;
        }

        var loaders = remoteServer.GetDownloadLoader(
            UpdateSourceChannel.Stable,
            SystemInfo.IsArm64System ? UpdateArch.Arm64 : UpdateArch.X64,
            latestZipPath);
        loaders.Add(
            new Loading.LoaderTask<int, int>(
                Lang.Text("Update.Task.ApplyFile"),
                _ =>
                {
                    using var zip = ZipFile.OpenRead(latestZipPath);
                    var entry = zip.Entries.FirstOrDefault(x =>
                            x.Name.Equals("PCL.Launcher.exe", StringComparison.OrdinalIgnoreCase))
                        ?? zip.Entries.FirstOrDefault(x =>
                            x.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
                    if (entry is null)
                        throw new Exception(Lang.Text("Update.Error.FileNotFound"));
                    entry.ExtractToFile(latestPclPath, true);
                }));
        var loader =
            new Loading.LoaderCombo<int>(Lang.Text("Update.Task.DownloadLatestStable"), loaders)
            {
                DisplayNameFactory = () => Lang.Text("Update.Task.DownloadLatestStable")
            };
        loader.Start();
        loader.WaitForExit();
    }

    private static void LoadOnlineInfo()
    {
        ScheduleBasedOnConfig();
        AnnouncementService.Load();
    }

    private static void ScheduleBasedOnConfig()
    {
        if (!SupportsInAppUpdate)
        {
            if (Config.Update.UpdateMode == LauncherAutoUpdateBehavior.Disable)
            {
                LauncherCommon.Log("[Update] 更新设置: 不自动检查更新");
                return;
            }

            // macOS/Linux 当前只检测并提示；安装交给 DMG/Flatpak/发布页。
            LauncherCommon.Log("[Update] 当前平台仅检查更新，不自动下载");
            UpdateStart(UpdateEnums.UpdateType.PromptOnly);
            return;
        }

        switch (Config.Update.UpdateMode)
        {
            case LauncherAutoUpdateBehavior.DownloadAndInstall:
                LauncherCommon.Log("[Update] 更新设置: 自动下载并安装更新");
                if (GetVersionStatus() != UpdateEnums.VersionStatus.Latest)
                    UpdateStart(UpdateEnums.UpdateType.Silent);
                break;

            case LauncherAutoUpdateBehavior.DownloadAndAnnounce:
                LauncherCommon.Log("[Update] 更新设置: 自动下载并提示更新");
                UpdateStart(UpdateEnums.UpdateType.DownloadAndPrompt);
                break;

            case LauncherAutoUpdateBehavior.AnnounceOnly:
                LauncherCommon.Log("[Update] 更新设置: 提示更新");
                UpdateStart(UpdateEnums.UpdateType.PromptOnly);
                break;

            case LauncherAutoUpdateBehavior.Disable:
            default:
                LauncherCommon.Log("[Update] 更新设置: 不自动检查更新");
                return;
        }
    }

    /// <summary>展示社区版提示</summary>
    /// <param name="IsUpdate">是否为更新时启动</param>
    public static void ShowCeAnnounce()
    {
        UpdateUi.Current?.ShowMessageBox(
            Lang.Text("Update.CommunityNotice.Body"),
            Lang.Text("Update.CommunityNotice.Title"),
            Lang.Text("Update.CommunityNotice.Confirm"));
    }
}