# 2026-12-31 Auto Pixel Labeling Rename and Auto-Labeling Documentation Update

[繁體中文](2026-12-31-auto-pixel-label-rename.md) · [English](2026-12-31-auto-pixel-label-rename.en.md) · [日本語](2026-12-31-auto-pixel-label-rename.ja.md)

- Time: 2026-12-31 10:36–10:38 (Taipei time, UTC+8)
- Base: `origin/main` `d6cd112`
- Branch: `ui/rename-anomaly-prelabel`
- Tested commit: `6f884c9`
- Environment: Linux, .NET SDK 10.0.405; build option `-p:EnableWindowsTargeting=true`

## Changes

- Renamed 「本機特徵貼邊預標（免訓練草稿）」 to 「自動像素標記（免訓練，CPU）」 (Auto pixel labeling (no training, CPU)), and updated status messages, tooltips, built-in help, the three READMEs, and other documentation.
- The combo text changed from `[本地可用] 本機特徵貼邊預標（免訓練草稿）（不規則遮罩）` to `[本地可用] 自動像素標記（免訓練，CPU）（不規則遮罩）`.
- The internal provider ID `local-edge-feature-mask`, classes, and settings keys are unchanged.
- Updated `docs/AUTO_LABELING.md` and its English and Japanese versions to match the current code: SAM 2.1 / HQ-SAM 2 with local cropping, local Ollama segmentation pre-label, and the cloud recommendations are integrated; MM-Grounding-DINO and YOLOE-26 have only catalog entries and an interface and cannot run in the app. All three languages now include a table of code, weights, and cloud service licenses with official sources; unconfirmed entries are marked unverified. The same outdated statements in the READMEs, OVERVIEW files, and built-in help were also corrected.

## Build

| Project | Errors | Warnings |
| --- | --- | --- |
| `VzAiStudio.App` | 0 | 17 |
| `VzAiStudio.Tests` | 0 | 0 |
| `VzAiStudio.HeadlessTests` | 0 | 0 |
| `VzAiStudio.CoreHostTests` | 0 | 0 |

Build warnings are the same as before the change; the 17 warnings in `VzAiStudio.App` are pre-existing.

## Tests

| Tests | After | Before (`d6cd112`) |
| --- | --- | --- |
| `VzAiStudio.CoreHostTests` | 39 passed, 0 failed, 0 skipped | 38 passed, 0 failed, 0 skipped |
| `VzAiStudio.HeadlessTests` | 79 passed, 11 failed, 1 skipped (91 total) | 79 passed, 11 failed, 1 skipped (91 total) |

The new test `AutoPixelLabelDisplayNameTests.LocalEdgeFeatureMask_ShowsNewDisplayName_AndKeepsProviderId` passed. It checks the new display name, the combo text, and the unchanged provider ID.

All 11 headless test failures were caused by the missing `VzAiStudio.Native` with LibTorch: 6 in `WorkstationSdkParityTests`, 4 in `LatencySizeAndCompareTests`, and 1 in `MultiModelStressTests`. The skipped test is a CUDA test. The failed and skipped tests are exactly the same as before the change; there are no new failures.

Text search: the tracked working tree contained 0 occurrences of the old Chinese names or the discarded intermediate names when the corresponding change was checked. This report quotes the old name only to explain the rename. The separate 「貼邊框選」 and 「貼邊點選」 tools kept their names.

## License records

`THIRD_PARTY_NOTICES` records SAM / MobileSAM / EfficientSAM, but does not yet list SAM 2.1, HQ-SAM 2, Ollama and Qwen, MM-Grounding-DINO, YOLOE-26, or the cloud services. This change did not add any of these models, and the application does not download them automatically. `THIRD_PARTY_NOTICES` was not modified, and no weights were added.

## Limitations

- `VzAiStudio.Tests` was not run on Windows, and the WPF interface was not operated.
- Licenses were checked against official public sources; entries that could not be confirmed, such as LocateAnything-3B, are marked unverified in the documentation.
- No Ollama, cloud, or SAM model inference was run.
