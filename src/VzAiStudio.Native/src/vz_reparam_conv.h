#pragma once

// ---------------------------------------------------------------------------
// P2-6：RepVGG 式多分支可重參數化卷積區塊（RepConvBlock）
//
// 設計目的：
//   訓練期以多分支拓樸提升梯度流動與特徵表達能力：
//     - 分支 1：3x3 Conv2d(in_c, out_c, 3, stride, padding=1, bias=false) + BatchNorm2d(out_c)
//     - 分支 2：1x1 Conv2d(in_c, out_c, 1, stride, padding=0, bias=false) + BatchNorm2d(out_c)
//     - 分支 3（當 in_c == out_c && stride == 1）：Identity + BatchNorm2d(out_c)
//   推論期（eval() 之後呼叫 switch_to_deploy()）透過精確線性代數折疊，
//   將所有分支的卷積核與 BatchNorm 參數等效合併為單一 3x3 Conv2d（含 bias），
//   前向計算從最多 3 次卷積/BN + 加總簡化為單一 3x3 Conv2d + ReLU，
//   數學上與未融合多分支完全等價（FP32 數值誤差 < 1e-5），同時大幅降低推論延遲。
//
// 環境變數開關：
//   VZ_DISABLE_REPARAM_FUSION=1 可停用重參數化折疊（維持訓練期多分支前向），
//   便於在同一個模型上嚴格驗證數學等價性與加速前後對照。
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
#include <utility>

namespace vz_reparam {

/// 檢查環境變數 VZ_DISABLE_REPARAM_FUSION 是否為 1/true/yes/on。
/// Windows 直接呼叫 GetEnvironmentVariableA，確保同一行程中由 .NET
/// Environment.SetEnvironmentVariable 修改的值即時生效。
inline bool is_reparam_fusion_disabled() {
    std::string s;
#ifdef _WIN32
    char buf[64] = {0};
    DWORD n = GetEnvironmentVariableA("VZ_DISABLE_REPARAM_FUSION", buf, static_cast<DWORD>(sizeof(buf)));
    if (n == 0 || n >= sizeof(buf)) return false;
    s.assign(buf, n);
#else
    const char* v = std::getenv("VZ_DISABLE_REPARAM_FUSION");
    if (v == nullptr || *v == '\0') return false;
    s.assign(v);
#endif
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    while (!s.empty() && (s.back() == ' ' || s.back() == '\r' || s.back() == '\n')) s.pop_back();
    return (s == "1" || s == "true" || s == "yes" || s == "on");
}

/// 推論期是否啟用 RepVGG 重參數化融合（預設啟用）。
inline bool reparam_fusion_enabled() {
    return !is_reparam_fusion_disabled();
}

/// 將卷積核 [out_c, in_c, kH, kW] 與緊接的 BatchNorm2d 折疊為等效 (weight, bias)。
inline std::pair<torch::Tensor, torch::Tensor> fold_bn_to_kernel(
    const torch::Tensor& kernel,
    const torch::nn::BatchNorm2d& bn) {
    torch::NoGradGuard no_grad;
    const auto opts = kernel.options();
    auto running_mean = bn->running_mean.to(opts);
    auto running_var = bn->running_var.to(opts);
    const double eps = bn->options.eps();
    auto std_val = torch::sqrt(running_var + eps);

    torch::Tensor gamma = (bn->options.affine() && bn->weight.defined())
        ? bn->weight.to(opts)
        : torch::ones_like(running_mean);
    torch::Tensor beta = (bn->options.affine() && bn->bias.defined())
        ? bn->bias.to(opts)
        : torch::zeros_like(running_mean);

    auto scale = gamma / std_val;
    auto fused_w = kernel * scale.reshape({-1, 1, 1, 1});
    auto fused_b = beta - running_mean * scale;
    return {fused_w, fused_b};
}

/// 釋放已被折疊的舊分支模組張量佔用，同時維持已註冊張量為合法的 0 元素張量，
/// 避免外部對 model->parameters() / buffers() 切換 FP32/FP16 時遇到未定義張量。
inline void release_branch_tensors(torch::nn::Module& mod) {
    torch::NoGradGuard no_grad;
    for (auto& p : mod.parameters()) {
        if (p.defined()) {
            p.set_data(torch::empty({0}, p.options()));
        }
    }
    for (auto& b : mod.buffers()) {
        if (b.defined() && b.is_floating_point()) {
            b.set_data(torch::empty({0}, b.options()));
        }
    }
}

struct RepConvBlockImpl : torch::nn::Module {
    int in_channels_ = 0;
    int out_channels_ = 0;
    int stride_ = 1;
    bool has_identity_ = false;
    bool deployed_ = false;

    // 訓練期多分支
    torch::nn::Conv2d rbr_dense_conv{nullptr};
    torch::nn::BatchNorm2d rbr_dense_bn{nullptr};
    torch::nn::Conv2d rbr_1x1_conv{nullptr};
    torch::nn::BatchNorm2d rbr_1x1_bn{nullptr};
    torch::nn::BatchNorm2d rbr_identity{nullptr};

