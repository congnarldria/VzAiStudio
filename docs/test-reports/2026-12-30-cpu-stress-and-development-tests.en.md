# Development and CPU Stress Tests, 2026-12-23 to 2026-12-30

[繁體中文](2026-12-30-cpu-stress-and-development-tests.md) · **English** · [日本語](2026-12-30-cpu-stress-and-development-tests.ja.md)

[Back to test report index](README.en.md)

This report collects test results from Git commit messages and early handover notes, newest first. Dates are commit times (UTC+8); exact test times are not inferred when the original data omitted them. Environments not stated in the original records are marked "Not recorded".

## Concurrent Multi-Model CPU Inference Stress Test

Source commit `4480e71` (2026-12-30 10:55, UTC+8), branch `stage5-cpustress`, merged into `main` by `bd3e1ad`. `FlowCli stress` supports multi-model CPU inference within one process or across separate processes, records latency, memory, and CPU usage, and compares concurrent results with standalone runs.

| Item | Result |
| --- | --- |
| Build | Release build: 0 errors. |
| Test projects | All test projects were run; the commit message does not list individual counts. |
| Cloud stress test | Small synthetic models ran for 3 minutes under each of three configurations; 0 inferences exceeded 1000 ms. |

This was a short cloud test with synthetic models; it does not represent the results of a long-running CPU stress test on the local RTX 2080 Ti computer.

## Branch Tests on 2026-12-30

| Commit time (UTC+8) | Commit | Environment | Scope and results |
| --- | --- | --- | --- |
| 2026-12-30 12:28 | `484274c` | Linux | Training reads images from the in-memory cache. Release build: 0 errors, 0 warnings. CoreHostTests: 23/23 passed (16 new). Other Linux-capable tests still had the same failures as the baseline before the change, due to the missing Windows native DLL and CPU thread allocation. WPF tests could not run on Linux. |
| 2026-12-30 12:17 | `a1f8573` | Cloud, no GPU; physical 2080 Ti | Before the fix, DETR fine-tuning on the 2080 Ti exited with `0xC0000409` because of a device mismatch. After the fix, the cloud Release build had 0 errors, 934 `VzAiStudio.Tests` passed, the other suites passed, and the process did not crash without `nvcuda.dll`. CUDA fine-tuning still needed retesting on the 2080 Ti at that time. The merge containing this fix was later reverted by `1700ecb`. |
| 2026-12-30 11:37 | `09c1a0c` | Not recorded | Status bar hardware usage coexists with the long-operation progress panel. Build succeeded; 937 `VzAiStudio.Tests` passed. |
| 2026-12-30 10:36 | `2c6b72e` | Not recorded | Flow node progress. Debug build passed; 939 `VzAiStudio.Tests` passed. Passed: ClassWeight 8, Yolo 4, Headless 20 (1 CUDA test skipped), CoreHost 7, CpuShare 8. |
| 2026-12-30 09:50 | `dcccebf` | Not recorded | Added training and inference icons to segmentation nodes in the flow bar. Debug build passed; all 634 tests passed. |
| 2026-12-30 08:41 | `eda228b` | Cloud, no GPU | SAM worker: unit tests verified only the protocol, the CPU path, and fallback when the worker fails; GPU behavior was not verified. |

## Issues Found During RTX 2080 Ti Retesting

