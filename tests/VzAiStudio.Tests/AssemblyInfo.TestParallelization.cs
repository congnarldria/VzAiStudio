// 測試之間共用行程層級的 HardwareRuntime 硬體設定與原生模型快取。
// 平行執行測試集合時，某個測試暫時把「最大 GPU 數量」設為 0，或 SDK 推論器套用／還原硬體設定，
// 可能讓另一個測試在同一瞬間讀到不同的裝置選擇，造成偶發失敗。
// 因此關閉測試集合平行化，讓完整測試套件的結果可重現；單一測試內部仍可使用多執行緒。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
