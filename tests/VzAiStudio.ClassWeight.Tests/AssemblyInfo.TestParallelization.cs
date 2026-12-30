using Xunit;

// 短訓練會呼叫原生引擎與共用亂數種子；平行跑會讓少數類 IoU 不穩。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
