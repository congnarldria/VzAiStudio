#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
一次性把官方 RT-DETR／D-FINE COCO 預訓練權重轉成 VzAiStudio 可用的 TorchScript。

用途：
  產品執行時只用 C# 與 LibTorch C++，不呼叫 Python。
  使用者自行下載官方 Apache-2.0 權重後，用本腳本轉成 TorchScript，
  放到 %LOCALAPPDATA%\\VzAiStudio\\models\\detr\\。

轉檔策略：
  - 保留官方 COCO 80 類原始分類頭，不在轉檔時改類別數。
  - 保留 3 通道輸入；灰階 1ch（第一層 3→1 平均）改由 LibTorch 載入時處理。
  - 另外匯出訓練用模組：輸出最終層、各 decoder 層、D-FINE pre 層與編碼器
    top-k 的分類／框，供 LibTorch 計算含匈牙利匹配的輔助損失。
  - 訓練用模組關閉 denoising 與多尺度，避免描跡時需要標註 targets。
  - 微調依官方 DETR 做法凍結 BatchNorm 在 eval，避免描跡把 BN 固定成 training=True。
  - D-FINE 的 anchors 一律依 batch 重複，讓 batch>1 也能前向。

限制：
  - 只接受官方發布的 COCO 權重（見 WEIGHTS 表）。
  - 拒絕 Ultralytics 權重與程式。
  - 不把權重寫進 git。
  - Objects365 權重不在允許清單（資料集條款另計）。

範例：
  python tools/convert_detr_torchscript.py --family rtdetr --variant r18vd
  python tools/convert_detr_torchscript.py --family dfine --variant n
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import sys
import types
from pathlib import Path

WEIGHTS = {
    ("rtdetr", "r18vd"): {
        "file": "rtdetr_r18vd_dec3_6x_coco_from_paddle.pth",
        "url": "https://github.com/lyuwenyu/storage/releases/download/v0.1/rtdetr_r18vd_dec3_6x_coco_from_paddle.pth",
        "sha256": "3ba8b5c909c9a1c4f21e96d0a7251ab1a485093955ca327d0061fef8d33c66f0",
        "license": "Apache-2.0",
        "repo": "https://github.com/lyuwenyu/RT-DETR",
        "config": "rtdetr_pytorch/configs/rtdetr/rtdetr_r18vd_6x_coco.yml",
        "src_root": "rtdetr_pytorch",
        "arch": "RtDetrR18",
    },
    ("dfine", "n"): {
        "file": "dfine_n_coco.pth",
        "url": "https://github.com/Peterande/storage/releases/download/dfinev1.0/dfine_n_coco.pth",
        "sha256": "41973938d2784d38a9836990d805b8392855ebf611aba55f0f7add90e110744c",
        "license": "Apache-2.0",
        "repo": "https://github.com/Peterande/D-FINE",
        "config": "configs/dfine/dfine_hgnetv2_n_coco.yml",
        "src_root": ".",
        "arch": "DFineN",
    },
}


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def default_models_dir() -> Path:
    env = os.environ.get("VZ_DETR_MODELS_DIR", "").strip()
    if env:
        return Path(env)
    local = os.environ.get("LOCALAPPDATA")
    if local:
        return Path(local) / "VzAiStudio" / "models" / "detr"
    return Path.home() / ".local" / "share" / "VzAiStudio" / "models" / "detr"


def reject_ultralytics(path: Path) -> None:
    text = str(path).lower()
    if "ultralytics" in text or "yolo" in path.name.lower():
        raise SystemExit("拒絕 Ultralytics／YOLO 權重。VzAiStudio 只接受官方 RT-DETR／D-FINE Apache-2.0 權重。")


def ensure_repo(family: str, repo_arg: str | None) -> Path:
    if repo_arg:
        p = Path(repo_arg).resolve()
        if not p.exists():
            raise SystemExit(f"找不到官方原始碼目錄：{p}")
        return p
    env_key = "VZ_RTDETR_REPO" if family == "rtdetr" else "VZ_DFINE_REPO"
    env = os.environ.get(env_key, "").strip()
    if env and Path(env).exists():
        return Path(env).resolve()
    cache = Path.home() / ".cache" / "VzAiStudio" / "upstream"
    cache.mkdir(parents=True, exist_ok=True)
    name = "RT-DETR" if family == "rtdetr" else "D-FINE"
    dest = cache / name
    if dest.exists():
        return dest
    url = "https://github.com/lyuwenyu/RT-DETR.git" if family == "rtdetr" else "https://github.com/Peterande/D-FINE.git"
    print(f"正在下載官方原始碼（僅供轉換，不進入產品）：{url}")
    rc = os.system(f'git clone --depth 1 "{url}" "{dest}"')
    if rc != 0 or not dest.exists():
        raise SystemExit("下載官方原始碼失敗。請自行 clone 後用 --repo 指定。")
    return dest


