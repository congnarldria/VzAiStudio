#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
一次性把官方 Ultralytics YOLO11 權重轉成 VzAiStudio 可用的 TorchScript。

用途：
  產品執行時只用 C# 與 LibTorch C++，不呼叫 Python，也不依賴 ultralytics。
  使用者自行下載官方 YOLO11 權重後，用本腳本轉成 TorchScript，
  放到 %LOCALAPPDATA%\\VzAiStudio\\models\\yolo\\。

轉檔策略：
  - 保留官方 COCO 80 類原始分類頭，不在轉檔時改類別數。
  - 保留 3 通道輸入；灰階 1ch（第一層 3→1 平均）改由 LibTorch 載入時處理。
  - 推論用與訓練用都輸出未解碼的原始頭：boxes（DFL 分布）、scores；
    分割再加 mask_coefficient 與 proto。DFL 解碼、NMS 與 mask 組合在 LibTorch C++ 完成。
  - 訓練用模組關閉 in-place 激活，避免第一步更新權重後下一輪前向失敗。
  - 訓練用模組在 train 模式描跡，BatchNorm 的 training 旗標會被寫死；推論必須用 eval 模式描跡的 infer 產物。

授權：
  Ultralytics YOLO11 程式碼與權重為 AGPL-3.0。本倉庫也是 AGPL-3.0。

限制：
  - 只接受官方發布的 yolo11n／yolo11s／yolo11n-seg／yolo11s-seg（見 WEIGHTS 表）。
  - 不把權重寫進 git。

範例：
  python tools/convert_yolo_torchscript.py --variant n
  python tools/convert_yolo_torchscript.py --variant s
  python tools/convert_yolo_torchscript.py --variant n-seg
  python tools/convert_yolo_torchscript.py --variant s-seg
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import sys
from pathlib import Path

WEIGHTS = {
    "n": {
        "file": "yolo11n.pt",
        "url": "https://github.com/ultralytics/assets/releases/download/v8.3.0/yolo11n.pt",
        "sha256": "0ebbc80d4a7680d14987a577cd21342b65ecfd94632bd9a8da63ae6417644ee1",
        "arch": "Yolo11n",
        "task": "detect",
        "license": "AGPL-3.0",
        "repo": "https://github.com/ultralytics/ultralytics",
    },
    "s": {
        "file": "yolo11s.pt",
        "url": "https://github.com/ultralytics/assets/releases/download/v8.3.0/yolo11s.pt",
        "sha256": "85a76fe86dd8afe384648546b56a7a78580c7cb7b404fc595f97969322d502d5",
        "arch": "Yolo11s",
        "task": "detect",
        "license": "AGPL-3.0",
        "repo": "https://github.com/ultralytics/ultralytics",
    },
    "n-seg": {
        "file": "yolo11n-seg.pt",
        "url": "https://github.com/ultralytics/assets/releases/download/v8.3.0/yolo11n-seg.pt",
        "sha256": "55ed65c56c91713d23e8402371c6c49a6fd84f257f7dce452e8d70e41dcbe152",
        "arch": "Yolo11nSeg",
        "task": "segment",
        "license": "AGPL-3.0",
        "repo": "https://github.com/ultralytics/ultralytics",
    },
    "s-seg": {
        "file": "yolo11s-seg.pt",
        "url": "https://github.com/ultralytics/assets/releases/download/v8.3.0/yolo11s-seg.pt",
        "sha256": "1caa81c0195412efa411b632bcfb8c184939dddb6ae41f6a80c41b211ff257c3",
        "arch": "Yolo11sSeg",
        "task": "segment",
        "license": "AGPL-3.0",
        "repo": "https://github.com/ultralytics/ultralytics",
    },
}


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def default_models_dir() -> Path:
    env = os.environ.get("VZ_YOLO_MODELS_DIR", "").strip()
    if env:
        return Path(env)
    local = os.environ.get("LOCALAPPDATA")
    if local:
        return Path(local) / "VzAiStudio" / "models" / "yolo"
    return Path.home() / ".local" / "share" / "VzAiStudio" / "models" / "yolo"


