# 2026-12-31 Local Windows WPF Flow-Card, On-Screen Keyboard & 2026 Auto-Labeling Test Report

- Languages: [繁體中文](2026-12-31-windows-wpf-flowcard-keyboard-autolabel-tests.md) | [English](2026-12-31-windows-wpf-flowcard-keyboard-autolabel-tests.en.md) | [日本語](2026-12-31-windows-wpf-flowcard-keyboard-autolabel-tests.ja.md)
- Back to index: [Test Reports Index](README.en.md)

## Summary

- **Date**: 2026-12-31 07:58 (UTC+8)
- **Commit**: `7b496f4` (`origin/main`)
- **Environment**: `DESKTOP-VBD690S` (Windows 10, RTX 2080 Ti, .NET 10 SDK, `net10.0-windows`)
- **Build**: `VzAiStudio.App.csproj` Debug build succeeded with **0 errors** (17 pre-existing platform warnings, produced `VzAiStudio.App.exe`)
- **Test Result**: **83 passed, 0 failed, 0 skipped** (duration: 3 s)

## Commands

```powershell
dotnet build src\VzAiStudio.App\VzAiStudio.App.csproj -c Debug --no-restore
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Debug --no-restore --filter "FlowCardInteraction|OnScreenKeyboardMode|OnScreenKeyboardEditing|AutoLabeling2026|Sam2BackendRouting"
```

## Covered Scope

1. **Flow-card interaction (`FlowCardInteraction` / `FlowCardInteractionWpfTests`)**: single-click selection and drag without switching the embedded workspace, double-click to switch/open embedded module workspaces, paired-card independent left/right open with group drag and undo, and single-click card action icons (train/infer/stop).
2. **On-screen keyboard mode preservation & editing (`OnScreenKeyboardMode` / `OnScreenKeyboardEditing`)**: preserving English/Symbol mode and Shift state after dragging (both within and beyond 120 px) and when focus returns to the same field without resetting to Zhuyin; top-right vector Backspace, Zhuyin candidate bar (`選字 ↓`, `1–9`, `◀ / ▶`), suppressing auto-popup on brush-size and read-only ComboBoxes, and dark-theme `Expander` styling.
3. **2026 auto-labeling integration (`AutoLabeling2026` / `Sam2BackendRouting`)**: SAM 2.1 / HQ-SAM 2 three-output ONNX routing, small-defect local crop magnification, local Ollama Qwen3-VL 0–1000 coordinate conversion, 2026 cloud preset catalog, and open-vocabulary detection bridge.

## Conclusion

All 83 Windows WPF and core unit tests passed with 0 failures and 0 skips.
