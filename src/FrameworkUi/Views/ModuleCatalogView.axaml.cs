using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using HYWDebugAssistant.Core.Api;
using HYWDebugAssistant.FrameworkUi.ViewModels;
using HYWDebugAssistant.Sdk.Text;
using HYWDebugAssistant.Ui.Controls;
using HYWDebugAssistant.Ui.Input;

namespace HYWDebugAssistant.FrameworkUi.Views;

/// <summary>模块清单弹窗视图的代码后置：**外部模块目录导入** + **双击列表项直接加入现场** + **悬停"思索"手势**。</summary>
/// <remarks>
/// **悬停与按住的唯一事实源**：哪一行被指向，只由"指针在列表上移动到了哪一行的可视子树里"推导，
/// 不缓存容器、不在模板里挂事件、不留"上一次是谁"的判定分支。
/// 一切退出路径都汇入 <see cref="ResetToIdle"/>，它把四个字段一次清干净 —— 这是本视图
/// **唯一**的清理入口（而不是散落在五个方法里各清一半）。
/// </remarks>
public partial class ModuleCatalogView : UserControl
{
    /// <summary>指针进入一行后到显示悬停卡的延时（给"扫过列表"留出余量）。</summary>
    private static readonly TimeSpan HintDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>思索引号键（按住它开始思索）。</summary>
    private const Key PonderKey = Key.W;

    /// <summary>悬停卡与所属行的间距（DIP）。</summary>
    private const double HintGap = 4;

    private readonly PonderGesture _gesture = new();

    /// <summary>当前指针所在的行（<see langword="null"/> = 没有悬停）。</summary>
    private ModuleCatalogListItem? _hovered;

    /// <summary>延时显示悬停卡的句柄（换行 / 退出 / 复位时取消）。</summary>
    private IDisposable? _hintDelay;

    /// <summary>按住期间挂在帧时钟上的回调；非 <see langword="null"/> 即表示已订阅。</summary>
    private Action? _holdTick;

    /// <summary>思索引号键当前是否被物理按住（用来吃掉系统自动重复的按键）。</summary>
    /// <remarks>
    /// 光看 <see cref="PonderGesture.IsHolding"/> 不够：触发完成时状态机已被取消，而用户的手**还按着**，
    /// 系统随后送来的自动重复按键会被当成"新的一次按下"，于是一直按住会反复重开阅读窗。
    /// 这个标记只由真实的按下 / 抬起改写。
    /// </remarks>
    private bool _ponderKeyHeld;

    /// <summary>当前挂钩的视图模型（换数据上下文时用它摘事件）。</summary>
    private ModuleCatalogViewModel? _catalog;

    private ListBox? _list;
    private Canvas? _hintLayer;
    private PonderHintCard? _hintCard;

    private TopLevel? _host;
    private Window? _hostWindow;
    private PonderWindow? _ponderWindow;

    /// <summary>创建视图。</summary>
    public ModuleCatalogView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Hook();

        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        // 控制解析放在挂树之后：`FindControl` 走名字域，构造期名字域尚未填完时可能拿不到。
        _hintLayer = this.FindControl<Canvas>("HintLayer");
        _hintCard = this.FindControl<PonderHintCard>("HintCard");

        // **指针订阅都在列表这一层**：`PointerMoved` 是  Tunnel|Bubble（列表能收到子元素的移动），
        // 而 `PointerEntered` / `PointerExited` 是 **Direct** —— 但这里订阅的正是事件元素自己，
        // 所以它们是有效订阅；从祖先去订阅 Direct 事件才是死订阅。
        if (this.FindControl<ListBox>("CatalogList") is { } list)
        {
            _list = list;
            list.AddHandler(InputElement.PointerMovedEvent, OnListPointerMoved, RoutingStrategies.Bubble, handledEventsToo: true);
            list.PointerEntered += OnListPointerEntered;
            list.PointerExited += OnListPointerExited;
        }

        _host = TopLevel.GetTopLevel(this);
        _hostWindow = _host as Window;

        if (_host is null)
        {
            return;
        }

