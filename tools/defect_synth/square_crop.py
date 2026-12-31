# -*- coding: utf-8 -*-
"""以遮罩為中心裁正方形，避免把 112×552 長條圖直接拉成正方形。"""
from __future__ import annotations

from PIL import Image


def square_box(mask: Image.Image, pad_ratio: float = 0.45) -> tuple[int, int, int, int]:
    w, h = mask.size
    bbox = mask.point(lambda v: 255 if v > 0 else 0).getbbox()
    side_limit = min(w, h)
    if bbox is None:
        side = side_limit
        return (0, 0, side, side)
    x0, y0, x1, y1 = bbox
    cx = (x0 + x1) / 2.0
    cy = (y0 + y1) / 2.0
    side = int(max(x1 - x0, y1 - y0) * (1.0 + pad_ratio))
    side = max(32, min(side, side_limit))
    left = int(round(cx - side / 2.0))
    top = int(round(cy - side / 2.0))
    left = max(0, min(left, w - side))
    top = max(0, min(top, h - side))
    return (left, top, left + side, top + side)


def crop_square(image: Image.Image, mask: Image.Image) -> tuple[Image.Image, Image.Image, tuple[int, int, int, int]]:
    box = square_box(mask)
    return image.crop(box), mask.crop(box), box