| Commit time (UTC+8) | Commit | Environment | Scope and results |
| --- | --- | --- | --- |
| 2026-12-30 03:49 | `73ec06b` | RTX 2080 Ti | FlowCli bench previously used a single thread when no thread count was specified. Measured CPU times were about 248 ms for thread damage and about 176 ms for rust water, missing the 150 ms target. Changed to auto, matching the SDK. These measurements were taken before the fix. |
| 2026-12-30 03:49 | `6da345e` | RTX 2080 Ti | 500 grayscale BMPs: first load 2097 ms, second load 4128 ms, although the second load already had 500/500 disk hits; the machine was under heavy load. The test was changed to verify decode counts and cache hits. |
| 2026-12-30 03:49 | `dd09508` | RTX 2080 Ti computer | During retesting, the short class-weight training test gave IoU and Recall of 0 for both weighted and unweighted runs. Three reruns and the full ClassWeight.Tests suite passed: unweighted IoU 0.183, Recall 0.183; weighted IoU 0.674, Recall 1. |
| 2026-12-29 23:46 | `d2dca8e` | RTX 2080 Ti | The short class-weight training test was the only failure among 880 tests on the 2080 Ti. After the fix, the Release subsets in `VzAiStudio.Tests` and `VzAiStudio.ClassWeight.Tests` each had 8 passed and 0 failed. |
| 2026-12-29 23:45 | `682a1b1` | CPU | RT-DETR device fix. Native Release build: 0 errors. CPU DETR self-test exit code 0; all four RT-DETR/D-FINE color and grayscale cases passed. `DetrDetectionTests`: 8 passed, 0 failed. CUDA still needed retesting at that time. |
| 2026-12-29 23:41 | `39f04ae` | Not recorded | YOLO11 BatchNorm check fix. Native Release build: 0 errors. Yolo11DetectionTests Release: 4 passed, 0 failed. The CUDA tolerance still needed retesting on the 2080 Ti at that time. |
| 2026-12-29 23:40 | `2e10638` | Not recorded | LibTorch and SAM share cuDNN 9. Native Release build: 0 errors. `SamProviderSelectorTests` Release: 29 passed, 0 failed. |
| 2026-12-29 23:40 | `c9ac281` | Not recorded | SAM CUDA version detection fix. Related `TryParseVersion` Release tests: 14 passed, 0 failed. |

## Feature and Regression Tests on 2026-12-29

| Commit time (UTC+8) | Commit | Environment | Scope and results |
| --- | --- | --- | --- |
| 2026-12-29 21:55 | `5c7f0bc` | Not recorded | Fixed inconsistencies between workstation and SDK comparison results. All 78 related `VzAiStudio.Tests` and 16 HeadlessTests passed. Release build: 0 warnings, 0 errors. |
| 2026-12-29 16:03 | `10b4a23` | Windows (MSVC) | Fixed five SDK issues. Native DLL and C# solution, Debug and Release: 0 errors. Both Debug and Release tests: 824 passed. Training and inference on synthetic data were also verified with net472 x64. |
| 2026-12-29 14:02 | `17a99e9` | Linux | Fixed the BatchNorm state after RT-DETR/D-FINE training. Native and C# Debug/Release builds: 0 errors. All four native self-test cases passed: RT-DETR color IoU 0.849, grayscale 0.840; D-FINE color 0.917, grayscale 0.886. |
| 2026-12-29 13:48 | `ef78742` | i7-9700 | Previous multi-model CPU inference: with two two-stage flows running concurrently, thread-damage processing went from 178 ms to 254 ms, and red-rust processing from 64 ms to 136 ms. These are measurements before automatic core allocation was introduced. |
| 2026-12-29 12:49 | `3978910` | Not recorded | Reduced CPU inference allocations and repeated grayscale computation. Headless tests for grayscale caching, grayscale cropping, and single-channel extraction passed. IncrementalReplay results matched those before the change (Dice 98.04%, probability 0.7983). |
| 2026-12-29 12:49 | `3ef0ec7` | Linux | Added FlowCli. Debug/Release builds: 0 errors. 9 HeadlessTests passed. `--help` was checked, and a missing project folder returned exit code 1. |
| 2026-12-29 12:49 | `81988cb` | Not recorded | Fixed the geometric matching fallback. The failing case had a center error of 10.126 px before the fix. Afterwards, the native path had a maximum center error of 1.129 px and minimum IoU of 0.9188; the C# fallback had 0.898 px and 0.9534. |
| 2026-12-29 12:42 | `606ea62` | Linux | Added RT-DETR-R18 and D-FINE-N. Debug/Release builds: 0 errors. CPU smoke inference and 1-epoch detection-head fine-tuning passed; the CenterNet self-test passed. WPF tests were not run in this environment. |
| 2026-12-29 12:40 | `7252e1b` | net10.0 host | All 11 EfficientAD and PatchCore smoke tests passed. |
| 2026-12-29 12:38 | `1bb0879` | Linux, no GPU | ONNX Runtime CUDA support for SAM. Debug/Release builds: 0 errors. Ran 26 SAM unit tests, including simulated probes. With CUDA components missing, the CPU option could still be created. |
| 2026-12-29 12:35 | `62f17d9` | Linux | X-AnyLabeling/ISAT file exchange. Debug/Release builds: 0 errors. Ran 7 round-trip tests on a net10.0 host. |
| 2026-12-29 11:57 | `9c74e34` | Linux / Wine | SAM smart annotation: all 15 SAM tests passed. Other tests failed because the native library was a stub without LibTorch and because fonts caused a FailFast while Wine measured WPF. The full suite still needed to run on Windows at that time. |
| 2026-12-29 09:03 | `98347e1` | Linux | Embedded palette, green default defects, and clear annotations. Debug/Release builds: 0 warnings, 0 errors. 179 related tests passed. |
| 2026-12-29 08:59 | `e9fd891` | Linux | Brush presets 5/25/50/100 px. Debug/Release builds: 0 warnings, 0 errors. 38 related tests passed. |
| 2026-12-29 08:27 | `ad85ae9` | RTX 2080 Ti; Linux | Background long-running operations and progress display. Before moving off Windows, this set of tests passed 633/633 on the 2080 Ti. A subsequent fix for detailed evaluation metrics being computed on the UI thread had not yet been retested. Linux Debug/Release builds: 0 warnings, 0 errors. |
| 2026-12-29 06:19 | `2e4ece9` | RTX 2080 Ti | Persistent top flow bar and embedded workspaces. A full local click-through with Windows UI Automation found 0 errors and 0 `BINDING_ERROR` entries in `studio.log`. |
| 2026-12-29 05:49 | `a0471b8` | Not recorded | Improved `studio.log` and context menus. Debug and Release builds: 0 warnings, 0 errors. Release tests: 626/626 passed. |
| 2026-12-29 05:21 | `ca2f2d9` | Not recorded | Fixed stage 1 issues, including project switching corrupting flows. `dotnet test VzAiStudio.sln -c Release`: 623/623 passed. |

