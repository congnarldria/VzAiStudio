namespace VzAiStudio.Sdk;

/// <summary>單一流程節點的執行狀態。</summary>
public enum VzNodeStatus
{
    /// <summary>節點已真實執行並產出結果。</summary>
    Completed = 0,

    /// <summary>節點被略過或目前環境無法執行（無權重、無 LibTorch、無外部端點等），不會偽造分數或假框。</summary>
    Skipped = 1,

    /// <summary>節點執行失敗。</summary>
    Failed = 2
}
