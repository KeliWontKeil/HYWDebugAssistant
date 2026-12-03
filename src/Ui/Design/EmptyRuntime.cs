using HYWDebugAssistant.Core.Api;
using HYWDebugAssistant.Sdk.Ports;
using HYWDebugAssistant.Sdk.Views;

namespace HYWDebugAssistant.Ui.Design;

/// <summary>
/// **设计时替身运行时**（XAML 预览器与视图层单元测试用）：查询返回**样例数据**、命令返回成功且**无副作用**。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>它不是产品实现——只用于让 XAML 预览器与视图层测试能构造视图模型（UI 只依赖 <c>Core.Api</c>，
///     因此可以在此提供一个最小替身，而不必拉起整个框架）；</item>
///   <item>**【用户第九轮反馈】返回样例数据而非空集合**：否则设计器里列表全是空的，
///     "改样式看不出效果" → 无法直接在 XAML 里调 UI。</item>
/// </list>
/// </remarks>
public sealed class EmptyRuntime : IRuntimeQuery, IRuntimeCommand
{
    /// <summary>单例。</summary>
    public static readonly EmptyRuntime Instance = new();

    /// <summary>设计时样例的**网络身份键 / 逐源诊断键**（单源单宿 ⇒ 二者字面相同）。</summary>
    private const string DiagnosticKey = "sender-1.out→monitor-1.in";

    // ---------------------------------------------------------------- 查询面（样例数据）

    /// <inheritdoc />
    public IReadOnlyList<ModuleInstanceView> GetInstances() =>
    [
        new("sender-1", "hyw/text-sender", "文本发送器", "Active", true,
            [new PortView("out", "Send", 12, true, false, 0.6, false, "bus1", "{ len:u16, data:bytes[1472] }")]),
        new("monitor-1", "hyw/data-monitor", "数据显示器", "Active", true,
            [new PortView("in", "Receive", 12, true, false, 0.4, false, "bus1", "{ len:u16, data:bytes[1472] }")]),
        new("sender-2", "hyw/text-sender", "旧发送器", "Active", true, []),
        new("monitor-2", "hyw/data-monitor", "旧数据显示器", "Active", true, []),
    ];

    /// <inheritdoc />
    public bool TryGetInstance(string instanceId, out ModuleInstanceView? view)
    {
        view = GetInstances().FirstOrDefault(i => string.Equals(i.InstanceId, instanceId, StringComparison.Ordinal));
        return view is not null;
    }

    /// <inheritdoc />
    public IReadOnlyList<NetworkView> GetNetworks() =>
    [
        new("bus1", IsAnonymous: false, IsStalled: false,
            "sender-1.out", ["monitor-1.in"])
        {
            // 身份键与**逐源诊断**一致（`源 → 宿子集`）：单源单宿时两者字面相同 ——
            // 设计时样例必须自带真实键，否则依赖它的界面（拓扑/标记）在设计器里会读到 0
            Key = DiagnosticKey,
            Sources = ["sender-1.out"],
        },
        new("bus2", IsAnonymous: false, IsStalled: true,
            "sender-2.out", [])
        {
            Key = "sender-2.out→monitor-2.in",
            Sources = ["sender-2.out"],
            UnresolvedSources = ["sender-2.out"],
            UnresolvedMembers = ["monitor-2.in"],
        },
    ];

    /// <inheritdoc />
    public IReadOnlyList<BindingDiagnosticView> GetDiagnostics() =>
    [
        new("bus1", Delivered: 1234, Dropped: 2, LastDataTime: DateTimeOffset.Now)
        {
            Key = DiagnosticKey,
            NetworkKey = DiagnosticKey,
            DropQueueFull = 2,
            DropTransport = 2,
            Published = 1234,
            UnitRateHz = 120,
            BusByteRate = 1234,
        },
    ];

