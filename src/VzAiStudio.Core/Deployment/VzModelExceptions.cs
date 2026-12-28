namespace VzAiStudio.Core.Deployment;

/// <summary>
/// 嘗試修改 .vzmodel 內唯讀結構參數（骨幹、通道數、類別數、正規化）時丟出。
/// 訊息一律使用繁體中文，方便產線程式直接顯示。
/// </summary>
public sealed class VzModelReadOnlyParameterException : InvalidOperationException
{
    /// <summary>被拒絕修改的參數名稱。</summary>
    public string ParameterName { get; }

    /// <summary>建立唯讀參數例外。</summary>
    public VzModelReadOnlyParameterException(string parameterName, string message)
        : base(message)
    {
        ParameterName = parameterName;
    }
}

/// <summary>.vzmodel 封裝或推論過程的可預期錯誤。</summary>
public sealed class VzModelException : InvalidOperationException
{
    /// <summary>建立模型封裝例外。</summary>
    public VzModelException(string message)
        : base(message)
    {
    }

    /// <summary>建立含內部例外的模型封裝例外。</summary>
    public VzModelException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
