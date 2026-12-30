# 2026-12-28 Real-Screw End-to-End Benchmark

[繁體中文](2026-12-28-real-screw-end-to-end-benchmark.md) · **English** · [日本語](2026-12-28-real-screw-end-to-end-benchmark.ja.md)

[Back to test report index](README.en.md)

**Conclusion:** CPU and RTX 2080 Ti CUDA outputs were consistent, and no CUDA crash was observed. The full set of upgrades was not clearly better than the old baseline on rust data. It was better on thread-damage data, but the thread annotations had known problems.

## Test Information

| Item | Details |
| --- | --- |
| Recorded at | 2026-12-28 07:20 (UTC+8) |
| Version | Testing was based on `3b9d257` with the upgrades not yet committed. The results were subsequently recorded in `83b1d71` (2026-12-28 07:31, UTC+8). |
| Environment and method | A temporary console program called the Release Core and native DLLs to compare CPU and RTX 2080 Ti CUDA. All training ran on RTX 2080 Ti CUDA. |
| Build and regression | Debug/Release builds: 0 warnings, 0 errors. Full Debug regression: 553/553 passed in two consecutive runs. |
| Source | [BOT交接計劃.md](../../BOT交接計劃.md) |

The original 10 validation/test images had only image-level OK/NG labels, so 5 images with pixel annotations were held out as a fixed pixel-level validation set. Color rust had 12 training images (10 NG, 2 OK); thread damage had 15 (12 NG, 3 OK). Each dataset used 5 pixel-validation images (4 NG, 1 OK) and a further 10 images (8 NG, 2 OK) for image-level evaluation. Settings: SmallDefect, seed 42, learning rate 0.001. Rust used color 320×240 images, batch 4; thread damage used grayscale images copied to 3 channels, 512×384, batch 2. The old baseline was StandardUNet, standard RGB, and Focal+Dice, without OHEM, EMA, best-checkpoint retention, or connected-component filtering, at threshold 0.5.

## Inference Speed Estimate Before Training

Values are medians; 3 warm-up runs and 10 measured runs.

| Module | Configuration | CPU only | RTX 2080 Ti CUDA | CUDA speedup |
|---|---|---|---|---|
| Supervised segmentation SmallDefect | StandardUNet 256×256 | 28.57 ms (35.00 FPS) | 1.36 ms (737.82 FPS) | 21.0× |
| Supervised segmentation SmallDefect | RepVGG not fused 256×256 | 58.57 ms (17.07 FPS) | 2.84 ms (351.83 FPS) | 20.6× |
| Supervised segmentation SmallDefect | RepVGG reparameterized and fused 256×256 | 29.14 ms (34.32 FPS) | 1.36 ms (736.92 FPS) | 21.4× |
| Supervised segmentation SmallDefect | StandardUNet 128×128 | 7.23 ms (138.22 FPS) | 0.89 ms (1122.96 FPS) | 8.1× |
| Supervised segmentation SmallDefect | RepVGG not fused 128×128 | 11.57 ms (86.43 FPS) | 2.22 ms (450.92 FPS) | 5.2× |
| Supervised segmentation SmallDefect | RepVGG reparameterized and fused 128×128 | 7.08 ms (141.22 FPS) | 0.85 ms (1181.27 FPS) | 8.3× |
| Object detection Medium | Fast 256×256 | 2.16 ms (463.07 FPS) | 0.51 ms (1973.36 FPS) | 4.2× |
| Object detection Medium | Balanced 320×320 | 6.79 ms (147.37 FPS) | 0.58 ms (1732.65 FPS) | 11.7× |
| Object detection Medium | HighPrecision 384×384 | 22.81 ms (43.84 FPS) | 1.50 ms (665.91 FPS) | 15.2× |

## Real Color Rust Screws: 30 Epochs