        // 隧道阶段挂：焦点在搜索框里也要能开始按住（打字时由 `TextEntryFocus` 让路）。
        _host.AddHandler(InputElement.KeyDownEvent, OnHostKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        _host.AddHandler(InputElement.KeyUpEvent, OnHostKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);

        if (_hostWindow is not null)
        {
            _hostWindow.Deactivated += OnHostDeactivated;
        }
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => Release();

    /// <summary>摘掉一切外部订阅（视图离开树 / 换数据上下文时都必须走这里）。</summary>
    private void Release()
    {
        // 视图要离开树了，抬起事件不会再送到这里 ⇒ 顺手清掉"键还按着"。
        _ponderKeyHeld = false;
        ResetToIdle();

        if (_list is { } list)
        {
            list.RemoveHandler(InputElement.PointerMovedEvent, OnListPointerMoved);
            list.PointerEntered -= OnListPointerEntered;
            list.PointerExited -= OnListPointerExited;
            _list = null;
        }

        if (_host is not null)
        {
            _host.RemoveHandler(InputElement.KeyDownEvent, OnHostKeyDown);
            _host.RemoveHandler(InputElement.KeyUpEvent, OnHostKeyUp);
            _host = null;
        }

        if (_hostWindow is not null)
        {
            _hostWindow.Deactivated -= OnHostDeactivated;
            _hostWindow = null;
        }

        _ponderWindow?.Close();
        _ponderWindow = null;

        _hintLayer = null;
        _hintCard = null;
    }

    /// <summary>
    /// **双击列表项 = 直接加入现场**。
    /// </summary>
    /// <remarks>
    /// 只在**确实双击到某一项**时生效（双击空白处不动作、也不报"请先选择"）。
    /// 动作走视图模型上的同一条路径（<see cref="ModuleCatalogViewModel.AddSelected"/>），不复制业务逻辑。
    /// </remarks>
    private void OnCatalogDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual source
            || source.FindAncestorOfType<ListBoxItem>() is not { DataContext: ModuleCatalogListItem { Entry: not null } item })
        {
            return;
        }

