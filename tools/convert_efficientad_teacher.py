#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
一次性把 Anomalib 提供的 EfficientAD teacher PDN（.pth）轉成 VzAiStudio 可讀的 .vzead。

用途：
  產品執行時不使用 Python。使用者自行下載授權允許商用的權重後，在本機執行本腳本，
  把輸出放到 %LOCALAPPDATA%\\VzAiStudio\\models\\efficientad\\。

允許的來源（請逐一核對授權）：
  Anomalib Apache-2.0 釋出的 efficientad_pretrained_weights.zip
  https://github.com/open-edge-platform/anomalib/releases/download/efficientad_pretrained_weights/efficientad_pretrained_weights.zip
  SHA256 c09aeaa2b33f244b3261a5efdaeae8f8284a949470a4c5a526c61275fe62684a
  內含 pretrained_teacher_small.pth、pretrained_teacher_medium.pth。
  權重來源可追溯至 Apache-2.0 的 nelson1425/EfficientAD。

不要把 .pth／.vzead 提交進 git。
"""

from __future__ import annotations

import argparse
import hashlib
import json
import struct
import sys
from pathlib import Path

MAGIC = b"VZEFFAD1"
EXPECTED_ZIP_SHA256 = "c09aeaa2b33f244b3261a5efdaeae8f8284a949470a4c5a526c61275fe62684a"
EXPECTED_PTH = {
    "small": "a16ded54719674435576aee641152616a640dfc6dc2b83115dab6e226610ae7d",
    "medium": "f7356663c8e00ada12ae01fb8c8aad0a1de2f800f8eadf252a46d29bbdfdf718",
}


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def write_container(path: Path, meta: dict, tensors: list[tuple[str, "object"]]) -> None:
    import numpy as np

    desc = []
    blobs = []
    for name, tensor in tensors:
        arr = tensor.detach().cpu().contiguous().float().numpy()
        desc.append({"name": name, "shape": list(arr.shape)})
        blobs.append(np.asarray(arr, dtype="<f4").tobytes())
    meta = dict(meta)
    meta["tensors"] = desc
    header = json.dumps(meta, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(path.suffix + ".part")
    with tmp.open("wb") as f:
        f.write(MAGIC)
        f.write(struct.pack("<I", len(header)))
        f.write(header)
        for b in blobs:
            f.write(b)
    tmp.replace(path)


def convert_pth(src: Path, dst: Path, model_size: str) -> None:
    import torch

    digest = sha256_file(src)
    expected = EXPECTED_PTH.get(model_size)
    if expected and digest != expected:
        raise SystemExit(f"{src} 的 SHA256 為 {digest}，與已記錄的 {expected} 不符，已停止轉換。")
    state = torch.load(src, map_location="cpu", weights_only=True)
    if not isinstance(state, dict):
        raise SystemExit(f"{src} 不是 state dict。")
    tensors = []
    for key, value in state.items():
        name = key[7:] if key.startswith("module.") else key
        tensors.append((name, value))
    write_container(
        dst,
        {
            "kind": "vz-efficientad-teacher",
            "version": 1,
            "modelSize": model_size,
            "sourceSha256": digest,
        },
        tensors,
    )
    print(f"已寫入 {dst}  SHA256={sha256_file(dst)}")


def main() -> int:
    p = argparse.ArgumentParser(description="將 EfficientAD teacher .pth 轉成 .vzead")
    p.add_argument("--pth", type=Path, help="pretrained_teacher_small.pth 或 pretrained_teacher_medium.pth")
    p.add_argument("--size", choices=["small", "medium"], help="模型尺寸；省略時由檔名推斷")
    p.add_argument("--out", type=Path, help="輸出 .vzead 路徑")
    p.add_argument("--zip", type=Path, help="可選：先核對官方 zip 的 SHA256")
    args = p.parse_args()
    if args.zip:
        digest = sha256_file(args.zip)
        if digest != EXPECTED_ZIP_SHA256:
            raise SystemExit(f"zip SHA256 為 {digest}，預期 {EXPECTED_ZIP_SHA256}")
        print("zip SHA256 相符。")
        if not args.pth:
            return 0
    if not args.pth:
        p.error("請指定 --pth")
    size = args.size
    if size is None:
        name = args.pth.name.lower()
        size = "medium" if "medium" in name else "small" if "small" in name else None
    if size is None:
        raise SystemExit("無法從檔名判斷尺寸，請加上 --size small 或 --size medium")
    out = args.out or Path(f"teacher_{size}.vzead")
    convert_pth(args.pth, out, size)
    return 0


if __name__ == "__main__":
    sys.exit(main())