    /// <inheritdoc />
    public PortMetricsView GetPortMetrics(string instanceId, string portName)
    {
        // 设计时样例：两个口同在 bus1 上 ⇒ **两侧读到同一组数**（"统一口径"即同一条线两侧同数）
        var literal = $"{instanceId}.{portName}";

        return literal is "sender-1.out" or "monitor-1.in"
            ? new PortMetricsView(Delivered: 1234, Dropped: 2, BytesPerSecond: 1234)
            {
                DropQueueFull = 2,
                BytesDelivered = 1234L * 12,

                // 界面显示的是**有效载荷**口径（速率只要有效数据）⇒ 设计时也要给有效值，
                // 否则设计器里看到的是"搬迁有数、有效为零"的假象。
                PayloadBytesDelivered = 1234L * 6,
                PayloadBytesPerSecond = 7404,
                UnitRateHz = 120,
                LastDataTime = DateTimeOffset.Now,
                NetworkKeys = [DiagnosticKey],
            }
            : new PortMetricsView(0, 0, 0);
    }

    /// <inheritdoc />
    public IReadOnlyList<PortQueueDepthView> GetQueueDepths() =>
    [
        new("monitor-1", "in", Depth: 0, Capacity: 1024, Enqueued: 1234, Dropped: 2),
    ];

    /// <inheritdoc />
    public PortFlowState GetPortFlowState(string instanceId, string portName) => PortFlowState.None;

    /// <inheritdoc />
    public IReadOnlyList<AppearanceView> GetAppearance(string instanceId) =>
        // 设计时样例：给某一格一个"被模块标了色"的样本（设计时也能看见这个能力）。
        // 真跑起来时模块给的是**角色词**（见 `ViewInkRoles`），走的不是这条绝对值。
        instanceId switch
        {
            // 绝对色：设计期预览的一份固定样例值 —— 它要演示的是"模块能标一个具体的色"，与主题配色表无关。
            "inputs-1" => [new("input", Outline: 0xFFD32F2F, Text: null)],
            _ => [],
        };

    /// <inheritdoc />
    public IReadOnlyList<RoleView> GetRoles(string instanceId) => instanceId switch
    {
        // 设计时样例：发送器 = 一个纯源功能块；显示器 = 一个纯汇功能块（`m/n` 用 `--` 表示"没有那一侧"）。
        // 速率/投递/丢弃 = **角色维度**的聚合值（UI 只格式化）。
        "sender-1" => [new("sender-1/text-send", "text-send", "文本发送", "RawBytes",
            "{ len:u16, data:bytes[1472] }", [], ["out"], null, 1, "文本按 UTF-8 编码，len = 字节数", null,
            PayloadRateBytesPerSecond: 7404, Delivered: 1234, Dropped: 2)],
        "monitor-1" => [new("monitor-1/monitor", "monitor", "显示", "RawBytes",
            "{ len:u16, data:bytes[1472] }", ["in"], [], 1, null, "把收到的字节显示出来", null,
            PayloadRateBytesPerSecond: 7404, Delivered: 1234, Dropped: 2)],
        _ => [],
    };

    /// <inheritdoc />
    public IReadOnlyList<RoleFlowView> GetRoleFlows(string instanceId) => instanceId switch
    {
        "sender-1" => [new("sender-1/text-send", true, "monitor-1", "monitor-1/monitor", 1, ["bus1"])],
        "monitor-1" => [new("monitor-1/monitor", false, "sender-1", "sender-1/text-send", 1, ["bus1"])],
        _ => [],
    };

    /// <inheritdoc />
    public IReadOnlyList<RoleOrderView> GetRoleOrder(string instanceId) => [];

