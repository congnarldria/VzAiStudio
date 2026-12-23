namespace VzAiStudio.Core.Exceptions;

/// <summary>
/// 工作站可預期的操作錯誤。訊息一律使用繁體中文，方便直接顯示給使用者。
/// </summary>
public sealed class StudioException : Exception
{
    public StudioException(string message)
        : base(message)
    {
    }

    public StudioException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
