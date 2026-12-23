namespace VzAiStudio.Core.Abstractions;

/// <summary>
/// 可替換時鐘，方便單元測試固定時間戳。
/// </summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

/// <summary>
/// 使用系統 UTC 時間的預設時鐘。
/// </summary>
public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