## Early Tests, 2026-12-23 to 2026-12-28

| Commit time (UTC+8) | Commit | Environment | Scope and results |
| --- | --- | --- | --- |
| 2026-12-28 20:37 | `8a902a1` | RTX 2080 Ti | Optimized the segmentation postprocessing memory pool and fixed test pollution of global hardware settings. Full suite: 620/620 passed. Postprocessing: 3.96 ms/image at 782×582 and 2.53 ms/image at 640×480. |
| 2026-12-28 16:25 | `7c1f16b` | Not recorded | `.vzmodel` production SDK, multi-model CPU scheduling, and canvas upgrades. `dotnet test`: 603/603 passed. |
| 2026-12-28 07:31 | `83b1d71` | CPU and RTX 2080 Ti | Debug/Release builds: 0 warnings, 0 errors. Full Debug regression: 553/553 passed in two consecutive runs. See the real-screw end-to-end benchmark report. |
| 2026-12-27 17:06 | `3b9d257` | CUDA / CPU | Fixed smart annotation, annotation saving for five modules, and model export. 292/292 passed. End-to-end real-screw segmentation passed on both CUDA and CPU-only. |

2026-12-23: [BOT交接計劃.md](../../BOT交接計劃.md) records that `VzAiStudio.Core` and the unit tests for stages 2 through 13 compiled and passed on cloud Linux. At that time, the WPF main window still awaited manual acceptance on `DESKTOP-VBD690S`; the cloud environment did not open desktop windows. The original record does not give test counts for these early stages.

## DETR Branch Not Yet Merged into main

Relative to `main` when this report was compiled (`ba01ed9`), `merge/detr-models-into-main` (`7975561`, 2026-12-30 16:47, UTC+8) had not been merged. The branch contains `9853d97`: after disabling GraphExecutor optimization, `forward()` passed on CPU and CUDA for four RT-DETR and D-FINE files; previously, `invalid vector subscript` had occurred. The commit message gives no other aggregate test counts.

[Real-screw end-to-end benchmark](2026-12-28-real-screw-end-to-end-benchmark.en.md)
