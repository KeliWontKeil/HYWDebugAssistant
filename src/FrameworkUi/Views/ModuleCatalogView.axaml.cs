using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using HYWDebugAssistant.FrameworkUi.ViewModels;
using HYWDebugAssistant.Sdk.Text;

namespace HYWDebugAssistant.FrameworkUi.Views;

/// <summary>模块清单弹窗视图的代码后置：**外部模块目录导入** + **双击列表项直接加入现场**。</summary>
public partial class ModuleCatalogView : UserControl
{
    /// <summary>创建视图。</summary>
    public ModuleCatalogView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Hook();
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
        if (DataContext is ModuleCatalogViewModel catalog)
        {
            catalog.ImportModulesRequested += OnPickImportDirectory;
        }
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
