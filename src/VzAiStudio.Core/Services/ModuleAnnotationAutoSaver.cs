using System.Text.Json;
using VzAiStudio.Core.IO;

namespace VzAiStudio.Core.Services;

/// <summary>提供標注自動儲存的模組工作區。</summary>
public interface IAutoSaveWorkspace
{
    ModuleAnnotationAutoSaver AutoSave { get; }
}

/// <summary>
/// 分類不學習區與檢測、OCR、定位、VLM 框／點標注共用的自動儲存。
/// 內容真的有變動才排程；先在呼叫端（UI）執行緒更新記憶體文件並收集要寫的位元組，
/// 去抖動後由背景以原子替換寫入。寫入失敗的內容會保留，下次檢查時仍算未儲存。
/// </summary>
public sealed class ModuleAnnotationAutoSaver
{
    public static readonly TimeSpan DefaultDelay = TimeSpan.FromMilliseconds(400);

    private readonly object _gate = new();
    private readonly object _writeGate = new();
    private readonly DebouncedSaveCoordinator _coordinator;
    private readonly List<(string Path, byte[] Bytes)> _pending = new();
    private bool _writing;

    private Func<(object? Shapes, byte[]? Mask)>? _read;
    private Action? _save;
    private string _baselineShapes = "";
    private byte[] _baselineMask = [];
    private Exception? _captureError;

    public ModuleAnnotationAutoSaver(string description, TimeSpan? delay = null)
    {
        Description = description;
        _coordinator = new DebouncedSaveCoordinator(delay ?? DefaultDelay);
        _coordinator.Failed += (_, ex) => Failed?.Invoke(ex);
    }

    /// <summary>顯示在離開前保存確認框的名稱。</summary>
    public string Description { get; }

    /// <summary>實際寫入的批次數。</summary>
    public int CompletedWrites { get; private set; }

    /// <summary>一批內容成功寫入後觸發（可能在背景執行緒）。</summary>
    public event Action? Saved;

    /// <summary>寫入或準備快照失敗時觸發（可能在背景執行緒）。</summary>
    public event Action<Exception>? Failed;

    /// <summary>把目前畫布內容當成基準。save 應使用綁定當下的影像與視圖識別碼。</summary>
    public void Attach(Func<(object? Shapes, byte[]? Mask)> read, Action save)
    {
        _read = read;
        _save = save;
        MarkCurrentAsSaved();
    }

    /// <summary>手動保存完成後，記錄目前內容已是最新。</summary>
    public void MarkCurrentAsSaved()
    {
        if (_read is null) return;
        var (shapes, mask) = _read();
        _baselineShapes = Serialize(shapes);
        _baselineMask = mask is null ? [] : (byte[])mask.Clone();
        _captureError = null;
    }

    private static string Serialize(object? shapes) =>
        shapes is null ? "" : JsonSerializer.Serialize(shapes, shapes.GetType(), JsonFileStore.Options);

    private bool HasCanvasChange(out string shapes, out byte[] mask)
    {
        shapes = ""; mask = [];
        if (_read is null) return false;
        var current = _read();
        shapes = Serialize(current.Shapes);
        mask = current.Mask ?? [];
        return shapes != _baselineShapes || !mask.AsSpan().SequenceEqual(_baselineMask);
    }

    /// <summary>檢查畫布是否有變動，有就排程背景寫入。</summary>
    public bool CaptureIfChanged()
    {
        if (_save is null || !HasCanvasChange(out var shapes, out var mask)) return false;
        List<(string Path, byte[] Bytes)> files;
        try { files = AtomicFileWriter.Capture(_save); }
        catch (Exception ex)
        {
            _captureError = ex;
            Failed?.Invoke(ex);
            return false;
        }
        _captureError = null;
        _baselineShapes = shapes;
        _baselineMask = (byte[])mask.Clone();
        lock (_gate) Merge(files);
        if (files.Count > 0)
            _coordinator.NotifyChanged("module", () => { Drain(); return Task.CompletedTask; });
        return files.Count > 0;
    }

    private void Merge(IEnumerable<(string Path, byte[] Bytes)> files)
    {
        foreach (var f in files)
        {
            _pending.RemoveAll(p => string.Equals(p.Path, f.Path, StringComparison.OrdinalIgnoreCase));
            _pending.Add(f);
        }
    }

    /// <summary>是否還有尚未寫入磁碟的內容。</summary>
    public bool HasUnsavedChanges
    {
        get
        {
            lock (_gate)
                if (_pending.Count > 0 || _writing) return true;
            return HasCanvasChange(out _, out _);
        }
    }

    // 每次都從待寫清單取最新內容，晚到的排程不會用舊資料覆蓋。
    private void Drain()
    {
        (string Path, byte[] Bytes)[] batch;
        lock (_writeGate)
        {
            lock (_gate)
            {
                if (_pending.Count == 0) return;
                batch = _pending.ToArray();
                _pending.Clear();
                _writing = true;
            }
            int done = 0;
            try
            {
                for (; done < batch.Length; done++)
                    AtomicFileWriter.WriteAllBytes(batch[done].Path, batch[done].Bytes);
            }
            catch
            {
                lock (_gate)
                {
                    var newer = _pending.ToArray();
                    _pending.Clear();
                    _pending.AddRange(batch.Skip(done));
                    Merge(newer);
                    _writing = false;
                }
                throw;
            }
            lock (_gate)
            {
                _writing = false;
                CompletedWrites++;
            }
        }
        Saved?.Invoke();
    }

    /// <summary>立刻寫出全部內容，並等待背景寫入結束。失敗時丟出例外。</summary>
    public void Flush()
    {
        CaptureIfChanged();
        if (_captureError is not null && HasCanvasChange(out _, out _))
            throw new IOException(Description + "無法儲存：" + _captureError.Message, _captureError);
        _coordinator.DiscardPending();
        Drain();
    }

    /// <summary>同 <see cref="Flush"/>，但失敗時只通知 <see cref="Failed"/> 並保留內容。</summary>
    public bool TryFlush()
    {
        try { Flush(); return true; }
        catch (Exception ex)
        {
            if (_captureError is null || ex.InnerException != _captureError) Failed?.Invoke(ex);
            return false;
        }
    }

    /// <summary>丟棄尚未寫入的內容，並停止追蹤目前畫布。</summary>
    public void Discard()
    {
        _read = null;
        _save = null;
        _captureError = null;
        _coordinator.DiscardPending();
        lock (_writeGate)
            lock (_gate) _pending.Clear();
    }
}