def download_weights(url: str, dest: Path) -> None:
    dest.parent.mkdir(parents=True, exist_ok=True)
    print(f"正在下載官方權重：{url}")
    try:
        from urllib.request import urlretrieve

        urlretrieve(url, dest)
    except Exception as ex:  # noqa: BLE001
        raise SystemExit(f"下載官方權重失敗：{ex}\n請自行下載：{url}\n放到：{dest}") from ex


def disable_inplace_activations(model) -> None:
    """訓練描跡若留下 in-place 激活，第一步更新權重後下一輪前向會失敗。"""
    for module in model.modules():
        if hasattr(module, "inplace"):
            module.inplace = False


def _as_dict(out):
    if isinstance(out, dict):
        return out
    if isinstance(out, (list, tuple)) and len(out) >= 2 and isinstance(out[1], dict):
        return out[1]
    raise SystemExit(f"YOLO11 前向輸出格式無法辨識：{type(out)}")


def _check_pair(eager, traced, label: str) -> None:
    if len(eager) != len(traced):
        raise SystemExit(f"{label} 輸出個數不符：eager={len(eager)} trace={len(traced)}")
    worst = 0.0
    for a, b in zip(eager, traced):
        worst = max(worst, float((a - b).abs().max()))
    if worst > 1e-4:
        raise SystemExit(f"{label} 與原模型輸出差距過大：{worst}")


def load_yolo(weights: Path):
    try:
        from ultralytics import YOLO
    except ImportError as ex:
        raise SystemExit(
            "轉檔需要 ultralytics 與 PyTorch 2.9.1。請先：pip install -r tools/requirements-yolo-convert.txt"
        ) from ex

    model = YOLO(str(weights))
    inner = model.model
    inner.float()
    disable_inplace_activations(inner)
    for p in inner.parameters():
        p.requires_grad_(True)
    return inner


def _head_inputs(model, images):
    """跑到 Detect／Segment 之前，取出三個尺度特徵。不走 Detect.forward，避免把 nc／no 寫死在 TorchScript。"""
    y = []
    x = images
    seq = model.model
    for m in seq[:-1]:
        if m.f != -1:
            x = y[m.f] if isinstance(m.f, int) else [x if j == -1 else y[j] for j in m.f]
        x = m(x)
        y.append(x if m.i in model.save else None)
    head = seq[-1]
    feats = [y[j] for j in head.f]
    return feats, head


def make_wrapper(inner, task: str):
    import torch
    import torch.nn as nn

    class DetectWrap(nn.Module):
        def __init__(self, m):
            super().__init__()
            self.m = m

        def forward(self, images):
            feats, head = _head_inputs(self.m, images)
            boxes = []
            scores = []
            for i in range(head.nl):
                # flatten 保留分類通道為動態維度，訓練時才能依節點類別數重建最後一層卷積。
                boxes.append(head.cv2[i](feats[i]).flatten(2))
                scores.append(head.cv3[i](feats[i]).flatten(2))
            return torch.cat(boxes, 2), torch.cat(scores, 2)

    class SegmentWrap(nn.Module):
        def __init__(self, m):
            super().__init__()
            self.m = m

        def forward(self, images):
            feats, head = _head_inputs(self.m, images)
            boxes = []
            scores = []
            coeffs = []
            for i in range(head.nl):
                boxes.append(head.cv2[i](feats[i]).flatten(2))
                scores.append(head.cv3[i](feats[i]).flatten(2))
                coeffs.append(head.cv4[i](feats[i]).flatten(2))
            proto = head.proto(feats[0])
            return torch.cat(boxes, 2), torch.cat(scores, 2), torch.cat(coeffs, 2), proto

    return SegmentWrap(inner) if task == "segment" else DetectWrap(inner)


