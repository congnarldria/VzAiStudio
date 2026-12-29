using System.Windows.Controls;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.App.Views;

/// <summary>流程節點右鍵「此節點使用的影像」選單。</summary>
public partial class MainWindow
{
    private void FillImageScopeMenu(string nodeId, MenuItem menu)
    {
        var project = _vm.Session.ActiveProject;
        var node = _vm.FindFlowNode(nodeId);
        if (project is null || node is null) return;
        var cur = node.ImageScope;
        int count = FlowNodeImageScopes.ImagesFor(project, nodeId).Count;
        menu.Header = $"此節點使用的影像（{count}/{project.Catalog.Images.Count} 張）";

        void Add(ItemsControl parent, string text, Action act, bool check = false)
        {
            var item = new MenuItem { Header = text, IsChecked = check };
            item.Click += (_, _) => act();
            parent.Items.Add(item);
        }
        Add(menu, "跟隨上游（上游未設定時為整個圖庫）", () => ChangeImageScope(nodeId, null), cur is null);
        Add(menu, "固定使用整個圖庫", () => ChangeImageScope(nodeId, new FlowNodeImageScope()),
            cur is { TagId: null, FileNamePrefix: null, ImageIds: null });

        var tags = project.Tags.Tags.Where(t => t.Kind == TagKind.Image).ToList();
        var tagMenu = new MenuItem { Header = tags.Count == 0 ? "只用某個標籤（尚未建立圖像標籤）" : "只用某個標籤", IsEnabled = tags.Count > 0 };
        foreach (var t in tags)
            Add(tagMenu, t.Name, () => ChangeImageScope(nodeId, new FlowNodeImageScope { TagId = t.Id, TagName = t.Name }), cur?.TagId == t.Id);
        menu.Items.Add(tagMenu);

        void AskPrefix(bool exclude)
        {
            var input = new TextInputDialog("影像範圍", exclude ? "排除檔名以此開頭的影像：" : "只使用檔名以此開頭的影像：", cur?.FileNamePrefix ?? "") { Owner = this };
            if (input.ShowDialog() == true && !string.IsNullOrWhiteSpace(input.Value))
                ChangeImageScope(nodeId, new FlowNodeImageScope { FileNamePrefix = input.Value.Trim(), ExcludePrefix = exclude });
        }
        Add(menu, "只用指定的檔名開頭…", () => AskPrefix(false), cur is { FileNamePrefix: not null, ExcludePrefix: false });
        Add(menu, "排除指定的檔名開頭…", () => AskPrefix(true), cur is { FileNamePrefix: not null, ExcludePrefix: true });

        var picked = _vm.SelectedGalleryImageIds();
        if (picked.Count > 0)
            Add(menu, $"只用圖庫目前選取的 {picked.Count} 張", () => ChangeImageScope(nodeId, new FlowNodeImageScope { ImageIds = picked.ToList() }));
        var split = FlowNodeImageScopes.SplitImageIds(project.RootPath, nodeId);
        if (split.Count > 0)
            Add(menu, $"只保留目前資料劃分內的 {split.Count} 張", () => ChangeImageScope(nodeId, new FlowNodeImageScope { ImageIds = split }), cur?.ImageIds is not null);
        else if (cur?.ImageIds is not null)
            menu.Items.Add(new MenuItem { Header = $"目前：{FlowNodeImageScopes.Describe(cur)}", IsChecked = true, IsEnabled = false });

        if (node.TypeId == ToolRegistry.ViewConverterTypeId && LegacyTwoStageConverter.CanConvert(project, nodeId))
        {
            menu.Items.Add(new Separator());
            Add(menu, "把舊式兩段工程轉為動態裁切…", () => ConvertLegacyTwoStage(nodeId));
        }
    }

    private bool PrepareImageScopeChange()
    {
        if (LongOperationHub.Shared.IsRunning)
        {
            new NoticeDialog("影像範圍", "有長時間作業正在執行，請等完成後再變更。") { Owner = this }.ShowDialog();
            return false;
        }
        bool dirty = (_embeddedSegmentation?.HasUnsavedChanges ?? false)
            || (EmbeddedModuleAutoSave is { } s && EmbeddedModuleNodeAlive() && s.HasUnsavedChanges);
        return !dirty || ConfirmSaveBeforeLeave("變更影像範圍");
    }

    private void ReopenAfterScopeChange(string? open)
    {
        if (open is not null && _vm.FindFlowNode(open) is not null) OnOpenNodeShell(open);
    }

    private void ChangeImageScope(string nodeId, FlowNodeImageScope? scope)
    {
        if (!PrepareImageScopeChange()) return;
        var open = _embeddedNodeId;
        CloseEmbeddedWorkspace();
        _vm.SetFlowNodeImageScope(nodeId, scope);
        ReopenAfterScopeChange(open);
    }

    private void ConvertLegacyTwoStage(string nodeId)
    {
        if (!PrepareImageScopeChange()) return;
        var ask = new ConfirmDialog("轉為動態裁切",
            "上游分割會設為「定位目標」且只用它目前劃分內的原圖；下游分割改看同一批原圖，沿用上游的訓練／測試劃分。\n\n" +
            "不會刪除影像、標注與權重。注意：舊裁切圖上的標注不會搬到原圖，重新訓練下游前要在原圖上補標注。建議先備份工程。") { Owner = this };
        if (ask.ShowDialog() != true) return;
        var open = _embeddedNodeId;
        CloseEmbeddedWorkspace();
        try { new NoticeDialog("轉為動態裁切", _vm.ConvertLegacyTwoStage(nodeId)) { Owner = this }.ShowDialog(); }
        catch (Exception ex)
        {
            _vm.Session.Logs.Error("轉為動態裁切", ex.Message, ex);
            new NoticeDialog("轉為動態裁切", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
        ReopenAfterScopeChange(open);
    }
}
