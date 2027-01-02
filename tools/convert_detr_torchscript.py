#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""
一次性把官方六大即時 DETR 系列預訓練權重轉成 VzAiStudio 可用的 TorchScript：
  - RT-DETR v1（r18vd）
  - RT-DETRv2（r18vd／r34vd／r50vd／r101vd）
  - D-FINE（n／s／m／l／x）
  - DEIM v1（n／s／m／l／x）
  - RT-DETRv4（s／m／l／x）
  - RF-DETR 檢測（nano／small／medium／large；及 PML-1.0 的 atto／femto／pico／xlarge／2xlarge）
  - RF-DETR-Seg 分割（nano／small／medium／large／xlarge／2xlarge）
  - LW-DETR（tiny／small／medium／large／xlarge，走純 PyTorch deformable attention fallback）

用途：
  產品執行時只用 C# 與 LibTorch C++，不呼叫 Python。
  使用者自行下載官方權重到 D:\Models\DETR\<family>\weights 或
  %LOCALAPPDATA%\VzAiStudio\models\detr\，再用本腳本一次性轉成 TorchScript。

轉檔策略：
  - 保留官方 COCO 原始分類頭，不在轉檔時改類別數；LibTorch 載入時依節點類別數重建。
  - 保留 3 通道輸入；灰階 1 通道（第一層 3→1 平均）改由 LibTorch 載入時處理。
  - RF-DETR／LW-DETR 將 ImageNet mean/std 折進第一層 patch embedding 卷積（padding=0，數學完全等價），
    讓推論與訓練皆吃 [0, 1] 張量，且 1 通道灰階平均後仍保持正確正規化。
  - RT-DETRv4 於描跡前自動將 hybrid_encoder 的 pos_embed 屬性註冊為 buffer，修正官方 repo 在 GPU 上的裝置錯配。
  - LW-DETR 自動注入純 PyTorch ms_deform_attn_core_pytorch，無須編譯 CUDA 擴充即可轉成 TorchScript。
  - 轉檔完成後自動驗證 eager vs TorchScript 誤差 (< 1e-4)、batch=2 動態批次，以及
    stage5-detrfix（vz_jit_device.cpp）無殘留不可改寫 device 常數的檢查。
  - 拒絕 Ultralytics 權重與程式（本腳本專供 DETR 系列）。

範例：
  python tools/convert_detr_torchscript.py --family rtdetr --variant r18vd
  python tools/convert_detr_torchscript.py --family dfine --variant n
  python tools/convert_detr_torchscript.py --family dfine --variant m
  python tools/convert_detr_torchscript.py --family deim --variant s
  python tools/convert_detr_torchscript.py --family rtdetrv2 --variant r18vd
  python tools/convert_detr_torchscript.py --family rtdetrv4 --variant s
  python tools/convert_detr_torchscript.py --family rfdetr --variant small
  python tools/convert_detr_torchscript.py --family rfdetr-seg --variant nano
  python tools/convert_detr_torchscript.py --family lwdetr --variant tiny