| Group | Operating point | Validation pixel F1 (Dice) | Validation pixel IoU | Validation image F1 | False positive rate | Miss rate | Training time | Median CUDA inference per image | Median CPU inference per image |
|---|---|---|---|---|---|---|---|---|---|
| Baseline | Threshold 0.5 | 88.06% | 78.66% | 100.00% | 0.00% | 0.00% | 14.24 s | 6.02 ms | 38.72 ms |
| Baseline (reference, scanned threshold 0.6) | Threshold 0.6 | 88.40% | 79.21% | 100.00% | 0.00% | 0.00% | Same as above | Same as above | Same as above |
| P0–P2 upgraded | Threshold 0.65, minimum area 0 | 86.17% | 75.70% | 100.00% | 0.00% | 0.00% | 17.02 s | 7.25 ms | 40.58 ms |
| Ablation: StandardUNet + upgrades | Threshold 0.7, minimum area 0 | 89.01% | 80.20% | 100.00% | 0.00% | 0.00% | 16.01 s | 7.50 ms | 40.70 ms |
| Ablation: only replaced backbone with RepVGG | Threshold 0.8 | 88.15% | 78.81% | 100.00% | 0.00% | 0.00% | 14.68 s | 5.40 ms | 38.10 ms |
| Ablation: upgraded without RustLabChroma | Threshold 0.65, minimum area 10 | 87.31% | 77.48% | 100.00% | 0.00% | 0.00% | 16.80 s | 5.40 ms | 38.30 ms |

## Real Color Rust Screws: 100 Epochs

| Group | Operating point | Validation pixel F1 (Dice) | Validation pixel IoU | Validation image F1 | False positive rate | Miss rate | Training time | Median CUDA inference per image | Median CPU inference per image |
|---|---|---|---|---|---|---|---|---|---|
| Baseline | Threshold 0.5 | 89.16% | 80.45% | 100.00% | 0.00% | 0.00% | 46.82 s | 6.43 ms | 41.02 ms |
| Baseline (reference, scanned threshold 0.7) | Threshold 0.7 | 89.52% | 81.04% | 100.00% | 0.00% | 0.00% | Same as above | Same as above | Same as above |
| P0–P2 upgraded | Threshold 0.7, minimum area 0 | 89.60% | 81.15% | 100.00% | 0.00% | 0.00% | 55.68 s | 7.54 ms | 42.70 ms |
| Ablation: StandardUNet + upgrades | Threshold 0.7 | 88.90% | 80.02% | 100.00% | 0.00% | 0.00% | 53.34 s | 8.25 ms | 42.69 ms |
| Ablation: only replaced backbone with RepVGG | Threshold 0.5 (best scanned value 0.05, same metrics) | **90.36%** | **82.42%** | 100.00% | 0.00% | 0.00% | 48.73 s | 5.07 ms | 40.04 ms |
| Ablation: upgraded without RustLabChroma | Threshold 0.65 | 90.30% | 82.31% | 100.00% | 0.00% | 0.00% | 55.48 s | 5.41 ms | 39.33 ms |
| Ablation: upgraded without EMA / best checkpoint | Threshold 0.75 | 89.54% | 81.06% | 100.00% | 0.00% | 0.00% | 49.04 s | 7.20 ms | 42.41 ms |

## Real Thread Damage: 30 Epochs

| Group | Operating point | Validation pixel F1 (Dice) | Validation pixel IoU | Validation image F1 | False positive rate | Miss rate | Training time | Median CUDA inference per image | Median CPU inference per image |
|---|---|---|---|---|---|---|---|---|---|
| Baseline | Threshold 0.5 | 46.19% | 30.03% | 88.89% | 100.00% | 0.00% | 28.92 s | 9.83 ms | 119.88 ms |
| Baseline (reference, scanned threshold 0.75) | Threshold 0.75 | 54.24% | 37.21% | 100.00% | 0.00% | 0.00% | Same as above | Same as above | Same as above |
| P0–P2 upgraded | Threshold 0.65, minimum area 160 | 58.80% | 41.64% | 100.00% | 0.00% | 0.00% | 35.84 s | 14.13 ms | 124.69 ms |
| Ablation: StandardUNet + upgrades | Threshold 0.05, minimum area 160 | 51.10% | 34.32% | 88.89% | 100.00% | 0.00% | 32.49 s | 14.01 ms | 124.18 ms |
| Ablation: only replaced backbone with RepVGG | Threshold 0.5 | 43.38% | 27.70% | 75.00% | 100.00% | 25.00% | 30.89 s | 8.55 ms | 119.35 ms |
| Ablation: upgraded without ThreadPeriodicResidual | Threshold 0.05, minimum area 160 | 29.23% | 17.12% | 66.67% | 0.00% | 50.00% | 36.09 s | 8.61 ms | 118.30 ms |
| Ablation: upgraded without EMA / best checkpoint | Threshold 0.55, minimum area 40 | 54.35% | 37.32% | 100.00% | 0.00% | 0.00% | 31.29 s | 13.86 ms | 122.69 ms |