def export_module(inner, task: str, train: bool, out_path: Path) -> int:
    import torch

    wrap = make_wrapper(inner, task)
    if train:
        inner.train()
        wrap.train()
    else:
        inner.eval()
        wrap.eval()
    example = torch.rand(1, 3, 640, 640)
    # 訓練模組必須在啟用梯度下記錄，否則 LibTorch 微調無法反向傳播。
    traced = torch.jit.trace(wrap, example, strict=False)
    with torch.no_grad():
        eager = wrap(example)
        _check_pair(eager, traced(example), "訓練 TorchScript" if train else "推論 TorchScript")
    if train:
        traced.train()
        probe = traced(example)
        loss = sum(t.float().mean() for t in probe)
        loss.backward()
        nonzero = 0
        for p in traced.parameters():
            if p.grad is not None and float(p.grad.abs().sum()) > 0:
                nonzero += 1
        if nonzero <= 0:
            raise SystemExit("訓練用 TorchScript 反向傳播後沒有非零梯度，已拒絕寫入。")
    out_path.parent.mkdir(parents=True, exist_ok=True)
    traced.save(str(out_path))
    return len(eager)


def main() -> None:
    parser = argparse.ArgumentParser(description="把官方 Ultralytics YOLO11 權重轉成 TorchScript")
    parser.add_argument("--variant", required=True, choices=["n", "s", "n-seg", "s-seg"])
    parser.add_argument("--weights", help="官方 .pt 路徑；省略則到模型目錄尋找或下載")
    parser.add_argument("--out-dir", help="輸出目錄，預設為 VzAiStudio yolo 模型目錄")
    parser.add_argument("--skip-hash", action="store_true", help="僅供除錯；正式轉換不可略過 SHA256")
    parser.add_argument("--download", action="store_true", help="找不到權重時從官方網址下載")
    args = parser.parse_args()

    meta = WEIGHTS[args.variant]
    models_dir = Path(args.out_dir) if args.out_dir else default_models_dir()
    models_dir.mkdir(parents=True, exist_ok=True)
    weights = Path(args.weights) if args.weights else models_dir / meta["file"]
    if not weights.exists():
        if args.download or not args.weights:
            download_weights(meta["url"], weights)
        else:
            raise SystemExit(f"找不到官方權重：{weights}\n請自行下載：{meta['url']}\n放到：{models_dir}")
    digest = sha256_file(weights)
    if not args.skip_hash and digest.lower() != meta["sha256"]:
        raise SystemExit(f"SHA256 不符。預期 {meta['sha256']}，實際 {digest}。已拒絕轉換。")

    infer_model = load_yolo(weights)
    train_model = load_yolo(weights)
    infer_name = f"{meta['arch']}.infer.torchscript.pt"
    train_name = f"{meta['arch']}.train.torchscript.pt"
    infer_path = models_dir / infer_name
    train_path = models_dir / train_name
    infer_outs = export_module(infer_model, meta["task"], False, infer_path)
    train_outs = export_module(train_model, meta["task"], True, train_path)
    sidecar = {
        "architecture": meta["arch"],
        "variant": args.variant,
        "task": meta["task"],
        "channels": 3,
        "numClasses": 80,
        "inputWidth": 640,
        "inputHeight": 640,
        "regMax": 16,
        "maskPrototypes": 32 if meta["task"] == "segment" else 0,
        "sourceWeights": meta["file"],
        "sourceUrl": meta["url"],
        "sourceSha256": digest,
        "license": meta["license"],
        "repo": meta["repo"],
        "inferTorchscript": infer_name,
        "trainTorchscript": train_name,
        "inferOutputs": infer_outs,
        "trainOutputs": train_outs,
        "note": "保留 COCO 80 類與 3 通道。類別數與灰階由 LibTorch 載入時處理。產品執行時不呼叫 Python／ultralytics。Ultralytics 程式碼與權重為 AGPL-3.0。",
    }
    (models_dir / (infer_name + ".json")).write_text(json.dumps(sidecar, ensure_ascii=False, indent=2), encoding="utf-8")
    (models_dir / (train_name + ".json")).write_text(json.dumps(sidecar, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"已寫入 {infer_path}")
    print(f"已寫入 {train_path}")
    print(f"來源 {meta['url']}")
    print(f"授權 {meta['license']}  SHA256 {digest}")


if __name__ == "__main__":
    main()
