#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
在 Linux／Windows 呼叫原生 vz_run_detr_self_test。

用途：產品執行時不依賴本腳本。雲端或本機可用它跑 DETR 梯度、合成資料收斂
與 BatchNorm 推論一致性測試。需要已建置的 VzAiStudio.Native 與轉好的 TorchScript。

範例：
  python tools/run_detr_self_test.py --native /tmp/vz-native-debug/VzAiStudio.Native.so --models /tmp/vz-detr-models --work /tmp/vz-detr-self
"""

from __future__ import annotations

import argparse
import ctypes
import json
import os
from pathlib import Path


def main() -> None:
    parser = argparse.ArgumentParser(description="執行 DETR 原生自我測試")
    parser.add_argument("--native", required=True, help="VzAiStudio.Native.so／.dll 路徑")
    parser.add_argument("--models", required=True, help="含 train.torchscript.pt 的模型目錄")
    parser.add_argument("--work", required=True, help="測試工作目錄")
    args = parser.parse_args()

    lib = ctypes.CDLL(str(Path(args.native).resolve()))
    lib.vz_run_detr_self_test.argtypes = [ctypes.c_char_p, ctypes.POINTER(ctypes.c_char_p)]
    lib.vz_run_detr_self_test.restype = ctypes.c_int
    lib.vz_get_last_error.restype = ctypes.c_char_p
    lib.vz_free_string.argtypes = [ctypes.c_char_p]

    Path(args.work).mkdir(parents=True, exist_ok=True)
    payload = json.dumps(
        {"workDir": str(Path(args.work).resolve()), "modelsDir": str(Path(args.models).resolve()), "device": "cpu"},
        ensure_ascii=False,
    )
    out = ctypes.c_char_p()
    rc = lib.vz_run_detr_self_test(payload.encode("utf-8"), ctypes.byref(out))
    text = out.value.decode("utf-8") if out.value else ""
    err = lib.vz_get_last_error().decode("utf-8") if lib.vz_get_last_error() else ""
    if out.value:
        lib.vz_free_string(out)
    if rc != 0:
        raise SystemExit(err or text or f"DETR 自我測試失敗，回傳碼 {rc}")
    print(text)


if __name__ == "__main__":
    main()