## Real Thread Damage: 100 Epochs

| Group | Operating point | Validation pixel F1 (Dice) | Validation pixel IoU | Validation image F1 | False positive rate | Miss rate | Training time | Median CUDA inference per image | Median CPU inference per image |
|---|---|---|---|---|---|---|---|---|---|
| Baseline | Threshold 0.5 | 49.79% | 33.15% | 100.00% | 0.00% | 0.00% | 97.12 s | 9.71 ms | 117.15 ms |
| Baseline (reference, scanned threshold 0.8) | Threshold 0.8 | 50.12% | 33.44% | 100.00% | 0.00% | 0.00% | Same as above | Same as above | Same as above |
| P0–P2 upgraded | Threshold 0.7, minimum area 0 | 59.52% | 42.37% | 100.00% | 0.00% | 0.00% | 118.08 s | 14.06 ms | 125.80 ms |
| Ablation: StandardUNet + upgrades | Threshold 0.05, minimum area 160 | 48.67% | 32.16% | 88.89% | 100.00% | 0.00% | 108.23 s | 14.75 ms | 125.62 ms |
| Ablation: only replaced backbone with RepVGG | Threshold 0.5 | 47.70% | 31.32% | 85.71% | 0.00% | 25.00% | 102.72 s | 8.75 ms | 118.39 ms |
| Ablation: upgraded without ThreadPeriodicResidual | Threshold 0.05, minimum area 80 | **62.65%** | **45.61%** | 85.71% | 0.00% | 25.00% | 118.20 s | 8.58 ms | 116.54 ms |
| Ablation: upgraded without EMA / best checkpoint | Threshold 0.05 | 61.65% | 44.56% | 100.00% | 0.00% | 0.00% | 104.72 s | 14.42 ms | 122.82 ms |

## Image-Level Evaluation and Limitations

- Rust: on the original 10 test images, every group at its listed operating point had image-level F1 of 100%, a false positive rate of 0%, and a miss rate of 0%.

Thread damage: on the original 10 test images, the 30-epoch baseline (threshold 0.5) had F1 of 94.12% (false positives 50%, misses 0%), and the upgraded group had 93.33% (false positives 0%, misses 12.5%). At 100 epochs, the baseline, the upgraded group, and the upgraded group without preprocessing all had 93.33% (false positives 0%, misses 12.5%); the upgraded group without EMA had 87.50% (false positives 50%, misses 12.5%).

The maximum absolute difference between CUDA and CPU probability maps for the same model ranged from 8.3×10⁻⁷ to 5.9×10⁻⁶. All CUDA cases actually ran on CUDA without falling back to CPU. Periodic thread-texture preprocessing clearly helped at 30 epochs, but at 100 epochs the highest result came from disabling it. Enabling color preprocessing increased end-to-end time by about 1–4 ms on CUDA and about 1–7 ms on CPU.

Limitations: the validation set had only 5 images, including only 1 OK image, so the image-level false positive rate varied widely. Thresholds and minimum areas were selected on the same validation set, making the estimates optimistic. Thread masks reused earlier coarse annotations that had been identified as incorrect, so thread accuracy is useful only as a relative comparison. Training time is the full wall-clock time of CUDA training. Inference time is the per-image end-to-end median, including preprocessing, native inference, and result retrieval, with 3 repetitions per image.