        if (DataContext is ModuleCatalogViewModel catalog)
        {
            // 分类标题行没有 Entry，不能双击加入；模块行先对齐选择，再走同一条加入路径。
            catalog.SelectedCatalogItem = item;
            _ = catalog.AddSelected();
        }
    }

    private void Hook()
    {
        // 换数据上下文 = 换了一份列表：悬停指向的那一行与手势都跟着作废，
        // 否则会留下"卡还开着、但指向的是上一份列表里的行"。
        ResetToIdle();

        // 数据上下文可能被换掉（同一视图复用）：先摘掉旧的那一份，否则旧视图模型的
        // 事件会继续打到一个已经指向新现场的视图上。
        if (_catalog is not null)
        {
            _catalog.ImportModulesRequested -= OnPickImportDirectory;
            _catalog.Catalog.CollectionChanged -= OnCatalogCollectionChanged;
            _catalog = null;
        }

        if (DataContext is ModuleCatalogViewModel catalog)
        {
            _catalog = catalog;
            catalog.ImportModulesRequested += OnPickImportDirectory;
            catalog.Catalog.CollectionChanged += OnCatalogCollectionChanged;
        }
    }

    // ---------------------------------------------------------------- 悬停卡

    /// <summary>指针在列表上移动：指向的行变了才重新开始悬停。</summary>
    private void OnListPointerMoved(object? sender, PointerEventArgs e)
    {
        // 行没变 ⇒ 什么都不做。**"谁被指向"的判定与"开始悬停"的触发必须分开**：
        // 若在同一个条件下连"重新开始悬停"也一并跳过，那么一次没能正常收尾的悬停
        // 会让那一行永远不再重排延时（指针不动就再没有机会触发）。
        if (!TryRowAt(e.Source, out var item) || ReferenceEquals(_hovered, item))
        {
            return;
        }

        Activate(item);
    }

    /// <summary>指针进入列表（可能不带移动，例如从窗口外直接落到某一行上）。</summary>
    private void OnListPointerEntered(object? sender, PointerEventArgs e)
    {
        if (TryRowAt(e.Source, out var item) && !ReferenceEquals(_hovered, item))
        {
            Activate(item);
        }
    }

    /// <summary>指针离开列表：悬停与按住一起收掉。</summary>
    private void OnListPointerExited(object? sender, PointerEventArgs e) => ResetToIdle();

    /// <summary>开始指向某一行：复位旧状态，排一次"延时显示"。</summary>
    /// <remarks>
    /// 指针在同一行的子元素之间移动不属于"换了行"：行内的进入/离开由这一个入口统一吸收，
    /// 所以不需要额外去问"一帧之后指针还在不在那一行上"。
    /// </remarks>
    private void Activate(ModuleCatalogListItem item)
    {
        ResetToIdle();

        if (item.IsHeader)
        {
            // 分类标题行没有手势，也不该弹一张只写着分类名的卡：那只是噪声。
            return;
        }

        _hovered = item;

        // 没有教程的行也要能看描述：只为"要不要显示手势行"区分，不为"要不要显示卡"区分。
        _hintDelay = UiFrameClock.ScheduleOnce(HintDelay, ShowHint);
    }

    /// <summary>指针指向的行解析成列表项（标题行也算"有行"，但由调用方决定要不要理会）。</summary>
    private static bool TryRowAt(object? source, out ModuleCatalogListItem item)
    {
        item = null!;

        var found = source as ListBoxItem ?? (source as Visual)?.FindAncestorOfType<ListBoxItem>();
        if (found?.DataContext is not ModuleCatalogListItem row)
        {
            return false;
        }

        item = row;
        return true;
    }

    private void ShowHint()
    {
        _hintDelay = null;

        if (DataContext is not ModuleCatalogViewModel catalog
            || _hintLayer is not { } layer
            || _hintCard is not { } card
            || _hovered is not { } row
            || ContainerOf(row) is not { } container)
        {
            // 定位前提不成立就**按空闲处理**：不能把 _hovered 留在那里，
            // 否则下一次指针移动到同一行时会被当成"没换行"，延时再也不会重排。
            ResetToIdle();
            return;
        }

        card.Text = row.TooltipText;
        card.Hint = row.Entry?.HoldHint(catalog.IsPonderKeyAvailable) ?? string.Empty;
        card.Progress = 0;

        // 先量再摆：卡宽由文字决定（有上下限），落位必须以量出来的尺寸为准。
        var layerWidth = layer.Bounds.Width;
        var layerHeight = layer.Bounds.Height;
        if (layerWidth <= 0 || layerHeight <= 0)
        {
            ResetToIdle();
            return;
        }

        card.Measure(new Size(layerWidth, double.PositiveInfinity));
        var size = card.DesiredSize;

        if (container.TranslatePoint(default, layer) is not { } anchor)
        {
            ResetToIdle();
            return;
        }

        var left = Math.Clamp(anchor.X, 0, Math.Max(0, layerWidth - size.Width));
        var top = anchor.Y + container.Bounds.Height + HintGap;

        // 下方放不下就翻到行上方：宁可盖住上一行，也不要被页面裁掉一半。
        if (top + size.Height > layerHeight)
        {
            top = anchor.Y - size.Height - HintGap;
        }

        Canvas.SetLeft(card, left);
        Canvas.SetTop(card, Math.Clamp(top, 0, Math.Max(0, layerHeight - size.Height)));
        card.IsVisible = true;
    }

    /// <summary>取某一行当前的容器（虚拟化下容器会换，所以每次按需取，不缓存）。</summary>
    private ListBoxItem? ContainerOf(ModuleCatalogListItem item) =>
        _list?.ContainerFromItem(item) as ListBoxItem;

    /// <summary>
    /// **两级的复位**：先分清"这次要复位的是按住，还是整个悬停"。
    /// </summary>
    /// <remarks>
    /// 悬停只取决于**指针指向哪一行**，与按住发生了什么无关 —— 所以按住被取消（松手、到阈值完成）
    /// 只该把刻度归零，不该把卡收起来、更不该丢掉"指针还在这一行上"这个事实。
    /// 两者混成一处就会出现"松手后卡消失、必须把鼠标移开再指回来"的怪行为：
    /// 指针没动 ⇒ 不会再有移动事件 ⇒ 卡永远回不来。指针还停在这一行上，卡就该在。
    /// 反过来，指针真的离开 / 列表换了 / 视图卸载时，才需要连悬停一起清。
    /// </remarks>
    private void CancelHold()
    {
        _gesture.Cancel();
        UnsubscribeHold();

        if (_hintCard is { } card)
        {
            card.Progress = 0;
        }
    }

    /// <summary>
    /// **把整个悬停状态送回空闲**：按住 + 悬停行 + 卡片。
    /// </summary>
    /// <remarks>
    /// 只在"指针不再指向这一行"这一族情形下调用（离开列表、失焦、卸载、列表刷新、
    /// 换数据上下文、定位前提不成立）。按住被取消**不**走这里，见 <see cref="CancelHold"/>。
    /// </remarks>
    private void ResetToIdle()
    {
        _hintDelay?.Dispose();
        _hintDelay = null;

        CancelHold();

        if (_hintCard is { } card)
        {
            card.IsVisible = false;
        }

        _hovered = null;
    }

    /// <summary>
    /// **列表刷新时清掉悬停态**：容器被回收复用后不一定还发得出相应的指针事件，
    /// 不做这一步会留下"卡还开着、但它指向的那一行已经换成别的模块"。
    /// </summary>
    private void OnCatalogCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        ResetToIdle();

    // ---------------------------------------------------------------- 按住手势

    private void OnHostKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != PonderKey)
        {
            return;
        }

        // 系统自动重复送来的按键不是"新的一次按下"：吃掉它，别让它重开一次阅读窗。
        if (_ponderKeyHeld)
        {
            e.Handled = true;
            return;
        }

        _ponderKeyHeld = true;

        if (e.KeyModifiers != KeyModifiers.None
            || _gesture.IsHolding
            || DataContext is not ModuleCatalogViewModel catalog
            || _hovered?.Entry is not { HasTutorial: true } row)
        {
            return;
        }

        // 正在打字 / 该键已被绑成动作 ⇒ 这个手势不存在（提示行也不显示，见 `HoldHint`）。
        if (TextEntryFocus.Is(e.Source) || !catalog.IsPonderKeyAvailable)
        {
            return;
        }

        // 只对着**看得见**的卡攒进度：卡没出来就按下去，用户看不到任何反馈。
        if (_hintCard is not { IsVisible: true })
        {
            return;
        }

        _gesture.Begin(Stopwatch.GetTimestamp());
        SubscribeHold(catalog, row.ModuleId);
        e.Handled = true;
    }

    private void OnHostKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key != PonderKey)
        {
            return;
        }

        // **不管这一刻还在不在按住，都要记下"键已经抬起"**：
        // 触发完成时状态机已经被取消，若只按 `IsHolding` 来判断，这里会提前 return，
        // 于是"键仍算按着"的标记再也清不掉，下一次按 W 会被当成自动重复而忽略。
        _ponderKeyHeld = false;

        if (!_gesture.IsHolding)
        {
            return;
        }

        // 只撤按住，**不动悬停**：指针还停在那一行上，卡就该继续在。
        CancelHold();
        e.Handled = true;
    }

    private void OnHostDeactivated(object? sender, EventArgs e)
    {
        // 失焦之后可能再也收不到抬起事件 ⇒ "键还按着"这个标记必须在这里清掉，
        // 否则回到界面后第一次按 W 会被当成自动重复而忽略。
        _ponderKeyHeld = false;
        ResetToIdle();
    }

    /// <summary>订阅每帧推进进度（持有订阅句柄的唯一判据是 <see cref="_holdTick"/> 非空）。</summary>
    private void SubscribeHold(ModuleCatalogViewModel catalog, string moduleId)
    {
        if (_holdTick is not null)
        {
            return;
        }

        _holdTick = () => OnHoldTick(catalog, moduleId);
        UiFrameClock.Subscribe(_holdTick);
    }

    private void OnHoldTick(ModuleCatalogViewModel catalog, string moduleId)
    {
        if (!_gesture.IsHolding)
        {
            UnsubscribeHold();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (_hintCard is not { IsVisible: true })
        {
            // 卡被收起了：手势作废（不再对着一个看不见的行攒进度）。
            ResetToIdle();
            return;
        }

        _hintCard.Progress = _gesture.Progress(now);

        if (!_gesture.TryComplete(now))
        {
            return;
        }

        // 完成后**立刻**把按住送回空闲，再打开窗：
        // 松手事件可能落在新窗口上（收不到），靠它来清状态会让手势永久卡在按住态。
        // `moduleId` 已按值捕获，复位不影响这次打开。
        // 只撤按住、**保留悬停**：指针仍停在那一行上，关掉阅读窗之后卡要能自己回来。
        CancelHold();

        if (_hintCard is { } card)
        {
            card.IsVisible = false;
        }

        OpenPonder(catalog, moduleId);
    }

    /// <summary>
    /// **指针还在原来那一行上时，把卡恢复出来**（阅读窗关闭后调用）。
    /// </summary>
    /// <remarks>
    /// 指针不动就不会再有移动事件；不主动恢复的话，用户关掉阅读窗后会看到"卡没了、要挪开鼠标再指回来"。
    /// 判据用 <c>IsPointerOver</c>：它只有一个来源，不必自己算几何。
    /// </remarks>
    private void RestoreHint()
    {
        if (_hovered is not { } row
            || _hintCard is not { IsVisible: false }
            || ContainerOf(row) is not { IsPointerOver: true })
        {
            return;
        }

        ShowHint();
    }

    /// <summary>退订帧回调（订阅与退订必须是**同一个委托实例**，否则退不掉）。</summary>
    private void UnsubscribeHold()
    {
        if (_holdTick is not { } tick)
        {
            return;
        }

        UiFrameClock.Unsubscribe(tick);
        _holdTick = null;
    }

    // ---------------------------------------------------------------- 思索窗

    private void OpenPonder(ModuleCatalogViewModel catalog, string moduleId)
    {
        if (_hostWindow is not { } owner)
        {
            return;
        }

        var tutorial = catalog.GetTutorial(moduleId);
        if (tutorial is null || tutorial.Pages.Count == 0)
        {
            // 教程读不出来（比如包刚被换掉）：当作没有教程，不弹空窗、不报错。
            return;
        }

        if (_ponderWindow is { } existing)
        {
            // 同一个模块的窗已经在读：抬到前面就够了，不重建（重建会让阅读位置归零）。
            if (string.Equals(existing.ModuleId, moduleId, StringComparison.Ordinal))
            {
                existing.Activate();
                return;
            }

            // 换了模块：旧窗关掉，不留下两份同时在读。
            existing.Close();
        }

        var window = new PonderWindow(owner, tutorial, pageIndex => catalog.GetTutorialImage(moduleId, pageIndex));
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_ponderWindow, window))
            {
                _ponderWindow = null;
            }

            // 关窗时指针通常还停在原来那一行上（用户是低头读、再关窗）：把卡恢复出来，
            // 不然他会觉得"读完一次之后这个功能就没了"，非得挪开鼠标再指回来。
            RestoreHint();
        };

        _ponderWindow = window;
        window.Show(owner);
    }

    /// <summary>
    /// 删除选中的外部模块包：能删的先问一句，删不掉的直接交给视图模型（由它把原因写进状态行）。
    /// </summary>
    /// <remarks>
    /// 确认框只出现在"真的会删"的时候；"内置包 / 还有实例 / 被依赖"三种情形不弹框，
    /// 因为它们的答案是同一句完整的原因，不需要用户再按一次「确定」才肯说出来。
    /// </remarks>
    private async void OnDeleteModuleClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ModuleCatalogViewModel catalog
            || catalog.SelectedCatalogEntry is not { } entry)
        {
            return;
        }

        if (catalog.ShouldConfirmDelete())
        {
            var owner = TopLevel.GetTopLevel(this) as Window;
            var confirmed = await ConfirmDialog.ShowAsync(
                owner,
                Loc("catalog.delete.title"),
                Loc("catalog.delete.message", entry.DisplayName),
                Loc("catalog.delete"));

            if (!confirmed)
            {
                return;
            }
        }

        catalog.DeleteSelectedModule();
    }

    private static string Loc(string key, params object?[] args) =>
        TextCatalog.Get(typeof(ModuleCatalogView).Assembly, key, args);

    /// <summary>选择外部模块目录：校验后复制到默认 `modules\external`，随后只扫描默认目录。</summary>
    private async void OnPickImportDirectory(object? sender, EventArgs e)
    {
        if (DataContext is not ModuleCatalogViewModel catalog)
        {
            return;
        }

        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
        {
            return;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = TextCatalog.Get(typeof(ModuleCatalogView).Assembly, "catalog.importTitle"),
            AllowMultiple = false,
        });

        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { Length: > 0 } path)
        {
            var owner = TopLevel.GetTopLevel(this) as Window;
            var conflicts = catalog.GetImportConflicts(path);
            if (conflicts.Count > 0)
            {
                var decisions = await ImportConflictDialog.ResolveAsync(owner, conflicts);
                if (decisions is null)
                {
                    return;
                }

                catalog.ImportDirectory(path, decisions);
                return;
            }

            catalog.ImportDirectory(path);
        }
    }
}
