using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HYWDebugAssistant.Core.Api;
using HYWDebugAssistant.Core.Binding;
using HYWDebugAssistant.Core.Changes;
// `Binding` 既是**命名空间**又是**类型名**（与 `ModuleRuntime` 同一手法）：显式别名，避免歧义
using RuntimeBinding = HYWDebugAssistant.Core.Binding.Binding;
using HYWDebugAssistant.Core.Composition;
using HYWDebugAssistant.Core.Diagnostics;
using HYWDebugAssistant.Core.Persistence;
using HYWDebugAssistant.Core.Runtime;
using HYWDebugAssistant.Core.Settings;
using HYWDebugAssistant.Core.Workspace;
using HYWDebugAssistant.Hosting.Installation;
using HYWDebugAssistant.Hosting.Packages;
using HYWDebugAssistant.Hosting.Registry;
using HYWDebugAssistant.Infrastructure.Storage;
using HYWDebugAssistant.Sdk;
using HYWDebugAssistant.Sdk.Configuration;
using HYWDebugAssistant.Sdk.Ports;
using HYWDebugAssistant.Sdk.Reporting;
using HYWDebugAssistant.Sdk.Values;

namespace HYWDebugAssistant.Core.Services;

/// <summary>
/// 运行时服务：<b>同时实现查询面与命令面</b>，由组合根（<c>App</c>）注入 UI。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>UI **只经本服务**读写框架（Q1-4/C4-4）；</item>
///   <item>每个命令对应一次 <c>ChangeSet</c>：**原子应用或整体拒绝**（拒绝时零副作用）；</item>
///   <item>本类不缓存状态：查询每次都取**当下快照**（绑定集本就是不可变快照）。</item>
/// </list>
/// </remarks>
public sealed class RuntimeServices : IRuntimeQuery, IRuntimeCommand
{
    private readonly ModuleRuntime _runtime;
    private readonly SettingsService _settings;
    private readonly ModuleRegistry _registry = new();
    private readonly ModuleInstaller _installer;
    private readonly CompositeService _composites;

    /// <summary>模块标识字面量 → 装入它的来源根与包目录（诊断用）。</summary>
    private readonly Dictionary<string, ModulePackageOrigin> _modulePackages = new(StringComparer.Ordinal);

    /// <summary>思索教程的读取（页结构来自定义、文案来自模块表、图片来自包目录）。</summary>
    private readonly ModuleTutorialSource _tutorials;

    /// <summary>绑定的速率计（键 = 绑定身份键）——**框架侧唯一的速率口径来源**。</summary>
    private readonly Dictionary<string, BindingRateMeters> _rateMeters = new(StringComparer.Ordinal);

    /// <summary>每 (实例, 口) 队列的速率计（键 = `实例.口名`）。</summary>
    private readonly Dictionary<string, BindingRateMeters> _portRateMeters = new(StringComparer.Ordinal);

    /// <summary>实例视图的缓存（键 = 现场/布局/壁纸修订号；命中即复用同一份对象）。</summary>
    private readonly Lock _viewCacheGate = new();
    private IReadOnlyList<Api.ModuleInstanceView>? _instancesCache;
    private (long Content, long Layout, long Wallpaper) _instancesKey;

    /// <summary>网络视图的缓存（键 = 现场修订号 + 绑定快照引用）。</summary>
    private IReadOnlyList<Api.NetworkView>? _networksCache;
    private (long Content, object? Bindings) _networksKey;

    /// <summary>同网络名不兼容端口的缓存（键 = 现场/布局修订号；只读查询）。</summary>
    private IReadOnlyList<Api.PortContractConflictView>? _portConflictsCache;
    private (long Content, long Layout) _portConflictsKey;

    /// <summary>布局视图的缓存（键 = 布局修订号）。</summary>
    private IReadOnlyList<Api.ModuleLayoutView>? _layoutCache;
    private long _layoutKey = -1;

    /// <summary>配置 Schema 缓存（键 = 实例；失效依据 = 配置变更号 + UI 语言）。</summary>
    private readonly Lock _schemaCacheGate = new();
    private readonly Dictionary<string, (long Version, string Language, long ChoicesRevision, ConfigurationSchemaView Schema)> _schemaCache =
        new(StringComparer.Ordinal);

    /// <summary>模块目录视图缓存（只随扫描/注册变化；UI 每帧刷新不再逐项建行）。</summary>
    private readonly Lock _catalogGate = new();
    private IReadOnlyList<ModuleCatalogEntryView>? _catalogCache;

    /// <summary>一条连接 / 一个口用的四个速率计（单元 · 搬运字节 · 有效载荷字节；样本档由单元档乘系数）。</summary>
    private sealed class BindingRateMeters
    {
        public RateMeter Unit { get; } = new();

        public RateMeter Bus { get; } = new();

        public RateMeter Payload { get; } = new();
    }

    private BindingRateMeters MetersOf(string key) =>
        _rateMeters.TryGetValue(key, out var meters)
            ? meters
            : _rateMeters[key] = new BindingRateMeters();

    private BindingRateMeters PortMetersOf(string key) =>
        _portRateMeters.TryGetValue(key, out var meters)
            ? meters
            : _portRateMeters[key] = new BindingRateMeters();

    /// <summary>上次来源根扫描的结果（`GetModuleSources` 的数据源）。</summary>
    private IReadOnlyList<ModuleSourceView> _moduleSources = [];

    /// <summary>本进程启动时刻（判定「包在本次启动后重新构建过」用）。</summary>
    private readonly DateTime _processStartUtc = DateTime.UtcNow;

    /// <summary>扫描期已报告过的“重复/内容变化”包（同一次扫描重复不刷 Issue）。</summary>
    private readonly HashSet<string> _reportedScanNotices = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>一次性重启恢复快照路径（生产 = `StoragePaths.RestartFile`；测试可注入临时路径）。</summary>
    private readonly string _restartSnapshotPath;

    /// <summary>本次启动从工作区恢复的外壳矩形。</summary>
    private WorkspacePlacementView? _workspacePlacement;

    /// <summary>
    /// 本次启动的工作区**没有成功载入**。退出保存前必须先备份原文件，避免用空现场覆盖它。
    /// </summary>
    private bool _workspaceLoadFailed;

    /// <summary>创建服务。</summary>
    /// <param name="runtime">运行时。</param>
    /// <param name="settings">设置服务（缺省：`StoragePaths.SettingsFile`；未加载时使用默认值）。</param>
    /// <param name="restartSnapshotPath">重启恢复快照路径（缺省 = `StoragePaths.RestartFile`；测试可注入临时路径）。</param>
    public RuntimeServices(ModuleRuntime runtime, SettingsService? settings = null, string? restartSnapshotPath = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        _runtime = runtime;
        _settings = settings ?? new SettingsService(runtime, StoragePaths.SettingsFile);
        _installer = new ModuleInstaller(_registry, runtime.Issues, _processStartUtc);
        _composites = new CompositeService(runtime, _registry, runtime.Issues);

        // 教程读取每次现查（不缓存文本：切语言后要立刻换语言）；图片目录取定义自带的包目录。
        _tutorials = new ModuleTutorialSource(ResolveDefinition);

        _restartSnapshotPath = Path.GetFullPath(restartSnapshotPath ?? StoragePaths.RestartFile);
    }

    /// <summary>底层运行时（组合根与测试用；UI 不应使用）。</summary>
    public ModuleRuntime Runtime => _runtime;

    /// <summary>模块注册表（组合根与测试用：装包后按标识加入实例；UI 不应使用）。</summary>
    public ModuleRegistry Registry => _registry;

    // ---------------------------------------------------------------- 命令面

    /// <inheritdoc />
    public CommandResult InstallModulePackage(string packageDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageDirectory);

        var result = _installer.Install(packageDirectory);
        if (result.Outcome != ModuleInstallOutcome.Failed)
        {
            // 已载入/重复/内容变化都不是失败：把真实状态告诉用户，不写 Error Issue。
            return CommandResult.Ok([result.Message]);
        }

