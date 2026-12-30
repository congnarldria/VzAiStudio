using System.Globalization;

namespace VzAiStudio.Core.Hardware;

/// <summary>VRAM 讀值狀態。CPU 模式與取不到必須分開，禁止編造數字。</summary>
public enum VramReadState
{
    /// <summary>已取得本程序顯存用量。</summary>
    Available = 0,
    /// <summary>CPU-only 或沒有 NVIDIA 顯卡。</summary>
    CpuMode = 1,
    /// <summary>有 NVIDIA 顯卡但這次取樣失敗。</summary>
    Unavailable = 2
}

/// <summary>單次硬體使用狀態取樣。數字只來自作業系統或驅動，失敗時保持空白。</summary>
public sealed class HardwareUsageSnapshot
{
    public DateTimeOffset SampledAt { get; init; } = DateTimeOffset.Now;

    /// <summary>本程式私有位元組（Private Bytes）。</summary>
    public long? RamPrivateBytes { get; init; }

    /// <summary>本程式工作集，僅供 tooltip 對照。</summary>
    public long? RamWorkingSetBytes { get; init; }

    /// <summary>系統實體記憶體總量。</summary>
    public long? SystemRamTotalBytes { get; init; }

    public string? RamError { get; init; }

    public VramReadState VramState { get; init; } = VramReadState.CpuMode;

    /// <summary>本程序在 NVIDIA 顯示卡上的 DXGI 本機顯存用量。</summary>
    public long? VramProcessBytes { get; init; }

    /// <summary>DXGI 分配給本程序的本機顯存預算。</summary>
    public long? VramBudgetBytes { get; init; }

    /// <summary>顯示卡專用顯存總量。</summary>
    public long? VramAdapterTotalBytes { get; init; }

    /// <summary>全卡已用顯存（若驅動能提供）。</summary>
    public long? VramAdapterUsedBytes { get; init; }

    public string? AdapterName { get; init; }

    public string? VramError { get; init; }

    public bool RamOverNinetyPercent =>
        RamPrivateBytes is > 0 && SystemRamTotalBytes is > 0 &&
        RamPrivateBytes.Value >= SystemRamTotalBytes.Value * 0.90;

    public bool VramOverNinetyPercent
    {
        get
        {
            if (VramState != VramReadState.Available || VramProcessBytes is null)
                return false;
            long? cap = VramBudgetBytes is > 0 ? VramBudgetBytes : VramAdapterTotalBytes;
            return cap is > 0 && VramProcessBytes.Value >= cap.Value * 0.90;
        }
    }
}

/// <summary>把取樣結果格式化成狀態列與 tooltip 文字。取不到就顯示原因，不填假數字。</summary>
public static class HardwareUsageFormatter
{
    public const string CpuModeVramText = "VRAM —（CPU 模式）";
    public const string UnavailableVramText = "VRAM 無法取得";
    public const string UnavailableRamText = "RAM 無法取得";

    public static string FormatBytes(long bytes)
    {
        double mb = bytes / (1024.0 * 1024.0);
        if (mb >= 1024.0)
            return (mb / 1024.0).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
        if (mb >= 100.0)
            return mb.ToString("0", CultureInfo.InvariantCulture) + " MB";
        return mb.ToString("0.0", CultureInfo.InvariantCulture) + " MB";
    }

    public static string FormatRamShort(HardwareUsageSnapshot sample)
    {
        if (sample.RamPrivateBytes is null)
            return UnavailableRamText;
        return "RAM " + FormatBytes(sample.RamPrivateBytes.Value);
    }

    public static string FormatVramShort(HardwareUsageSnapshot sample)
    {
        return sample.VramState switch
        {
            VramReadState.CpuMode => CpuModeVramText,
            VramReadState.Unavailable => UnavailableVramText,
            _ when sample.VramProcessBytes is null => UnavailableVramText,
            _ => "VRAM " + FormatBytes(sample.VramProcessBytes.Value)
        };
    }

    public static string FormatStatusLine(HardwareUsageSnapshot sample) =>
        FormatRamShort(sample) + "   " + FormatVramShort(sample);

