# -*- coding: utf-8 -*-
"""以真實缺陷樣本對 SD 1.5 inpainting 做 LoRA 微調。

預設 FP16、batch=1、梯度檢查點，目標是放進 RTX 2080 Ti 11GB。
--smoke --mock 只驗證資料準備與輸出路徑，不載入正式權重、不跑正式訓練。
"""
from __future__ import annotations

import argparse
import json
import os
import random
from pathlib import Path

from PIL import Image

from square_crop import crop_square


def parse_args() -> argparse.Namespace:
    p = argparse.ArgumentParser(description="缺陷圖生成 LoRA 訓練")
    p.add_argument("--dataset", required=True, help="已標註缺陷資料夾")
    p.add_argument("--kind", choices=["thread", "rust"], required=True)
    p.add_argument("--root", default=os.environ.get("VZ_DEFECT_SYNTH_ROOT", r"D:\Models\DefectSynth"))
    p.add_argument("--steps", type=int, default=1000)
    p.add_argument("--rank", type=int, default=8)
    p.add_argument("--lr", type=float, default=1e-4)
    p.add_argument("--subtypes", default="", help="可選 CSV：檔名,子類型。沒寫到的樣本用通用牙傷提示詞。")
    p.add_argument("--fp16", action="store_true", default=True)
    p.add_argument("--smoke", action="store_true")
    p.add_argument("--mock", action="store_true")
    p.add_argument("--cpu", action="store_true", help="強制用 CPU；無 CUDA 時也會自動改走 CPU。")
    p.add_argument("--resolution", type=int, default=512, help="訓練解析度，須為 8 的倍數。")
    p.add_argument("--seed", type=int, default=123)
    return p.parse_args()


def list_pairs(dataset: Path) -> list[tuple[Path, Path]]:
    exts = {".bmp", ".png", ".jpg", ".jpeg"}
    pairs = []
    for img in sorted(dataset.iterdir()):
        if img.suffix.lower() not in exts:
            continue
        if img.name.endswith(".mask.png") or img.name.endswith("_mask.png"):
            continue
        for cand in (
            img.with_name(img.stem + ".mask.png"),
            img.with_name(img.stem + "_mask.png"),
            img.with_suffix(".png") if img.suffix.lower() != ".png" else None,
            dataset / "masks" / (img.stem + ".png"),
        ):
            if cand is not None and cand.exists() and cand != img:
                pairs.append((img, cand))
                break
    return pairs


def load_rgb(path: Path) -> Image.Image:
    im = Image.open(path)
    if im.mode == "L":
        im = im.convert("RGB")
    else:
        im = im.convert("RGB")
    return im


def load_mask(path: Path, size: tuple[int, int] | None = None) -> Image.Image:
    m = Image.open(path).convert("L")
    if size is not None:
        m = m.resize(size, Image.NEAREST)
    return m.point(lambda v: 255 if v > 0 else 0)


PROMPTS = {
    "dent": "vzthreaddent, grayscale industrial camera close-up of a metal screw thread, crushed and flattened thread crest, deformed metal and changed highlight, black and white inspection photo",
    "break": "vzthreadbreak, grayscale industrial camera close-up of a metal screw thread, broken thread with a missing segment, interrupted crest, black and white inspection photo",
    "generic": "vzthreaddamage, grayscale industrial camera close-up of a metal screw thread, local thread damage, black and white inspection photo",
    "rust": "vzrustrain, color industrial camera close-up of a metal part, dark brown rust stain on the middle layer, inspection photo",
}


def load_subtypes(dataset: Path, explicit: str) -> dict[str, str]:
    path = Path(explicit) if explicit else dataset / "subtypes.csv"
    mapping: dict[str, str] = {}
    if not path.exists():
        return mapping
    for raw in path.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if not line or line.startswith("#") or line.lower().startswith("filename") or line.startswith("檔名"):
            continue
        parts = [p.strip() for p in line.split(",")]
        if len(parts) < 2:
            continue
        name = Path(parts[0]).name
        mapping[name] = parts[1]
        mapping[Path(name).stem] = parts[1]
    return mapping


def prompt_for(kind: str, image: Path, subtypes: dict[str, str]) -> str:
    if kind == "rust":
        return PROMPTS["rust"]
    label = subtypes.get(image.name) or subtypes.get(image.stem) or "generic"
    key = label.strip().lower()
    if key in ("壓傷", "dent", "vzthreaddent"):
        return PROMPTS["dent"]
    if key in ("斷牙", "斷裂", "break", "vzthreadbreak"):
        return PROMPTS["break"]
    return PROMPTS["generic"]


