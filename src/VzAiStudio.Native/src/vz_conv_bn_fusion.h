#pragma once

// ---------------------------------------------------------------------------
// 推論期 Conv2d + BatchNorm2d 權重折疊融合（Conv+BN Fusion）共用工具
//
// 目的：推論時 BatchNorm 在 eval() 下是逐通道的線性變換
//       y = gamma * (x - running_mean) / sqrt(running_var + eps) + beta
//       可以事先折疊進前一層卷積的權重與偏置，推論時就不必再對整張 4D 特徵圖
//       做一次 BatchNorm 的記憶體讀寫與逐元素運算。
//
// 數學公式：
//   scale        = gamma / sqrt(running_var + eps)
//   fused_weight = conv_weight * scale.reshape({out_channels, 1, 1, 1})
//   fused_bias   = (orig_bias - running_mean) * scale + beta
//   （conv 原本 bias(false) 時 orig_bias = 0；BN 未開 affine 時 gamma = 1、beta = 0）
//
// 重要限制：
//   1. 只能在「推論載入模型 → eval() → 放入推論快取之前」呼叫；訓練與續訓路徑絕不呼叫，
//      因此 .pt 權重檔格式、訓練與續訓檢查點完全不受影響。
//   2. 本專案的 Conv+BN 區塊，卷積多為 bias(false)。LibTorch 在 bias(false) 時只註冊了一個
//      未定義的 "bias" 參數，成員 conv->bias 仍是未定義張量；若直接對它寫入會失敗，
//      而且事後指派給成員的張量不會被登記成參數，監督分割推論暫時切換 FP16 時
//      （只轉換 parameters() 與 buffers()）會漏掉它而造成型別不一致。
//      因此融合後的偏置一律登記成所屬區塊的 buffer（名稱 fused_bias_*），
//      推論時以 F::conv2d 帶入該偏置執行，確保精度切換、裝置搬移都能正確涵蓋。
//   3. 環境變數 VZ_DISABLE_CONV_BN_FUSION=1 可停用融合（預設啟用），
//      方便對同一個模型比較融合前後的數值誤差與耗時。
// ---------------------------------------------------------------------------

#include <torch/torch.h>

#include <cctype>
#include <cstdlib>
#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#endif
#include <string>

namespace vz_fusion {

/// 讀取環境變數開關：VZ_DISABLE_CONV_BN_FUSION 為 1/true/yes/on 時停用融合。
inline bool conv_bn_fusion_enabled() {
    // 注意：MSVC 的 std::getenv 讀的是 CRT 啟動時的環境副本，看不到行程執行中由 .NET
    // Environment.SetEnvironmentVariable 以 SetEnvironmentVariableW 修改的值；
    // 因此 Windows 直接呼叫 GetEnvironmentVariableA 讀取目前行程環境。
    std::string s;
#ifdef _WIN32
    char buf[64] = {0};
    DWORD n = GetEnvironmentVariableA("VZ_DISABLE_CONV_BN_FUSION", buf, static_cast<DWORD>(sizeof(buf)));
    if (n == 0 || n >= sizeof(buf)) return true;
    s.assign(buf, n);
#else
    const char* v = std::getenv("VZ_DISABLE_CONV_BN_FUSION");
    if (v == nullptr || *v == '\0') return true;
    s.assign(v);
#endif
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    while (!s.empty() && (s.back() == ' ' || s.back() == '\r' || s.back() == '\n')) s.pop_back();
    return !(s == "1" || s == "true" || s == "yes" || s == "on");
}

/// 把 conv 與緊接其後的 bn 折疊：改寫 conv->weight，並回傳融合後的偏置。
/// 失敗（模組為空、缺少 running stats）時回傳未定義張量，呼叫端應維持原本未融合路徑。
inline torch::Tensor fold_conv_bn(
    torch::nn::Conv2d& conv,
    torch::nn::BatchNorm2d& bn) {
    if (conv.is_empty() || bn.is_empty()) return torch::Tensor();
    if (!bn->running_mean.defined() || !bn->running_var.defined()) return torch::Tensor();
    if (!conv->weight.defined()) return torch::Tensor();

    torch::NoGradGuard no_grad;
    const auto w_opts = conv->weight.options();
    const int64_t out_channels = conv->weight.size(0);

    // 以 FP64 計算折疊係數，降低浮點誤差後再轉回權重原本的型別。
    auto calc_opts = conv->weight.options().dtype(torch::kFloat64);
    auto running_mean = bn->running_mean.detach().to(calc_opts);
    auto running_var = bn->running_var.detach().to(calc_opts);
    const double eps = bn->options.eps();

    torch::Tensor gamma;
    torch::Tensor beta;
    if (bn->options.affine() && bn->weight.defined() && bn->bias.defined()) {
        gamma = bn->weight.detach().to(calc_opts);
        beta = bn->bias.detach().to(calc_opts);
    } else {
        gamma = torch::ones({out_channels}, calc_opts);
        beta = torch::zeros({out_channels}, calc_opts);
    }

    auto scale = gamma / torch::sqrt(running_var + eps);
    auto weight64 = conv->weight.detach().to(calc_opts);
    auto fused_weight = weight64 * scale.reshape({out_channels, 1, 1, 1});

    torch::Tensor orig_bias;
    if (conv->options.bias() && conv->bias.defined())
        orig_bias = conv->bias.detach().to(calc_opts);
    else
        orig_bias = torch::zeros({out_channels}, calc_opts);
    auto fused_bias = (orig_bias - running_mean) * scale + beta;

    conv->weight.copy_(fused_weight.to(w_opts));

    auto bias_opts = conv->weight.options();
    if (conv->options.bias() && conv->bias.defined()) {
        // 原本就有 bias：直接覆寫已登記的參數，forward 可沿用 conv(x)。
        conv->bias.copy_(fused_bias.to(conv->bias.options()));
        return conv->bias.detach();
    }
    // 原本 bias(false)：回傳融合偏置，由呼叫端登記成 buffer 並以 F::conv2d 執行。
    return fused_bias.to(bias_opts).contiguous();
}

/// 以 F::conv2d 執行已折疊的卷積（帶入融合偏置），參數沿用原 Conv2d 設定。
inline torch::Tensor fused_conv2d(
    const torch::Tensor& x,
    const torch::nn::Conv2d& conv,
    const torch::Tensor& fused_bias) {
    namespace F = torch::nn::functional;
    auto bias = fused_bias;
    if (bias.defined() && (bias.scalar_type() != x.scalar_type() || bias.device() != x.device()))
        bias = bias.to(x.device(), x.scalar_type());
    auto options = F::Conv2dFuncOptions()
                       .stride(conv->options.stride())
                       .padding(conv->options.padding())
                       .dilation(conv->options.dilation())
                       .groups(conv->options.groups());
    if (bias.defined()) options = options.bias(bias);
    return F::conv2d(x, conv->weight, options);
}

}  // namespace vz_fusion
