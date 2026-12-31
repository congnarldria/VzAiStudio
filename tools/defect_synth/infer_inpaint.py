# -*- coding: utf-8 -*-
"""以 LoRA 微調後的 SD 1.5 inpainting 在 OK 圖上畫缺陷。全程本機。"""
from __future__ import annotations

import argparse
import os
from pathlib import Path

from PIL import Image, ImageFilter


def parse_args() -> argparse.Namespace:
    p = argparse.ArgumentParser(description="缺陷圖 inpainting 推論")
    p.add_argument("--image", required=True)
    p.add_argument("--mask", required=True)
    p.add_argument("--output", required=True)
    p.add_argument("--kind", choices=["thread", "rust"], required=True)
    p.add_argument("--root", default=os.environ.get("VZ_DEFECT_SYNTH_ROOT", r"D:\Models\DefectSynth"))
    p.add_argument("--lora", default="")
    p.add_argument("--seed", type=int, default=1)
    p.add_argument("--steps", type=int, default=25)
    p.add_argument("--resolution", type=int, default=512)
    p.add_argument("--require-lora", action="store_true")
    p.add_argument("--mock", action="store_true")
    p.add_argument("--cpu", action="store_true")
    return p.parse_args()


def load_rgb(path: Path) -> tuple[Image.Image, str]:
    im = Image.open(path)
    mode = im.mode
    return im.convert("RGB"), mode


def mock_inpaint(image: Image.Image, mask: Image.Image, kind: str) -> Image.Image:
    out = image.copy()
    px = out.load()
    mk = mask.load()
    w, h = out.size
    for y in range(h):
        for x in range(w):
            if mk[x, y] < 128:
                continue
            if kind == "rust":
                px[x, y] = (96, 50, 24)
            else:
                r, g, b = px[x, y]
                d = max(8, r - 60)
                px[x, y] = (d, d, d)
    return out


def real_inpaint(args: argparse.Namespace, image: Image.Image, mask: Image.Image) -> Image.Image:
    import torch
    from diffusers import StableDiffusionInpaintPipeline

    model_dir = Path(args.root) / "sd15-inpaint"
    if not model_dir.exists():
        raise SystemExit(f"找不到模型：{model_dir}")
    lora_dir = Path(args.lora) if args.lora else Path(args.root) / "lora" / args.kind
    if args.require_lora and not lora_dir.exists():
        raise SystemExit(f"尚未找到 LoRA：{lora_dir}。請先用真實缺陷樣本訓練，否則生成會太假。")

    use_cuda = torch.cuda.is_available() and not args.cpu
    dtype = torch.float16 if use_cuda else torch.float32
    device = "cuda" if use_cuda else "cpu"
    pipe = StableDiffusionInpaintPipeline.from_pretrained(
        str(model_dir),
        torch_dtype=dtype,
        safety_checker=None,
        requires_safety_checker=False,
        local_files_only=True,
    )
    if lora_dir.exists():
        pipe.load_lora_weights(str(lora_dir))
    pipe = pipe.to(device)
    prompt = (
        "photo of a metal screw with thread damage, missing and crushed threads, industrial inspection"
        if args.kind == "thread"
        else "photo of metal with dark brown rust stain, rust water mark, industrial inspection"
    )
    generator = torch.Generator(device=device).manual_seed(args.seed)
    # 小圖先放到 512 再貼回，符合 SD1.5 訓練解析度。
    src_size = image.size
    resolution = max(64, args.resolution - (args.resolution % 8))
    image_512 = image.resize((resolution, resolution), Image.BICUBIC)
    mask_512 = mask.resize((resolution, resolution), Image.NEAREST)
    result = pipe(
        prompt=prompt,
        image=image_512,
        mask_image=mask_512,
        num_inference_steps=args.steps,
        guidance_scale=7.0,
        generator=generator,
    ).images[0]
    result = result.resize(src_size, Image.BICUBIC)
    # 只把遮罩內像素貼回，避免整圖被重畫。
    blended = image.copy()
    blended.paste(result, mask=mask.filter(ImageFilter.MaxFilter(3)))
    return blended


def main() -> None:
    args = parse_args()
    image, mode = load_rgb(Path(args.image))
    mask = Image.open(args.mask).convert("L").resize(image.size, Image.NEAREST)
    if args.mock:
        out = mock_inpaint(image, mask, args.kind)
    else:
        out = real_inpaint(args, image, mask)
    if mode == "L" or args.kind == "thread":
        out = out.convert("L")
    Path(args.output).parent.mkdir(parents=True, exist_ok=True)
    out.save(args.output)
    print("wrote", args.output)


if __name__ == "__main__":
    main()