def prepare_preview(pairs, out_dir: Path, kind: str) -> None:
    out_dir.mkdir(parents=True, exist_ok=True)
    meta = {"kind": kind, "count": len(pairs), "pairs": []}
    for img, mask in pairs:
        meta["pairs"].append({"image": str(img), "mask": str(mask)})
    (out_dir / "dataset_index.json").write_text(json.dumps(meta, ensure_ascii=False, indent=2), encoding="utf-8")


def mock_train(args: argparse.Namespace, pairs) -> None:
    out = Path(args.root) / "lora" / args.kind
    out.mkdir(parents=True, exist_ok=True)
    prepare_preview(pairs, out, args.kind)
    info = {
        "mock": True,
        "smoke": bool(args.smoke),
        "steps": min(args.steps, 2) if args.smoke else args.steps,
        "fp16": True,
        "note": "冒煙模式未載入 Stable Diffusion，也未寫入正式 LoRA 權重。",
    }
    (out / "smoke_train.json").write_text(json.dumps(info, ensure_ascii=False, indent=2), encoding="utf-8")
    print("mock/smoke 訓練完成：", out)


def real_train(args: argparse.Namespace, pairs) -> None:
    import torch
    import torch.nn.functional as F
    from diffusers import DDPMScheduler, StableDiffusionInpaintPipeline
    from peft import LoraConfig

    use_cuda = torch.cuda.is_available() and not args.cpu
    if use_cuda:
        # 2080 Ti 是 sm_75，只能用 FP16，不能用 BF16。
        dtype = torch.float16
        device = torch.device("cuda")
    else:
        # CPU 沒有可用的 FP16 訓練路徑，改用 FP32。
        dtype = torch.float32
        device = torch.device("cpu")
        print("使用 CPU／FP32 訓練。", flush=True)

    resolution = max(64, args.resolution - (args.resolution % 8))
    model_dir = Path(args.root) / "sd15-inpaint"
    if not model_dir.exists():
        raise SystemExit(f"找不到模型目錄：{model_dir}。請先執行 download_models.ps1。")

    pipe = StableDiffusionInpaintPipeline.from_pretrained(
        str(model_dir),
        torch_dtype=dtype,
        safety_checker=None,
        requires_safety_checker=False,
        local_files_only=True,
    )
    unet, vae, text_encoder, tokenizer = pipe.unet, pipe.vae, pipe.text_encoder, pipe.tokenizer
    scheduler = DDPMScheduler.from_pretrained(str(model_dir), subfolder="scheduler")
    vae.requires_grad_(False)
    text_encoder.requires_grad_(False)
    unet.requires_grad_(False)
    unet.add_adapter(
        LoraConfig(
            r=args.rank,
            lora_alpha=args.rank,
            init_lora_weights="gaussian",
            target_modules=["to_k", "to_q", "to_v", "to_out.0"],
        )
    )
    if use_cuda:
        unet.enable_gradient_checkpointing()
    unet.to(device, dtype=dtype)
    vae.to(device, dtype=dtype)
    text_encoder.to(device, dtype=dtype)
    params = [p for p in unet.parameters() if p.requires_grad]
    if use_cuda:
        # GradScaler 不能 unscale FP16 梯度：LoRA 可訓練參數保留 FP32（前向仍由 autocast 走 FP16）。
        for p in params:
            p.data = p.data.float()
    opt = torch.optim.AdamW(params, lr=args.lr)
    scaler = torch.amp.GradScaler("cuda") if use_cuda else None
    subtypes = load_subtypes(Path(args.dataset), args.subtypes)
    embed_cache: dict[str, object] = {}

    def embeds_for(prompt: str):
        cached = embed_cache.get(prompt)
        if cached is not None:
            return cached
        tokens = tokenizer(prompt, padding="max_length", max_length=tokenizer.model_max_length, truncation=True, return_tensors="pt")
        with torch.no_grad():
            value = text_encoder(tokens.input_ids.to(device))[0]
        embed_cache[prompt] = value
        return value

    rng = random.Random(args.seed)
    torch.manual_seed(args.seed)
    steps = 2 if args.smoke else args.steps
    unet.train()
    loss_log = []
    for step in range(steps):
        img_path, mask_path = pairs[rng.randrange(len(pairs))]
        prompt_embeds = embeds_for(prompt_for(args.kind, img_path, subtypes))
        full = load_rgb(img_path)
        full_mask = load_mask(mask_path)
        if full_mask.size != full.size:
            full_mask = full_mask.resize(full.size, Image.NEAREST)
        image, mask, _ = crop_square(full, full_mask)
        image = image.resize((resolution, resolution), Image.BICUBIC)
        mask = mask.resize((resolution, resolution), Image.NEAREST)
        img_t = torch.from_numpy(__import__("numpy").array(image)).permute(2, 0, 1).float() / 127.5 - 1.0
        mask_t = torch.from_numpy(__import__("numpy").array(mask)).float() / 255.0
        img_t = img_t.unsqueeze(0).to(device, dtype=dtype)
        mask_t = mask_t.unsqueeze(0).unsqueeze(0).to(device, dtype=dtype)
        masked = img_t * (mask_t < 0.5)
        with torch.no_grad():
            latents = vae.encode(img_t).latent_dist.sample() * vae.config.scaling_factor
            masked_latents = vae.encode(masked).latent_dist.sample() * vae.config.scaling_factor
            mask_lat = F.interpolate(mask_t, size=latents.shape[-2:])
        noise = torch.randn_like(latents)
        timesteps = torch.randint(0, scheduler.config.num_train_timesteps, (1,), device=device).long()
        noisy = scheduler.add_noise(latents, noise, timesteps)
        if use_cuda:
            with torch.autocast("cuda", dtype=torch.float16):
                pred = unet(torch.cat([noisy, mask_lat, masked_latents], dim=1), timesteps, encoder_hidden_states=prompt_embeds).sample
                loss = F.mse_loss(pred.float(), noise.float())
            scaler.scale(loss).backward()
            scaler.step(opt)
            scaler.update()
        else:
            pred = unet(torch.cat([noisy, mask_lat, masked_latents], dim=1), timesteps, encoder_hidden_states=prompt_embeds).sample
            loss = F.mse_loss(pred.float(), noise.float())
            loss.backward()
            opt.step()
        opt.zero_grad(set_to_none=True)
        loss_log.append(float(loss.detach().cpu()))
        if (step + 1) % 10 == 0 or step == 0 or step + 1 == steps:
            extra = ""
            if use_cuda:
                extra = f" vram={torch.cuda.max_memory_allocated() / (1024 ** 3):.2f}GB"
            print(f"step {step+1}/{steps} loss={loss_log[-1]:.4f}{extra}", flush=True)

    out = Path(args.root) / "lora" / args.kind
    out.mkdir(parents=True, exist_ok=True)
    unet.save_attn_procs(str(out)) if hasattr(unet, "save_attn_procs") else None
    try:
        from peft.utils import get_peft_model_state_dict
        from diffusers.utils import convert_state_dict_to_diffusers
        lora_state = convert_state_dict_to_diffusers(get_peft_model_state_dict(unet))
        StableDiffusionInpaintPipeline.save_lora_weights(str(out), unet_lora_layers=lora_state)
    except Exception as ex:
        print("改用 unet.save_pretrained 存 LoRA：", ex, flush=True)
        unet.save_pretrained(str(out))
    saved = list(out.glob("*"))
    if not saved:
        raise SystemExit(f"LoRA 目錄是空的：{out}")
    (out / "train_info.json").write_text(
        json.dumps({
            "kind": args.kind,
            "steps": steps,
            "rank": args.rank,
            "fp16": bool(use_cuda),
            "device": str(device),
            "resolution": resolution,
            "lr": args.lr,
            "square_crop": True,
            "last_loss": loss_log[-1],
            "files": [p.name for p in saved],
        }, indent=2),
        encoding="utf-8",
    )
    print("LoRA 已寫入", out)


def main() -> None:
    args = parse_args()
    dataset = Path(args.dataset)
    if not dataset.is_dir():
        raise SystemExit(f"找不到資料夾：{dataset}")
    pairs = list_pairs(dataset)
    if len(pairs) < 1:
        raise SystemExit("資料夾裡找不到成對的缺陷圖與遮罩。請提供同名 .mask.png 或 masks/。")
    if args.mock or args.smoke:
        mock_train(args, pairs)
        if args.mock:
            return
    real_train(args, pairs)


if __name__ == "__main__":
    main()