def _ns(name: str, path: Path) -> None:
    m = types.ModuleType(name)
    m.__path__ = [str(path)]
    m.__package__ = name
    sys.modules[name] = m


def load_rtdetr(repo: Path, weights: Path):
    import torch

    src_parent = repo / "rtdetr_pytorch"
    for k in list(sys.modules):
        if k == "src" or k.startswith("src."):
            del sys.modules[k]
    _ns("src", src_parent / "src")
    from src.core import YAMLConfig  # type: ignore
    import src.nn  # noqa: F401
    import src.zoo  # noqa: F401

    cfg = YAMLConfig(str(src_parent / "configs/rtdetr/rtdetr_r18vd_6x_coco.yml"))
    if "PResNet" in cfg.yaml_cfg:
        cfg.yaml_cfg["PResNet"]["pretrained"] = False
    ckpt = torch.load(str(weights), map_location="cpu", weights_only=False)
    state = ckpt["ema"]["module"] if isinstance(ckpt, dict) and "ema" in ckpt else (
        ckpt["model"] if isinstance(ckpt, dict) and "model" in ckpt else ckpt
    )
    missing, unexpected = cfg.model.load_state_dict(state, strict=False)
    if missing or unexpected:
        raise SystemExit(f"RT-DETR 權重不相容：missing={len(missing)} unexpected={len(unexpected)}")
    return cfg.model


def load_dfine(repo: Path, weights: Path):
    import torch

    src_root = repo / "src"
    for k in list(sys.modules):
        if k == "src" or k.startswith("src."):
            del sys.modules[k]
    _ns("src", src_root)
    _ns("src.nn", src_root / "nn")
    _ns("src.zoo", src_root / "zoo")
    _ns("src.zoo.dfine", src_root / "zoo" / "dfine")
    from src.core import YAMLConfig  # type: ignore
    import src.nn.backbone  # noqa: F401
    import src.zoo.dfine.dfine  # noqa: F401
    import src.zoo.dfine.hybrid_encoder  # noqa: F401
    import src.zoo.dfine.dfine_decoder  # noqa: F401
    import src.zoo.dfine.postprocessor  # noqa: F401

    cfg = YAMLConfig(str(repo / "configs/dfine/dfine_hgnetv2_n_coco.yml"))
    if "HGNetv2" in cfg.yaml_cfg:
        cfg.yaml_cfg["HGNetv2"]["pretrained"] = False
    ckpt = torch.load(str(weights), map_location="cpu", weights_only=False)
    state = ckpt["ema"]["module"] if isinstance(ckpt, dict) and "ema" in ckpt else (
        ckpt["model"] if isinstance(ckpt, dict) and "model" in ckpt else ckpt
    )
    missing, unexpected = cfg.model.load_state_dict(state, strict=False)
    if missing or unexpected:
        raise SystemExit(f"D-FINE 權重不相容：missing={len(missing)} unexpected={len(unexpected)}")
    return cfg.model


def _check_pair(eager, traced, label: str) -> None:
    if len(eager) != len(traced):
        raise SystemExit(f"{label} 輸出個數不符：eager={len(eager)} trace={len(traced)}")
    worst = 0.0
    for a, b in zip(eager, traced):
        worst = max(worst, float((a - b).abs().max()))
    if worst > 1e-4:
        raise SystemExit(f"{label} 與原模型輸出差距過大：{worst}")


def export_infer(model, out_path: Path) -> None:
    import torch
    import torch.nn as nn

    class Wrap(nn.Module):
        def __init__(self, inner):
            super().__init__()
            self.m = inner

        def forward(self, images):
            out = self.m(images)
            return out["pred_logits"], out["pred_boxes"]

    deployed = model.deploy().eval()
    enable_dfine_dynamic_batch(deployed)
    wrap = Wrap(deployed).eval()
    example = torch.rand(1, 3, 640, 640)
    with torch.no_grad():
        traced = torch.jit.trace(wrap, example, strict=False)
        _check_pair(wrap(example), traced(example), "推論 TorchScript")
    out_path.parent.mkdir(parents=True, exist_ok=True)
    traced.save(str(out_path))


