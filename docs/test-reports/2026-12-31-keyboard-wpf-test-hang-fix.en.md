# 2026-12-31 On-Screen Keyboard WPF Test Hang Fix

[繁體中文](2026-12-31-keyboard-wpf-test-hang-fix.md) · [English](2026-12-31-keyboard-wpf-test-hang-fix.en.md) · [日本語](2026-12-31-keyboard-wpf-test-hang-fix.ja.md)

[Back to test report index](README.en.md)

- Time: 2026-12-31 10:48–10:53 (Taipei time, UTC+8)
- Base: `origin/main` `677e0c2`
- Branch: `test/fix-keyboard-wpf-hang`
- Tested fix commit: `5df13e0`
- Windows verification: **pending**

## Symptoms

When running `tests/VzAiStudio.Tests` on the Windows 10 PC `DESKTOP-VBD690S`, the first 21 tests passed. The last passing test was `VzAiStudio.Tests.OnScreenKeyboardModeWpfTests.DraggingAndRefocusingSameInput_PreservesModeAndShift(mode: ChineseZhuyin, detached: True)` (826 ms). The second case of the same theory never completed, and blame-hang collected a dump after 3 minutes of inactivity. The dump was no longer available during this analysis; the cause below was determined from the test and product code and the WPF `.NET 10` source code.

## Root cause

1. The first keyboard mode test case created an `Application` on a new STA thread. When it finished, it closed its own window and removed its temporary directory, but it did not shut down the `Application` or the `Dispatcher` before the thread ended.
2. `Application.Current` still referred to that application. Subsequent cases checked only `HasShutdownStarted` / `HasShutdownFinished`, not whether the thread was alive, and called `existing.Invoke(Execute)` without a timeout. They therefore waited forever for a Dispatcher that would never process messages again. The original 60-second timeout protected only the case that created the thread.
3. Other WPF tests in the same project, including `FlowCardInteractionWpfTests`, created their own STA threads, and most shut down their Dispatcher afterward while leaving the same `Application` behind. Test classes therefore affected one another depending on execution order. Most of these tests used `Join()` without a time limit.
4. In the product, `OnScreenKeyboardService` starts on the main UI thread when the app starts; each test case creates its own keyboard service. No product-code problem causing this hang was found, so neither product code nor native C++ was changed.

## Fix

- Added `tests/VzAiStudio.Tests/TestSupport/WpfTestHost.cs`. WPF allows only one `Application` to be created per AppDomain, and another cannot be created after it shuts down. Instead of creating a new STA thread for every case, a single background STA thread runs `Dispatcher.Run()` continuously and executes all WPF tests in sequence. This also matches the single UI thread of the actual application.
- After every case, whether it succeeds or fails, the host releases mouse capture, clears focus, closes remaining windows, processes deferred messages, and resets application resources and properties. The Application and Dispatcher are shut down when the test process exits.
- Each case is limited to 60 seconds in total, including waiting, execution, and cleanup. On timeout, a `TimeoutException` reports the test name and the stage where it stopped. The shared test environment is then disabled, and later WPF tests fail immediately with the reason, preventing further waits or interference. Message pumping has an additional 15-second limit.
- All other WPF tests in the project now use this host, retaining their original test content and assertions. `ImageLoaderCrossThreadTests` requires two different threads, so it keeps separate STA threads, now background threads with a 60-second timeout.
- Added `WpfTestHostTests.ConsecutiveCases_CleanUpWindowsAndResources_EvenAfterFailure` to check cleanup after both successful and failed cases.

## Linux build and tests

Environment: Linux, .NET SDK 10.0.405. `EnableWindowsTargeting=true` was specified only on the command line, and the target framework was not changed. On Linux, a temporary `powershell` replacement skipped the post-build step that copies the Windows native DLL; build files were not modified.

```bash
dotnet build tests/VzAiStudio.Tests/VzAiStudio.Tests.csproj -c Debug -p:EnableWindowsTargeting=true
dotnet test tests/VzAiStudio.CoreHostTests/VzAiStudio.CoreHostTests.csproj -c Debug -p:EnableWindowsTargeting=true --no-build
dotnet test tests/VzAiStudio.HeadlessTests/VzAiStudio.HeadlessTests.csproj -c Debug -p:EnableWindowsTargeting=true --no-build
```

| Build | Errors | Warnings |
| --- | --- | --- |
| `VzAiStudio.Tests` | 0 | 0 (incremental build; the initial build recorded 17 platform warnings in existing projects) |
| `VzAiStudio.CoreHostTests` | 0 | 0 |
| `VzAiStudio.HeadlessTests` | 0 | 0 |

| Tests | Result |
| --- | --- |
| `VzAiStudio.CoreHostTests` | 39 passed, 0 failed, 0 skipped |
| `VzAiStudio.HeadlessTests` | 79 passed, 11 failed, 1 skipped (91 total) |

The results match the baseline. All 11 failures were caused by the missing LibTorch-enabled `VzAiStudio.Native` on Linux: 6 in `WorkstationSdkParityTests`, 4 in `LatencySizeAndCompareTests`, and 1 in `MultiModelStressTests`. The skipped test is a CUDA test.

## Pending Windows verification

Linux cannot run WPF, and the fixed WPF tests have not yet been run on Windows. Run the following when the desktop is not in use, or in a cloud Windows environment:

```powershell
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Debug --filter "FullyQualifiedName~OnScreenKeyboardModeWpfTests|FullyQualifiedName~OnScreenKeyboardEditingWpfTests|FullyQualifiedName~FlowCardInteractionWpfTests|FullyQualifiedName~ImageSourceMemoryTrainTests.GrayColorGuard_DefaultCancel_AndConfirmDialog|FullyQualifiedName~SegmentationToolbarSplitterTests|FullyQualifiedName~UiVendorStringScanTests|FullyQualifiedName~SegmentationGalleryReloadTests|FullyQualifiedName~FlowTemplateUiTests|FullyQualifiedName~P0ProjectSwitchAndWindowRegressionTests|FullyQualifiedName~ProductVersionTests.AboutDialog_ShowsAssemblyVersion|FullyQualifiedName~PersistentFlowEmbeddedWorkspaceTests|FullyQualifiedName~ImageLoaderCrossThreadTests|FullyQualifiedName~WpfTestHostTests" --logger "console;verbosity=normal" --blame-hang --blame-hang-timeout 3m
```