    /// <inheritdoc />
    public IReadOnlyList<IssueView> GetIssues(int maxCount) =>
    [
        new(1, "module:sender-1", "ModuleError", "Warning", "发送值无法解析为数值：\"abc\"", DateTimeOffset.Now.AddSeconds(-1), "Module"),
        new(2, "module:monitor-1", "ConfigurationError", "Error", "保存路径为空：请先选择一个可写目录", DateTimeOffset.Now.AddSeconds(-12), "Framework"),
        new(3, "network:bus1", "CommunicationError", "Warning", "网络停流：全部源成员未锚定", DateTimeOffset.Now.AddSeconds(-30), "Framework"),
        new(4, "package:D:/my-modules/sample", "CompositionError", "Info", "模块包在本次启动后重新构建 —— 重启应用才生效", DateTimeOffset.Now.AddSeconds(-65), "Framework"),
    ];

    /// <inheritdoc />
    public IssueSummaryView GetIssueSummary() =>
        new(Total: 4, Error: 1, Warning: 2, Info: 1);

    /// <inheritdoc />
    /// <remarks>
    /// 设计期样例**覆盖清单预览图块的四种外圈**：单类型（两类发送器/显示器）、
    /// 双类型转换器（一色一半）、零端口模块（中性外圈）。设计器里就能看到分色效果，
    /// 不必等运行时装包。
    /// </remarks>
    public IReadOnlyList<ModuleCatalogEntryView> GetModuleCatalog() =>
    [
        new("hyw/text-sender", "文本发送器", "发送一串文本；单次点击 + 连续发送（开关 + 间隔）", "Network", "modules/text-sender", false, ["text", "sender"], TypeKeys: ["RawBytes"], HasTutorial: true),
        new("hyw/hex-sender", "HEX 发送器", "把一串十六进制文本解析成字节发出去", "Network", "modules/hex-sender", false, ["hex", "sender"], TypeKeys: ["RawBytes"]),
        new("hyw/data-monitor", "数据显示器", "把收到的字节显示出来（文本 / 十六进制）；可暂停、换行、加时间戳、清空、保存 .txt", "None", "modules/data-monitor", false, ["monitor", "display"], TypeKeys: ["RawBytes"]),
        new("hyw/raw-to-waveform", "原始波形转换器", "把字节流整形成波形帧（两种类型：入口字节、出口波形）", "Network", "modules/raw-to-waveform", false, ["converter", "waveform", "protocol"], TypeKeys: ["RawBytes", "WaveformFrame"]),
        new("hyw/hex-string-converter", "HEX ↔ 字符串转换器", "十六进制与字符串互转的离线小工具（无端口）", "None", "modules/hex-string-converter", false, ["hex", "tool"]),
        // 一条**外部**包：设计器里要能同时看到"删除按钮可用/不可用"两态。
        new("author/external-sample", "外部示例模块", "从外部包目录导入的模块（来源标注与内置不同）", "None", "modules/external/external-sample", false, ["other"], IsExternal: true),
    ];

    /// <inheritdoc />
    public ModuleUsageView GetModuleUsage(string moduleIdLiteral) => new(0, [], []);

    /// <inheritdoc />
    public StorageLocationsView GetStorageLocations() => new(
        AppContext.BaseDirectory,
        Path.Combine(AppContext.BaseDirectory, "modules"),
        Path.Combine(AppContext.BaseDirectory, "composites"),
        SettingsFile: string.Empty,   // 设计时只展示目录；文件路径由真实路径解析器给出
        WorkspaceRoot: Path.Combine(AppContext.BaseDirectory, "workspace"),
        Path.Combine(AppContext.BaseDirectory, "logs"),
        SeedsRoot: Path.Combine(AppContext.BaseDirectory, "resources", "seeds"));

    /// <inheritdoc />
    public IReadOnlyList<CompositeFileView> GetCompositeFiles() => [];

    /// <inheritdoc />
    public ImportPathKind ClassifyImportPath(string path) => ImportPathKind.None;

    /// <inheritdoc />
    public IReadOnlyList<ImportConflictView> GetImportConflicts(
        string sourcePath,
        ImportScope scope = ImportScope.All) => [];

    public IReadOnlyList<ModuleSourceView> GetModuleSources() =>
    [
        new(Path.Combine(AppContext.BaseDirectory, "modules"), Exists: true, PackagesFound: 4, SkippedDirectories: 0, FailedPackages: 0, Messages: []),
    ];