"""

from __future__ import annotations

import argparse
import copy
import hashlib
import inspect
import json
import os
import sys
import types
from pathlib import Path

IMAGENET_MEAN = (0.485, 0.456, 0.406)
IMAGENET_STD = (0.229, 0.224, 0.225)

WEIGHTS = {
    # === RT-DETR v1 ===
    ("rtdetr", "r18vd"): {
        "file": "rtdetr_r18vd_dec3_6x_coco_from_paddle.pth",
        "url": "https://github.com/lyuwenyu/storage/releases/download/v0.1/rtdetr_r18vd_dec3_6x_coco_from_paddle.pth",
        "sha256": "3ba8b5c909c9a1c4f21e96d0a7251ab1a485093955ca327d0061fef8d33c66f0",
        "license": "Apache-2.0",
        "repo": "https://github.com/lyuwenyu/RT-DETR",
        "ext_folder": "RT-DETRv2",
        "config": "rtdetr_pytorch/configs/rtdetr/rtdetr_r18vd_6x_coco.yml",
        "arch": "RtDetrR18",
        "res": 640,
    },
    # === D-FINE (COCO) ===
    ("dfine", "n"): {
        "file": "dfine_n_coco.pth",
        "url": "https://github.com/Peterande/storage/releases/download/dfinev1.0/dfine_n_coco.pth",
        "sha256": "41973938d2784d38a9836990d805b8392855ebf611aba55f0f7add90e110744c",
        "license": "Apache-2.0",
        "repo": "https://github.com/Peterande/D-FINE",
        "ext_folder": "D-FINE",
        "config": "configs/dfine/dfine_hgnetv2_n_coco.yml",
        "arch": "DFineN",
        "res": 640,
    },
    ("dfine", "s"): {
        "file": "dfine_s_coco.pth",
        "url": "https://github.com/Peterande/storage/releases/download/dfinev1.0/dfine_s_coco.pth",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/Peterande/D-FINE",
        "ext_folder": "D-FINE",
        "config": "configs/dfine/dfine_hgnetv2_s_coco.yml",
        "arch": "DFineS",
        "res": 640,
    },
    ("dfine", "m"): {
        "file": "dfine_m_coco.pth",
        "url": "https://github.com/Peterande/storage/releases/download/dfinev1.0/dfine_m_coco.pth",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/Peterande/D-FINE",
        "ext_folder": "D-FINE",
        "config": "configs/dfine/dfine_hgnetv2_m_coco.yml",
        "arch": "DFineM",
        "res": 640,
    },
    ("dfine", "l"): {
        "file": "dfine_l_coco.pth",
        "url": "https://github.com/Peterande/storage/releases/download/dfinev1.0/dfine_l_coco.pth",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/Peterande/D-FINE",
        "ext_folder": "D-FINE",
        "config": "configs/dfine/dfine_hgnetv2_l_coco.yml",
        "arch": "DFineL",
        "res": 640,
    },
    ("dfine", "x"): {
        "file": "dfine_x_coco.pth",
        "url": "https://github.com/Peterande/storage/releases/download/dfinev1.0/dfine_x_coco.pth",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/Peterande/D-FINE",
        "ext_folder": "D-FINE",
        "config": "configs/dfine/dfine_hgnetv2_x_coco.yml",
        "arch": "DFineX",
        "res": 640,
    },
    # === DEIM v1 (D-FINE 骨幹 COCO 權重) ===
    ("deim", "n"): {
        "file": "deim_dfine_hgnetv2_n_coco.pth",
        "url": "https://drive.google.com/file/d/1ZPEhiU9nhW4M5jLnYOFwTSLQC1Ugf62e/view?usp=sharing",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/ShihuaHuang95/DEIM",
        "ext_folder": "DEIM",
        "config": "configs/deim_dfine/deim_hgnetv2_n_coco.yml",
        "arch": "DeimN",
        "res": 640,
    },
    ("deim", "s"): {
        "file": "deim_dfine_hgnetv2_s_coco.pth",
        "url": "https://drive.google.com/file/d/1tB8gVJNrfb6dhFvoHJECKOF5VpkthhfC/view?usp=drive_link",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/ShihuaHuang95/DEIM",
        "ext_folder": "DEIM",
        "config": "configs/deim_dfine/deim_hgnetv2_s_coco.yml",
        "arch": "DeimS",
        "res": 640,
    },
    ("deim", "m"): {
        "file": "deim_dfine_hgnetv2_m_coco.pth",
        "url": "https://drive.google.com/file/d/18Lj2a6UN6k_n_UzqnJyiaiLGpDzQQit8/view?usp=drive_link",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/ShihuaHuang95/DEIM",
        "ext_folder": "DEIM",
        "config": "configs/deim_dfine/deim_hgnetv2_m_coco.yml",
        "arch": "DeimM",
        "res": 640,
    },
    ("deim", "l"): {
        "file": "deim_dfine_hgnetv2_l_coco.pth",
        "url": "https://drive.google.com/file/d/1PIRf02XkrA2xAD3wEiKE2FaamZgSGTAr/view?usp=drive_link",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/ShihuaHuang95/DEIM",
        "ext_folder": "DEIM",
        "config": "configs/deim_dfine/deim_hgnetv2_l_coco.yml",
        "arch": "DeimL",
        "res": 640,
    },
    ("deim", "x"): {
        "file": "deim_dfine_hgnetv2_x_coco.pth",
        "url": "https://drive.google.com/file/d/1dPtbgtGgq1Oa7k_LgH1GXPelg1IVeu0j/view?usp=drive_link",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/ShihuaHuang95/DEIM",
        "ext_folder": "DEIM",
        "config": "configs/deim_dfine/deim_hgnetv2_x_coco.yml",
        "arch": "DeimX",
        "res": 640,
    },
    # === RT-DETRv2 ===
    ("rtdetrv2", "r18vd"): {
        "file": "rtdetrv2_r18vd_120e_coco_rerun_48.1.pth",
        "url": "https://github.com/lyuwenyu/storage/releases/download/v0.2/rtdetrv2_r18vd_120e_coco_rerun_48.1.pth",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/lyuwenyu/RT-DETR",
        "ext_folder": "RT-DETRv2",
        "config": "rtdetrv2_pytorch/configs/rtdetrv2/rtdetrv2_r18vd_120e_coco.yml",
        "arch": "RtDetrV2R18",
        "res": 640,
    },
    ("rtdetrv2", "r34vd"): {
        "file": "rtdetrv2_r34vd_120e_coco_ema.pth",
        "url": "https://github.com/lyuwenyu/storage/releases/download/v0.1/rtdetrv2_r34vd_120e_coco_ema.pth",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/lyuwenyu/RT-DETR",
        "ext_folder": "RT-DETRv2",
        "config": "rtdetrv2_pytorch/configs/rtdetrv2/rtdetrv2_r34vd_120e_coco.yml",
        "arch": "RtDetrV2R34",
        "res": 640,
    },
    ("rtdetrv2", "r50vd"): {
        "file": "rtdetrv2_r50vd_6x_coco_ema.pth",
        "url": "https://github.com/lyuwenyu/storage/releases/download/v0.1/rtdetrv2_r50vd_6x_coco_ema.pth",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/lyuwenyu/RT-DETR",
        "ext_folder": "RT-DETRv2",
        "config": "rtdetrv2_pytorch/configs/rtdetrv2/rtdetrv2_r50vd_6x_coco.yml",
        "arch": "RtDetrV2R50",
        "res": 640,
    },
    ("rtdetrv2", "r101vd"): {
        "file": "rtdetrv2_r101vd_6x_coco_from_paddle.pth",
        "url": "https://github.com/lyuwenyu/storage/releases/download/v0.1/rtdetrv2_r101vd_6x_coco_from_paddle.pth",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/lyuwenyu/RT-DETR",
        "ext_folder": "RT-DETRv2",
        "config": "rtdetrv2_pytorch/configs/rtdetrv2/rtdetrv2_r101vd_6x_coco.yml",
        "arch": "RtDetrV2R101",
        "res": 640,
    },
    # === RT-DETRv4 ===
    ("rtdetrv4", "s"): {
        "file": "rtv4_hgnetv2_s_coco.pth",
        "url": "https://drive.google.com/file/d/1jDAVxblqRPEWed7Hxm6GwcEl7zn72U6z",
        "sha256": "",
        "license": "Apache-2.0（程式碼）／權重授權未明示",
        "repo": "https://github.com/RT-DETRs/RT-DETRv4",
        "ext_folder": "RT-DETRv4",
        "config": "configs/rtv4/rtv4_hgnetv2_s_coco.yml",
        "arch": "RtDetrV4S",
        "res": 640,
    },
    ("rtdetrv4", "m"): {
        "file": "rtv4_hgnetv2_m_coco.pth",
        "url": "https://drive.google.com/file/d/1O-YpP4X-quuOXbi96y2TKkztbjroP5mX",
        "sha256": "",
        "license": "Apache-2.0（程式碼）／權重授權未明示",
        "repo": "https://github.com/RT-DETRs/RT-DETRv4",
        "ext_folder": "RT-DETRv4",
        "config": "configs/rtv4/rtv4_hgnetv2_m_coco.yml",
        "arch": "RtDetrV4M",
        "res": 640,
    },
    ("rtdetrv4", "l"): {
        "file": "rtv4_hgnetv2_l_coco.pth",
        "url": "https://drive.google.com/file/d/1shO9EzZvXZyKedE2urLsN4dwEv8Jqa_8",
        "sha256": "",
        "license": "Apache-2.0（程式碼）／權重授權未明示",
        "repo": "https://github.com/RT-DETRs/RT-DETRv4",
        "ext_folder": "RT-DETRv4",
        "config": "configs/rtv4/rtv4_hgnetv2_l_coco.yml",
        "arch": "RtDetrV4L",
        "res": 640,
    },
    ("rtdetrv4", "x"): {
        "file": "rtv4_hgnetv2_x_coco.pth",
        "url": "https://drive.google.com/file/d/19gnkMTgFveJsrOvSmEPQXCTG6v9oQHN3",
        "sha256": "",
        "license": "Apache-2.0（程式碼）／權重授權未明示",
        "repo": "https://github.com/RT-DETRs/RT-DETRv4",
        "ext_folder": "RT-DETRv4",
        "config": "configs/rtv4/rtv4_hgnetv2_x_coco.yml",
        "arch": "RtDetrV4X",
        "res": 640,
    },
    # === RF-DETR 檢測（Apache-2.0: N/S/M/L；PML-1.0: A/F/P/XL/2XL）===
    ("rfdetr", "nano"): {
        "file": "rf-detr-nano.pth",
        "url": "https://repo.roboflow.com/rfdetr/nano_coco/checkpoint_best_regular.pth",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/roboflow/rf-detr",
        "ext_folder": "RF-DETR",
        "cls": "RFDETRNano",
        "arch": "RfDetrNano",
        "res": 384,
    },
    ("rfdetr", "small"): {
        "file": "rf-detr-small.pth",
        "url": "https://repo.roboflow.com/rfdetr/small_coco/checkpoint_best_regular.pth",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/roboflow/rf-detr",
        "ext_folder": "RF-DETR",
        "cls": "RFDETRSmall",
        "arch": "RfDetrSmall",
        "res": 512,
    },
    ("rfdetr", "medium"): {
        "file": "rf-detr-medium.pth",
        "url": "https://repo.roboflow.com/rfdetr/medium_coco/checkpoint_best_regular.pth",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/roboflow/rf-detr",
        "ext_folder": "RF-DETR",
        "cls": "RFDETRMedium",
        "arch": "RfDetrMedium",
        "res": 576,
    },
    ("rfdetr", "large"): {
        "file": "rf-detr-large-2026.pth",
        "url": "https://repo.roboflow.com/rfdetr/rf-detr-large-2026.pth",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/roboflow/rf-detr",
        "ext_folder": "RF-DETR",
        "cls": "RFDETRLarge",
        "arch": "RfDetrLarge",
        "res": 704,
    },
    ("rfdetr", "atto"): {
        "file": "rf-detr-atto.pth",
        "url": "https://github.com/roboflow/rf-detr",
        "sha256": "",
        "license": "PML-1.0",
        "repo": "https://github.com/roboflow/rf-detr",
        "ext_folder": "RF-DETR",
        "cls": "RFDETRAtto",
        "arch": "RfDetrAtto",
        "res": 380,
    },
    ("rfdetr", "femto"): {
        "file": "rf-detr-femto.pth",
        "url": "https://github.com/roboflow/rf-detr",
        "sha256": "",
        "license": "PML-1.0",
        "repo": "https://github.com/roboflow/rf-detr",
        "ext_folder": "RF-DETR",
        "cls": "RFDETRFemto",
        "arch": "RfDetrFemto",
        "res": 384,
    },
    ("rfdetr", "pico"): {
        "file": "rf-detr-pico.pth",
        "url": "https://github.com/roboflow/rf-detr",
        "sha256": "",
        "license": "PML-1.0",
        "repo": "https://github.com/roboflow/rf-detr",
        "ext_folder": "RF-DETR",
        "cls": "RFDETRPico",
        "arch": "RfDetrPico",
        "res": 560,
    },
    ("rfdetr", "xlarge"): {
        "file": "rf-detr-xlarge.pth",
        "url": "https://github.com/roboflow/rf-detr",
        "sha256": "",
        "license": "PML-1.0",
        "repo": "https://github.com/roboflow/rf-detr",
        "ext_folder": "RF-DETR",
        "cls": "RFDETRXLarge",
        "arch": "RfDetrXLarge",
        "res": 700,
    },
    ("rfdetr", "2xlarge"): {
        "file": "rf-detr-xxlarge.pth",
        "url": "https://github.com/roboflow/rf-detr",
        "sha256": "",
        "license": "PML-1.0",
        "repo": "https://github.com/roboflow/rf-detr",
        "ext_folder": "RF-DETR",
        "cls": "RFDETR2XLarge",
        "arch": "RfDetr2XLarge",
        "res": 880,
    },
    # === RF-DETR-Seg（全部尺寸 Apache-2.0）===
    ("rfdetr-seg", "nano"): {
        "file": "rf-detr-seg-nano.pt",
        "url": "https://repo.roboflow.com/rfdetr/rf-detr-seg-n-ft.pth",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/roboflow/rf-detr",
        "ext_folder": "RF-DETR",
        "cls": "RFDETRSegNano",
        "arch": "RfDetrSegNano",
        "res": 312,
        "is_seg": True,
    },
    ("rfdetr-seg", "small"): {
        "file": "rf-detr-seg-small.pt",
        "url": "https://repo.roboflow.com/rfdetr/rf-detr-seg-s-ft.pth",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/roboflow/rf-detr",
        "ext_folder": "RF-DETR",
        "cls": "RFDETRSegSmall",
        "arch": "RfDetrSegSmall",
        "res": 384,
        "is_seg": True,
    },
    ("rfdetr-seg", "medium"): {
        "file": "rf-detr-seg-medium.pt",
        "url": "https://repo.roboflow.com/rfdetr/rf-detr-seg-m-ft.pth",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/roboflow/rf-detr",
        "ext_folder": "RF-DETR",
        "cls": "RFDETRSegMedium",
        "arch": "RfDetrSegMedium",
        "res": 432,
        "is_seg": True,
    },
    ("rfdetr-seg", "large"): {
        "file": "rf-detr-seg-large.pt",
        "url": "https://repo.roboflow.com/rfdetr/rf-detr-seg-l-ft.pth",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/roboflow/rf-detr",
        "ext_folder": "RF-DETR",
        "cls": "RFDETRSegLarge",
        "arch": "RfDetrSegLarge",
        "res": 504,
        "is_seg": True,
    },
    ("rfdetr-seg", "xlarge"): {
        "file": "rf-detr-seg-xlarge.pt",
        "url": "https://repo.roboflow.com/rfdetr/rf-detr-seg-xl-ft.pth",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/roboflow/rf-detr",
        "ext_folder": "RF-DETR",
        "cls": "RFDETRSegXLarge",
        "arch": "RfDetrSegXLarge",
        "res": 624,
        "is_seg": True,
    },
    ("rfdetr-seg", "2xlarge"): {
        "file": "rf-detr-seg-xxlarge.pt",
        "url": "https://repo.roboflow.com/rfdetr/rf-detr-seg-2xl-ft.pth",
        "sha256": "",
        "license": "Apache-2.0",
        "repo": "https://github.com/roboflow/rf-detr",
        "ext_folder": "RF-DETR",
        "cls": "RFDETRSeg2XLarge",
        "arch": "RfDetrSeg2XLarge",
        "res": 768,
        "is_seg": True,
    },
    # === LW-DETR（純 PyTorch deformable attention fallback）===
    ("lwdetr", "tiny"): {
        "file": "LWDETR_tiny_60e_coco.pth",
        "url": "https://huggingface.co/xbsu/LW-DETR/resolve/main/pretrain_weights/LWDETR_tiny_60e_coco.pth",
        "sha256": "",
        "license": "Apache-2.0（程式碼）／Objects365 預訓練權重",
        "repo": "https://github.com/Atten4Vis/LW-DETR",
        "ext_folder": "LW-DETR",
        "arch": "LwDetrTiny",
        "res": 640,
        "lw_args": [
            "--encoder", "vit_tiny", "--vit_encoder_num_layers", "6",
            "--window_block_indexes", "0", "2", "4", "--out_feature_indexes", "1", "3", "5",
            "--dec_layers", "3", "--group_detr", "1", "--two_stage", "--projector_scale", "P4",
            "--hidden_dim", "256", "--sa_nheads", "8", "--ca_nheads", "16", "--dec_n_points", "2",
            "--bbox_reparam", "--lite_refpoint_refine", "--num_queries", "100", "--num_select", "100",
            "--square_resize_div_64",
        ],
    },
    ("lwdetr", "small"): {
        "file": "LWDETR_small_60e_coco.pth",
        "url": "https://huggingface.co/xbsu/LW-DETR/resolve/main/pretrain_weights/LWDETR_small_60e_coco.pth",
        "sha256": "",
        "license": "Apache-2.0（程式碼）／Objects365 預訓練權重",
        "repo": "https://github.com/Atten4Vis/LW-DETR",
        "ext_folder": "LW-DETR",
        "arch": "LwDetrSmall",
        "res": 640,
        "lw_args": [
            "--encoder", "vit_tiny", "--vit_encoder_num_layers", "10",
            "--window_block_indexes", "0", "1", "3", "6", "7", "9", "--out_feature_indexes", "2", "4", "5", "9",
            "--dec_layers", "3", "--group_detr", "1", "--two_stage", "--projector_scale", "P4",
            "--hidden_dim", "256", "--sa_nheads", "8", "--ca_nheads", "16", "--dec_n_points", "2",
            "--bbox_reparam", "--lite_refpoint_refine", "--num_select", "300", "--square_resize_div_64",
        ],
    },
    ("lwdetr", "medium"): {
        "file": "LWDETR_medium_60e_coco.pth",
        "url": "https://huggingface.co/xbsu/LW-DETR/resolve/main/pretrain_weights/LWDETR_medium_60e_coco.pth",
        "sha256": "",
        "license": "Apache-2.0（程式碼）／Objects365 預訓練權重",
        "repo": "https://github.com/Atten4Vis/LW-DETR",
        "ext_folder": "LW-DETR",
        "arch": "LwDetrMedium",
        "res": 640,
        "lw_args": [
            "--encoder", "vit_small", "--vit_encoder_num_layers", "10",
            "--window_block_indexes", "0", "1", "3", "6", "7", "9", "--out_feature_indexes", "2", "4", "5", "9",
            "--dec_layers", "3", "--group_detr", "1", "--two_stage", "--projector_scale", "P4",
            "--hidden_dim", "256", "--sa_nheads", "8", "--ca_nheads", "16", "--dec_n_points", "2",
            "--bbox_reparam", "--lite_refpoint_refine", "--num_select", "300", "--square_resize_div_64",
        ],
    },
    ("lwdetr", "large"): {
        "file": "LWDETR_large_60e_coco.pth",
        "url": "https://huggingface.co/xbsu/LW-DETR/resolve/main/pretrain_weights/LWDETR_large_60e_coco.pth",
        "sha256": "",
        "license": "Apache-2.0（程式碼）／Objects365 預訓練權重",
        "repo": "https://github.com/Atten4Vis/LW-DETR",
        "ext_folder": "LW-DETR",
        "arch": "LwDetrLarge",
        "res": 640,
        "lw_args": [
            "--encoder", "vit_small", "--vit_encoder_num_layers", "10",
            "--window_block_indexes", "0", "1", "3", "6", "7", "9", "--out_feature_indexes", "2", "4", "5", "9",
            "--dec_layers", "3", "--group_detr", "1", "--two_stage", "--projector_scale", "P3", "P5",
            "--hidden_dim", "384", "--sa_nheads", "12", "--ca_nheads", "24", "--dec_n_points", "4",
            "--bbox_reparam", "--lite_refpoint_refine", "--num_select", "300", "--square_resize_div_64",
        ],
    },
    ("lwdetr", "xlarge"): {
        "file": "LWDETR_xlarge_60e_coco.pth",
        "url": "https://huggingface.co/xbsu/LW-DETR/resolve/main/pretrain_weights/LWDETR_xlarge_60e_coco.pth",
        "sha256": "",
        "license": "Apache-2.0（程式碼）／Objects365 預訓練權重",
        "repo": "https://github.com/Atten4Vis/LW-DETR",
        "ext_folder": "LW-DETR",
        "arch": "LwDetrXLarge",
        "res": 640,
        "lw_args": [
            "--encoder", "vit_base", "--vit_encoder_num_layers", "10",
            "--window_block_indexes", "0", "1", "3", "6", "7", "9", "--out_feature_indexes", "2", "4", "5", "9",
            "--dec_layers", "3", "--group_detr", "1", "--two_stage", "--projector_scale", "P3", "P5",
            "--hidden_dim", "384", "--sa_nheads", "12", "--ca_nheads", "24", "--dec_n_points", "4",
            "--bbox_reparam", "--lite_refpoint_refine", "--num_select", "300", "--square_resize_div_64",
        ],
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


def external_detr_root() -> Path:
    env = os.environ.get("VZ_DETR_EXTERNAL_ROOT", "").strip()
    if env:
        return Path(env)
    return Path(r"D:\Models\DETR")


def reject_ultralytics(path: Path) -> None:
    text = str(path).lower()
    if "ultralytics" in text or "yolo" in path.name.lower():
        raise SystemExit("拒絕 Ultralytics／YOLO 權重。本轉換腳本專供 DETR 系列模型使用。")


def _stub_module(name: str, attrs: dict | None = None) -> None:
    parts = name.split(".")
    for i in range(1, len(parts) + 1):
        sub = ".".join(parts[:i])
        if sub not in sys.modules:
            m = types.ModuleType(sub)
            m.__path__ = []
            sys.modules[sub] = m
            if i > 1:
                setattr(sys.modules[".".join(parts[: i - 1])], parts[i - 1], m)
    if attrs:
        for k, v in attrs.items():
            setattr(sys.modules[name], k, v)


def _install_optional_stubs() -> None:
    """轉換 TorchScript 不需要訓練／評測相依套件（tensorboard、faster_coco_eval、pycocotools、fairscale）。"""
    class _DummyBase:
        pass

    for mod, attrs in [
        ("torch.utils.tensorboard", {"SummaryWriter": _DummyBase}),
        ("faster_coco_eval", {"COCO": _DummyBase, "COCOeval_faster": _DummyBase, "init_as_pycocotools": lambda: None}),
        ("faster_coco_eval.utils.pytorch", {"FasterCocoDetection": _DummyBase, "FasterCocoEvaluator": _DummyBase}),
        ("faster_coco_eval.core.mask", {"encode": None, "decode": None}),
        ("pycocotools.coco", {"COCO": _DummyBase}),
        ("pycocotools.cocoeval", {"COCOeval": _DummyBase}),
        ("pycocotools.mask", {"encode": None, "decode": None}),
        ("fairscale.nn.checkpoint", {"checkpoint_wrapper": lambda m, *a, **k: m}),
        ("calflops", {"calculate_flops": None}),
    ]:
        if mod not in sys.modules:
            _stub_module(mod, attrs)


def _clear_repo_packages() -> None:
    for k in list(sys.modules):
        if any(k == p or k.startswith(p + ".") for p in ("src", "engine", "models", "util")):
            del sys.modules[k]


def _ns(name: str, path: Path) -> None:
    m = types.ModuleType(name)
    m.__path__ = [str(path)]
    m.__package__ = name
    sys.modules[name] = m


def ensure_repo(family: str, meta: dict, repo_arg: str | None) -> Path | None:
    if repo_arg:
        p = Path(repo_arg).resolve()
        if not p.exists():
            raise SystemExit(f"找不到官方原始碼目錄：{p}")
        return p
    env_map = {
        "rtdetr": "VZ_RTDETR_REPO",
        "rtdetrv2": "VZ_RTDETR_REPO",
        "dfine": "VZ_DFINE_REPO",
        "deim": "VZ_DEIM_REPO",
        "rtdetrv4": "VZ_RTDETRV4_REPO",
        "lwdetr": "VZ_LWDETR_REPO",
        "rfdetr": "VZ_RFDETR_REPO",
        "rfdetr-seg": "VZ_RFDETR_REPO",
    }
    env = os.environ.get(env_map.get(family, ""), "").strip()
    if env and Path(env).exists():
        return Path(env).resolve()

    # 優先使用本機 D:\Models\DETR\<ext_folder>\repo
    ext_repo = external_detr_root() / meta["ext_folder"] / "repo"
    if ext_repo.exists():
        return ext_repo.resolve()

    # RF-DETR 若已 pip install rfdetr，則不強制要求 repo 目錄
    if family in ("rfdetr", "rfdetr-seg"):
        return None

    cache = Path.home() / ".cache" / "VzAiStudio" / "upstream"
    cache.mkdir(parents=True, exist_ok=True)
    name = meta["ext_folder"]
    dest = cache / name
    if dest.exists():
        return dest
    url = meta["repo"] + ".git"
    print(f"正在下載官方原始碼（僅供轉換，不進入產品）：{url}")
    rc = os.system(f'git clone --depth 1 "{url}" "{dest}"')
    if rc != 0 or not dest.exists():
        raise SystemExit("下載官方原始碼失敗。請自行 clone 後用 --repo 指定。")
    return dest


def _extract_state_dict(ckpt):
    if isinstance(ckpt, dict):
        if "ema" in ckpt and isinstance(ckpt["ema"], dict) and "module" in ckpt["ema"]:
            return ckpt["ema"]["module"]
        if "model" in ckpt:
            return ckpt["model"]
    return ckpt


def load_rtdetr_style(family: str, repo: Path, meta: dict, weights: Path | None):
    import torch

    _install_optional_stubs()
    _clear_repo_packages()

    if family == "rtdetr":
        src_parent = repo / "rtdetr_pytorch"
        _ns("src", src_parent / "src")
        from src.core import YAMLConfig  # type: ignore
        import src.nn  # noqa: F401
        import src.zoo  # noqa: F401
        cfg = YAMLConfig(str(repo / meta["config"]))
    elif family == "rtdetrv2":
        src_parent = repo / "rtdetrv2_pytorch"
        if str(src_parent) not in sys.path:
            sys.path.insert(0, str(src_parent))
        from src.core import YAMLConfig  # type: ignore
        cfg = YAMLConfig(str(repo / meta["config"]))
    elif family == "dfine":
        src_root = repo / "src"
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
        cfg = YAMLConfig(str(repo / meta["config"]))
    elif family in ("deim", "rtdetrv4"):
        if str(repo) not in sys.path:
            sys.path.insert(0, str(repo))
        from engine.core import YAMLConfig  # type: ignore
        cfg = YAMLConfig(str(repo / meta["config"]))
    else:
        raise SystemExit(f"不支援的 RT-DETR 家族：{family}")

    for k in ("PResNet", "HGNetv2", "HybridEncoder"):
        if k in cfg.yaml_cfg and isinstance(cfg.yaml_cfg[k], dict) and "pretrained" in cfg.yaml_cfg[k]:
            cfg.yaml_cfg[k]["pretrained"] = False
    if "teacher_model" in cfg.yaml_cfg:
        cfg.yaml_cfg["teacher_model"] = None

    model = cfg.model
    if weights is not None:
        ckpt = torch.load(str(weights), map_location="cpu", weights_only=False)
        state = _extract_state_dict(ckpt)
        missing, unexpected = model.load_state_dict(state, strict=False)
        if missing or unexpected:
            raise SystemExit(f"{meta['arch']} 權重不相容：missing={len(missing)} unexpected={len(unexpected)}")

    if family == "rtdetrv4":
        register_encoder_pos_embeds_as_buffers(model)

    return model


def fold_imagenet_norm_into_first_conv(model) -> None:
    """將 ImageNet (x - mean) / std 折進第一層 3 通道 padding=0 卷積（ViT patch embedding），
    使 TorchScript 直接接受 [0, 1] 影像，且 LibTorch 灰階 3→1 平均後仍完全等價。"""
    import torch
    import torch.nn as nn

    for module in model.modules():
        if isinstance(module, nn.Conv2d) and module.in_channels == 3:
            if module.padding != (0, 0) and module.padding != 0:
                return
            with torch.no_grad():
                mean = torch.tensor(IMAGENET_MEAN, dtype=module.weight.dtype, device=module.weight.device)
                std = torch.tensor(IMAGENET_STD, dtype=module.weight.dtype, device=module.weight.device)
                w = module.weight.data
                shift = (w * (mean / std).view(1, 3, 1, 1)).sum(dim=(1, 2, 3))
                w.div_(std.view(1, 3, 1, 1))
                if module.bias is None:
                    module.bias = nn.Parameter(-shift)
                else:
                    module.bias.data.sub_(shift)
            return


def load_lwdetr(repo: Path, meta: dict, weights: Path | None):
    import torch

    _install_optional_stubs()
    _clear_repo_packages()
    _stub_module("MultiScaleDeformableAttention", {"ms_deform_attn_forward": None, "ms_deform_attn_backward": None})
    if str(repo) not in sys.path:
        sys.path.insert(0, str(repo))

    import models.ops.functions.ms_deform_attn_func as msda_func  # type: ignore
    import models.ops.modules.ms_deform_attn as msda_mod  # type: ignore

    def pure_pytorch_forward(self, query, reference_points, input_flatten, input_spatial_shapes, input_level_start_index, input_padding_mask=None):
        n_b, len_q, _ = query.shape
        _, len_in, _ = input_flatten.shape
        value = self.value_proj(input_flatten)
        if input_padding_mask is not None:
            value = value.masked_fill(input_padding_mask[..., None], float(0))
        value = value.view(n_b, len_in, self.n_heads, self.d_model // self.n_heads)
        sampling_offsets = self.sampling_offsets(query).view(n_b, len_q, self.n_heads, self.n_levels, self.n_points, 2)
        attention_weights = self.attention_weights(query).view(n_b, len_q, self.n_heads, self.n_levels * self.n_points)
        attention_weights = torch.nn.functional.softmax(attention_weights, -1).view(n_b, len_q, self.n_heads, self.n_levels, self.n_points)
        if reference_points.shape[-1] == 2:
            offset_normalizer = torch.stack([input_spatial_shapes[..., 1], input_spatial_shapes[..., 0]], -1)
            sampling_locations = reference_points[:, :, None, :, None, :] + sampling_offsets / offset_normalizer[None, None, None, :, None, :]
        else:
            sampling_locations = reference_points[:, :, None, :, None, :2] + sampling_offsets / self.n_points * reference_points[:, :, None, :, None, 2:] * 0.5
        val_t = value.transpose(1, 2).transpose(2, 3).contiguous()
        output = msda_func.ms_deform_attn_core_pytorch(val_t, input_spatial_shapes, sampling_locations, attention_weights)
        return self.output_proj(output)

    msda_mod.MSDeformAttn.forward = pure_pytorch_forward

    from main import get_args_parser  # type: ignore
    from models.lwdetr import build as build_lwdetr  # type: ignore

    args = get_args_parser().parse_args(meta["lw_args"])
    args.device = "cpu"
    args.num_classes = 91
    args.pretrain_weights = None
    model, _, _ = build_lwdetr(args)
    if weights is not None:
        ckpt = torch.load(str(weights), map_location="cpu", weights_only=False)
        state = _extract_state_dict(ckpt)
        # 若 checkpoint 含多組 group_detr，只截取第 0 組以配合 group_detr=1 單組描跡
        model_sd = model.state_dict()
        filtered = {}
        for k, v in state.items():
            if k in model_sd:
                if v.shape == model_sd[k].shape:
                    filtered[k] = v
                elif k in ("refpoint_embed.weight", "query_feat.weight") and v.shape[0] >= model_sd[k].shape[0]:
                    filtered[k] = v[: model_sd[k].shape[0]]
        missing, unexpected = model.load_state_dict(filtered, strict=False)
        if missing:
            raise SystemExit(f"{meta['arch']} 權重缺少參數：{len(missing)}（例：{missing[:4]}）")
    model.group_detr = 1
    if hasattr(model, "transformer") and hasattr(model.transformer, "group_detr"):
        model.transformer.group_detr = 1
    fold_imagenet_norm_into_first_conv(model)
    return model


def load_rfdetr(repo: Path | None, meta: dict, weights: Path | None):
    if repo is not None:
        src_dir = repo / "src"
        if src_dir.exists() and str(src_dir) not in sys.path:
            sys.path.insert(0, str(src_dir))
    import rfdetr  # type: ignore

    cls_name = meta["cls"]
    cls = getattr(rfdetr, cls_name, None)
    if cls is None:
        # PML 變體（Atto/Femto/Pico/XL/2XL）在 rfdetr_plus（rfdetr[plus]）
        try:
            import rfdetr_plus  # type: ignore
            cls = getattr(rfdetr_plus, cls_name, None)
        except ImportError:
            pass
    if cls is None:
        raise SystemExit(
            f"找不到 {cls_name}。若為 PML 變體（Atto/Femto/Pico/XLarge/2XLarge），請在 RF-DETR venv 安裝 rfdetr[plus]。"
        )
    wrapper = cls(pretrain_weights=str(weights) if weights is not None else None, device="cpu")
    model = wrapper.model.model
    model.group_detr = 1
    if hasattr(model, "transformer") and hasattr(model.transformer, "group_detr"):
        model.transformer.group_detr = 1
    fold_imagenet_norm_into_first_conv(model)
    return model


def register_encoder_pos_embeds_as_buffers(model) -> int:
    """修正 RT-DETRv4 hybrid_encoder.py 以 setattr 存放 pos_embed 而未註冊為 buffer 造成的 GPU 裝置錯配。"""
    import torch

    enc = getattr(model, "encoder", None)
    if enc is None:
        return 0
    fixed = 0
    for name in list(vars(enc).keys()):
        if name.startswith("pos_embed"):
            val = getattr(enc, name)
            if isinstance(val, torch.Tensor):
                delattr(enc, name)
                enc.register_buffer(name, val)
                fixed += 1
    return fixed


def verify_no_unrewritable_device_constants(script_mod, label: str) -> None:
    """模擬 stage5-detrfix（vz_jit_device.cpp）掃描子模組圖：
    若某個不含 Tensor 輸入／輸出的子方法裡藏有 device 常數，LibTorch 載入時無法改寫成 prim::device 並會報錯。"""
    def is_tensor_type(val) -> bool:
        return val.type().kind() == "TensorType"

    def collect_dev_consts(block):
        found = []
        for node in block.nodes():
            if node.kind() == "prim::Constant":
                for out in node.outputs():
                    if out.type().kind() == "DeviceObjType":
                        found.append(out)
            for sub in node.blocks():
                found.extend(collect_dev_consts(sub))
        return found

    def has_tensor(graph) -> bool:
        for inp in graph.inputs():
            if is_tensor_type(inp):
                return True
        for node in graph.nodes():
            for out in node.outputs():
                if is_tensor_type(out):
                    return True
        return False

    unrewritable = 0
    for _, sub in script_mod.named_modules():
        try:
            for method in sub._c._get_methods():
                consts = collect_dev_consts(method.graph.block())
                if consts and not has_tensor(method.graph):
                    unrewritable += len(consts)
        except Exception:
            pass
    if unrewritable > 0:
        raise SystemExit(f"{label} 掃描到 {unrewritable} 個無法改寫成 prim::device 的寫死 device 常數，將無法通過 vz_jit_device 載入檢查。")


def _check_pair(eager, traced, label: str) -> None:
    if len(eager) != len(traced):
        raise SystemExit(f"{label} 輸出個數不符：eager={len(eager)} trace={len(traced)}")
    worst = 0.0
    for a, b in zip(eager, traced):
        worst = max(worst, float((a - b).abs().max()))
    if worst > 1e-4:
        raise SystemExit(f"{label} 與原模型輸出差距過大：{worst}")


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
    """D-FINE／DEIM／RT-DETRv4 原本只在 batch>1 時重複 anchors；batch=1 描跡會把這段寫死，batch=2 就失敗。"""
    import torch

    decoder = getattr(model, "decoder", None)
    if decoder is None or getattr(decoder, "_vz_dynamic_batch", False):
        return
    if not hasattr(decoder, "_generate_anchors") or not hasattr(decoder, "_select_topk"):
        return
    try:
        src = inspect.getsource(decoder._get_decoder_input)
    except Exception:
        src = ""
    if "if memory.shape[0] > 1:" not in src:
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
    """把 D-FINE／DEIM／RT-DETRv4 積分投影固定成 buffer。訓練前向若每次重算 project，TorchScript 第二次反向會尺寸不符。"""
    import torch

    decoder = getattr(model, "decoder", None)
    inner = getattr(decoder, "decoder", None)
    if inner is None or hasattr(inner, "project"):
        return
    if not hasattr(inner, "reg_max") or not hasattr(inner, "up") or not hasattr(inner, "reg_scale"):
        return
    reg_max = inner.reg_max
    w_scale = inner.reg_scale
    up = inner.up
    upper_bound1 = abs(up[0]) * abs(w_scale)
    upper_bound2 = abs(up[0]) * abs(w_scale) * 2
    step = (upper_bound1 + 1) ** (2 / (reg_max - 2))
    left_values = [-(step) ** i + 1 for i in range(reg_max // 2 - 1, 0, -1)]
    right_values = [(step) ** i - 1 for i in range(1, reg_max // 2)]
    values = [-upper_bound2] + left_values + [torch.zeros_like(up[0][None])] + right_values + [upper_bound2]
    project = torch.cat(values, 0)
    inner.register_buffer("project", project)


def export_infer(family: str, model, res: int, out_path: Path, is_seg: bool = False) -> None:
    import torch
    import torch.nn as nn

    deployed = copy.deepcopy(model)
    if hasattr(deployed, "deploy"):
        deployed = deployed.deploy()
    deployed.eval()
    enable_dfine_dynamic_batch(deployed)

    if family in ("rfdetr", "rfdetr-seg"):
        # RF-DETR-Seg 的 DepthwiseConvBlock 在 CPU 上使用自訂 autograd.Function（無法序列化為 TorchScript），
        # 轉檔前改回標準 self.dwconv(x) 以確保 torch.jit.save 與 LibTorch 載入成功。
        for sub in deployed.modules():
            if hasattr(sub, "_depthwise_conv") and hasattr(sub, "dwconv"):
                sub._depthwise_conv = types.MethodType(lambda self, x: self.dwconv(x), sub)
        deployed.export()

        class RfInferWrap(nn.Module):
            def __init__(self, inner):
                super().__init__()
                self.m = inner

            def forward(self, images):
                out = self.m(images)
                if is_seg:
                    # rfdetr export 回傳 (boxes, logits, masks) -> 統一轉成 (logits, boxes, masks)
                    return out[1], out[0], out[2]
                return out[1], out[0]

        wrap = RfInferWrap(deployed).eval()
    elif family == "lwdetr":
        from util.misc import NestedTensor as LwNestedTensor  # type: ignore

        class LwInferWrap(nn.Module):
            def __init__(self, inner):
                super().__init__()
                self.m = inner

            def forward(self, images):
                mask = images.new_zeros((images.shape[0], images.shape[2], images.shape[3]), dtype=torch.bool)
                out = self.m(LwNestedTensor(images, mask))
                return out["pred_logits"], out["pred_boxes"]

        wrap = LwInferWrap(deployed).eval()
    else:
        class RtInferWrap(nn.Module):
            def __init__(self, inner):
                super().__init__()
                self.m = inner

            def forward(self, images):
                out = self.m(images)
                return out["pred_logits"], out["pred_boxes"]

        wrap = RtInferWrap(deployed).eval()

    example = torch.rand(1, 3, res, res)
    example_b2 = torch.rand(2, 3, res, res)
    with torch.no_grad():
        traced = torch.jit.trace(wrap, example, strict=False)
        _check_pair(wrap(example), traced(example), "推論 TorchScript")
        traced(example_b2)
        verify_no_unrewritable_device_constants(traced, "推論 TorchScript")
    out_path.parent.mkdir(parents=True, exist_ok=True)
    traced.save(str(out_path))


def export_train(family: str, model, res: int, out_path: Path) -> int:
    import torch
    import torch.nn as nn

    if hasattr(model, "multi_scale"):
        model.multi_scale = None
    if hasattr(model, "decoder") and hasattr(model.decoder, "num_denoising"):
        model.decoder.num_denoising = 0
    disable_inplace_activations(model)
    freeze_dfine_project(model)
    enable_dfine_dynamic_batch(model)

    if family in ("rfdetr", "lwdetr"):
        if family == "rfdetr":
            from rfdetr.utilities.tensors import NestedTensor  # type: ignore
        else:
            from util.misc import NestedTensor  # type: ignore

        class ViTDetrTrainWrap(nn.Module):
            def __init__(self, inner):
                super().__init__()
                self.m = inner

            def forward(self, images):
                mask = images.new_zeros((images.shape[0], images.shape[2], images.shape[3]), dtype=torch.bool)
                out = self.m(NestedTensor(images, mask))
                tensors = [out["pred_logits"], out["pred_boxes"]]
                for aux in out.get("aux_outputs", []):
                    tensors.extend([aux["pred_logits"], aux["pred_boxes"]])
                if "enc_outputs" in out and isinstance(out["enc_outputs"], dict) and "pred_logits" in out["enc_outputs"]:
                    tensors.extend([out["enc_outputs"]["pred_logits"], out["enc_outputs"]["pred_boxes"]])
                return tuple(tensors)

        # RF-DETR／LW-DETR 在 eval() 下仍輸出 aux_outputs 與 enc_outputs，且避開 group_detr 動態批次分割限制。
        model.eval()
        wrap = ViTDetrTrainWrap(model).eval()
        freeze_batch_norm(wrap)
    else:
        class RtTrainWrap(nn.Module):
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

        model.train()
        wrap = RtTrainWrap(model).train()
        frozen = freeze_batch_norm(wrap)
        if frozen <= 0:
            raise SystemExit("訓練用模組找不到 BatchNorm，無法凍結。")

    example = torch.rand(1, 3, res, res)
    example_b2 = torch.rand(2, 3, res, res)
    with torch.no_grad():
        eager = wrap(example)
        traced = torch.jit.trace(wrap, example, strict=False)
        _check_pair(eager, traced(example), "訓練 TorchScript")
        traced(example_b2)
        verify_no_unrewritable_device_constants(traced, "訓練 TorchScript")
    if len(eager) < 4 or len(eager) % 2 != 0:
        raise SystemExit(f"訓練輸出不足，沒有輔助層：{len(eager)}")
    out_path.parent.mkdir(parents=True, exist_ok=True)
    traced.save(str(out_path))
    return len(eager) // 2


def main() -> None:
    families = sorted({k[0] for k in WEIGHTS})
    parser = argparse.ArgumentParser(description="把官方六大 DETR 系列預訓練權重轉成 VzAiStudio TorchScript")
    parser.add_argument("--family", required=True, choices=families)
    parser.add_argument("--variant", required=True, help="各家族尺寸代號（例如 r18vd／n／s／m／l／x／nano／small／medium／large／tiny）")
    parser.add_argument("--weights", help="官方 .pth／.pt 路徑（也可用此參數指定同架構的 O365 預訓練權重）；省略則自動尋找")
    parser.add_argument("--repo", help=r"官方原始碼目錄；省略則優先尋找 D:\Models\DETR\<family>\repo")
    parser.add_argument("--out-dir", help="輸出目錄，預設為 VzAiStudio detr 模型目錄")
    parser.add_argument("--skip-hash", action="store_true", help="僅供除錯或替代權重（如 O365）；略過 SHA256 驗證")
    parser.add_argument("--random-init", action="store_true", help="僅供無權重環境驗證 TorchScript 描跡與裝置掃描，不可用於正式部署")
    args = parser.parse_args()

    key = (args.family, args.variant)
    if key not in WEIGHTS:
        valid = ", ".join(v for f, v in WEIGHTS if f == args.family)
        raise SystemExit(f"家族 {args.family} 不支援變體 {args.variant}；可用變體：{valid}")
    meta = WEIGHTS[key]
    is_seg = bool(meta.get("is_seg", False))
    res = int(meta.get("res", 640))

    models_dir = Path(args.out_dir) if args.out_dir else default_models_dir()
    models_dir.mkdir(parents=True, exist_ok=True)

    weights: Path | None = None
    if not args.random_init:
        if args.weights:
            weights = Path(args.weights)
        else:
            candidates = [
                models_dir / meta["file"],
                external_detr_root() / meta["ext_folder"] / "weights" / meta["file"],
            ]
            weights = next((c for c in candidates if c.exists()), candidates[0])
        reject_ultralytics(weights)
        if not weights.exists():
            raise SystemExit(
                f"找不到官方權重：{weights}\n"
                f"請先下載：{meta['url']}\n"
                f"授權：{meta['license']}"
            )
        if meta["sha256"] and not args.skip_hash:
            actual = sha256_file(weights)
            if actual.lower() != meta["sha256"].lower():
                raise SystemExit(f"SHA256 不符：預期 {meta['sha256']}，實際 {actual}")

    repo = ensure_repo(args.family, meta, args.repo)
    if args.family in ("rfdetr", "rfdetr-seg"):
        model = load_rfdetr(repo, meta, weights)
    elif args.family == "lwdetr":
        assert repo is not None
        model = load_lwdetr(repo, meta, weights)
    else:
        assert repo is not None
        model = load_rtdetr_style(args.family, repo, meta, weights)

    infer_out = models_dir / f"{meta['arch']}.infer.torchscript.pt"
    train_out = models_dir / f"{meta['arch']}.train.torchscript.pt"

    export_infer(args.family, model, res, infer_out, is_seg=is_seg)
    pairs = 0
    if not is_seg:
        pairs = export_train(args.family, model, res, train_out)

    cpu_infer_out = None
    cpu_input_size = None
    if is_seg:
        # Nano 實測：168 仍對得上 COCO 主實例，CPU 20 次最大 wall 低於 150 ms。
        # 其他尺寸依 168/312 等比，並取 12 的倍數。CUDA 仍用原本解析度。
        cpu_input_size = max(144, int(round(res * 168 / 312 / 12.0)) * 12)
        cpu_infer_out = models_dir / f"{meta['arch']}.cpu.infer.torchscript.pt"
        export_infer(args.family, model, cpu_input_size, cpu_infer_out, is_seg=True)
        cpu_meta = {
            "architecture": meta["arch"],
            "inputSize": cpu_input_size,
            "baseInputSize": res,
            "device": "cpu",
            "license": meta["license"],
        }
        cpu_infer_out.with_suffix(".json").write_text(
            json.dumps(cpu_meta, ensure_ascii=False, indent=2), encoding="utf-8"
        )

    manifest = {
        "architecture": meta["arch"],
        "family": args.family,
        "variant": args.variant,
        "license": meta["license"],
        "inputSize": res,
        "isSegmentation": is_seg,
        "randomInit": args.random_init,
        "inferTorchScript": str(infer_out),
        "cpuInferTorchScript": None if cpu_infer_out is None else str(cpu_infer_out),
        "cpuInputSize": cpu_input_size,
        "trainTorchScript": None if is_seg else str(train_out),
        "trainHeadPairs": pairs,
    }
    print(json.dumps(manifest, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