        var recent = _runtime.Issues.Recent(1);
        return CommandResult.Fail([recent.Count > 0 ? recent[0].Issue.Message : CoreText.Get("core.services.modulePackageLoadFailed")]);
    }

    /// <summary>
    /// 扫描**模块来源根列表**并装入其中的模块包。
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    ///   <item>按列表**顺序**逐根扫描；每根只扫**直接子目录**中含模块清单文件者（**不递归、不扫任意位置**）；</item>
    ///   <item>同 ID 重复 → **先到者胜**，后者记 **Info**（不刷 Warning）；</item>
    ///   <item>每个包独立处理，失败只记 Issue 并计入诊断结果；</item>
    ///   <item>结果写入 <see cref="GetModuleSources"/> 的数据源（供「模块清单」弹窗诊断）。</item>
    /// </list>
    /// </remarks>
    /// <param name="sourceDirectories">来源根（顺序即优先级；空项被忽略）。</param>
    /// <returns>装入的包数。</returns>
    public int ScanModuleSources(IReadOnlyList<string>? sourceDirectories)
    {
        var roots = NormalizeRoots(sourceDirectories);
        var results = new List<ModuleSourceView>(roots.Count);
        var installed = 0;

        foreach (var root in roots)
        {
            if (!Directory.Exists(root))
            {
                results.Add(new ModuleSourceView(root, Exists: false, 0, 0, 0, [CoreText.Get("core.services.directoryMissingSkipped")]));
                continue;
            }

            var isExternal = IsExternalRoot(root);
            var messages = new List<string>();
            var found = 0;
            var skipped = 0;
            var failed = 0;
            var alreadyLoaded = 0;
            var duplicates = 0;
            var changed = 0;

            // **依赖顺序无关**：先把带 module.json 的包排成队列，按"依赖已就位"分轮安装；
            // 这一轮装不了的留到下一轮。目录枚举顺序不再决定成败（旧写法里"被依赖的包排在后面"
            // 会让先遇到的包整包失败，用户看到的是随机失败）。
            var pending = new List<string>();
            var manifests = new Dictionary<string, string[]>(StringComparer.Ordinal);

            foreach (var directory in Directory.EnumerateDirectories(root))
            {
                if (IsTrashDirectory(directory))
                {
                    // 回收站不是来源：里面的包已被用户删除，别再当"跳过了一个包"计进诊断。
                    continue;
                }

                if (!File.Exists(Path.Combine(directory, "module.json")))
                {
                    skipped++;
                    continue;
                }

                found++;
                pending.Add(directory);
                _ = ModuleManifestReader.TryRead(directory, out var manifest, out _);
                manifests[directory] = manifest?.DependsOn ?? [];
            }

            var progress = true;
            while (pending.Count > 0 && progress)
            {
                progress = false;

                for (var index = pending.Count - 1; index >= 0; index--)
                {
                    if (!DependenciesReady(manifests[pending[index]]))
                    {
                        continue;   // 留到下一轮
                    }

                    var directory = pending[index];
                    pending.RemoveAt(index);
                    progress = true;
                    InstallOne(directory);
                }
            }

            // 依赖始终不满足：仍走同一条安装路径，让安装器给出**明确原因**（不静默跳过）。
            foreach (var directory in pending)
            {
                InstallOne(directory);
            }

            bool DependenciesReady(string[] dependsOn)
            {
                foreach (var dependency in dependsOn)
                {
                    if (ModuleId.TryParse(dependency, out var dependencyId)
                        && !_registry.TryResolve(dependencyId, out _))
                    {
                        return false;
                    }
                }

                return true;
            }

            void InstallOne(string directory)
            {
                var name = Path.GetFileName(directory);
                var result = _installer.Install(directory);

                if (result.Outcome == ModuleInstallOutcome.Failed || result.Definition is null)
                {
                    // 失败原因已由安装器记 Issue 并归属 package:<目录>
                    failed++;
                    messages.Add(CoreText.Get("core.services.rescan.installFailed", name));
                    return;
                }

                var packageDirectory = Path.GetFullPath(directory);
                var key = result.Definition.Id.ToString();

                switch (result.Outcome)
                {
                    case ModuleInstallOutcome.Installed:
                        installed++;
                        _modulePackages[key] = new ModulePackageOrigin(root, packageDirectory, NeedsRestart: false, isExternal);
                        messages.Add($"✓ {name} → {result.Definition.Id}");
                        break;

                    case ModuleInstallOutcome.AlreadyLoaded:
                        alreadyLoaded++;
                        if (_modulePackages.TryGetValue(key, out var origin))
                        {
                            _modulePackages[key] = origin with { NeedsRestart = false };
                        }
                        else
                        {
                            _modulePackages[key] = new ModulePackageOrigin(root, packageDirectory, NeedsRestart: false, isExternal);
                        }

                        messages.Add(CoreText.Get("core.services.rescan.unchanged", name));
                        break;

                    case ModuleInstallOutcome.DuplicatePackage:
                        duplicates++;
                        messages.Add(CoreText.Get("core.services.rescan.duplicateSource", name));
                        if (_reportedScanNotices.Add($"duplicate:{packageDirectory}"))
                        {
                            _runtime.Issues.Report($"package:{packageDirectory}", new IssueReport(
                                IssueCategory.ModuleError,
                                IssueSeverity.Info,
                                result.Message));
                        }

                        break;

                    case ModuleInstallOutcome.ContentChanged:
                        changed++;
                        if (_modulePackages.TryGetValue(key, out var changedOrigin))
                        {
                            _modulePackages[key] = changedOrigin with { NeedsRestart = true };
                        }
                        else
                        {
                            _modulePackages[key] = new ModulePackageOrigin(root, packageDirectory, NeedsRestart: true, isExternal);
                        }

                        messages.Add(CoreText.Get("core.services.rescan.contentChanged", name));
                        if (_reportedScanNotices.Add($"changed:{packageDirectory}"))
                        {
                            _runtime.Issues.Report($"package:{packageDirectory}", new IssueReport(
                                IssueCategory.ModuleError,
                                IssueSeverity.Warning,
                                result.Message));
                        }

                        break;

                    default:
                        break;
                }
            }

            results.Add(new ModuleSourceView(
                root,
                Exists: true,
                found,
                skipped,
                failed,
                messages,
                AlreadyLoadedPackages: alreadyLoaded,
                DuplicatePackages: duplicates,
                ChangedPackages: changed));
        }

        _moduleSources = results;

        lock (_catalogGate)
        {
            _catalogCache = null;
        }

        return installed;
    }

    /// <inheritdoc />
    public IReadOnlyList<ModuleSourceView> GetModuleSources() => _moduleSources;

    /// <inheritdoc />
    /// <remarks>
    /// **只返回会被真正建立的连接**：几何候选再经 L4 的唯一接受判定（方向 + 契约）过滤，
    /// 与落地同一规则——否则预览会比实际多（"预告能连、松手不连"）。
    /// </remarks>
    public IReadOnlyList<ConnectionCandidateView> PreviewConnections(IReadOnlyList<ModuleLayoutView>? provisionalLayouts = null) =>
        [.. _runtime.CollectAcceptedDockPairs(provisionalLayouts)
            .Select(pair => new ConnectionCandidateView(pair.SourceLiteral, pair.TargetLiteral))];

    /// <inheritdoc />
    public IReadOnlyList<PortContractConflictView> GetPortContractConflicts()
    {
        var content = _runtime.Content;
        var key = (content.Revision, content.Layout.Revision);

        lock (_viewCacheGate)
        {
            if (_portConflictsCache is { } cached && _portConflictsKey == key)
            {
                return cached;
            }

            var views = _runtime.DescribeLabelContractConflicts()
                .Select(conflict => new PortContractConflictView(
                    conflict.InstanceId,
                    conflict.PortName,
                    conflict.PeerInstanceId,
                    conflict.PeerPortName,
                    conflict.NetworkName,
                    conflict.Reason))
                .ToList();

            _portConflictsKey = key;
            _portConflictsCache = views;
            return views;
        }
    }

    /// <inheritdoc />
    public AnchorDockHintView? SuggestAnchorDock(
        string instanceId,
        string portName,
        HYWDebugAssistant.Sdk.Ports.PortEdge edge,
        double offset)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);

        return double.IsFinite(offset)
            ? _runtime.SuggestAnchorDock(instanceId, portName, edge, offset)
            : null;
    }

    /// <inheritdoc />
    public CommandResult RescanModuleSources()
    {
        // 点「重新加载」后模块来源目录消失、也没重扫 —— 真因：**「扫哪些根」有两个来源**：
        // 启动路径（组合根）扫 `内置 modules\ + 设置里的根`，而这里只扫 `设置里的根`；
        // 偏偏组合根**刻意把内置目录排除在设置之外**（它「不可移除、不显示为可编辑项」）
        // ⇒ 用户没有自配来源根时（默认情形）这里的根列表是**空的** ⇒ 扫描结果表被覆盖成空表
        // ⇒ 「模块来源目录」列表**清空**（看起来像「目录被清掉了」），而且**什么都没重扫**。
        // 两条路径**共用同一个根列表**（`ResolveScanRoots`）⇒ 重扫永远不会丢掉内置根。
        // 本方法**不删任何文件**，消失的只是「列表内容」。
        var roots = ResolveScanRoots();
        var installed = ScanModuleSources(roots);

        var failed = _moduleSources.Sum(s => s.FailedPackages);
        var message = installed > 0
            ? CoreText.Get("core.services.rescan.installed", installed)
            : CoreText.Get("core.services.rescan.nothingNew");

        return CommandResult.Ok(failed > 0
            ? [CoreText.Get("core.services.rescan.partialFailure", message, failed)]
            : [message]);
    }

    /// <summary>
    /// **本次进程扫描的根列表**（唯一来源）：内置模块目录 + 外部导入目录；不再读取用户来源根。
    /// </summary>
    /// <remarks>
    /// 外部目录可能尚不存在（首次运行）；导入时创建。扫描结果仍会记录“目录不存在（已跳过）”，
    /// 但不会阻断启动。
    /// </remarks>
    public IReadOnlyList<string> ResolveScanRoots()
    {
        var roots = new List<string>();

        if (!string.IsNullOrWhiteSpace(BuiltInModuleDirectory))
        {
            roots.Add(BuiltInModuleDirectory);
        }

        if (!string.IsNullOrWhiteSpace(ExternalModuleDirectory)
            && !string.Equals(BuiltInModuleDirectory, ExternalModuleDirectory, StringComparison.OrdinalIgnoreCase))
        {
            roots.Add(ExternalModuleDirectory);
        }

        return NormalizeRoots(roots);
    }

    /// <summary>
    /// **内置包目录**（应用目录下的 `modules\`）——由**组合根**在启动时注入。
    /// </summary>
    /// <remarks>
    /// 由外部注入而不是写在这里：Core **不认识**"应用目录"（那是交付形态的事），
    /// 而"内置目录永远参与扫描"这条语义必须在**扫描侧**（本类）兑现。
    /// </remarks>
    public string? BuiltInModuleDirectory { get; set; }

    /// <summary>外部导入包目录（`modules\external`）——由组合根注入；来源标记按此路径判定。</summary>
    public string? ExternalModuleDirectory { get; set; }

    /// <summary>
    /// 单一来源目录扫描（兼容入口）：等价于把该目录作为唯一根扫描。
    /// </summary>
    /// <param name="sourceDirectory">来源目录（为空/不存在 = 不扫描，返回 false）。</param>
    /// <param name="installed">装入的包数。</param>
    /// <param name="failed">失败的包数。</param>
    public bool TryScanSourceDirectory(string? sourceDirectory, out int installed, out int failed)
    {
        installed = 0;
        failed = 0;

        if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
        {
            return false;
        }

        installed = ScanModuleSources([sourceDirectory]);
        failed = _moduleSources.Sum(s => s.FailedPackages);
        return true;
    }

    /// <inheritdoc />
    public CommandResult ImportModuleDirectory(
        string sourceDirectory,
        IReadOnlyDictionary<string, ImportConflictChoice>? conflicts = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);

        if (string.IsNullOrWhiteSpace(ExternalModuleDirectory))
        {
            return CommandResult.Fail([CoreText.Get("core.services.externalDirectoryNotConfigured")]);
        }

        if (!Directory.Exists(sourceDirectory))
        {
            return CommandResult.Fail([CoreText.Get("core.services.directoryMissing", sourceDirectory)]);
        }

        var packages = FolderImportScanner.Scan(sourceDirectory).ModuleDirectories;
        if (packages.Count == 0)
        {
            return CommandResult.Fail([CoreText.Get("core.services.noModulePackagesInDirectory")]);
        }

        var (imported, skipped, notices, failures) = ImportModulePackages(packages, conflicts);

        // 用户明确选过「跳过」也算这一轮有交代：不能报成"整体失败"。
        if (imported > 0 || skipped > 0)
        {
            return new CommandResult(true, failures, notices, skipped);
        }

        return failures.Count > 0
            ? CommandResult.Fail(failures)
            : CommandResult.Ok(notices);
    }

    /// <inheritdoc />
    public FolderImportResult ImportFolder(
        string sourceDirectory,
        IReadOnlyDictionary<string, ImportConflictChoice>? conflicts = null)
    {
        if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
        {
            return new FolderImportResult(
                0,
                0,
                [],
                [CoreText.Get("core.services.directoryMissing", sourceDirectory ?? string.Empty)]);
        }

        var scan = FolderImportScanner.Scan(sourceDirectory);
        var notices = new List<string>();
        var failures = new List<string>();
        var moduleCount = 0;
        var skippedCount = 0;

        if (scan.ModuleDirectories.Count > 0)
        {
            var (imported, skipped, moduleNotices, moduleFailures) =
                ImportModulePackages(scan.ModuleDirectories, conflicts);
            moduleCount = imported;
            skippedCount += skipped;
            notices.AddRange(moduleNotices);
            failures.AddRange(moduleFailures);
        }

        var compositeCount = 0;
        foreach (var directory in scan.CompositeDirectories)
        {
            var result = ImportComposite(directory, conflicts);
            if (result.Skipped)
            {
                skippedCount++;
                notices.AddRange(result.Notices);
            }
            else if (result.Succeeded)
            {
                compositeCount++;
                notices.AddRange(result.Notices);
            }
            else
            {
                failures.AddRange(result.Failures);
            }
        }

        if (scan.LimitReached)
        {
            failures.Add(CoreText.Get("core.services.import.folderLimit", FolderImportScanner.MaxPackages));
        }

        return new FolderImportResult(moduleCount, compositeCount, notices, failures, skippedCount);
    }

    /// <inheritdoc />
    public CommandResult DeleteModulePackage(string moduleIdLiteral)
    {
        if (!ModuleId.TryParse(moduleIdLiteral, out var moduleId)
            || !_registry.TryResolve(moduleId, out var definition)
            || definition is null)
        {
            return CommandResult.Fail([CoreText.Get("core.services.moduleDelete.notFound", moduleIdLiteral)]);
        }

        var key = moduleId.ToString();
        if (!_modulePackages.TryGetValue(key, out var origin) || !origin.IsExternal)
        {
            // 内置包随产品发布：删掉会让产品与发布记录对不上，也不该由界面做。
            return CommandResult.Fail([CoreText.Get("core.services.moduleDelete.builtIn", definition.DisplayName)]);
        }

        var usage = GetModuleUsage(key);
        if (usage.InstanceCount > 0)
        {
            return CommandResult.Fail([CoreText.Get(
                "core.services.moduleDelete.inUse",
                definition.DisplayName,
                usage.InstanceCount)]);
        }

        if (usage.DependentModuleIds.Count > 0)
        {
            return CommandResult.Fail([CoreText.Get(
                "core.services.moduleDelete.requiredBy",
                definition.DisplayName,
                string.Join("、", usage.DependentModuleIds))]);
        }

        // **先移动、后注销**：移动失败时清单与注册表都保持原样，用户还有机会重试或手工处理。
        var trashRoot = ResolveTrashRoot();
        var target = Path.Combine(
            trashRoot,
            $"{Path.GetFileName(Path.TrimEndingDirectorySeparator(origin.PackageDirectory))}"
            + $"-{DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture)}");
        try
        {
            _ = Directory.CreateDirectory(trashRoot);
            Directory.Move(origin.PackageDirectory, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CommandResult.Fail([CoreText.Get(
                "core.services.moduleDelete.moveFailed",
                definition.DisplayName,
                ex.Message)]);
        }

        _ = _installer.TryUninstall(moduleId);
        _ = _modulePackages.Remove(key);
        _ = _reportedScanNotices.Remove($"changed:{origin.PackageDirectory}");
        _ = _reportedScanNotices.Remove($"duplicate:{origin.PackageDirectory}");

        lock (_catalogGate)
        {
            _catalogCache = null;
        }

        return CommandResult.Ok([CoreText.Get(
            "core.services.moduleDelete.done",
            definition.DisplayName)]);
    }

    /// <summary>
    /// 清空外部包回收站：由组合根在**扫描之前**调用。
    /// </summary>
    /// <remarks>
    /// 删除外部模块时程序集还被本进程占着（实测：文件与目录删除都被拒，只有改名/移动可行），
    /// 所以那一轮只把目录移进回收站；真正的删除只能留给下一次启动 —— 那时没有任何包被载入。
    /// 清不掉（被别的进程占着）就留着，下次再试：这里不报错、不阻断启动。
    /// </remarks>
    /// <param name="trashRoot">回收站目录；缺省 = 默认外部目录下的 `_trash`。</param>
    public static void PurgeDeletedModulePackages(string? trashRoot = null)
    {
        var trash = trashRoot ?? StoragePaths.ModuleTrashRoot;
        if (!Directory.Exists(trash))
        {
            return;
        }

        foreach (var directory in Directory.EnumerateDirectories(trash))
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 占用中：留在回收站，下次启动再清。
            }
        }

        try
        {
            if (!Directory.EnumerateFileSystemEntries(trash).Any())
            {
                Directory.Delete(trash);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// 这台实例的回收站目录：**挂在它自己的外部包目录下**（`&lt;ExternalModuleDirectory&gt;\_trash`）。
    /// </summary>
    /// <remarks>
    /// 刻意不从 <see cref="StoragePaths"/> 直接取：那次取的是"产品目录下的默认外部目录"，
    /// 而实例可能被注入到别处（测试、别的分发形态）。回收站必须跟着**这个实例**的外部目录走，
    /// 否则"移到别处去了、扫描时不跳过了、删除也就不生效"。
    /// </remarks>
    private string ResolveTrashRoot() =>
        Path.Combine(
            ExternalModuleDirectory ?? StoragePaths.ExternalModulesRoot,
            StoragePaths.ModuleTrashDirectoryName);

    /// <summary>这个目录是不是外部包回收站（扫包时必须跳过，否则会把它当成"跳过了一个包"）。</summary>
    private static bool IsTrashDirectory(string directory) =>
        string.Equals(
            Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)),
            StoragePaths.ModuleTrashDirectoryName,
            StringComparison.OrdinalIgnoreCase);

    /// <summary>导入一批已发现的模块包目录；失败项不中断其余。</summary>
    /// <param name="packages">包目录（来自扫描器）。</param>
    /// <param name="conflicts">同名冲突的处置（键 = 来源全路径）。</param>
    /// <returns>成功导入数、用户跳过数、提示、失败原因。</returns>
    /// <remarks>
    /// 同名目录**不再自动加序号**：没有用户决定时按失败处理，因为静默改名会让用户以为
    /// 导入失败或覆盖成功。目录名被**已加载**的包占着时只能失败 —— 替换等于删掉正在用的包。
    /// </remarks>
    private (int Imported, int Skipped, List<string> Notices, List<string> Failures) ImportModulePackages(
        IReadOnlyList<string> packages,
        IReadOnlyDictionary<string, ImportConflictChoice>? conflicts)
    {
        var notices = new List<string>();
        var failures = new List<string>();
        var imported = 0;
        var skipped = 0;

        if (string.IsNullOrWhiteSpace(ExternalModuleDirectory))
        {
            return (0, 0, notices, [CoreText.Get("core.services.externalDirectoryNotConfigured")]);
        }

        _ = Directory.CreateDirectory(ExternalModuleDirectory);

        foreach (var package in packages)
        {
            var packageName = Path.GetFileName(Path.TrimEndingDirectorySeparator(package));
            var load = ModulePackageLoader.Load(package);
            if (!load.Succeeded)
            {
                failures.Add($"{packageName}：{load.FailureReason}");
                continue;
            }

            ModuleDefinition definition;
            try
            {
                definition = ModuleDefinition.FromPackage(load.Package!);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                failures.Add($"{packageName}：{ex.Message}");
                continue;
            }

            if (_registry.TryResolve(definition.Id, out var existing))
            {
                failures.Add(CoreText.Get(
                    "core.services.import.alreadyExists",
                    definition.Id,
                    existing!.PackageDirectory));
                continue;
            }

            var target = Path.Combine(ExternalModuleDirectory, SanitizeDirectoryName(packageName));
            var occupiedBy = Directory.Exists(target) ? DescribeLoadedOwner(target) : null;
            if (occupiedBy is { Length: > 0 })
            {
                failures.Add(CoreText.Get(
                    "core.services.import.moduleDirectoryOccupied",
                    packageName,
                    occupiedBy));
                continue;
            }

            if (Directory.Exists(target))
            {
                var choice = ResolveConflictChoice(conflicts, package);
                if (choice is null)
                {
                    failures.Add(CoreText.Get("core.services.import.conflictUnresolved", packageName));
                    continue;
                }

                if (choice == ImportConflictChoice.Skip)
                {
                    skipped++;
                    notices.Add(CoreText.Get("core.services.import.skipped", packageName));
                    continue;
                }

                if (!TryReplaceDirectory(package, target, CopyDirectory, out var replaceError))
                {
                    failures.Add(CoreText.Get("core.services.import.copyFailed", packageName, replaceError!));
                    continue;
                }

                imported++;
                notices.Add(CoreText.Get("core.services.import.replaced", packageName));
                continue;
            }

            try
            {
                CopyDirectory(package, target);
                imported++;
                notices.Add(CoreText.Get("core.services.import.importedToTarget", definition.Id, target));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDeleteDirectory(target);
                failures.Add(CoreText.Get("core.services.import.copyFailed", packageName, ex.Message));
            }
        }

        if (imported > 0)
        {
            var rescan = RescanModuleSources();
            notices.AddRange(rescan.Notices);
        }

        foreach (var failure in failures)
        {
            _runtime.Issues.Report("module:import", new IssueReport(
                IssueCategory.ModuleError, IssueSeverity.Error, failure));
        }

        return (imported, skipped, notices, failures);
    }

    /// <summary>把包目录名收敛成合法的目录名（非法字符换成下划线；空 ⇒ <c>module</c>）。</summary>
    private static string SanitizeDirectoryName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return clean.Length == 0 ? "module" : clean;
    }

    /// <summary>这个目录若是某个**已加载**包的落地目录，返回其模块标识；否则 null。</summary>
    private string? DescribeLoadedOwner(string directory)
    {
        var full = Path.GetFullPath(directory);
        foreach (var definition in _registry.Definitions)
        {
            if (string.Equals(Path.GetFullPath(definition.PackageDirectory), full, StringComparison.OrdinalIgnoreCase))
            {
                return definition.Id.ToString();
            }
        }

        return null;
    }

    /// <summary>按来源全路径查用户决定；没有决定 ⇒ null（调用方按失败处理）。</summary>
    private static ImportConflictChoice? ResolveConflictChoice(
        IReadOnlyDictionary<string, ImportConflictChoice>? conflicts,
        string sourcePath)
    {
        if (conflicts is null || conflicts.Count == 0)
        {
            return null;
        }

        var full = Path.GetFullPath(sourcePath);
        foreach (var pair in conflicts)
        {
            if (string.Equals(Path.GetFullPath(pair.Key), full, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    /// <summary>
    /// **整目录替换**：先完整复制到同父目录的临时项，成功后再删旧目标并把临时项改名过去。
    /// </summary>
    /// <remarks>
    /// 不保留副本（用户选替换即视为已知风险），但绝不半写：复制失败时旧目标保持原样，
    /// 临时项被清掉。删除与改名的窗口极小，且都在同一卷上。
    /// </remarks>
    /// <param name="copy">具体的复制动作（模块包整目录 / 组合包只取已知文件）。</param>
    private static bool TryReplaceDirectory(
        string source,
        string target,
        Action<string, string> copy,
        out string? error)
    {
        error = null;
        var staged = target + ".importing-" + DateTime.Now.ToString("yyyyMMdd-HHmmssffff", CultureInfo.InvariantCulture);

        try
        {
            TryDeleteDirectory(staged);
            copy(source, staged);
            TryDeleteDirectory(target);
            Directory.Move(staged, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            TryDeleteDirectory(staged);
            return false;
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        _ = Directory.CreateDirectory(target);

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var destination = Path.Combine(target, relative);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private bool IsExternalRoot(string root) =>
        !string.IsNullOrWhiteSpace(ExternalModuleDirectory)
        && string.Equals(Path.GetFullPath(root), Path.GetFullPath(ExternalModuleDirectory), StringComparison.OrdinalIgnoreCase);

    /// <summary>去重并保持顺序（忽略空白项）。</summary>
    private static List<string> NormalizeRoots(IReadOnlyList<string>? sourceDirectories)
    {        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var directory in sourceDirectories ?? [])
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            var full = Path.GetFullPath(directory.Trim());
            if (seen.Add(full))
            {
                roots.Add(full);
            }
        }

        return roots;
    }

    /// <inheritdoc />
    public CommandResult AddModule(string instanceId, string moduleIdLiteral)
    {
        if (!ModuleId.TryParse(moduleIdLiteral, out var moduleId)
            || !_registry.TryResolve(moduleId, out var definition)
            || definition is null)
        {
            return CommandResult.Fail([CoreText.Get("core.services.moduleNotRegistered", moduleIdLiteral)]);
        }

        return Map(_runtime.Apply(ChangeSet.OfOne(new AddModuleOperation(instanceId, definition))));
    }

    /// <inheritdoc />
    public CommandResult RemoveModule(string instanceId)
    {
        var result = Map(_runtime.Apply(ChangeSet.OfOne(new RemoveModuleOperation(instanceId))));

        lock (_schemaCacheGate)
        {
            _ = _schemaCache.Remove(instanceId);
        }

        return result;
    }

    /// <inheritdoc />
    public CommandResult SetModuleEnabled(string instanceId, bool enabled) =>
        Map(_runtime.Apply(ChangeSet.OfOne(new SetModuleEnabledOperation(instanceId, enabled))));

    /// <inheritdoc />
    public CommandResult UpdateConfiguration(string instanceId, object configuration) =>
        Map(_runtime.Apply(ChangeSet.OfOne(new UpdateConfigurationOperation(instanceId, configuration))));

    /// <inheritdoc />
    public CommandResult UpdateSettings(ApplicationSettings settings) => _settings.Update(settings);

    /// <inheritdoc />
    public ModuleWallpaperView? GetModuleWallpaper(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return null;
        }

        return _runtime.GetAsset(instanceId, ModuleInstanceAssetKind.Wallpaper) is { } asset
            ? new ModuleWallpaperView(asset.Revision, asset.Bytes)
            : null;
    }

    /// <inheritdoc />
    public ModuleViewImageAssetView? GetModuleViewImage(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return null;
        }

        return _runtime.GetAsset(instanceId, ModuleInstanceAssetKind.ViewImage) is { } asset
            ? new ModuleViewImageAssetView(asset.Revision, asset.Bytes, asset.Crop)
            : null;
    }

    /// <inheritdoc />
    public long GetModuleViewImageRevision(string instanceId) =>
        string.IsNullOrWhiteSpace(instanceId)
            ? 0
            : _runtime.GetAssetRevision(instanceId, ModuleInstanceAssetKind.ViewImage);

    /// <inheritdoc />
    public CommandResult SetModuleViewImage(string instanceId, byte[]? bytes, ViewImageCrop crop)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

        if (bytes is { Length: > 0 })
        {
            if (bytes.Length > CompositeAssetRef.MaxAssetBytes)
            {
                return CommandResult.Fail([CoreText.Get("core.runtime.imageTooLarge")]);
            }

            if (ImageAssetFormat.DetectExtension(bytes) is not { } extension)
            {
                return CommandResult.Fail([CoreText.Get("core.runtime.imageFormatUnsupported")]);
            }

            return _runtime.SetAsset(instanceId, ModuleInstanceAssetKind.ViewImage, bytes, crop, extension)
                ? CommandResult.Ok()
                : CommandResult.Fail([CoreText.Get("core.runtime.instanceMissing", instanceId)]);
        }

        return _runtime.SetAsset(instanceId, ModuleInstanceAssetKind.ViewImage, null, crop, "png")
            ? CommandResult.Ok()
            : CommandResult.Fail([CoreText.Get("core.runtime.instanceMissing", instanceId)]);
    }

    /// <inheritdoc />
    public CommandResult SetModuleWallpaper(string instanceId, byte[]? png)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

        if (png is { Length: > 0 } && png.Length > CompositeAssetRef.MaxAssetBytes)
        {
            return CommandResult.Fail([CoreText.Get("core.runtime.imageTooLarge")]);
        }

        if (!_runtime.SetAsset(instanceId, ModuleInstanceAssetKind.Wallpaper, png, ViewImageCrop.Full, "png"))
        {
            return CommandResult.Fail([CoreText.Get("core.runtime.instanceMissing", instanceId)]);
        }

        return CommandResult.Ok([png is { Length: > 0 }
            ? CoreText.Get("core.services.wallpaperSet")
            : CoreText.Get("core.services.wallpaperCleared")]);
    }

    /// <inheritdoc />
    public CommandResult SetWorkspaceExitBehavior(string behavior)
    {
        if (behavior is not ("Ask" or "Save" or "Discard"))
        {
            return CommandResult.Fail([CoreText.Get("core.services.exitBehaviorInvalid")]);
        }

        var settings = _settings.Current.Clone();
        settings.WorkspaceExitBehavior = behavior;
        return _settings.UpdateStrict(settings);
    }

    /// <inheritdoc />
    public IReadOnlyList<ThemeFileView> GetThemeFiles() => _settings.Themes.LoadAll();

    /// <inheritdoc />
    public bool TryGetThemeWallpaper(string themeId, out byte[]? png) =>
        _settings.Themes.TryReadWallpaper(themeId, out png);

    /// <inheritdoc />
    public ModuleTutorialView? GetModuleTutorial(string moduleIdLiteral) => _tutorials.Get(moduleIdLiteral);

    /// <inheritdoc />
    public bool TryGetModuleTutorialImage(string moduleIdLiteral, int pageIndex, out byte[]? image) =>
        _tutorials.TryGetImage(moduleIdLiteral, pageIndex, out image);

    /// <inheritdoc />
    public CommandResult SaveTheme(ThemeSaveRequest request) => _settings.Themes.Save(request);

    /// <inheritdoc />
    public CommandResult DeleteTheme(string themeId) => _settings.Themes.Delete(themeId);

    /// <inheritdoc />
    public CommandResult UpdateModuleLayout(ModuleLayoutView layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return Map(_runtime.Apply(ChangeSet.OfOne(new UpdateModuleLayoutOperation(layout))));
    }

    /// <inheritdoc />
    public CommandResult UpdateModuleLayouts(IReadOnlyList<ModuleLayoutView> layouts)
    {
        ArgumentNullException.ThrowIfNull(layouts);

        if (layouts.Count == 0)
        {
            return CommandResult.Ok();
        }

        // 一次 ChangeSet：整体拖动要么全部生效、要么整体拒绝（C5-1 约束 1）
        return Map(_runtime.Apply(ChangeSet.Of([.. layouts.Select(l => (ChangeOperation)new UpdateModuleLayoutOperation(l))])));
    }

    /// <inheritdoc />
    public CommandResult UpdatePortGeometry(string instanceId, PortGeometryView geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return Map(_runtime.Apply(ChangeSet.OfOne(new UpdatePortGeometryOperation(instanceId, geometry))));
    }

    /// <inheritdoc />
    public CommandResult UpdatePortNetwork(string instanceId, string portName, string? networkName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);

        return Map(_runtime.Apply(ChangeSet.OfOne(new UpdatePortNetworkOperation(instanceId, portName, networkName))));
    }

    /// <inheritdoc />
    public CommandResult SendCommand(string instanceId, string commandName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(commandName);

        return Map(_runtime.Apply(ChangeSet.OfOne(new SendCommandOperation(instanceId, commandName))));
    }

    /// <inheritdoc />
    public CommandResult SubmitInput(string instanceId, string source, string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(text);

        return Map(_runtime.Apply(ChangeSet.OfOne(new SubmitInputOperation(instanceId, source, text))));
    }

    /// <inheritdoc />
    public CommandResult SaveComposite(string filePath, string? name = null, IReadOnlyList<string>? instanceIds = null) =>
        filePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? _composites.Save(filePath, name, instanceIds)
            : _composites.SavePackage(filePath, name, instanceIds);

    /// <inheritdoc />
    public CompositeImportResult ImportComposite(
        string sourcePath,
        IReadOnlyDictionary<string, ImportConflictChoice>? conflicts = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return FailCompositeImport(CoreText.Get("core.services.composite.fileMissing"));
        }

        if (ResolveCompositeDocument(sourcePath) is not { } document)
        {
            // 外层文件夹（含只装组合包的）：**同一套扫描规则**，逐个导入并汇总。
            // 只认"路径自身就是组合包"会让冲突列表（按扫描器递归取）与执行（只看一层）
            // 指向不同的包：对话框列得出文件夹里的包，答复后却找不到可导入的对象。
            if (Directory.Exists(sourcePath))
            {
                return ImportCompositesFromFolder(sourcePath, conflicts);
            }

            return FailCompositeImport(CoreText.Get("core.services.composite.fileMissing"));
        }

        var inspection = _composites.Inspect(document);
        if (inspection.Error is { Length: > 0 } error)
        {
            return FailCompositeImport(CoreText.Get("core.services.composite.importFailed", error));
        }

        try
        {
            var root = StoragePaths.CompositesRoot;
            _ = Directory.CreateDirectory(root);

            var plan = DescribeCompositeImport(document);

            // 源就在默认目录：这不是导入，无操作早退（也不弹窗）。
            if (plan.InDefaultDirectory)
            {
                return new CompositeImportResult(
                    true,
                    plan.TargetDocument,
                    [CoreText.Get("core.services.composite.inDefaultDirectory")],
                    []) { ImportedCount = 0 };
            }

            if (plan.TargetDocument is not { Length: > 0 } targetDocument)
            {
                return FailCompositeImport(CoreText.Get("core.services.composite.fileMissing"));
            }

            if (plan.Conflicting)
            {
                var choice = ResolveConflictChoice(conflicts, plan.SourceDocument);
                if (choice is null)
                {
                    return FailCompositeImport(CoreText.Get(
                        "core.services.import.conflictUnresolved",
                        plan.TargetName));
                }

                if (choice == ImportConflictChoice.Skip)
                {
                    return new CompositeImportResult(
                        true,
                        null,
                        [CoreText.Get("core.services.import.skipped", plan.TargetName)],
                        [],
                        Skipped: true);
                }
            }

            if (plan.IsPackage)
            {
                var sourceDirectory = Path.GetDirectoryName(plan.SourceDocument)!;
                var targetDirectory = Path.GetDirectoryName(targetDocument)!;
                if (!TryReplaceDirectory(sourceDirectory, targetDirectory, CopyCompositePackage, out var replaceError))
                {
                    return FailCompositeImport(CoreText.Get(
                        "core.services.composite.copyFailed",
                        replaceError!));
                }

                return new CompositeImportResult(
                    true,
                    targetDocument,
                    BuildCompositeImportNotices(targetDocument, inspection),
                    []) { ImportedCount = 1 };
            }

            CopyLegacyComposite(plan.SourceDocument, targetDocument);

            return new CompositeImportResult(
                true,
                targetDocument,
                BuildCompositeImportNotices(targetDocument, inspection),
                []) { ImportedCount = 1 };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return FailCompositeImport(CoreText.Get("core.services.composite.copyFailed", ex.Message));
        }
    }

    /// <summary>
    /// 把一个外层文件夹里的**组合包**逐个导入并汇总（模块包不归本入口，见 <see cref="ImportFolder"/>）。
    /// </summary>
    /// <param name="sourceDirectory">外层文件夹。</param>
    /// <param name="conflicts">同名冲突的处置（键 = 来源全路径）。</param>
    /// <remarks>
    /// 扫描深度与包边界只有 <see cref="FolderImportScanner"/> 一处；本方法只决定"结果怎么汇总"。
    /// </remarks>
    private CompositeImportResult ImportCompositesFromFolder(
        string sourceDirectory,
        IReadOnlyDictionary<string, ImportConflictChoice>? conflicts)
    {
        var scan = FolderImportScanner.Scan(sourceDirectory);
        if (scan.CompositeDirectories.Count == 0)
        {
            return FailCompositeImport(CoreText.Get(
                "core.services.import.noCompositeInFolder",
                Path.GetFileName(Path.TrimEndingDirectorySeparator(sourceDirectory))));
        }

        var notices = new List<string>();
        var failures = new List<string>();
        var imported = 0;
        var skipped = 0;
        string? singleTarget = null;

        foreach (var directory in scan.CompositeDirectories)
        {
            var result = ImportComposite(directory, conflicts);
            if (result.Skipped)
            {
                skipped++;
                notices.AddRange(result.Notices);
                continue;
            }

            if (result.Succeeded)
            {
                imported++;
                singleTarget = result.TargetPath;
                notices.AddRange(result.Notices);
                continue;
            }

            failures.AddRange(result.Failures);
        }

        if (scan.LimitReached)
        {
            failures.Add(CoreText.Get("core.services.import.folderLimit", FolderImportScanner.MaxPackages));
        }

        // 只要有落地就算成功（部分失败仍把成功项如实计入），失败原因照常返回。
        return new CompositeImportResult(
            failures.Count == 0,
            imported == 1 ? singleTarget : null,
            notices,
            failures,
            imported == 0 && skipped > 0 && failures.Count == 0)
        {
            ImportedCount = imported,
        };
    }

    /// <summary>
    /// **组合导入的判定结果**：目标文档、是否包、是否落在默认目录、是否撞名。
    /// </summary>
    /// <param name="SourceDocument">来源组合文档（全路径，决定表的键）。</param>
    /// <param name="TargetDocument">默认目录中的目标文档（失败时为 null）。</param>
    /// <param name="TargetName">将被占用的名字（目录名或文件名）。</param>
    /// <param name="IsPackage">是否组合包（目录形态）。</param>
    /// <param name="InDefaultDirectory">来源本身就在默认目录（无操作早退，**不是冲突**）。</param>
    /// <param name="Conflicting">目标目录/文件已存在（**只看名字，不比内容**）。</param>
    private readonly record struct CompositeImportPlan(
        string SourceDocument,
        string? TargetDocument,
        string TargetName,
        bool IsPackage,
        bool InDefaultDirectory,
        bool Conflicting);

    /// <summary>推导一次组合导入的落点与冲突情况（**只读**，查询面与执行面共用）。</summary>
    /// <param name="document">来源组合文档（已确认可读）。</param>
    /// <remarks>
    /// **撞名只按名字判定**，不比内容：与资源管理器一致，也让"有没有被问过"与"内容恰不恰好相同"
    /// 脱钩 —— 内容相同却静默复用，用户无法与"什么都没做"区分，询问机制等于失效。
    /// </remarks>
    private static CompositeImportPlan DescribeCompositeImport(string document)
    {
        var root = Path.GetFullPath(StoragePaths.CompositesRoot);
        var sourceDocument = Path.GetFullPath(document);
        var sourceDirectory = Path.GetDirectoryName(sourceDocument);

        var isPackage = string.Equals(
                Path.GetFileName(sourceDocument),
                StoragePaths.CompositeDocumentFileName,
                StringComparison.OrdinalIgnoreCase)
            && sourceDirectory is { Length: > 0 };

        if (isPackage)
        {
            var packageName = Path.GetFileName(sourceDirectory!);
            var targetDirectory = Path.Combine(root, packageName);

            // 源即目标：不是导入，必须早退 —— 否则"替换"会把来源目录删掉（那是它自己的目录）。
            var sameDirectory = string.Equals(
                Path.GetFullPath(sourceDirectory!),
                Path.GetFullPath(targetDirectory),
                StringComparison.OrdinalIgnoreCase);

            return new CompositeImportPlan(
                sourceDocument,
                CompositeFileStore.DocumentPathFor(targetDirectory),
                packageName,
                IsPackage: true,
                InDefaultDirectory: sameDirectory,
                Conflicting: !sameDirectory && Directory.Exists(targetDirectory));
        }

        var name = Path.GetFileName(sourceDocument);
        var target = Path.Combine(root, name);

        if (string.Equals(sourceDocument, Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
        {
            return new CompositeImportPlan(
                sourceDocument, target, name, IsPackage: false, InDefaultDirectory: true, Conflicting: false);
        }

        return new CompositeImportPlan(
            sourceDocument,
            target,
            name,
            IsPackage: false,
            InDefaultDirectory: false,
            Conflicting: File.Exists(target));
    }

    /// <summary>导入成功后的提示（含缺失模块计数）。</summary>
    private static List<string> BuildCompositeImportNotices(string targetDocument, CompositeInspection inspection)
    {
        var notices = new List<string> { CoreText.Get("core.services.composite.imported", targetDocument) };
        if (inspection.MissingModules.Count > 0)
        {
            notices.Add(CoreText.Get("core.services.composite.missingModules", inspection.MissingModules.Count));
        }

        return notices;
    }

    /// <summary>复制旧扁平组合（JSON + 可选 `<名>.preview.png` 封面 + 同目录 assets/）。</summary>
    private static void CopyLegacyComposite(string sourceDocument, string targetDocument)
    {
        File.Copy(sourceDocument, targetDocument, overwrite: true);

        var sourceCover = CompositeFileStore.CoverPathFor(sourceDocument);
        var targetCover = CompositeFileStore.CoverPathFor(targetDocument);
        if (File.Exists(sourceCover))
        {
            File.Copy(sourceCover, targetCover, overwrite: true);
        }
        else if (File.Exists(targetCover))
        {
            // 替换：旧封面属于被替换的内容，留着会与新组合对不上。
            File.Delete(targetCover);
        }

        var sourceDirectory = Path.GetDirectoryName(sourceDocument);
        if (sourceDirectory is { Length: > 0 })
        {
            CopyAssetFiles(sourceDirectory, Path.GetDirectoryName(targetDocument)!);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ImportConflictView> GetImportConflicts(
        string sourcePath,
        ImportScope scope = ImportScope.All)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return [];
        }

        var conflicts = new List<ImportConflictView>();
        var kind = ClassifyImportPath(sourcePath);

        // 单个组合包：只有范围内含组合包时才问。
        if (kind == ImportPathKind.CompositePackage)
        {
            if (scope is ImportScope.All or ImportScope.Composites
                && ResolveCompositeDocument(sourcePath) is { } document)
            {
                var plan = DescribeCompositeImport(document);
                if (plan.Conflicting)
                {
                    conflicts.Add(new ImportConflictView(plan.SourceDocument, plan.TargetName));
                }
            }

            return conflicts;
        }

        // 单个模块包：只有范围内含模块包时才问。
        if (kind == ImportPathKind.ModulePackage)
        {
            if (scope is ImportScope.All or ImportScope.Modules)
            {
                foreach (var package in FolderImportScanner.Scan(sourcePath).ModuleDirectories)
                {
                    if (DescribeModuleImportConflict(package) is { } conflict)
                    {
                        conflicts.Add(conflict);
                    }
                }
            }

            return conflicts;
        }

        // 外层文件夹（含只装组合包的）：按批量导入**同一套扫描规则**取冲突。
        // 少了这一支，批量路径拿不到冲突 ⇒ 直接按"未决定"失败，同样没有提示。
        if (kind == ImportPathKind.Folder)
        {
            foreach (var conflict in DescribeFolderImportConflicts(sourcePath, scope))
            {
                conflicts.Add(conflict);
            }
        }

        return conflicts;
    }

    /// <summary>外层文件夹导入的冲突列表（顺序 = 扫描顺序，与执行面一致）。</summary>
    /// <param name="sourceDirectory">外层文件夹。</param>
    /// <param name="scope">本次导入要处理的包类别。</param>
    private List<ImportConflictView> DescribeFolderImportConflicts(string sourceDirectory, ImportScope scope)
    {
        var conflicts = new List<ImportConflictView>();
        var scan = FolderImportScanner.Scan(sourceDirectory);

        if (scope is ImportScope.All or ImportScope.Modules)
        {
            foreach (var package in scan.ModuleDirectories)
            {
                if (DescribeModuleImportConflict(package) is { } conflict)
                {
                    conflicts.Add(conflict);
                }
            }
        }

        if (scope is ImportScope.All or ImportScope.Composites)
        {
            foreach (var directory in scan.CompositeDirectories)
            {
                if (ResolveCompositeDocument(directory) is not { } document)
                {
                    continue;
                }

                var plan = DescribeCompositeImport(document);
                if (plan.Conflicting)
                {
                    conflicts.Add(new ImportConflictView(plan.SourceDocument, plan.TargetName));
                }
            }
        }

        return conflicts;
    }

    /// <summary>一个模块包目录的可处置冲突；不撞名、或撞的是已加载包的目录 ⇒ null。</summary>
    private ImportConflictView? DescribeModuleImportConflict(string package)
    {
        if (string.IsNullOrWhiteSpace(ExternalModuleDirectory))
        {
            return null;
        }

        var packageName = Path.GetFileName(Path.TrimEndingDirectorySeparator(package));
        var target = Path.Combine(ExternalModuleDirectory, SanitizeDirectoryName(packageName));
        if (!Directory.Exists(target) || DescribeLoadedOwner(target) is { Length: > 0 })
        {
            return null;
        }

        return new ImportConflictView(Path.GetFullPath(package), packageName);
    }

    /// <summary>把"组合文件夹或组合文档"收敛到唯一入口：文件夹取其中的 <c>composite.json</c>。</summary>
    /// <param name="sourcePath">外部路径。</param>
    /// <returns>可读的组合文档路径；不存在或文件夹缺文档 ⇒ <see langword="null"/>。</returns>
    private static string? ResolveCompositeDocument(string sourcePath)
    {
        if (Directory.Exists(sourcePath))
        {
            var candidate = Path.Combine(sourcePath, StoragePaths.CompositeDocumentFileName);
            return File.Exists(candidate) ? candidate : null;
        }

        return File.Exists(sourcePath) ? sourcePath : null;
    }

    private CompositeImportResult FailCompositeImport(string reason)
    {
        _runtime.Issues.Report("composite:import", new IssueReport(
            IssueCategory.ConfigurationError, IssueSeverity.Error, reason));
        return new CompositeImportResult(false, null, [], [reason]);
    }

    /// <inheritdoc />
    public CommandResult DeleteCompositeFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return CommandResult.Fail([CoreText.Get("core.services.composite.pathEmpty")]);
        }

        try
        {
            var root = Path.GetFullPath(StoragePaths.CompositesRoot);
            var full = Path.GetFullPath(filePath);
            var parent = Path.GetDirectoryName(full);

            var isPackage = string.Equals(Path.GetFileName(full), StoragePaths.CompositeDocumentFileName, StringComparison.OrdinalIgnoreCase)
                && parent is { Length: > 0 }
                && string.Equals(Path.GetDirectoryName(parent), root, StringComparison.OrdinalIgnoreCase);
            var isLegacy = string.Equals(parent, root, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetExtension(full), ".json", StringComparison.OrdinalIgnoreCase);

            if (!isPackage && !isLegacy)
            {
                return FailCompositeDelete(full, CoreText.Get("core.services.composite.deleteOnlyDefaultDirectory"));
            }

            if (!File.Exists(full))
            {
                return FailCompositeDelete(full, CoreText.Get("core.services.composite.fileMissing"));
            }

            if (isPackage)
            {
                Directory.Delete(parent!, recursive: true);
                return CommandResult.Ok([CoreText.Get("core.services.composite.deleted", Path.GetFileName(parent))]);
            }

            File.Delete(full);
            var cover = CompositeFileStore.CoverPathFor(full);
            if (File.Exists(cover))
            {
                try
                {
                    File.Delete(cover);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _runtime.Issues.Report("composite:delete", new IssueReport(
                        IssueCategory.ConfigurationError, IssueSeverity.Warning, CoreText.Get("core.services.composite.coverDeleteFailed", ex.Message)));
                }
            }

            return CommandResult.Ok([CoreText.Get("core.services.composite.deleted", Path.GetFileName(full))]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return FailCompositeDelete(filePath, CoreText.Get("core.services.composite.deleteFailed", ex.Message));
        }
    }

    private CommandResult FailCompositeDelete(string filePath, string reason)
    {
        _runtime.Issues.Report("composite:delete", new IssueReport(
            IssueCategory.ConfigurationError, IssueSeverity.Error, reason));
        return CommandResult.Fail([reason]);
    }

    /// <inheritdoc />
    public CompositeRenameResult RenameCompositeFile(string filePath, string newName)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(newName))
        {
            return FailCompositeRename(CoreText.Get("core.services.composite.rename.nameEmpty"));
        }

        try
        {
            var root = Path.GetFullPath(StoragePaths.CompositesRoot);
            var source = Path.GetFullPath(filePath);
            var parent = Path.GetDirectoryName(source);
            var isPackage = string.Equals(Path.GetFileName(source), StoragePaths.CompositeDocumentFileName, StringComparison.OrdinalIgnoreCase)
                && parent is { Length: > 0 }
                && string.Equals(Path.GetDirectoryName(parent), root, StringComparison.OrdinalIgnoreCase);
            var isLegacy = string.Equals(parent, root, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetExtension(source), ".json", StringComparison.OrdinalIgnoreCase);

            if ((!isPackage && !isLegacy) || !File.Exists(source))
            {
                return FailCompositeRename(CoreText.Get("core.services.composite.rename.onlyDefaultDirectory"));
            }

            var stem = newName.Trim();
            if (stem.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                stem = stem[..^5];
            }

            var invalid = Path.GetInvalidFileNameChars();
            if (stem.Length == 0
                || stem.Any(ch => invalid.Contains(ch))
                || !string.Equals(Path.GetFileName(stem), stem, StringComparison.Ordinal))
            {
                return FailCompositeRename(CoreText.Get("core.services.composite.rename.invalidChars"));
            }

            if (isPackage)
            {
                var targetDirectory = Path.Combine(root, stem);
                if (string.Equals(parent, targetDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    return FailCompositeRename(CoreText.Get("core.services.composite.rename.sameName"));
                }

                if (Directory.Exists(targetDirectory) || File.Exists(Path.Combine(root, stem + ".json")))
                {
                    return FailCompositeRename(CoreText.Get("core.services.composite.rename.targetExists"));
                }

                Directory.Move(parent!, targetDirectory);
                return new CompositeRenameResult(true, CompositeFileStore.DocumentPathFor(targetDirectory), []);
            }

            var target = Path.Combine(root, stem + ".json");
            if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
            {
                return FailCompositeRename(CoreText.Get("core.services.composite.rename.sameName"));
            }

            if (File.Exists(target))
            {
                return FailCompositeRename(CoreText.Get("core.services.composite.rename.targetExists"));
            }

            var sourceCover = CompositeFileStore.CoverPathFor(source);
            var targetCover = CompositeFileStore.CoverPathFor(target);
            if (File.Exists(targetCover))
            {
                return FailCompositeRename(CoreText.Get("core.services.composite.rename.coverExists"));
            }

            File.Move(source, target);
            if (File.Exists(sourceCover))
            {
                try
                {
                    File.Move(sourceCover, targetCover);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _runtime.Issues.Report("composite:rename", new IssueReport(
                        IssueCategory.ConfigurationError, IssueSeverity.Warning, CoreText.Get("core.services.composite.rename.coverMoveFailed", ex.Message)));
                }
            }

            return new CompositeRenameResult(true, target, []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return FailCompositeRename(CoreText.Get("core.services.composite.rename.failed", ex.Message));
        }
    }

    /// <inheritdoc />
    public CommandResult SetCompositeCover(string filePath, string imagePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)
            || string.IsNullOrWhiteSpace(imagePath)
            || !File.Exists(imagePath))
        {
            return FailCompositeCover(CoreText.Get("core.services.composite.cover.fileMissing"));
        }

        try
        {
            return SetCompositeCoverPng(filePath, File.ReadAllBytes(imagePath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return FailCompositeCover(CoreText.Get("core.services.composite.cover.changeFailed", ex.Message));
        }
    }

    /// <inheritdoc />
    public CommandResult SetCompositeCoverPng(string filePath, byte[] png)
    {
        if (string.IsNullOrWhiteSpace(filePath) || png is not { Length: > 0 })
        {
            return FailCompositeCover(CoreText.Get("core.services.composite.cover.empty"));
        }

        try
        {
            var root = Path.GetFullPath(StoragePaths.CompositesRoot);
            var source = Path.GetFullPath(filePath);
            if (!File.Exists(source))
            {
                return FailCompositeCover(CoreText.Get("core.services.composite.fileMissing"));
            }

            var isPackage = string.Equals(Path.GetFileName(source), StoragePaths.CompositeDocumentFileName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetDirectoryName(Path.GetDirectoryName(source)), root, StringComparison.OrdinalIgnoreCase);
            var isLegacy = string.Equals(Path.GetDirectoryName(source), root, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetExtension(source), ".json", StringComparison.OrdinalIgnoreCase);

            if (!isPackage && !isLegacy)
            {
                return FailCompositeCover(CoreText.Get("core.services.composite.cover.onlyDefaultDirectory"));
            }

            var target = CompositeFileStore.CoverPathFor(source);
            File.WriteAllBytes(target, png);
            return CommandResult.Ok([CoreText.Get("core.services.composite.cover.changed", Path.GetFileName(target))]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return FailCompositeCover(CoreText.Get("core.services.composite.cover.changeFailed", ex.Message));
        }
    }

    private CommandResult FailCompositeCover(string reason)
    {
        _runtime.Issues.Report("composite:cover", new IssueReport(
            IssueCategory.ConfigurationError, IssueSeverity.Error, reason));
        return CommandResult.Fail([reason]);
    }

    private CompositeRenameResult FailCompositeRename(string reason)
    {
        _runtime.Issues.Report("composite:rename", new IssueReport(
            IssueCategory.ConfigurationError, IssueSeverity.Error, reason));
        return new CompositeRenameResult(false, null, [reason]);
    }

    /// <summary>复制一个组合件包的**已知文件**（文档 / 封面 / 内容寻址资产），不跟随链接。</summary>
    /// <remarks>
    /// 组合包只承诺这三类内容；来源目录里的其它文件不属于组合件，不进默认目录。
    /// </remarks>
    private static void CopyCompositePackage(string source, string target)
    {
        _ = Directory.CreateDirectory(target);

        var document = Path.Combine(source, StoragePaths.CompositeDocumentFileName);
        File.Copy(document, Path.Combine(target, StoragePaths.CompositeDocumentFileName), overwrite: true);

        var cover = Path.Combine(source, StoragePaths.CompositeCoverFileName);
        var targetCover = Path.Combine(target, StoragePaths.CompositeCoverFileName);
        if (File.Exists(cover))
        {
            File.Copy(cover, targetCover, overwrite: true);
        }
        else if (File.Exists(targetCover))
        {
            // 替换：旧封面属于被替换的内容，留着会与新组合对不上。
            File.Delete(targetCover);
        }

        CopyAssetFiles(source, target);
    }

    /// <summary>把源目录 <c>assets/</c> 中符合内容寻址命名的文件复制到目标目录（同名即同内容）。</summary>
    /// <param name="sourceDirectory">源目录（含 <c>assets/</c>）。</param>
    /// <param name="targetDirectory">目标目录（在其下创建 <c>assets/</c>）。</param>
    private static void CopyAssetFiles(string sourceDirectory, string targetDirectory)
    {
        var sourceAssets = Path.Combine(sourceDirectory, StoragePaths.CompositeAssetsDirectoryName);
        if (!Directory.Exists(sourceAssets))
        {
            return;
        }

        var targetAssets = Path.Combine(targetDirectory, StoragePaths.CompositeAssetsDirectoryName);
        _ = Directory.CreateDirectory(targetAssets);

        foreach (var file in Directory.EnumerateFiles(sourceAssets, "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(file);
            if (!CompositeAssetRef.IsValidFileName(name))
            {
                continue;
            }

            var destination = Path.Combine(targetAssets, name);
            if (!File.Exists(destination))
            {
                File.Copy(file, destination, overwrite: false);
            }
        }
    }

    /// <inheritdoc />
    public CommandResult LoadComposite(string filePath) => _composites.Load(filePath);

    /// <inheritdoc />
    public CommandResult SaveWorkspace(WorkspacePlacementView placement)
    {
        if (_workspaceLoadFailed && !TryBackupUnreadableWorkspace(out var backupFailure))
        {
            _runtime.Issues.Report("workspace:save", new IssueReport(
                IssueCategory.ConfigurationError, IssueSeverity.Error, backupFailure));
            return CommandResult.Fail([backupFailure]);
        }

        var result = _composites.SavePackage(
            StoragePaths.WorkspaceRoot,
            "workspace",
            instanceIds: null,
            workspacePlacement: placement,
            documentFileName: StoragePaths.WorkspaceFileName);

        if (result.Succeeded)
        {
            _workspaceLoadFailed = false;
        }

        return result;
    }

    /// <summary>
    /// 工作区载入失败后，首次保存前把原文件另存一份；返回 <see langword="false"/> 时调用方**不得**写新文件。
    /// </summary>
    private bool TryBackupUnreadableWorkspace(out string failure)
    {
        failure = string.Empty;
        var document = StoragePaths.WorkspaceFile;
        if (!File.Exists(document))
        {
            return true;
        }

        var backup = document + ".unreadable-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".bak";
        try
        {
            File.Copy(document, backup, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failure = CoreText.Get("core.workspace.backupFailed", document, ex.Message);
            return false;
        }

        _runtime.Issues.Report("workspace:load", new IssueReport(
            IssueCategory.ConfigurationError, IssueSeverity.Warning,
            CoreText.Get("core.workspace.unreadableBackedUp", backup)));
        return true;
    }

    /// <summary>启动时恢复工作区（存在才做；失败不阻断启动）。</summary>
    public CommandResult LoadWorkspaceIfAny()
    {
        if (!Directory.Exists(StoragePaths.WorkspaceRoot))
        {
            return CommandResult.Ok();
        }

        var document = StoragePaths.WorkspaceFile;
        if (!File.Exists(document))
        {
            return CommandResult.Ok();
        }

        var result = _composites.Load(document);
        _workspaceLoadFailed = !result.Succeeded;
        _workspacePlacement = _composites.LastLoadedWorkspacePlacement;
        return result;
    }

    /// <inheritdoc />
    public WorkspacePlacementView? GetWorkspacePlacement() => _workspacePlacement;

    /// <inheritdoc />
    public CommandResult SaveRestartSnapshot()
    {
        var directory = Path.GetDirectoryName(_restartSnapshotPath);
        if (!string.IsNullOrEmpty(directory))
        {
            try
            {
                _ = Directory.CreateDirectory(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var failure = CoreText.Get("core.services.restartSnapshot.createDirFailed", directory, ex.Message);
                _runtime.Issues.Report("restart", new IssueReport(
                    IssueCategory.ConfigurationError, IssueSeverity.Error, failure));
                return CommandResult.Fail([failure]);
            }
        }

        // 快照就是“当前全部模块的关系”——复用组合件保存；加载端只看 ID 冲突决定是否重映射。
        return _composites.Save(_restartSnapshotPath, "restart", instanceIds: null);
    }

    /// <inheritdoc />
    public CommandResult DeleteRestartSnapshot()
    {
        try
        {
            if (File.Exists(_restartSnapshotPath))
            {
                File.Delete(_restartSnapshotPath);
            }

            return CommandResult.Ok();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var failure = CoreText.Get("core.services.restartSnapshot.deleteFailed", ex.Message, _restartSnapshotPath);
            _runtime.Issues.Report("restart", new IssueReport(
                IssueCategory.ConfigurationError, IssueSeverity.Warning, failure));
            return CommandResult.Fail([failure]);
        }
    }

    /// <summary>
    /// 启动时恢复一次性重启快照（存在才做）：加载后删除；损坏/版本过新也删除，避免每次启动重复失败。
    /// </summary>
    /// <remarks>由组合根在模块扫描之后、显示窗口之前调用；不是会话系统。</remarks>
    public CommandResult RestoreRestartSnapshotIfAny()
    {
        if (!File.Exists(_restartSnapshotPath))
        {
            return CommandResult.Ok();
        }

        var result = _composites.Load(_restartSnapshotPath);

        try
        {
            File.Delete(_restartSnapshotPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _runtime.Issues.Report("restart", new IssueReport(
                IssueCategory.ConfigurationError,
                IssueSeverity.Warning,
                CoreText.Get("core.services.restartSnapshot.loadedButNotDeleted", ex.Message, _restartSnapshotPath)));
        }

        return result;
    }

    /// <inheritdoc />
    public CommandResult ResolvePlaceholder(string instanceId, string moduleIdLiteral) =>
        _composites.ResolvePlaceholder(instanceId, moduleIdLiteral);

    /// <inheritdoc />
    public CommandResult UpdateConfigurationJson(string instanceId, string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

        if (!_runtime.Content.TryGetInstance(instanceId, out var instance) || instance is null)
        {
            return CommandResult.Fail([CoreText.Get("core.runtime.instanceMissing", instanceId)]);
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            return CommandResult.Fail([CoreText.Get("core.services.config.jsonEmpty")]);
        }

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException ex)
        {
            return CommandResult.Fail([CoreText.Get("core.services.config.jsonParseFailed", ex.Message)]);
        }

        if (root is null)
        {
            return CommandResult.Fail([CoreText.Get("core.services.config.jsonRootNotObject")]);
        }

        // 全部解析成功后才提交（整体应用或整体拒绝，经变更入口）
        var pending = new List<object>();
        var failures = new List<string>();

        foreach (var (typeName, node) in root)
        {
            if (node is null)
            {
                continue;
            }

            var type = instance.Definition.EntryType.Assembly.GetType(typeName, throwOnError: false)
                ?? Type.GetType(typeName, throwOnError: false);

            if (type is null)
            {
                failures.Add(CoreText.Get("core.services.config.typeUnresolved", typeName));
                continue;
            }

            try
            {
                if (node.Deserialize(type, ConfigurationJson.Options) is { } value)
                {
                    pending.Add(value);
                }
                else
                {
                    failures.Add(CoreText.Get("core.services.config.itemDeserializedEmpty", typeName));
                }
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                failures.Add(CoreText.Get("core.services.config.itemUnresolved", typeName, ex.Message));
            }
        }

        if (failures.Count > 0)
        {
            return CommandResult.Fail(failures);
        }

        if (pending.Count == 0)
        {
            return CommandResult.Ok([CoreText.Get("core.services.config.emptyNoChange")]);
        }

        // 走变更入口：一次 ChangeSet、只触发一次配置变更通知
        return Map(_runtime.Apply(ChangeSet.OfOne(new UpdateConfigurationsOperation(instanceId, pending))));
    }

    /// <inheritdoc />
    public CommandResult ResetModuleConfiguration(string instanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

        return Map(_runtime.Apply(ChangeSet.OfOne(new ResetModuleConfigurationOperation(instanceId))));
    }

    // ---------------------------------------------------------------- 查询面

    /// <inheritdoc />
    public IReadOnlyList<ModuleInstanceView> GetInstances()
    {
        var content = _runtime.Content;
        var key = (content.Revision, content.Layout.Revision, _runtime.WallpaperVersion);

        lock (_viewCacheGate)
        {
            if (_instancesCache is { } cached && _instancesKey == key)
            {
                return cached;
            }

            var views = new List<ModuleInstanceView>(content.InstanceCount + content.PlaceholderCount);
            views.AddRange(content.Instances.Select(ToView));
            views.AddRange(content.Placeholders.Select(ToView));

            _instancesKey = key;
            _instancesCache = views;
            return views;
        }
    }

    /// <inheritdoc />
    public bool TryGetInstance(string instanceId, out ModuleInstanceView? view)
    {
        if (_runtime.Content.TryGetInstance(instanceId, out var instance) && instance is not null)
        {
            view = ToView(instance);
            return true;
        }

        if (_runtime.Content.TryGetPlaceholder(instanceId, out var placeholder) && placeholder is not null)
        {
            view = ToView(placeholder);
            return true;
        }

        view = null;
        return false;
    }

    /// <inheritdoc />
    public IReadOnlyList<NetworkView> GetNetworks()
    {
        var content = _runtime.Content;
        var bindings = _runtime.Bindings;
        var key = (content.Revision, (object?)bindings);

        lock (_viewCacheGate)
        {
            if (_networksCache is { } cached && _networksKey == key)
            {
                return cached;
            }

            var views = content.Networks.Select(n =>
            {
                // 多源是一等组合：**全部声明的源**（在场的在前 + 悬空的声明在后，各组内字典序稳定）。
                // `Source` 只是兼容访问器，必须与 `Sources[0]` 一致（旧实现取 n.Source，与排序后的
                // 视图列表可能不是同一个；多源成员判定一律用 `Sources`）。
                var presentSources = n.Sources.Select(s => s.ToString()).OrderBy(s => s, StringComparer.Ordinal).ToList();
                var unresolvedSources = n.UnresolvedSources.Select(s => s.ToString()).OrderBy(s => s, StringComparer.Ordinal).ToList();
                var sources = new List<string>(presentSources.Count + unresolvedSources.Count);
                sources.AddRange(presentSources);
                sources.AddRange(unresolvedSources);

                return new NetworkView(
                    n.Name,
                    IsAnonymous: !n.IsNamed,
                    n.IsStalled,
                    sources.Count > 0 ? sources[0] : string.Empty,
                    [.. n.Targets.Select(t => t.ToString())],
                    [.. n.UnresolvedMembers.Select(m => m.ToString())])
                {
                    // 【P40】**网络身份键**：视图层靠它配对（网络名不唯一：匿名网络名为空串）
                    Key = ModuleRuntime.DescribeKey(n),
                    Sources = sources,
                    UnresolvedSources = unresolvedSources,
                };
            }).ToList();

            _networksKey = key;
            _networksCache = views;
            return views;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ModuleLayoutView> GetLayout()
    {
        var layout = _runtime.Content.Layout;

        lock (_viewCacheGate)
        {
            if (_layoutCache is { } cached && _layoutKey == layout.Revision)
            {
                return cached;
            }

            _layoutKey = layout.Revision;
            _layoutCache = layout.Modules;
            return _layoutCache;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<BindingDiagnosticView> GetDiagnostics()
    {
        var now = Stopwatch.GetTimestamp();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var views = new List<BindingDiagnosticView>(_runtime.Bindings.Bindings.Count);

        foreach (var b in _runtime.Bindings.Bindings)
        {
            var view = BuildDiagnostic(b, now);
            _ = seen.Add(view.Key);
            views.Add(view);
        }

        // 绑定被重建/删除后，旧键的速率计一并清掉（否则长期运行会积累无主状态）
        PruneStaleRateMeters(seen);

        return views;
    }

    /// <summary>
    /// 把 <c>_rateMeters</c> 里**已经不对应任何绑定**的键清掉（长期运行不积累无主状态）。
    /// </summary>
    /// <remarks>
    /// <b>判据必须是"全部绑定的键"</b>（不是"本次查询用到的那些"）：否则按端口查询会把别的端口/别的绑定的
    /// 速率计一起删掉 ⇒ 那些口下次读到 0 并重建基准（表现为速率莫名归零）。故调用方一律传**全量**键集合。
    /// </remarks>
    /// <param name="liveKeys">当前全部绑定的身份键（`源 → 宿子集`）。</param>
    private void PruneStaleRateMeters(HashSet<string> liveKeys)
    {
        foreach (var stale in _rateMeters.Keys.Where(k => !liveKeys.Contains(k)).ToList())
        {
            _ = _rateMeters.Remove(stale);
        }
    }

    /// <summary>
    /// 构造**一条绑定**的逐源诊断视图（键 = `单源 → 宿子集`）—— **框架侧唯一的速率 / 丢弃口径实现**。
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    ///   <item><b>为什么抽出来</b>：<see cref="GetDiagnostics"/>（逐源行）与 <see cref="GetPortMetrics"/>
    ///     （按端口汇总）必须读<b>同一份</b>实现、<b>同一批</b>速率计（<c>_rateMeters</c>）——
    ///     否则"统一口径"只是换个地方再分叉一次（那正是本次缺陷的成因）；</item>
    ///   <item><b>四档速率由框架给出</b>：UI 不得自行差分估算；</item>
    ///   <item><b>三类丢弃分开计</b>：停流未投递 ≠ 传输丢弃。</item>
    /// </list>
    /// </remarks>
    /// <param name="b">绑定（= 一条"源 → 宿子集"的流）。</param>
    /// <param name="now">本次观察时刻（<see cref="Stopwatch.GetTimestamp"/>；同一趟刷新共用一个）。</param>
    private BindingDiagnosticView BuildDiagnostic(RuntimeBinding b, long now)
    {
        // 诊断/绑定的键 = **单源 → 宿子集**（多源网络下**按源归属**）
        var key = ModuleRuntime.DescribeSourceKey(b.Source, b.Targets);
        var meters = MetersOf(key);

        return new BindingDiagnosticView(
            b.Network.Name,
            b.Diagnostics.Delivered,
            b.Diagnostics.Dropped,
            b.Diagnostics.LastDataTime)
        {
            Key = key,

            // 丢弃按原因分类（停流未投递 ≠ 传输丢弃）
            DropStalled = b.Diagnostics.DroppedByReason(DropReason.Stalled),

            // "队列满"是**两种事实的合计**：挤旧（本次投递成立、旧单元没送到）与拒新（本次被拒）。
            // 视图里它们是同一个格子的数，链路上仍分开记账——合并只发生在这里
            DropQueueFull = b.Diagnostics.DroppedByReason(DropReason.QueueFullEvicted)
                + b.Diagnostics.DroppedByReason(DropReason.QueueFullRejected),

            // 两个分项各自给：界面要区分"挤掉的旧数据"与"被拒的新数据"时不必再猜
            DropQueueFullEvicted = b.Diagnostics.DroppedByReason(DropReason.QueueFullEvicted),
            DropQueueFullRejected = b.Diagnostics.DroppedByReason(DropReason.QueueFullRejected),
            DropCarrierStopped = b.Diagnostics.DroppedByReason(DropReason.CarrierStopped),
            DropNoCarrier = b.Diagnostics.DroppedByReason(DropReason.NoCarrier),
            DropInvalidPayload = b.Diagnostics.DroppedByReason(DropReason.InvalidPayload),

            // **三类之一：传输丢弃**（队列满 + 无承载 + 承载已停 + 载荷非法；不含"停流未投递"）
            DropTransport = b.Diagnostics.DroppedByReason(DropReason.QueueFullEvicted)
                + b.Diagnostics.DroppedByReason(DropReason.QueueFullRejected)
                + b.Diagnostics.DroppedByReason(DropReason.NoCarrier)
                + b.Diagnostics.DroppedByReason(DropReason.CarrierStopped)
                + b.Diagnostics.DroppedByReason(DropReason.InvalidPayload),

            // **四档速率由框架给出**（UI 不得自行差分估算）
            Published = b.Diagnostics.Published,
            NetworkKey = ModuleRuntime.DescribeKey(b.Network),
            UnitRateHz = meters.Unit.Observe(b.Diagnostics.Published, now),
            BusByteRate = meters.Bus.Observe(b.Diagnostics.Delivered * b.Layout.SizeInBytes, now),

            // 第 3 档读的是**累计有效字节**（逐单元读类型声明的
            // 有效长度字段；未声明 ⇒ 静态 `PayloadSizeInBytes` ?? 契约尺寸）—— 不能拿「发布数 × 静态尺寸」现乘
            // （那样变长载荷会把补零也算成有效数据）。
            PayloadByteRate = meters.Payload.Observe(b.Diagnostics.PayloadBytes, now),
            SampleRateHz = meters.Unit.Rate * b.Metering.SamplesPerUnit,
            ChannelSampleRateHz = meters.Unit.Rate * b.Metering.SamplesPerUnit * b.Metering.ChannelCount,
            NominalRateHz = b.Metering.NominalRateHz,
        };
    }

    /// <inheritdoc />
    public PortMetricsView GetPortMetrics(string instanceId, string portName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);

        // **一趟刷新共用一个时刻**：与 GetDiagnostics 同一手法（RateMeter 只认"观察时刻"，
        // 同一时刻重复观察返回上次速率 ⇒ 本次汇总不会因为多读几次而互相清零）。
        var now = Stopwatch.GetTimestamp();

        long delivered = 0;
        long dropped = 0;
        long stalled = 0;
        long queueFull = 0;
        long queueFullEvicted = 0;
        long queueFullRejected = 0;
        long carrierStopped = 0;
        long noCarrier = 0;
        long invalidPayload = 0;
        long bytes = 0;
        long payloadBytes = 0;
        double bytesPerSecond = 0;
        double payloadBytesPerSecond = 0;
        double unitRate = 0;
        DateTimeOffset? lastData = null;
        var networkKeys = new HashSet<string>(StringComparer.Ordinal);

        // **全量绑定键**（不只是本口参与的那些）：用于结尾清理陈旧速率计，判据见 PruneStaleRateMeters
        var liveKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var b in _runtime.Bindings.Bindings)
        {
            _ = liveKeys.Add(ModuleRuntime.DescribeSourceKey(b.Source, b.Targets));

            // **"流" = 一条 (源成员 → 宿成员) 绑定**：本口是**源**或**宿**都算参与
            // ⇒ **宿口按网络把该网络的各源诊断加起来**（缺陷根因就在这里被挡住：
            //    绝不再拿宿口字面量去查只含"源"键的表）
            if (!IsPortInvolved(b, instanceId, portName))
            {
                continue;
            }

            var view = BuildDiagnostic(b, now);

            delivered += view.Delivered;

            // **只取"传输丢弃"**：停流未投递是合法状态，单独走 DropStalled（三类不混算）
            dropped += view.DropTransport;
            stalled += view.DropStalled;
            queueFull += view.DropQueueFull;
            queueFullEvicted += view.DropQueueFullEvicted;
            queueFullRejected += view.DropQueueFullRejected;
            carrierStopped += view.DropCarrierStopped;
            noCarrier += view.DropNoCarrier;
            invalidPayload += view.DropInvalidPayload;

            // 累计搬运字节与 BusByteRate **同一口径**（Delivered × 该源契约尺寸）
            bytes += view.Delivered * b.Layout.SizeInBytes;

            // 界面显示的**速率与累计流量**都取有效口径：
            // 累计有效字节 = 该绑定逐单元累计的有效字节之和（**按源计**，与 Published 同一次发布累加）。
            payloadBytes += b.Diagnostics.PayloadBytes;

            // 速率 = 逐源诊断的速率之和（**与角色方块同一批速率计**，不另起第二套）
            bytesPerSecond += view.BusByteRate;
            payloadBytesPerSecond += view.PayloadByteRate;
            unitRate += view.UnitRateHz;

            if (view.LastDataTime is { } time && (lastData is null || time > lastData))
            {
                lastData = time;
            }

            if (view.NetworkKey.Length > 0)
            {
                _ = networkKeys.Add(view.NetworkKey);
            }
        }

        // 与 `GetDiagnostics` 同一份清理判据（本查询可能**单独**被界面调用 ⇒ 不能依赖别人替它清）
        PruneStaleRateMeters(liveKeys);

        return new PortMetricsView(delivered, dropped, bytesPerSecond)
        {
            DropStalled = stalled,
            DropQueueFull = queueFull,
            DropQueueFullEvicted = queueFullEvicted,
            DropQueueFullRejected = queueFullRejected,
            DropCarrierStopped = carrierStopped,
            DropNoCarrier = noCarrier,
            DropInvalidPayload = invalidPayload,
            BytesDelivered = bytes,
            PayloadBytesDelivered = payloadBytes,
            PayloadBytesPerSecond = payloadBytesPerSecond,
            UnitRateHz = unitRate,
            LastDataTime = lastData,
            NetworkKeys = [.. networkKeys.OrderBy(k => k, StringComparer.Ordinal)],
        };
    }

    /// <summary>
    /// 该口是否**参与**这条绑定（= 它是这条流的**源或宿**）—— "一个端口该读哪些流"的**唯一判据**。
    /// </summary>
    /// <param name="binding">一条绑定。</param>
    /// <param name="instanceId">实例 ID。</param>
    /// <param name="portName">口名。</param>
    private static bool IsPortInvolved(RuntimeBinding binding, string instanceId, string portName) =>
        IsSamePort(binding.Source, instanceId, portName)
        || binding.Targets.Any(t => IsSamePort(t, instanceId, portName));

    /// <summary>该成员是否就是"该 (实例, 口)"（成员比对**唯一实现**）。</summary>
    /// <param name="member">网络成员。</param>
    /// <param name="instanceId">实例 ID。</param>
    /// <param name="portName">口名。</param>
    private static bool IsSamePort(NetworkMember member, string instanceId, string portName) =>
        string.Equals(member.InstanceId, instanceId, StringComparison.Ordinal)
        && string.Equals(member.PortName, portName, StringComparison.Ordinal);

    /// <summary>
    /// **每 (实例, 口) 队列**的深度、吞吐与**原因账本**（框架速率计的「水位」）。
    /// </summary>
    /// <remarks>
    /// 搬运字节速率**按宿计**（第 2 档）：只有每口一条队列才能给出这个口径。
    /// 原因账本与队列自己读的是**同一次快照**（<c>TryGetFlowState</c>），不另算一套。
    /// </remarks>
    public IReadOnlyList<PortQueueDepthView> GetQueueDepths()
    {
        var now = Stopwatch.GetTimestamp();
        var views = new List<PortQueueDepthView>();

        foreach (var carrier in _runtime.Carriers.Carriers)
        {
            for (var index = 0; index < carrier.PortNames.Count; index++)
            {
                var port = carrier.PortNames[index];
                var queue = carrier.Queues[index];
                var meters = PortMetersOf($"{carrier.InstanceId}.{port}");

                // 契约尺寸：按该口所属网络的绑定反查（未建网 ⇒ 0 ⇒ 只给单元速率）
                var size = ResolveBusByteSize(carrier.InstanceId, port);

                _ = queue.TryGetFlowState(out var flow);

                views.Add(new PortQueueDepthView(
                    carrier.InstanceId,
                    port,
                    queue.Count,
                    queue.Capacity,
                    queue.Enqueued,
                    queue.Dropped)
                {
                    UnitRateHz = meters.Unit.Observe(queue.Enqueued, now),
                    BusByteRate = meters.Bus.Observe(queue.Enqueued * size, now),
                    PeakDepth = flow.PeakDepth,
                    DroppedEvictedUnits = queue.DroppedByReason(DropReason.QueueFullEvicted),
                    DroppedRejectedUnits = queue.DroppedByReason(DropReason.QueueFullRejected),
                    DroppedBytes = queue.DroppedBytes,
                    DiscardedOnStopUnits = queue.DroppedByReason(DropReason.DiscardedOnStop),
                    ModuleInternalDroppedUnits = queue.DroppedByReason(DropReason.ModuleInternal),
                    ExpiredUnits = queue.DroppedByReason(DropReason.Expired),
                    DroppedWhileSaturatedUnits = flow.DroppedWhileSaturatedUnits,
                    Saturated = flow.Saturated,
                    SaturatedFor = flow.SaturatedFor,
                    LastDropReason = flow.LastDropReason,
                    SinceLastDrop = flow.SinceLastDrop,
                });
            }
        }

        return views;
    }

    /// <inheritdoc />
    public PortFlowState GetPortFlowState(string instanceId, string portName) =>
        _runtime.TryGetPortFlow(instanceId, portName, out var state) ? state : PortFlowState.None;

    /// <summary>按接收口反查其所在绑定的契约尺寸（用于"按宿计"的搬运字节速率）。</summary>
    private int ResolveBusByteSize(string instanceId, string portName)
    {
        foreach (var binding in _runtime.Bindings.Bindings)
        {
            foreach (var target in binding.Targets)
            {
                if (string.Equals(target.InstanceId, instanceId, StringComparison.Ordinal)
                    && string.Equals(target.PortName, portName, StringComparison.Ordinal))
                {
                    return binding.Layout.SizeInBytes;
                }
            }
        }

        return 0;
    }

    /// <inheritdoc />
    public IReadOnlyList<IssueView> GetIssues(int maxCount) =>
        [.. _runtime.Issues.Recent(maxCount).Select(e => new IssueView(
            e.Sequence,
            e.ObjectPath,
            e.Issue.Category.ToString(),
            e.Issue.Severity.ToString(),
            e.Issue.Message,
            e.Timestamp,
            e.Issue.Source.ToString())
        {
            IsUnread = e.Unread,
        })];

    /// <inheritdoc />
    public IssueSummaryView GetIssueSummary() => _runtime.Issues.Summary();

    /// <inheritdoc />
    public CommandResult RemoveIssues(IReadOnlyCollection<long> sequences)
    {
        ArgumentNullException.ThrowIfNull(sequences);

        var removed = _runtime.Issues.Remove(sequences);
        return removed > 0
            ? CommandResult.Ok([CoreText.Get("core.services.issues.removed", removed)])
            : CommandResult.Ok();
    }

    /// <inheritdoc />
    public CommandResult MarkIssuesRead(IReadOnlyCollection<long> sequences, bool read)
    {
        ArgumentNullException.ThrowIfNull(sequences);

        var changed = _runtime.Issues.MarkRead(sequences, read);
        return changed > 0
            ? CommandResult.Ok([CoreText.Get(
                read ? "core.services.issues.markedRead" : "core.services.issues.markedUnread",
                changed)])
            : CommandResult.Ok();
    }

    /// <inheritdoc />
    public CommandResult MarkAllIssuesRead()
    {
        var changed = _runtime.Issues.MarkAllRead();
        return changed > 0
            ? CommandResult.Ok([CoreText.Get("core.services.issues.markedRead", changed)])
            : CommandResult.Ok();
    }

    /// <inheritdoc />
    public CommandResult ClearIssues()
    {
        _runtime.Issues.Clear();
        return CommandResult.Ok();
    }

    /// <inheritdoc />
    public IReadOnlyList<ModuleCatalogEntryView> GetModuleCatalog()
    {
        lock (_catalogGate)
        {
            if (_catalogCache is { } cached)
            {
                return cached;
            }

            var catalog = _registry.Definitions.Select(d =>
            {
                _ = _modulePackages.TryGetValue(d.Id.ToString(), out var package);
                var preview = package?.PackageDirectory is { Length: > 0 } directory
                    ? Path.Combine(directory, ModulePackageLayout.CoverFileName)
                    : null;
                if (preview is not null && !File.Exists(preview))
                {
                    preview = null;
                }

                return new ModuleCatalogEntryView(
                    d.Id.ToString(),
                    d.DisplayName,
                    d.Description,
                    d.Capabilities.ToString(),
                    package?.Root,
                    package?.NeedsRestart ?? false,
                    d.Tags,
                    package?.IsExternal ?? false,
                    preview,
                    DescribeTypeKeys(d),
                    d.TutorialPages.Count > 0);
            }).ToList();

            _catalogCache = catalog;
            return catalog;
        }
    }

    /// <inheritdoc />
    public ModuleUsageView GetModuleUsage(string moduleIdLiteral)
    {
        if (string.IsNullOrWhiteSpace(moduleIdLiteral))
        {
            return new ModuleUsageView(0, [], []);
        }

        var instanceIds = new List<string>();
        foreach (var instance in _runtime.Content.Instances)
        {
            if (string.Equals(instance.Definition.Id.ToString(), moduleIdLiteral, StringComparison.Ordinal))
            {
                instanceIds.Add(instance.InstanceId);
            }
        }

        // 依赖反查只看**已加载**的定义：没加载的包没有"谁依赖我"可言。
        var dependents = new List<string>();
        foreach (var definition in _registry.Definitions)
        {
            foreach (var dependency in definition.DependsOn)
            {
                if (string.Equals(dependency, moduleIdLiteral, StringComparison.Ordinal))
                {
                    dependents.Add(definition.Id.ToString());
                    break;
                }
            }
        }

        instanceIds.Sort(StringComparer.Ordinal);
        dependents.Sort(StringComparer.Ordinal);
        return new ModuleUsageView(instanceIds.Count, instanceIds, dependents);
    }

    /// <summary>
    /// 一个模块**声明端口**承载的数据类型标识（去重、按序）：清单预览图块的外圈据此着色。
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    ///   <item><b>只取声明</b>（`PortSpecs`，来自视图 XAML），不读运行期实例：清单回答的是
    ///     "这个模块是干什么的"，与"当前现场装入了哪些实例"无关；读实例会让同一模块的行
    ///     随现场变化而变色，且每帧查询要枚举实例（清单按刷新节拍取）。</item>
    ///   <item><b>零口模块返回空</b>（`HexStringConverter` / `ImageFrame`）：界面据空值显示中性外圈，
    ///     不把它当成"某种类型"。</item>
    ///   <item>用 C# `DeclarePort` 的旧模块同样为空 —— 那是兼容路径，不从已注册实例反推类型。</item>
    /// </list>
    /// </remarks>
    /// <param name="definition">模块定义。</param>
    /// <returns>类型标识（去重、`Ordinal` 序）；没有端口时为 <see langword="null"/>。</returns>
    private static List<string>? DescribeTypeKeys(ModuleDefinition definition)
    {
        if (definition.PortSpecs.Count == 0)
        {
            return null;
        }

        var keys = new List<string>(definition.PortSpecs.Count);
        foreach (var spec in definition.PortSpecs)
        {
            if (string.IsNullOrWhiteSpace(spec.TypeId))
            {
                continue;
            }

            var seen = false;
            foreach (var key in keys)
            {
                if (string.Equals(key, spec.TypeId, StringComparison.Ordinal))
                {
                    seen = true;
                    break;
                }
            }

            if (!seen)
            {
                keys.Add(spec.TypeId);
            }
        }

        if (keys.Count == 0)
        {
            return null;
        }

        keys.Sort(StringComparer.Ordinal);
        return keys;
    }
    /// <summary>模块标识字面量 → 已加载的定义（未知 / 非法 ⇒ <see langword="null"/>，不抛）。</summary>
    /// <param name="moduleIdLiteral">模块标识字面量。</param>
    private ModuleDefinition? ResolveDefinition(string moduleIdLiteral) =>
        !string.IsNullOrWhiteSpace(moduleIdLiteral)
        && ModuleId.TryParse(moduleIdLiteral, out var id)
        && _registry.TryResolve(id, out var definition)
            ? definition
            : null;

    /// <summary>
    /// 模块包的来源信息（**NeedsRestart 在扫描时算一次并缓存**）：
    /// 该判定要访问文件系统，若每次查询都现算，界面每帧刷新就会变成每秒数百次目录枚举。
    /// </summary>
    private sealed record ModulePackageOrigin(string Root, string PackageDirectory, bool NeedsRestart, bool IsExternal);

    /// <inheritdoc />
    public ApplicationSettings GetSettings() => _settings.Current.Clone();

    /// <inheritdoc />
    public StorageLocationsView GetStorageLocations() => new(
        StoragePaths.AppRoot,
        StoragePaths.ModulesRoot,
        StoragePaths.CompositesRoot,
        StoragePaths.SettingsFile,
        StoragePaths.WorkspaceRoot,
        StoragePaths.LogsRoot,
        StoragePaths.SeedsRoot);

    /// <inheritdoc />
    public IReadOnlyList<CompositeFileView> GetCompositeFiles() =>
        [.. CompositeFileStore.Scan(StoragePaths.CompositesRoot).Select(file =>
        {
            try
            {
                var inspection = _composites.Inspect(file.Path);
                return file with
                {
                    ModuleCount = inspection.ModuleCount,
                    MissingModules = inspection.MissingModules,
                    ReadError = inspection.Error,
                };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return file with { ReadError = CoreText.Get("core.services.composite.readFailed", ex.Message) };
            }
        })];

    /// <inheritdoc />
    /// <remarks>
    /// **深浅口径只有一处**：路径自身是单个包时按包回答，否则交给批量扫描器
    /// （<see cref="FolderImportScanner.MaxDepth"/>）—— 分类、冲突查询与执行因此读同一份结论。
    /// 分类若自定一套更浅的规则（例如只看一层、只认模块包），多层级文件夹会被判成
    /// <see cref="ImportPathKind.None"/>，而冲突查询按扫描器列得出包、执行又找不到它：三处各说一套。
    /// </remarks>
    public ImportPathKind ClassifyImportPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return ImportPathKind.None;
        }

        if (Directory.Exists(path))
        {
            if (File.Exists(Path.Combine(path, StoragePaths.CompositeDocumentFileName)))
            {
                return ImportPathKind.CompositePackage;
            }

            if (File.Exists(Path.Combine(path, ModuleManifestReader.FileName)))
            {
                return ImportPathKind.ModulePackage;
            }

            var scan = FolderImportScanner.Scan(path);
            return scan.ModuleDirectories.Count + scan.CompositeDirectories.Count > 0
                ? ImportPathKind.Folder
                : ImportPathKind.None;
        }

        return File.Exists(path)
            && string.Equals(Path.GetFileName(path), StoragePaths.CompositeDocumentFileName, StringComparison.OrdinalIgnoreCase)
                ? ImportPathKind.CompositePackage
                : ImportPathKind.None;
    }

    /// <inheritdoc />
    public IReadOnlyList<SubscriptionSourceView> GetSubscriptionSources()
    {
        var sources = new List<SubscriptionSourceView>();
        foreach (var set in _runtime.Subscriptions)
        {
            foreach (var buffer in set.Buffers)
            {
                sources.Add(new SubscriptionSourceView(
                    buffer.InstanceId,
                    buffer.DataSourceName,
                    buffer.Kind,
                    buffer.Form == Views.SubscriptionBufferForm.Ring,
                    buffer.Capacity,
                    buffer.SampleSizeInBytes,
                    buffer.ValueType,
                    buffer.Written,
                    buffer.Overwritten,
                    buffer.Dropped)
                {
                    // 解码器句柄随视图交给呈现层（框架只回调，不内建解码）
                    Decoder = buffer.Decoder,
                    DataType = buffer.DataType,
                });
            }
        }

        return sources;
    }

    /// <inheritdoc />
    /// <inheritdoc />
    public long GetAppearanceRevision(string instanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

        return _runtime.Content.TryGetInstance(instanceId, out var instance) && instance is not null
            ? instance.Context.AppearanceStore.Version
            : 0;
    }

    /// <inheritdoc />
    public IReadOnlyList<AppearanceView> GetAppearance(string instanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

        // 不存在 / 占位实例 ⇒ 空表（没设过外观就没有条目 —— "不设 = 全按主题"）
        return !_runtime.Content.TryGetInstance(instanceId, out var instance) || instance is null
            ? []
            : [.. instance.Context.AppearanceStore.Snapshot()
                .Select(e => new AppearanceView(
                    e.SourceName, e.Outline, e.Text, e.TextSize, e.Revision, e.ReadOnly,
                    e.OutlineRole, e.TextRole, e.Enabled))];
    }

    /// <inheritdoc />
    public IReadOnlyList<RoleView> GetRoles(string instanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

        if (!_runtime.Content.TryGetInstance(instanceId, out var instance) || instance is null)
        {
            return [];   // 不存在 / 占位实例 ⇒ 无角色（叠加层不画方块）
        }

        var networks = _runtime.Content.Networks.ToList();

        // **角色指标的唯一来源 = 绑定集合**（不是网络合计）：
        // 多源网络里每条绑定按源归属；多宿绑定的 `PayloadBytes` 按源累计（速率不会被宿数放大）。
        // 早先按 `NetworkKey` 建 `byNetwork` 再让每个角色读同一份合计 ⇒ 同一网络里
        // 每个源角色都显示网络总和（空闲源与发送源完全相同），部分兼容时还会把
        // 没投到本宿的源也算进来。现在按“该角色选定侧的口所承载的绑定”求和。
        var now = Stopwatch.GetTimestamp();
        var bindings = _runtime.Bindings.Bindings;
        var liveKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var binding in bindings)
        {
            _ = liveKeys.Add(ModuleRuntime.DescribeSourceKey(binding.Source, binding.Targets));
        }

        string PeerRoleKeyOf(string peerInstanceId, string peerPortName)
        {
            _ = _runtime.Content.TryGetInstance(peerInstanceId, out var peer);
            var key = RoleModel.RoleKeyOf(peer, peerPortName);
            return key.Length > 0 ? key : $"{peerInstanceId}/?";
        }

        var views = new List<RoleView>(instance.Roles.Count);

        foreach (var role in instance.Roles)
        {
            var inbound = role.Inputs.Count == 0
                ? (int?)null
                : RoleModel.PeersOf(instance, role.Inputs, networks, PeerRoleKeyOf).Count;

            var outbound = role.Outputs.Count == 0
                ? (int?)null
                : RoleModel.PeersOf(instance, role.Outputs, networks, PeerRoleKeyOf).Count;

            var key = RoleModel.RoleKey(instanceId, role.Id);
            var typeKey = role.TypeId;
            var declaration = instance.FindDataType(role.TypeId);

            // **角色自身的量**：产出侧优先（有输出口 ⇒ 看它发出去多少；纯汇分块 ⇒ 看它收进来多少）。
            // **不把入/出两侧相加**：那是多条不同通路的和，会被读成"这块功能的总吞吐"（口径不清、无意义）。
            // 同一绑定只计一次：一个绑定投到同一角色的两个口时，不按口重复放大（速率按源计）。
            var outputSide = role.Outputs.Count > 0;
            var metricPorts = new HashSet<string>(outputSide ? role.Outputs : role.Inputs, StringComparer.Ordinal);

            var rate = 0.0;
            long delivered = 0;
            long dropped = 0;

            foreach (var binding in bindings)
            {
                var touches = outputSide
                    ? string.Equals(binding.Source.InstanceId, instanceId, StringComparison.Ordinal)
                        && metricPorts.Contains(binding.Source.PortName)
                    : binding.Targets.Any(t =>
                        string.Equals(t.InstanceId, instanceId, StringComparison.Ordinal)
                        && metricPorts.Contains(t.PortName));

                if (!touches)
                {
                    continue;
                }

                var diagnostic = BuildDiagnostic(binding, now);

                // 角色方块显示的是**有效载荷字节速率**（逐单元读有效长度字段；未声明 ⇒ 静态尺寸），
                // 与网络标签/端口标记同一口径。
                rate += diagnostic.PayloadByteRate;
                delivered += diagnostic.Delivered;
                dropped += diagnostic.DropTransport;
            }

            views.Add(new RoleView(
                key,
                role.Id,
                role.DisplayName ?? string.Empty,
                typeKey,
                RoleModel.TypeTextOf(role, instance),
                role.Inputs,
                role.Outputs,
                inbound,
                outbound,
                declaration is null ? string.Empty : string.Join(" / ", declaration.SemanticTags),
                declaration?.Metering.NominalRateHz,
                rate,
                delivered,
                dropped));
        }

        // 与 `GetDiagnostics` / `GetPortMetrics` 同一份清理判据（本查询可能单独被界面调用）。
        PruneStaleRateMeters(liveKeys);

        return views;
    }

    /// <inheritdoc />
    public IReadOnlyList<RoleFlowView> GetRoleFlows(string instanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

        if (!_runtime.Content.TryGetInstance(instanceId, out var instance) || instance is null)
        {
            return [];
        }

        string RoleKeyOf(string otherInstanceId, string portName)
        {
            _ = _runtime.Content.TryGetInstance(otherInstanceId, out var other);
            return RoleModel.RoleKeyOf(other, portName);
        }

        var flows = RoleModel.FlowsOf(instance, _runtime.DescribePortLinks(), RoleKeyOf);

        return [.. flows
            .OrderBy(f => f.Key.Local, StringComparer.Ordinal)
            .ThenBy(f => f.Key.PeerInstance, StringComparer.Ordinal)
            .ThenBy(f => f.Key.PeerRole, StringComparer.Ordinal)
            .Select(f => new RoleFlowView(
                f.Key.Local,
                f.Key.LocalIsSend,
                f.Key.PeerInstance,
                f.Key.PeerRole,
                f.Value.Count,
                [.. f.Value.Networks.OrderBy(k => k, StringComparer.Ordinal)]))];
    }

    /// <inheritdoc />
    public IReadOnlyList<RoleOrderView> GetRoleOrder(string instanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

        if (!_runtime.Content.TryGetInstance(instanceId, out var instance) || instance is null)
        {
            return [];
        }

        return [.. instance.Flows.Select(f => new RoleOrderView(
            RoleModel.RoleKey(instanceId, f.FromRoleId),
            RoleModel.RoleKey(instanceId, f.ToRoleId),
            f.Label))];
    }

    /// <summary>取端口实例（连接枚举专用；调用前已确认该口存在）。</summary>
    private Hosting.Instances.PortInstance FindPortOrThrow(Composition.NetworkMember member) =>
        _runtime.Content.TryGetInstance(member.InstanceId, out var instance) && instance is not null
            ? instance.FindPort(member.PortName) ?? throw new InvalidOperationException(CoreText.Get("core.runtime.portMissing", member.InstanceId, member.PortName))
            : throw new InvalidOperationException(CoreText.Get("core.runtime.instanceMissing", member.InstanceId));

    /// <inheritdoc />
    public bool TryReadLatest(string instanceId, string dataSourceName, Span<byte> destination, out int length)
    {
        length = 0;
        return _runtime.TryGetSubscriptions(instanceId, out var set)
            && set is not null
            && set.TryGet(dataSourceName, out var buffer)
            && buffer is not null
            && buffer.TryReadLatest(destination, out length);
    }

    /// <inheritdoc />
    public int ReadSeries(string instanceId, string dataSourceName, Span<byte> destination, int maxSamples) =>
        _runtime.TryGetSubscriptions(instanceId, out var set) && set is not null
        && set.TryGet(dataSourceName, out var buffer) && buffer is not null
            ? buffer.ReadSeries(destination, maxSamples)
            : 0;

    /// <inheritdoc />
    public bool TryGetConfigurationSchema(string instanceId, out ConfigurationSchemaView? schema)
    {
        schema = null;

        if (!_runtime.Content.TryGetInstance(instanceId, out var instance) || instance is null)
        {
            // 占位实例：定义缺失 → 没有可编辑字段（配置片段原样保留在组合件里）
            if (_runtime.Content.TryGetPlaceholder(instanceId, out _))
            {
                schema = new ConfigurationSchemaView(instanceId, [], CoreText.Get("core.services.config.placeholderSchemaUnavailable"));
                return true;
            }

            return false;
        }

        var version = instance.Context.ConfigurationVersion;
        var language = CultureInfo.CurrentUICulture.Name;
        var snapshot = instance.Context.ConfigurationSnapshot;
        var choicesRevision = ChoicesRevisionOf(snapshot);

        lock (_schemaCacheGate)
        {
            if (_schemaCache.TryGetValue(instanceId, out var cached)
                && cached.Version == version
                && string.Equals(cached.Language, language, StringComparison.Ordinal)
                && cached.ChoicesRevision == choicesRevision)
            {
                schema = cached.Schema;
                return true;
            }

            schema = ConfigurationSchemaBuilder.Build(
                instanceId,
                snapshot,
                instance.Module.GetType().Assembly);

            _schemaCache[instanceId] = (version, language, choicesRevision, schema);
            return true;
        }
    }

    /// <inheritdoc />
    public bool TryGetValueDeclaration(string instanceId, string name, out ValueDeclaration? declaration)
    {
        declaration = null;

        return !string.IsNullOrWhiteSpace(name)
            && _runtime.Content.TryGetInstance(instanceId, out var instance)
            && instance is not null
            && (declaration = instance.Context.FindValueDeclaration(name)) is not null;
    }

    /// <inheritdoc />
    public bool TryGetValueValidity(string instanceId, string name, out ValueValidity validity)
    {
        validity = ValueValidity.Valid;

        return !string.IsNullOrWhiteSpace(name)
            && _runtime.Content.TryGetInstance(instanceId, out var instance)
            && instance is not null
            && instance.Context.TryGetValueValidity(name, out validity);
    }

    /// <summary>动态可选项的版本号（无动态字段时为 0）。</summary>
    private static long ChoicesRevisionOf(IReadOnlyDictionary<string, object> snapshot)
    {
        long revision = 0;

        foreach (var configuration in snapshot.Values)
        {
            if (configuration is not IConfigurationChoices choices)
            {
                continue;
            }

            try
            {
                revision = unchecked((revision * 31) + choices.GetChoicesRevision());
            }
            catch (Exception)
            {
                // 动态提供者不得打断 Schema 读取；拿不到版本就按不变处理。
            }
        }

        return revision;
    }

    /// <inheritdoc />
    public CommandResult UpdateConfigurationField(string instanceId, string fieldName, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);
        ArgumentNullException.ThrowIfNull(value);

        if (!_runtime.Content.TryGetInstance(instanceId, out var instance) || instance is null)
        {
            return CommandResult.Fail([CoreText.Get("core.services.instanceMissingOrPlaceholder", instanceId)]);
        }

        if (!ConfigurationSchemaBuilder.TryCreateUpdated(
                instance.Context.ConfigurationSnapshot,
                fieldName,
                value,
                out var updated,
                out var failure) || updated is null)
        {
            return CommandResult.Fail([failure ?? CoreText.Get("core.services.config.fieldWriteFailed")]);
        }

        // 走变更入口：一次 ChangeSet、只触发一次配置变更通知
        return Map(_runtime.Apply(ChangeSet.OfOne(new UpdateConfigurationsOperation(instanceId, [updated]))));
    }

    /// <inheritdoc />
    public bool TryGetConfigurationJson(string instanceId, out string? json)
    {
        json = null;

        if (!_runtime.Content.TryGetInstance(instanceId, out var instance) || instance is null)
        {
            return false;
        }

        var root = new JsonObject();
        foreach (var (typeName, value) in instance.Context.ConfigurationSnapshot)
        {
            if (JsonSerializer.SerializeToNode(value, value.GetType(), ConfigurationJson.Options) is { } node)
            {
                root[typeName] = node;
            }
        }

        json = root.ToJsonString(ConfigurationJson.Options);
        return true;
    }

    // ---------------------------------------------------------------- 内部

    private ModuleInstanceView ToView(Hosting.Instances.ModuleInstance instance)
    {
        var ports = new List<PortView>(instance.Ports.Count);
        foreach (var port in instance.Ports)
        {
            var connected = IsPortConnected(instance.InstanceId, port.Name);
            var stalled = IsPortStalled(instance.InstanceId, port.Name);
            // **端口几何**：用户拖动覆盖 > 模块代码声明的默认位置（没有惯例回退）。
            // `recorded` 区分"工作区里有这个口的记录"与"从没动过"（后者才用声明的 offset）。
            var recorded = _runtime.Content.Layout.TryGetPort(instance.InstanceId, port.Name, out var stored);
            var geometry = Composition.PortGeometryResolution.Resolve(
                port.Declaration, stored, recorded);
            ports.Add(new PortView(
                port.Name,
                port.Direction.ToString(),
                port.Declaration.Shape.SizeInBytes,
                connected,
                stalled,
                geometry.Offset,
                // 【G5 · C5-7】**有效「固定」态**：用户设置过（三态里的具体值）优先；
                // 没设置过 ⇒ 看模块声明（默认固定）。
                Composition.PortGeometryResolution.ResolveAnchorFixed(
                    geometry.IsAnchorFixed,
                    port.Declaration.AnchorDraggable),
                geometry.Label,
                port.Declaration.Shape.Describe())
            {
                // 【G5 · C5-7】**有效挂载边**：用户拖动覆盖 > 包内声明（没有惯例回退）；
                // 已在上面一次解析完，这里直接用。
                Edge = geometry.Edge,
                // **类型身份**（色板键）：已声明 ⇒ 类型标识；未声明 ⇒ 结构描述。
                // 与角色键**同一来源**（`DescribePortTypeKey`）⇒ 端口标记的窄色条与角色方块填充色永远一致。
                TypeKey = _runtime.DescribePortTypeKey(instance.InstanceId, port),
            });
        }

        return new ModuleInstanceView(
            instance.InstanceId,
            instance.Definition.Id.ToString(),
            instance.Definition.DisplayName,
            instance.State.ToString(),
            instance.ViewType is not null,
            ports,
            IsPlaceholder: false,
            instance.ViewType,
            new ModuleWindowView(
                instance.Definition.WindowWidth,
                instance.Definition.WindowHeight,
                instance.Definition.MinWidth,
                instance.Definition.MinHeight),
            WallpaperRevision: _runtime.GetAssetRevision(instance.InstanceId, ModuleInstanceAssetKind.Wallpaper));
    }

    /// <summary>占位实例视图（模块定义缺失/版本不兼容）：无活动、无口，只有 ID 与声明归属。</summary>
    private static ModuleInstanceView ToView(PlaceholderInstance placeholder) =>
        new(placeholder.InstanceId,
            placeholder.ModuleIdLiteral,
            placeholder.ModuleIdLiteral,
            RuntimeStateNames.Placeholder,
            HasView: false,
            Ports: [],
            IsPlaceholder: true);

    /// <summary>
    /// 口是否**已加入网络**（**唯一来源** = 网络成员关系）。
    /// </summary>
    /// <remarks>
    /// **为什么不用绑定**：停流网络（全部源未锚定）**不建立绑定**，但它在**声明上仍然是「连着」的**
    /// —— 界面需要看到「声明上连给谁」。用绑定判会出现「停流 ⇒ 显示未连」，与 UI
    /// （按 `GetNetworks()` 判定）**两处口径不一致**；**所有数据指标必须来源唯一**
    /// ⇒ 统一到**网络成员关系**这一处。
    /// </remarks>
    /// <param name="instanceId">实例 ID。</param>
    /// <param name="portName">口名。</param>
    private bool IsPortConnected(string instanceId, string portName) =>
        FindPortNetwork(instanceId, portName) is not null;

    /// <summary>口是否**停流**（唯一来源 = 所在网络的 <c>Network.IsStalled</c>，其本身是 `Sources.Count == 0` 的派生量）。</summary>
    /// <param name="instanceId">实例 ID。</param>
    /// <param name="portName">口名。</param>
    private bool IsPortStalled(string instanceId, string portName) =>
        FindPortNetwork(instanceId, portName)?.IsStalled ?? false;

    /// <summary>取口所在的网络（**声明成员关系**，含停流网络）；未入网 ⇒ <see langword="null"/>。</summary>
    /// <remarks>
    /// 一个口在**合法**情形下只属于一条网络（同名标签唯一 / 对齐建网唯一），但多源网络的宿成员可同时出现在
    /// 多条网络里 ⇒ 命中多条时取**第一条命中**（呈现口径与 `ModuleWindowsViewModel` 的标记刷新一致）。
    /// </remarks>
    /// <param name="instanceId">实例 ID。</param>
    /// <param name="portName">口名。</param>
    private Composition.Network? FindPortNetwork(string instanceId, string portName)
    {
        foreach (var network in _runtime.Content.Networks)
        {
            foreach (var member in network.Members)
            {
                if (string.Equals(member.InstanceId, instanceId, StringComparison.Ordinal)
                    && string.Equals(member.PortName, portName, StringComparison.Ordinal))
                {
                    return network;
                }
            }
        }

        return null;
    }

    private static CommandResult Map(ChangeSetResult result) =>
        result.Applied ? CommandResult.Ok(result.Notices) : CommandResult.Fail(result.Failures);
}