    // 推論部署期重參數化後的單一 3x3 卷積（含 bias）
    torch::nn::Conv2d rbr_reparam{nullptr};

    RepConvBlockImpl(int in_c, int out_c, int stride = 1)
        : in_channels_(in_c),
          out_channels_(out_c),
          stride_(stride),
          has_identity_(in_c == out_c && stride == 1) {
        rbr_dense_conv = register_module(
            "rbr_dense_conv",
            torch::nn::Conv2d(torch::nn::Conv2dOptions(in_c, out_c, 3).stride(stride).padding(1).bias(false)));
        rbr_dense_bn = register_module("rbr_dense_bn", torch::nn::BatchNorm2d(out_c));

        rbr_1x1_conv = register_module(
            "rbr_1x1_conv",
            torch::nn::Conv2d(torch::nn::Conv2dOptions(in_c, out_c, 1).stride(stride).padding(0).bias(false)));
        rbr_1x1_bn = register_module("rbr_1x1_bn", torch::nn::BatchNorm2d(out_c));

        if (has_identity_) {
            rbr_identity = register_module("rbr_identity", torch::nn::BatchNorm2d(out_c));
        }
    }

    bool is_deployed() const { return deployed_; }

    torch::Tensor forward(torch::Tensor x) {
        if (deployed_) {
            return torch::relu(rbr_reparam(x));
        }
        auto out = rbr_dense_bn(rbr_dense_conv(x)) + rbr_1x1_bn(rbr_1x1_conv(x));
        if (has_identity_ && !rbr_identity.is_empty()) {
            out = out + rbr_identity(x);
        }
        return torch::relu(out);
    }

    /// 推論期精確代數重參數化：將 3x3+BN、1x1+BN 與（可選）Identity+BN 合併為單一 3x3 Conv2d(bias=true)。
    void switch_to_deploy() {
        if (deployed_) return;
        if (rbr_dense_conv.is_empty() || rbr_dense_bn.is_empty() ||
            rbr_1x1_conv.is_empty() || rbr_1x1_bn.is_empty()) {
            return;
        }
        if (!rbr_dense_conv->weight.defined() || !rbr_dense_bn->running_mean.defined() ||
            !rbr_dense_bn->running_var.defined() || !rbr_1x1_conv->weight.defined() ||
            !rbr_1x1_bn->running_mean.defined() || !rbr_1x1_bn->running_var.defined()) {
            return;
        }

        torch::NoGradGuard no_grad;

        // 1. 折疊 3x3 分支
        auto [w3, b3] = fold_bn_to_kernel(rbr_dense_conv->weight, rbr_dense_bn);

        // 2. 折疊 1x1 分支，並零填充至 3x3 中心位置
        auto [w1, b1] = fold_bn_to_kernel(rbr_1x1_conv->weight, rbr_1x1_bn);
        auto w1_3x3 = torch::nn::functional::pad(
            w1, torch::nn::functional::PadFuncOptions({1, 1, 1, 1}));

        auto w_fused = w3 + w1_3x3;
        auto b_fused = b3 + b1;

        // 3. 若啟用恆等捷徑分支（in_c == out_c && stride == 1），建立單位 3x3 卷積核並折疊 BN
        if (has_identity_ && !rbr_identity.is_empty() &&
            rbr_identity->running_mean.defined() && rbr_identity->running_var.defined()) {
            auto id_kernel = torch::zeros({out_channels_, in_channels_, 3, 3}, w3.options());
            auto idx = torch::arange(
                out_channels_,
                torch::TensorOptions().dtype(torch::kLong).device(w3.device()));
            id_kernel.index_put_({idx, idx, 1, 1}, 1.0f);
            auto [wid, bid] = fold_bn_to_kernel(id_kernel, rbr_identity);
            w_fused = w_fused + wid;
            b_fused = b_fused + bid;
        }

        // 4. 建立並寫入部署期單一 3x3 卷積層（保持與權重相同的裝置與精度）
        auto conv = torch::nn::Conv2d(
            torch::nn::Conv2dOptions(in_channels_, out_channels_, 3)
                .stride(stride_)
                .padding(1)
                .bias(true));
        conv->to(w_fused.device(), w_fused.scalar_type());
        conv->weight.copy_(w_fused);
        conv->bias.copy_(b_fused);
        rbr_reparam = register_module("rbr_reparam", conv);

        // 5. 釋放多分支張量佔用
        release_branch_tensors(*rbr_dense_conv);
        release_branch_tensors(*rbr_dense_bn);
        release_branch_tensors(*rbr_1x1_conv);
        release_branch_tensors(*rbr_1x1_bn);
        if (has_identity_ && !rbr_identity.is_empty()) {
            release_branch_tensors(*rbr_identity);
        }

        deployed_ = true;
    }
};
TORCH_MODULE(RepConvBlock);

}  // namespace vz_reparam
