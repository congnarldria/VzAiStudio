# 2026-12-31 DETR Models Branch Integration Build and Test Report

- Languages: [繁體中文](2026-12-31-detr-models-merge-test.md) | [English](2026-12-31-detr-models-merge-test.en.md) | [日本語](2026-12-31-detr-models-merge-test.ja.md)
- Back to index: [Test report index](README.en.md)

## Integration Scope

- **Test date**: 2026-12-31 08:20–08:23 (UTC+8)
- **Tested commit**: `2036f98`
- **Environment**: Linux, .NET SDK 10.0.405, Debug; separate Git worktree. The user's Windows computer was not used.
- Starting from `origin/main` (`a77d47b`), a normal merge of `origin/merge/detr-models-into-main` (`7975561`) created merge commit `dfe5864` without conflicts. The contents of both sides were preserved.
- `stage5-detrfix` (`9853d97`), `feature/detr-models` (`88b076e`), and the original `main` are all ancestors of the result. Merging `feature/detr-models` directly would have conflicted in 2 files, so the previously prepared merge branch was used.
- **Restoration of previously reverted changes**: `stage5-detrfix` had been reverted by `1700ecb`. The initial post-merge build of `VzAiStudio.Tests` failed with 3 compilation errors (missing `RunJitDeviceGraphSelfTest` and a mismatched `RunDetrSelfTest` signature). Commit `2036f98` restored the remaining changes in 16 files: device fixes, C# and native bridging, timeout handling, and scripts. It retained the in-memory training changes from `main` and the newer device-rewriting code.

## Build Results (After the Fix)

| Project | Warnings | Errors |
| --- | --- | --- |
| `VzAiStudio.App` | 17 (existing platform and related analysis warnings) | 0 |
| `VzAiStudio.Tests` | 0 | 0 |
| `VzAiStudio.HeadlessTests` | 0 | 0 |

No project files changed. `EnableWindowsTargeting` was passed only on the command line, and net11 was not added. No forbidden vendor names were found in the changes relative to the original `main`.

## Test Results

| Test | Passed | Failed | Skipped | Total |
| --- | --- | --- | --- | --- |
| `VzAiStudio.HeadlessTests`, filter `CoreHostTests` | 0 | 0 | 0 | 0 (no matching tests) |
| `VzAiStudio.HeadlessTests`, filter `Detr\|OnScreenKeyboard\|FlowCardInteraction\|AutoLabeling2026` | 63 | 0 | 0 | 63 |
| Separate `VzAiStudio.CoreHostTests` project, all tests | 38 | 0 | 0 | 38 |
| `VzAiStudio.HeadlessTests`, additional full run | 79 | 11 | 1 | 91 |

- The 63 tests selected by the filter consist of 45 on-screen keyboard tests and 18 flow card tests. No tests in this headless project match DETR or AutoLabeling2026 by name.
- The separate `VzAiStudio.CoreHostTests` project verified DETR and 2026 auto-labeling: 4 DETR catalog tests, 4 DETR export tests, 7 auto-labeling tests, 7 external annotation round-trip tests, and 16 training cache and mixed-format tests all passed.
- All 11 failures in the additional full headless run were caused by the missing LibTorch-enabled `VzAiStudio.Native` library. One CUDA test was skipped because the native DLL was not loaded. These test groups overlap and are not added together.

## Commands

```bash
export PATH="/workspace/tools-pwsh:$PATH"
dotnet build src/VzAiStudio.App/VzAiStudio.App.csproj -c Debug -p:EnableWindowsTargeting=true
dotnet build tests/VzAiStudio.Tests/VzAiStudio.Tests.csproj -c Debug -p:EnableWindowsTargeting=true
dotnet build tests/VzAiStudio.HeadlessTests/VzAiStudio.HeadlessTests.csproj -c Debug -p:EnableWindowsTargeting=true
dotnet test tests/VzAiStudio.HeadlessTests/VzAiStudio.HeadlessTests.csproj -c Debug -p:EnableWindowsTargeting=true --no-build --filter CoreHostTests
dotnet test tests/VzAiStudio.HeadlessTests/VzAiStudio.HeadlessTests.csproj -c Debug -p:EnableWindowsTargeting=true --no-build --filter "Detr|OnScreenKeyboard|FlowCardInteraction|AutoLabeling2026"
dotnet test tests/VzAiStudio.CoreHostTests/VzAiStudio.CoreHostTests.csproj -c Debug -p:EnableWindowsTargeting=true
dotnet test tests/VzAiStudio.HeadlessTests/VzAiStudio.HeadlessTests.csproj -c Debug -p:EnableWindowsTargeting=true --no-build
```

## Limitations and Follow-up Checks

- This Linux environment has neither CMake nor a C++ compiler. The native C++ DLL was not built, and neither Windows WPF UI tests nor RTX 2080 Ti hardware tests were run. `VzAiStudio.Tests` was built but not executed.
- On Windows, rebuild the native DLL first, then open the detection training screen and confirm that the new DETR architectures can be selected.
- Only an RTX 2080 Ti can confirm that CUDA inference and fine-tuning on a small number of images with RT-DETR / D-FINE weights no longer produce device mismatch or `invalid vector subscript` errors. Also confirm that CPU mode still works.
