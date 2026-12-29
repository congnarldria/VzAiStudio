#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
一次性把官方 RT-DETR／D-FINE COCO 預訓練權重轉成 VzAiStudio 可用的 TorchScript。

用途：
  產品執行時只用 C# 與 LibTorch C++，不呼叫 Python。
  使用者自行下載官方 Apache-2.0 權重後，用本腳本轉成 TorchScript，
  放到 %LOCALAPPDATA%\\VzAiStudio\\models\\detr\\。

限制：
  - 只接受官方發布的 COCO 權重（見 WEIGHTS 表）。
  - 拒絕 Ultralytics 權重與程式。
  - 不把權重寫進 git。
  - Objects365 權重不在允許清單（資料集條款另計）。

範例：
  python tools/convert_detr_torchscript.py --family rtdetr --variant r18vd --channels 3 --num-classes 1
  python tools/convert_detr_torchscript.py --family dfine --variant n --channels 1 --num-classes 2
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


def load_rtdetr(repo: Path, config_rel: str, weights: Path):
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


def replace_class_heads(model, num_classes: int) -> None:
    import torch.nn as nn

    decoder = model.decoder
    hidden = decoder.enc_score_head.in_features
    decoder.num_classes = num_classes
    decoder.enc_score_head = nn.Linear(hidden, num_classes)
    new_heads = []
    for head in decoder.dec_score_head:
        if isinstance(head, nn.Linear):
            new_heads.append(nn.Linear(head.in_features, num_classes))
        else:
            new_heads.append(head)
    decoder.dec_score_head = nn.ModuleList(new_heads)
    if hasattr(decoder, "denoising_class_embed") and isinstance(decoder.denoising_class_embed, nn.Embedding):
        decoder.denoising_class_embed = nn.Embedding(num_classes + 1, hidden, padding_idx=num_classes)
    bias = -4.595  # 約等於先驗機率 0.01 的 logit
    nn.init.constant_(decoder.enc_score_head.bias, bias)
    for head in decoder.dec_score_head:
        if isinstance(head, nn.Linear):
            nn.init.constant_(head.bias, bias)


def convert_first_conv_to_gray(model) -> None:
    import torch
    import torch.nn as nn

    for module in model.modules():
        if isinstance(module, nn.Conv2d) and module.in_channels == 3:
            weight = module.weight.data.mean(dim=1, keepdim=True)
            new = nn.Conv2d(
                1,
                module.out_channels,
                kernel_size=module.kernel_size,
                stride=module.stride,
                padding=module.padding,
                dilation=module.dilation,
                groups=module.groups,
                bias=module.bias is not None,
                padding_mode=module.padding_mode,
            )
            new.weight.data.copy_(weight)
            if module.bias is not None:
                new.bias.data.copy_(module.bias.data)
            # 以模組樹搜尋並替換第一個 3 通道卷積
            _replace_module(model, module, new)
            return
    raise SystemExit("找不到輸入通道為 3 的第一層卷積，無法改成灰階。")


def _replace_module(root, target, replacement) -> bool:
    for name, child in root.named_children():
        if child is target:
            setattr(root, name, replacement)
            return True
        if _replace_module(child, target, replacement):
            return True
    return False


def export_torchscript(model, channels: int, out_path: Path) -> None:
    import torch
    import torch.nn as nn

    class Wrap(nn.Module):
        def __init__(self, inner):
            super().__init__()
            self.m = inner

        def forward(self, images):
            out = self.m(images)
            return out["pred_logits"], out["pred_boxes"]

    model = model.deploy().eval()
    wrap = Wrap(model).eval()
    example = torch.rand(1, channels, 640, 640)
    with torch.no_grad():
        traced = torch.jit.trace(wrap, example, strict=False)
        eager = wrap(example)
        got = traced(example)
        diff = max(float((got[0] - eager[0]).abs().max()), float((got[1] - eager[1]).abs().max()))
        if diff > 1e-4:
            raise SystemExit(f"TorchScript 與原模型輸出差距過大：{diff}")
    out_path.parent.mkdir(parents=True, exist_ok=True)
    traced.save(str(out_path))


def main() -> None:
    parser = argparse.ArgumentParser(description="把官方 RT-DETR／D-FINE COCO 權重轉成 TorchScript")
    parser.add_argument("--family", required=True, choices=["rtdetr", "dfine"])
    parser.add_argument("--variant", required=True, help="rtdetr 用 r18vd；dfine 用 n")
    parser.add_argument("--weights", help="官方 .pth 路徑；省略則到模型目錄尋找")
    parser.add_argument("--repo", help="官方原始碼目錄；省略則使用快取或自動 clone")
    parser.add_argument("--channels", type=int, default=3, choices=[1, 3])
    parser.add_argument("--num-classes", type=int, default=80)
    parser.add_argument("--out-dir", help="輸出目錄，預設為 VzAiStudio detr 模型目錄")
    parser.add_argument("--skip-hash", action="store_true", help="僅供除錯；正式轉換不可略過 SHA256")
    args = parser.parse_args()

    key = (args.family, args.variant)
    if key not in WEIGHTS:
        raise SystemExit("目前轉換腳本只支援官方最小模型：RT-DETR r18vd、D-FINE n。")
    meta = WEIGHTS[key]
    if args.num_classes < 1 or args.num_classes > 254:
        raise SystemExit("類別數須介於 1～254。")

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
        model = load_rtdetr(repo, meta["config"], weights)
    else:
        model = load_dfine(repo, weights)

    if args.num_classes != 80:
        replace_class_heads(model, args.num_classes)
    if args.channels == 1:
        convert_first_conv_to_gray(model)

    out_name = f"{meta['arch']}_c{args.num_classes}_ch{args.channels}.torchscript.pt"
    out_path = models_dir / out_name
    export_torchscript(model, args.channels, out_path)
    sidecar = {
        "architecture": meta["arch"],
        "family": args.family,
        "variant": args.variant,
        "channels": args.channels,
        "numClasses": args.num_classes,
        "inputWidth": 640,
        "inputHeight": 640,
        "sourceWeights": meta["file"],
        "sourceUrl": meta["url"],
        "sourceSha256": digest,
        "license": meta["license"],
        "repo": meta["repo"],
        "torchscript": out_name,
        "note": "一次性轉換產物。產品執行時只以 LibTorch 載入此 TorchScript，不呼叫 Python。",
    }
    (models_dir / (out_name + ".json")).write_text(json.dumps(sidecar, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"已寫入 {out_path}")
    print(f"來源 {meta['url']}")
    print(f"授權 {meta['license']}  SHA256 {digest}")


if __name__ == "__main__":
    main()
