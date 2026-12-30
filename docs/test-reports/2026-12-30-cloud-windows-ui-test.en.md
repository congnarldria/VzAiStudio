# 2026-12-30 Cloud Windows UI Test

[繁體中文](2026-12-30-cloud-windows-ui-test.md) · **English** · [日本語](2026-12-30-cloud-windows-ui-test.ja.md)

[Back to test report index](README.en.md)

**Conclusion:** The main workflows passed at both `1920×1080` and `1600×900`. One actual issue was found: dragging the on-screen keyboard in English mode resets the input mode to Chinese/Zhuyin. This was reproduced twice.

## Test Information

| Item | Details |
| --- | --- |
| Test time | 2026-12-30 20:30–20:52 (UTC+8) |
| Tested commit | `ba01ed9` (`origin/main`) |
| Environment | Cloud Windows VM, CPU-only, no CUDA GPU; `en-US` locale, Microsoft Bopomofo IME not installed |
| Resolutions | `1920×1080` / `1600×900` |
| Out of scope | No training or long inference was run in this test |

## Build and Startup

```powershell
scripts/build-windows.ps1 -Configuration Debug
```

| Item | Result | Details |
| --- | --- | --- |
| Build | Passed | Target `net10.0-windows`; 0 errors, 18 warnings, exit code 0. |
| Startup and `studio.log` | Passed | Started cleanly with the title `VzAiStudio 0.1.0.0 — 未開啟工程`; native DLL `VzAiStudio.Native.dll` loaded; no startup exceptions. |

## UI Test Cases

| # | Item | Result | Procedure and observations |
| --- | --- | --- | --- |
| 1 | Open an existing project | Passed | Opened `既有專案測試` (10 images). No false save-before-leave dialog appeared when no project was open or there were no unsaved changes. The gallery (10/10) and flow loaded; the status bar showed `影像已全部載入記憶體 10/10`. |
| 2 | Create a screw thread-damage project | Passed | Created `牙傷測試專案`, generated 10 synthetic `1024×1024` PNGs outside the repository, and imported them. Thumbnail switching (for example, to T10) and RAM preloading (100% hit rate) worked. |
| 3 | Flow template and node creation | Passed | Applied `兩段式灰階螺絲牙傷` and added a `分割` node through `＋新增節點`. The flow bar remained pinned at the top. |
| 4 | Manual annotation | Passed | Double-clicked `牙傷分割` to open the embedded workspace; no separate window opened and there was no `返回主流程` button. Brushes of 5/25/50/100 px and a custom 40 px brush worked; the defect mask was green (`#2ECC71`), and the upper splitter was draggable. The full canvas context menu included brush size, switch to eraser, undo, redo, clear current mask, zoom to fit, 100%, previous image, next image, and save (`筆刷大小` / `切換到橡皮擦` / `復原` / `重做` / `清除目前遮罩` / `縮放至適合` / `100%` / `上一張` / `下一張` / `保存`). Canceling the clear-mask confirmation preserved the mask. |
| 5 | Hardware status and Roboflow placeholders | Passed | The status bar `硬體使用狀態` showed RAM; VRAM showed `–` in CPU mode. Roboflow options were disabled in the `影像` menu, the `訓練推理` menu, and the batch export dialog. |
| 6 | On-screen keyboard layout, drag position, and close | Passed | The English QWERTY layout worked; dragging more than 120 px kept the keyboard detached; the title bar `✕` closed it. The input-mode problem after dragging is described below. |

## Issue Found

Dragging the on-screen keyboard more than 120 px in **English mode** preserves the detached position, but **resets the input mode to Chinese/Zhuyin** and shows the missing Microsoft Bopomofo warning again. Reproduced twice. The issue existed in the tested commit `ba01ed9`.

## Environment Limitations

| Limitation | Impact |
| --- | --- |
| The cloud VM had only `en-US` and no Microsoft Bopomofo IME | Chinese Zhuyin typing could not be verified on this VM; the app correctly displayed the missing-IME warning. |
| SAM weights were missing | The status bar showed an accurate warning; manual brush annotation was unaffected. |
