namespace VzAiStudio.Core.Imaging.Sources;

/// <summary>
/// GPU 訓練時是否把整批 uint8 原始資料放在顯存。預設關閉。
/// 先估算顯存是否足夠（保留模型所需），不夠就改走主記憶體。
/// </summary>
public static class GpuUint8DatasetPlanner
{
    public const long DefaultModelReserveBytes = 512L * 1024 * 1024;

    public static GpuUint8Plan Evaluate(
        bool optionEnabled,
        bool cudaAvailable,
        long datasetBytes,
        long vramFreeBytes,
        long modelReserveBytes = DefaultModelReserveBytes)
    {
        if (!optionEnabled)
            return new GpuUint8Plan(false, false, "GPU 整批 uint8 顯存選項未開啟，資料維持在主記憶體。");
        if (!cudaAvailable)
            return new GpuUint8Plan(false, true, "⚠ 目前沒有可用 CUDA，整批 uint8 改走主記憶體。");
        if (datasetBytes < 0)
            datasetBytes = 0;
        long need = datasetBytes + Math.Max(0, modelReserveBytes);
        if (vramFreeBytes < need)
        {
            return new GpuUint8Plan(
                false,
                true,
                $"⚠ 顯存不足，無法把整批 uint8 放入顯存（資料 {datasetBytes} 位元組，需保留模型 {modelReserveBytes} 位元組，可用 {vramFreeBytes} 位元組）。已自動改走主記憶體。");
        }

        return new GpuUint8Plan(true, false, "顯存足夠，將把整批 uint8 原始資料放在顯存。");
    }
}

public readonly record struct GpuUint8Plan(bool PlaceOnGpu, bool Warned, string Message);
