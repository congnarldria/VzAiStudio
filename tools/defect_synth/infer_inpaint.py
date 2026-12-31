# -*- coding: utf-8 -*-
"""以 LoRA 微調後的 SD 1.5 inpainting 在 OK 圖上畫缺陷。全程本機。"""
from __future__ import annotations

import argparse
import os
from pathlib import Path

from PIL import Image

from square_crop import crop_square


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
    p.add_argument("--prompt", default="", help="生成提示詞。觸發詞若缺少，由呼叫端補上。")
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
    prompt = args.prompt.strip() or (
        "vzthreaddamage, grayscale industrial camera close-up of a metal screw thread, local thread damage, black and white inspection photo"
        if args.kind == "thread"
        else "vzrustrain, color industrial camera close-up of a metal part, dark brown rust stain on the middle layer, inspection photo"
    )
    generator = torch.Generator(device=device).manual_seed(args.seed)
    resolution = max(64, args.resolution - (args.resolution % 8))
    crop_img, crop_mask, box = crop_square(image, mask)
    crop_size = crop_img.size
    image_sq = crop_img.resize((resolution, resolution), Image.BICUBIC)
    mask_sq = crop_mask.resize((resolution, resolution), Image.NEAREST)
    result = pipe(
        prompt=prompt,
        image=image_sq,
        mask_image=mask_sq,
        num_inference_steps=args.steps,
        guidance_scale=7.0,
        generator=generator,
    ).images[0]
    result = result.resize(crop_size, Image.BICUBIC)
    # 只把規劃遮罩內的像素貼回原圖，輸出遮罩即這塊實際貼上的區域。
    blended = image.copy()
    patch = blended.crop(box)
    patch.paste(result, mask=crop_mask)
    blended.paste(patch, box)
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
