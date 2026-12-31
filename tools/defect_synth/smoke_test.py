# -*- coding: utf-8 -*-
"""小圖、少步數、可 mock 的冒煙測試。不跑正式 LoRA 訓練。"""
from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
import tempfile
from pathlib import Path

from PIL import Image, ImageDraw


def write_gray_ok(path: Path) -> None:
    im = Image.new("L", (64, 48), 30)
    dr = ImageDraw.Draw(im)
    dr.rectangle((8, 6, 56, 42), fill=140)
    for y in range(10, 40, 3):
        dr.line((12, y, 52, y), fill=190)
    im.save(path)


def write_rust_ok(path: Path) -> None:
    im = Image.new("RGB", (64, 48), (20, 20, 20))
    dr = ImageDraw.Draw(im)
    dr.ellipse((10, 8, 54, 40), fill=(150, 150, 148))
    im.save(path)


def write_defect(path: Path, mask_path: Path, rust: bool) -> None:
    if rust:
        im = Image.new("RGB", (64, 48), (140, 140, 138))
        dr = ImageDraw.Draw(im)
        dr.ellipse((24, 16, 40, 32), fill=(96, 50, 24))
    else:
        im = Image.new("L", (64, 48), 140)
        dr = ImageDraw.Draw(im)
        dr.ellipse((22, 18, 42, 30), fill=40)
    im.save(path)
    m = Image.new("L", (64, 48), 0)
    ImageDraw.Draw(m).ellipse((22, 16, 42, 32), fill=255)
    m.save(mask_path)


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", default="")
    args = parser.parse_args()
    here = Path(__file__).resolve().parent
    with tempfile.TemporaryDirectory(prefix="vzsynth_smoke_") as tmp:
        tmp_path = Path(tmp)
        ok = tmp_path / "ok"
        ng = tmp_path / "ng"
        out = tmp_path / "out"
        ok.mkdir(); ng.mkdir(); out.mkdir()
        write_gray_ok(ok / "ok_thread.bmp")
        write_defect(ng / "ng_thread.bmp", ng / "ng_thread.mask.png", rust=False)
        root = args.root or str(tmp_path / "models")
        Path(root).mkdir(parents=True, exist_ok=True)

        env = os.environ.copy()
        env["PYTHONUTF8"] = "1"
        env["PYTHONIOENCODING"] = "utf-8"
        train = subprocess.run(
            [sys.executable, str(here / "train_lora.py"), "--dataset", str(ng), "--kind", "thread",
             "--root", root, "--steps", "2", "--smoke", "--mock"],
            check=False, capture_output=True, text=True, encoding="utf-8", errors="replace", env=env,
        )
        if train.returncode != 0:
            raise SystemExit("train smoke failed:\n" + train.stdout + train.stderr)

        infer = subprocess.run(
            [sys.executable, str(here / "infer_inpaint.py"),
             "--image", str(ok / "ok_thread.bmp"),
             "--mask", str(ng / "ng_thread.mask.png"),
             "--output", str(out / "synth_ok_thread.bmp"),
             "--kind", "thread", "--root", root, "--mock"],
            check=False, capture_output=True, text=True, encoding="utf-8", errors="replace", env=env,
        )
        if infer.returncode != 0:
            raise SystemExit("infer smoke failed:\n" + infer.stdout + infer.stderr)
        if not (out / "synth_ok_thread.bmp").exists():
            raise SystemExit("missing synth output")
        info = json.loads((Path(root) / "lora" / "thread" / "smoke_train.json").read_text(encoding="utf-8"))
        if not info.get("mock"):
            raise SystemExit("smoke train was not mock")
        print("smoke ok")


if __name__ == "__main__":
    main()