    /// <inheritdoc />
    public IReadOnlyList<ConnectionCandidateView> PreviewConnections(IReadOnlyList<ModuleLayoutView>? provisionalLayouts = null) => [];

    /// <inheritdoc />
    public IReadOnlyList<PortContractConflictView> GetPortContractConflicts() => [];

    /// <inheritdoc />
    public ApplicationSettings GetSettings() => new()
    {
        Hotkeys = new Dictionary<string, string>(StringComparer.Ordinal),
        // 设计预览：给外观页一张“自定义主题”卡（真实运行默认仍是跟随系统）
        Appearance = new AppearanceSettings
        {
            ThemeSelection = "custom-preview",
        },
    };

    /// <inheritdoc />
    /// <remarks>
    /// 设计时样例：**标题 / 数量与旧"内联方案"样例一致**（一张自定义主题卡）——
    /// 数据形状从"设置里内联"变成"主题文件夹"不改变外观页的观感。
    /// </remarks>
    public IReadOnlyList<ThemeFileView> GetThemeFiles() =>
    [
        new(
            "custom-preview",
            "示例方案",
            ThemeBaseKind.Dark,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                // 绝对色：设计时样例（仅用于 XAML 预览器展示“自定义方案”卡，不是运行时主题值）
                ["AccentPrimary"] = "#7C3AED",
                ["DirectionSend"] = "#F59E0B",
            },
            null,
            0.55,
            0.70),
    ];

    /// <inheritdoc />
    public bool TryGetThemeWallpaper(string themeId, out byte[]? png)
    {
        png = null;
        return false;
    }

    /// <inheritdoc />
    /// <remarks>
    /// 设计时样例：一条三页的"思索"教程，给**有教程的模块行**演示入口与阅读窗的样子。
    /// 图片恒失败（设计器不该依赖包内文件），因此样例页都是有字无图的那一种形态。
    /// </remarks>
    public ModuleTutorialView? GetModuleTutorial(string moduleIdLiteral) =>
        moduleIdLiteral == "hyw/text-sender"
            ? new ModuleTutorialView(
                moduleIdLiteral,
                "文本发送器",
                [
                    new(0, "它做什么", "把一串文本编码成字节，从发送口送出去。", HasImage: false),
                    new(1, "窗口里有什么", "打开开关、发送按钮、计数与最近一次发送的内容。", HasImage: false),
                    new(2, "基础特性", "可单次发送，也可按固定间隔连续发送。", HasImage: false),
                ])
            : null;

    /// <inheritdoc />
    public bool TryGetModuleTutorialImage(string moduleIdLiteral, int pageIndex, out byte[]? image)
    {
        image = null;
        return false;
    }

    /// <inheritdoc />
    public ModuleWallpaperView? GetModuleWallpaper(string instanceId) => null;

    /// <inheritdoc />
    public ModuleViewImageAssetView? GetModuleViewImage(string instanceId) => null;

    /// <inheritdoc />
    public long GetModuleViewImageRevision(string instanceId) => 0;

    /// <inheritdoc />
    public WorkspacePlacementView? GetWorkspacePlacement() => null;

    /// <inheritdoc />
    /// <remarks>设计时/空现场：没有模块，也就没有"连接对齐"可言（恒 null = 不吸附、不高亮）。</remarks>
    public AnchorDockHintView? SuggestAnchorDock(
        string instanceId,
        string portName,
        HYWDebugAssistant.Sdk.Ports.PortEdge edge,
        double offset) => null;

    /// <inheritdoc />
    public IReadOnlyList<ModuleLayoutView> GetLayout() => [];

    /// <inheritdoc />
    public IReadOnlyList<SubscriptionSourceView> GetSubscriptionSources() => [];

    /// <inheritdoc />
    public bool TryReadLatest(string instanceId, string dataSourceName, Span<byte> destination, out int length)
    {
        length = 0;
        return false;
    }

    /// <inheritdoc />
    public int ReadSeries(string instanceId, string dataSourceName, Span<byte> destination, int maxSamples) => 0;

    /// <inheritdoc />
    public bool TryGetConfigurationJson(string instanceId, out string? json)
    {
        json = null;
        return false;
    }

    /// <inheritdoc />
    public bool TryGetConfigurationSchema(string instanceId, out ConfigurationSchemaView? schema)
    {
        schema = null;
        return false;
    }

    /// <inheritdoc />
    public CommandResult UpdateConfigurationField(string instanceId, string fieldName, string value) => CommandResult.Ok();

    // ---------------------------------------------------------------- 命令面

    /// <inheritdoc />
    public CommandResult InstallModulePackage(string packageDirectory) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult ImportModuleDirectory(
        string sourceDirectory,
        IReadOnlyDictionary<string, ImportConflictChoice>? conflicts = null) => CommandResult.Ok();

    /// <inheritdoc />
    public FolderImportResult ImportFolder(
        string sourceDirectory,
        IReadOnlyDictionary<string, ImportConflictChoice>? conflicts = null) => new(0, 0, [], []);

    /// <inheritdoc />
    public CommandResult RescanModuleSources() => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult DeleteModulePackage(string moduleIdLiteral) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult AddModule(string instanceId, string moduleIdLiteral) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult RemoveModule(string instanceId) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult SetModuleEnabled(string instanceId, bool enabled) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult UpdateConfiguration(string instanceId, object configuration) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult UpdateSettings(ApplicationSettings settings) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult SaveTheme(ThemeSaveRequest request) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult DeleteTheme(string themeId) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult SetModuleWallpaper(string instanceId, byte[]? png) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult SetModuleViewImage(string instanceId, byte[]? bytes, ViewImageCrop crop) =>
        CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult SetWorkspaceExitBehavior(string behavior) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult RemoveIssues(IReadOnlyCollection<long> sequences) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult MarkIssuesRead(IReadOnlyCollection<long> sequences, bool read) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult MarkAllIssuesRead() => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult ClearIssues() => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult UpdateModuleLayout(ModuleLayoutView layout) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult UpdateModuleLayouts(IReadOnlyList<ModuleLayoutView> layouts) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult UpdatePortGeometry(string instanceId, PortGeometryView geometry) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult UpdatePortNetwork(string instanceId, string portName, string? networkName) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult SendCommand(string instanceId, string commandName) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult SubmitInput(string instanceId, string source, string text) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult ResetModuleConfiguration(string instanceId) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult SaveComposite(string filePath, string? name = null, IReadOnlyList<string>? instanceIds = null) =>
        CommandResult.Ok();

    /// <inheritdoc />
    public CompositeImportResult ImportComposite(
        string sourcePath,
        IReadOnlyDictionary<string, ImportConflictChoice>? conflicts = null) =>
        new(false, null, [], ["设计时不可导入"]);

    /// <inheritdoc />
    public CommandResult DeleteCompositeFile(string filePath) => CommandResult.Ok();

    /// <inheritdoc />
    public CompositeRenameResult RenameCompositeFile(string filePath, string newName) =>
        new(false, null, ["设计时不可重命名"]);

    /// <inheritdoc />
    public CommandResult SetCompositeCover(string filePath, string imagePath) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult SetCompositeCoverPng(string filePath, byte[] png) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult LoadComposite(string filePath) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult SaveWorkspace(WorkspacePlacementView placement) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult SaveRestartSnapshot() => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult DeleteRestartSnapshot() => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult ResolvePlaceholder(string instanceId, string moduleIdLiteral) => CommandResult.Ok();

    /// <inheritdoc />
    public CommandResult UpdateConfigurationJson(string instanceId, string json) => CommandResult.Ok();
}
