using System.IO;
using System.Windows.Input;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Inference;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.App.ViewModels;

/// <summary>視圖轉換「動態裁切」分頁：依上游每個連通區塊裁切。</summary>
public sealed partial class ViewConverterViewModel
{
    public string DynamicCropHint { get; private set; } = "";
    public ICommand GenerateDynamicViewsCommand { get; private set; } = null!;

    private ViewDynamicCropSettings Crop => _editor.Document.DynamicCrop ??= new ViewDynamicCropSettings();

    private void EditCrop(Action<ViewDynamicCropSettings> edit, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        edit(Crop);
        Crop.Clamp();
        Persist();
        OnPropertyChanged(name);
    }

    public bool DynamicCropEnabled
    {
        get => _session.ActiveProject is { } p && DynamicCropResolver.IsActive(p.RootPath, p.Flow, _nodeId, _editor.Document);
        set
        {
            if (value && _session.ActiveProject is { } p && DynamicCropResolver.FindSource(p.Flow, _nodeId) is null)
            {
                StatusText = "動態裁切需要在前面直接接上分割、非監督分割、檢測或定位模組。";
                return;
            }
            EditCrop(c => c.Enabled = value);
        }
    }
    public bool DynamicCropRotation { get => Crop.EnableRotation; set => EditCrop(c => c.EnableRotation = value); }
    public int DynamicCropPadding { get => Crop.Padding; set => EditCrop(c => c.Padding = value); }
    public int DynamicCropMinArea { get => Crop.MinComponentArea; set => EditCrop(c => c.MinComponentArea = value); }
    public int DynamicCropMaxCount { get => Crop.MaxComponents; set => EditCrop(c => c.MaxComponents = value); }
    public int DynamicCropWidth { get => Crop.FixedWidth; set => EditCrop(c => c.FixedWidth = value); }
    public int DynamicCropHeight { get => Crop.FixedHeight; set => EditCrop(c => c.FixedHeight = value); }
    public int DynamicCropClassId { get => Crop.ClassId; set => EditCrop(c => c.ClassId = value); }

    private void BindDynamicCrop()
    {
        var src = _session.ActiveProject is { } p ? DynamicCropResolver.FindSource(p.Flow, _nodeId) : null;
        DynamicCropHint = src is null
            ? "上游沒有分割、非監督分割、檢測或定位模組。把本模組接在這些模組之後才能使用動態裁切。"
            : $"裁切來源：「{src.DisplayName}」。每個連通區塊會各自裁成一個視圖送給下游。";
        if (src is { TypeId: "segment" } && _session.ActiveProject is { } proj)
        {
            var doc = _session.Segmentations.LoadOrCreate(proj, src.Id);
            DynamicCropHint += "\n上游類別：" + string.Join("、", doc.Palette.Classes.Where(c => c.Id > 0).Select(c => $"{c.Id}＝{c.Name}"));
        }
        if (_session.ActiveProject is { } cur && LegacyTwoStageConverter.CanConvert(cur, _nodeId))
            DynamicCropHint += "\n前後兩段使用不同的影像。直接勾選會讓下游看不到舊裁切圖上的個體樣本；建議在流程節點按右鍵「此節點使用的影像 → 把舊式兩段工程轉為動態裁切」。";
        GenerateDynamicViewsCommand = new RelayCommand(GenerateDynamicViews);
    }

    private async void GenerateDynamicViews()
    {
        var project = _session.ActiveProject;
        var hub = LongOperationHub.Shared;
        if (project is null) return;
        if (!DynamicCropEnabled) { StatusText = "請先勾選「依上游結果動態裁切」。"; return; }
        if (!hub.TryBegin("動態裁切", "正在準備動態裁切…", out var token)) { StatusText = "已有長時間作業執行中。"; return; }
        string outcome = "完成";
        try
        {
            Crop.Enabled = true;
            var doc = _editor.Document.Clone();
            var images = VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).ToList();
            var results = await Task.Run(() =>
            {
                var core = new OneClickInferenceService(_session);
                var map = new Dictionary<string, List<ViewItem>>();
                for (int i = 0; i < images.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var img = images[i];
                    hub.Report($"正在裁切：{img.FileName}", i, images.Count, $"{i}/{images.Count}");
                    var path = ProjectService.ResolveImagePath(project.RootPath, img);
                    if (!File.Exists(path)) continue;
                    var rgb = OneClickInferenceService.DecodeImageFile(path);
                    map[img.Id] = DynamicCropResolver.Resolve(project, _nodeId, doc, img.Id, rgb,
                        s => core.InferDecoded(project, s, img.Id, img.Id, img.Id, rgb)).Views;
                }
                return map;
            }, token);
            foreach (var (id, views) in results)
            {
                var state = _editor.EnsureImage(id);
                state.Views.Clear();
                foreach (var v in views)
                {
                    state.Views.Add(v.Clone());
                    _editor.Document.TransformGroups[v.TransformGroupId] = new ViewTransformParams { Width = v.Width, Height = v.Height, AngleDeg = v.AngleDeg };
                }
            }
            _editor.Apply(confirmLargeChange: true, downstreamIsClassifyLike: false);
            Persist();
            RefreshParamPanel();
            ReloadImageList(keepSelection: true);
            RequestRefresh?.Invoke();
            StatusText = $"已從 {results.Count} 張影像裁出 {results.Values.Sum(v => v.Count)} 個視圖並套用。";
        }
        catch (OperationCanceledException) { outcome = "已停止"; StatusText = "動態裁切已停止，視圖未變更。"; }
        catch (Exception ex) { outcome = "失敗"; StatusText = "產生動態裁切視圖失敗：" + ex.Message; }
        finally { hub.Finish(outcome, StatusText); }
        if (outcome == "失敗") RequestNotice?.Invoke("動態裁切", StatusText);
    }
}