    public static string FormatTooltip(
        HardwareUsageSnapshot sample,
        long? peakRamPrivateBytes,
        long? peakRamWorkingSetBytes,
        long? peakVramProcessBytes)
    {
        var lines = new List<string>
        {
            "硬體使用狀態",
            "每 1 秒在背景取樣，不佔用 UI 執行緒。",
            "",
            "RAM 顯示本程式私有位元組（Private Bytes）：只計算本程序自己提交的記憶體，不含與其他程式共用的 DLL 頁，比工作集更適合看本程式用量。"
        };

        if (sample.RamPrivateBytes is long ram)
            lines.Add("目前 RAM：" + FormatBytes(ram));
        else
            lines.Add("目前 RAM：無法取得" + (string.IsNullOrWhiteSpace(sample.RamError) ? "。" : "（" + sample.RamError + "）"));

        if (sample.RamWorkingSetBytes is long ws)
            lines.Add("目前工作集：" + FormatBytes(ws) + "（含共用頁，僅供對照）");
        if (sample.SystemRamTotalBytes is long totalRam)
            lines.Add("系統實體記憶體：" + FormatBytes(totalRam));
        if (peakRamPrivateBytes is long peakRam)
            lines.Add("本次執行峰值 RAM：" + FormatBytes(peakRam));
        if (peakRamWorkingSetBytes is long peakWs)
            lines.Add("本次執行峰值工作集：" + FormatBytes(peakWs));
        if (sample.RamOverNinetyPercent)
            lines.Add("提醒：本程式 RAM 已超過系統實體記憶體的 90%。");

        lines.Add("");
        switch (sample.VramState)
        {
            case VramReadState.CpuMode:
                lines.Add("VRAM —（CPU 模式）");
                lines.Add(string.IsNullOrWhiteSpace(sample.VramError)
                    ? "目前是 CPU-only 或沒有 NVIDIA 顯卡，因此不顯示顯存數字。"
                    : sample.VramError);
                break;
            case VramReadState.Unavailable:
                lines.Add("VRAM 無法取得");
                lines.Add(string.IsNullOrWhiteSpace(sample.VramError)
                    ? "無法向顯示驅動查詢本程序顯存。"
                    : sample.VramError);
                break;
            default:
                lines.Add("VRAM 取樣方式：Windows DXGI QueryVideoMemoryInfo（本程序在 WDDM 下的本機顯存）。");
                lines.Add("nvidia-smi 在 Windows WDDM 看不到單一程序顯存；LibTorch allocator 只涵蓋張量配置，不含 CUDA 內容與驅動配置，因此以 DXGI 本程序用量為準。");
                if (!string.IsNullOrWhiteSpace(sample.AdapterName))
                    lines.Add("顯示卡：" + sample.AdapterName);
                if (sample.VramProcessBytes is long vram)
                    lines.Add("目前本程序 VRAM：" + FormatBytes(vram));
                if (sample.VramBudgetBytes is long budget)
                    lines.Add("本程序顯存預算：" + FormatBytes(budget));
                if (sample.VramAdapterUsedBytes is long used && sample.VramAdapterTotalBytes is long cardTotal)
                    lines.Add("全卡用量／總量：" + FormatBytes(used) + "／" + FormatBytes(cardTotal));
                else if (sample.VramAdapterTotalBytes is long onlyTotal)
                    lines.Add("全卡總量：" + FormatBytes(onlyTotal));
                if (peakVramProcessBytes is long peakVram)
                    lines.Add("本次執行峰值 VRAM：" + FormatBytes(peakVram));
                if (sample.VramOverNinetyPercent)
                    lines.Add("提醒：本程序 VRAM 已超過預算或全卡總量的 90%。");
                break;
        }

        return string.Join(Environment.NewLine, lines);
    }

    public static string FormatJobLog(
        string jobName,
        long? peakRamPrivateBytes,
        long? peakVramProcessBytes,
        VramReadState vramState,
        string? vramError)
    {
        string ram = peakRamPrivateBytes is long r ? FormatBytes(r) : "無法取得";
        string vram = vramState switch
        {
            VramReadState.CpuMode => "—（CPU 模式）",
            VramReadState.Unavailable => "無法取得" + (string.IsNullOrWhiteSpace(vramError) ? "" : "（" + vramError + "）"),
            _ when peakVramProcessBytes is long v => FormatBytes(v),
            _ => "無法取得"
        };
        return $"硬體使用狀態：{jobName}結束。峰值 RAM {ram}（私有位元組），峰值 VRAM {vram}。";
    }
}
