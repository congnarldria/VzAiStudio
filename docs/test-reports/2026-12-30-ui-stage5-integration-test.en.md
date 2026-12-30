# 2026-12-30 Full UI and Stage 5 Integration Test

[繁體中文](2026-12-30-ui-stage5-integration-test.md) · **English** · [日本語](2026-12-30-ui-stage5-integration-test.ja.md)

[Back to test report index](README.en.md)

**Conclusion:** The integrated build on cloud Windows had 0 errors. Automated tests: 1,128 passed, 0 failed, and 1 skipped. The local GPU computer completed the CUDA build, and the post-integration fixes were verified there.

## Test Information and Integration Scope

The tested commit was `18f80a5`, committed on 2026-12-30 at 14:53 (UTC+8). It integrates 8 UI feature branches, `stage5-nightly3`, `stage5-sdk-samples`, `stage5-cpustress`, `feature/detr-export`, and documentation. The original records do not state the exact start and end times of this test.

| Category | Branch | Merge commit |
| --- | --- | --- |
| UI | `ui/flow-node-train-infer` | `71747c2` |
| UI | `ui/onscreen-keyboard` | `8b72362` |
| UI | `ui/rules-compliance` | `b7283f2` |
| UI | `ui/train-curve-metrics` | `751de76` |
| UI | `ui/statusbar-memory` | `1073541` |
| UI | `ui/gallery-thumbs-fastswitch` | `46d5751` |
| UI | `ui/annot-toolbar-splitter` | `e28dea3` |
| UI | `ui/image-source-memory-train` | `2d87b15`、`d54aeca` |
| Stage 5 | `stage5-nightly3` | `9a60fc3` |
| Stage 5 | `stage5-sdk-samples` | `ef2588e` |
| Stage 5 | `stage5-cpustress` | `4b1ed66` |
| DETR | `feature/detr-export` | `95e33a1` |
| Documentation | `main` (`74eb713`, `64ab35b`) | `b3aa8a0`, `18f80a5` |

Git history also shows that `stage5-detrfix` was merged in `54dc79d`, and that merge was subsequently reverted by `1700ecb`.

## Build and Test Results

| Environment | Item | Result |
| --- | --- | --- |
| Cloud Windows (CPU-only) | Debug build | 0 errors, target `net10.0-windows`. |
| Cloud Windows (CPU-only) | Automated test suite | **1,128 passed, 0 failed, 1 skipped**. The skipped test required CUDA, and the VM was CPU-only. |
| `DESKTOP-VBD690S`（Windows 10, RTX 2080 Ti） | CUDA native DLL | Built `VzAiStudio.Native.dll` with VS 18 Insiders CMake and LibTorch (`D:\third_party\libtorch`); size 1,833,984 bytes. |
| `DESKTOP-VBD690S`（Windows 10, RTX 2080 Ti） | `VzAiStudio.App.exe` | Built with 0 errors. |

## Post-Integration Fixes

The following fixes were committed after the integration commit and verified on `DESKTOP-VBD690S`. These results are separate from the tests of `18f80a5` itself.

| Commit | Commit time (UTC+8) | Fix |
| --- | --- | --- |
| `a7a0b69` | 2026-12-30 16:23 | Fixed a startup crash by setting the `ImageMemoryLoadPercent` binding to `Mode=OneWay`. |
| `f9d2a59` | 2026-12-30 16:29 | Fixed Zhuyin `SendInput` by completing the x64 `INPUT` union to 40 bytes. |
| `665f623` | 2026-12-30 16:30 | Added disabled Roboflow placeholder options. |
| `f1616cf` | 2026-12-30 16:32 | The on-screen keyboard detaches when dragged more than 120 DIP; added a close button. |
| `04f53bf` | 2026-12-30 16:38 | Fixed false save-before-leave dialogs. |
| `ce40e2a` | 2026-12-30 16:46 | Added a splitter between the flow area and workspace, and changed thumbnails to compact 56×56 images. |