def disable_inplace_activations(model) -> None:
    """訓練描跡若留下 in-place 激活，第一步更新權重後下一輪前向會失敗。"""
    for module in model.modules():
        if hasattr(module, "inplace"):
            module.inplace = False


def freeze_batch_norm(model) -> int:
    """官方 DETR 微調凍結 BN。描跡前把 BN 設成 eval，推論才會用 running stats。"""
    import torch.nn as nn

    count = 0
    for module in model.modules():
        if isinstance(module, nn.modules.batchnorm._BatchNorm):
            module.eval()
            count += 1
    return count


def enable_dfine_dynamic_batch(model) -> None:
    """D-FINE 原本只在 batch>1 時重複 anchors；batch=1 描跡會把這段寫死，batch=2 就失敗。"""
    import types
    import torch

    decoder = getattr(model, "decoder", None)
    if decoder is None or getattr(decoder, "_vz_dynamic_batch", False):
        return
    if not hasattr(decoder, "_generate_anchors") or not hasattr(decoder, "_select_topk"):
        return

    def _get_decoder_input(self, memory, spatial_shapes, denoising_logits=None, denoising_bbox_unact=None):
        if self.training or self.eval_spatial_size is None:
            anchors, valid_mask = self._generate_anchors(spatial_shapes, device=memory.device)
        else:
            anchors = self.anchors
            valid_mask = self.valid_mask
        anchors = anchors.repeat(memory.shape[0], 1, 1)
        memory = valid_mask.to(memory.dtype) * memory
        output_memory = self.enc_output(memory)
        enc_outputs_logits = self.enc_score_head(output_memory)
        enc_topk_bboxes_list, enc_topk_logits_list = [], []
        enc_topk_memory, enc_topk_logits, enc_topk_anchors = self._select_topk(
            output_memory, enc_outputs_logits, anchors, self.num_queries
        )
        enc_topk_bbox_unact = self.enc_bbox_head(enc_topk_memory) + enc_topk_anchors
        if self.training:
            enc_topk_bboxes_list.append(torch.nn.functional.sigmoid(enc_topk_bbox_unact))
            enc_topk_logits_list.append(enc_topk_logits)
        if self.learn_query_content:
            content = self.tgt_embed.weight.unsqueeze(0).tile([memory.shape[0], 1, 1])
        else:
            content = enc_topk_memory.detach()
        enc_topk_bbox_unact = enc_topk_bbox_unact.detach()
        if denoising_bbox_unact is not None:
            enc_topk_bbox_unact = torch.concat([denoising_bbox_unact, enc_topk_bbox_unact], dim=1)
            content = torch.concat([denoising_logits, content], dim=1)
        return content, enc_topk_bbox_unact, enc_topk_bboxes_list, enc_topk_logits_list

    decoder._get_decoder_input = types.MethodType(_get_decoder_input, decoder)
    decoder._vz_dynamic_batch = True


def freeze_dfine_project(model) -> None:
    """把 D-FINE 積分投影固定成 buffer。訓練前向若每次重算 project，TorchScript 第二次反向會尺寸不符。"""
    decoder = getattr(model, "decoder", None)
    inner = getattr(decoder, "decoder", None)
    if inner is None or hasattr(inner, "project"):
        return
    if not hasattr(inner, "reg_max") or not hasattr(inner, "up") or not hasattr(inner, "reg_scale"):
        return
    from src.zoo.dfine.dfine_utils import weighting_function  # type: ignore

    project = weighting_function(inner.reg_max, inner.up, inner.reg_scale, deploy=True)
    inner.register_buffer("project", project)


