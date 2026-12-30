# 2026-12-29 Windows CPU GUI Test

[繁體中文](2026-12-29-windows-cpu-gui-test.md) · **English** · [日本語](2026-12-29-windows-cpu-gui-test.ja.md)

[Back to test report index](README.en.md)

**Conclusion:** The build and startup succeeded.

## Test Information

| Item | Details |
| --- | --- |
| Date | The original record is dated 2026-12-29. The recording commit was made on 2026-12-30 at 09:27 (UTC+8). |
| Version | Branch `UItest`, based on `main` at `0c675a4`; testing only, with no product code changes. Recording commit: `fb12dc4`. |
| Environment | Windows Server 2022, 1024×768 screen, DPI 96, no `nvcuda.dll`. |
| Data | 16 synthetic images (8 NG, 8 OK), 256×256. |
| Source | [UItest / uitest-2026-12-29.md](https://github.com/congnarldria/VzAiStudio/blob/fb12dc43e0038b3799f87a147661424e049fcf99/docs/uitest-2026-12-29.md) |

```powershell
scripts/build-windows.ps1 -Configuration Debug
```

## Build and Functionality

The Debug build succeeded with 0 warnings and 0 errors; the native DLL used CPU-only LibTorch. The app started, and both the training window and `model-meta.json` showed CPU. The test covered projects, the flow bar, nodes, annotation, context menus, settings, CPU training, stopping, inference, and export. Settings for CPU, disabling the automatic version-save prompt, and recent projects persisted after restart. The original record notes that `studio.log` contained only three session-start lines throughout, with no entries for saving annotations, training, or exceptions.

## Training Results

Values below are from the actual `curves.json`.

### Segmentation Training: 8 Epochs

Device: CPU. The original record lists 13 training and 3 validation samples.

| Epoch | Training loss | Validation loss | Validation Dice |
| --- | --- | --- | --- |
| 1 | 1.17574 | 1.22463 | 0 |
| 4 | 1.04404 | 1.10060 | 1 |
| 8 | 1.02751 | 1.07950 | 0 |

### Segmentation Training: 20 Epochs

| Epoch | Training loss | Validation loss | Validation Dice |
| --- | --- | --- | --- |
| 1 | 1.07043 | 1.11047 | 1 |
| 4 | 0.980335 | 1.02904 | 1 |
| 10 | 0.95543 | 1.00581 | 1 |
| 19 | 0.929911 | 1.00296 | 1 |
| 20 | 0.942136 | 1.00304 | 1 |

The loss was Focal + foreground Soft Dice (`lambda_dice = 1`). Validation loss stayed around 1.00–1.03 from epoch 4 onward, while training loss decreased. Validation Dice jumped between 0 and 1; the program records Dice as 1.0 when the denominator is 0.

| Item | Result |
| --- | --- |
| Classification, 4 CPU epochs | Loss 0.695114 → 0.536237 |
| Unsupervised segmentation, 4 CPU epochs | Loss 0.0233051 → 0.0215616 |
| Stop training | Version `v20261229-171215-135` had `epochsFinished` = 1 and did not complete 20 epochs. |

## Issues Found at the Time

| Severity | Issues |
| --- | --- |
| High | Adding a node that requires a view converter produced an English binding error; the segmentation workspace covered the flow bar and still had `返回主流程`; other nodes opened separate windows extending beyond the screen; the training window was modal, preventing node switching or continued annotation during training; the UI displayed third-party names that should not appear in public interfaces. |
| Medium | Default defect color was red `#E74C3C`; there were no 5/25/50/100 brush presets; the gallery duplicated entries after `保存為 OK 並下一張`; switching away from unmodified images rewrote the mask; training showed no estimated remaining time; evaluation recall of the 8-epoch model was 0%, inconsistent with later 20-epoch inference; the test set showed recall 1 even though `labeledCount` was 0. |
| Low | The startup window exceeded 1024×768; the detection list showed English `Unlabeled`; empty areas of the flow bar and the annotation canvas had no context menus; the option to apply a flow template could not be found. |