def export_train(model, out_path: Path) -> int:
    import torch
    import torch.nn as nn

    class Wrap(nn.Module):
        def __init__(self, inner):
            super().__init__()
            self.m = inner

        def forward(self, images):
            out = self.m(images)
            tensors = [out["pred_logits"], out["pred_boxes"]]
            for aux in out.get("aux_outputs", []):
                tensors.extend([aux["pred_logits"], aux["pred_boxes"]])
            if "pre_outputs" in out:
                tensors.extend([out["pre_outputs"]["pred_logits"], out["pre_outputs"]["pred_boxes"]])
            for aux in out.get("enc_aux_outputs", []):
                tensors.extend([aux["pred_logits"], aux["pred_boxes"]])
            return tuple(tensors)

    # 關閉 denoising／多尺度，讓訓練前向只需影像、不必傳 targets。
    if hasattr(model, "multi_scale"):
        model.multi_scale = None
    if hasattr(model, "decoder") and hasattr(model.decoder, "num_denoising"):
        model.decoder.num_denoising = 0
    disable_inplace_activations(model)
    freeze_dfine_project(model)
    enable_dfine_dynamic_batch(model)
    model.train()
    wrap = Wrap(model).train()
    frozen = freeze_batch_norm(wrap)
    if frozen <= 0:
        raise SystemExit("訓練用模組找不到 BatchNorm，無法凍結。")
    example = torch.rand(1, 3, 640, 640)
    with torch.no_grad():
        eager = wrap(example)
        traced = torch.jit.trace(wrap, example, strict=False)
        _check_pair(eager, traced(example), "訓練 TorchScript")
    if len(eager) < 4 or len(eager) % 2 != 0:
        raise SystemExit(f"訓練輸出不足，沒有輔助層：{len(eager)}")
    out_path.parent.mkdir(parents=True, exist_ok=True)
    traced.save(str(out_path))
    return len(eager) // 2


def main() -> None:
    parser = argparse.ArgumentParser(description="把官方 RT-DETR／D-FINE COCO 權重轉成 TorchScript")
    parser.add_argument("--family", required=True, choices=["rtdetr", "dfine"])
    parser.add_argument("--variant", required=True, help="rtdetr 用 r18vd；dfine 用 n")
    parser.add_argument("--weights", help="官方 .pth 路徑；省略則到模型目錄尋找")
    parser.add_argument("--repo", help="官方原始碼目錄；省略則使用快取或自動 clone")
    parser.add_argument("--out-dir", help="輸出目錄，預設為 VzAiStudio detr 模型目錄")
    parser.add_argument("--skip-hash", action="store_true", help="僅供除錯；正式轉換不可略過 SHA256")
    args = parser.parse_args()

    key = (args.family, args.variant)
    if key not in WEIGHTS:
        raise SystemExit("目前轉換腳本只支援官方最小模型：RT-DETR r18vd、D-FINE n。")
    meta = WEIGHTS[key]

    models_dir = Path(args.out_dir) if args.out_dir else default_models_dir()
    models_dir.mkdir(parents=True, exist_ok=True)
    weights = Path(args.weights) if args.weights else models_dir / meta["file"]
    reject_ultralytics(weights)
    if not weights.exists():
        raise SystemExit(
            f"找不到官方權重：{weights}\n請自行下載：{meta['url']}\n放到：{models_dir}"
        )
    digest = sha256_file(weights)
    if not args.skip_hash and digest.lower() != meta["sha256"]:
        raise SystemExit(f"SHA256 不符。預期 {meta['sha256']}，實際 {digest}。已拒絕轉換。")

    repo = ensure_repo(args.family, args.repo)
    if args.family == "rtdetr":
        train_model = load_rtdetr(repo, weights)
        infer_model = load_rtdetr(repo, weights)
    else:
        train_model = load_dfine(repo, weights)
        infer_model = load_dfine(repo, weights)

    infer_name = f"{meta['arch']}.infer.torchscript.pt"
    train_name = f"{meta['arch']}.train.torchscript.pt"
    infer_path = models_dir / infer_name
    train_path = models_dir / train_name
    export_infer(infer_model, infer_path)
    groups = export_train(train_model, train_path)
    sidecar = {
        "architecture": meta["arch"],
        "family": args.family,
        "variant": args.variant,
        "channels": 3,
        "numClasses": 80,
        "inputWidth": 640,
        "inputHeight": 640,
        "sourceWeights": meta["file"],
        "sourceUrl": meta["url"],
        "sourceSha256": digest,
        "license": meta["license"],
        "repo": meta["repo"],
        "inferTorchscript": infer_name,
        "trainTorchscript": train_name,
        "trainOutputGroups": groups,
        "note": "保留 COCO 80 類與 3 通道。類別數與灰階由 LibTorch 載入時處理。訓練模組已凍結 BatchNorm。產品執行時不呼叫 Python。",
    }
    (models_dir / (infer_name + ".json")).write_text(json.dumps(sidecar, ensure_ascii=False, indent=2), encoding="utf-8")
    (models_dir / (train_name + ".json")).write_text(json.dumps(sidecar, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"已寫入 {infer_path}")
    print(f"已寫入 {train_path}")
    print(f"來源 {meta['url']}")
    print(f"授權 {meta['license']}  SHA256 {digest}")


if __name__ == "__main__":
    main()
