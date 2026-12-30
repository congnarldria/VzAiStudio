# Stage 5 Nightly Integration Tests (2026-12-29 to 2026-12-30)

[繁體中文](2026-12-29-stage5-nightly-tests.md) · **English** · [日本語](2026-12-29-stage5-nightly-tests.ja.md)

[Back to test report index](README.en.md)

Source: [docs/NIGHTLY_進度.md](../NIGHTLY_進度.md). The environment was cloud Windows without a GPU or `nvcuda.dll`. At the time, the notes stated that CUDA fixes still needed verification on the RTX 2080 Ti. Subsets may overlap with full suites, so the counts are not added together. Some original notes are dated 2026-12-29; the dates below are the times of the recording commits converted to UTC+8. Unless otherwise stated, the listed commit is the one that **recorded the result**.

## Main Test Suites

| Round | Recording commit and time (UTC+8) | `VzAiStudio.Tests` |
| --- | --- | --- |
| `stage5-nightly3` | `3dfaf74` — 2026-12-30 11:24 | 972 passed; failure count not listed |
| `stage5-nightly2` | `ef6de34` — 2026-12-30 09:49 | 932 passed, 1 failed, 933 total; 54 min 12 s |
| `stage5-cudafix2` | `9846967` — 2026-12-30 08:29 | First run: 921 passed, 1 failed, 922 total |
| `stage5-nightly`: after merging cudafix and testfix | `427adc6` — 2026-12-30 06:46 | Release: 921 passed, 0 failed, 0 skipped; 42 min 6 s |
| `stage5-nightly`: after merging compare-fix and latency | `fdcd157` — 2026-12-30 02:25 | Release: 916 passed, 0 failed, 0 skipped; 59 min 56 s. Debug: 916 passed, 0 failed, 0 skipped; 58 min 25 s |
| `stage5-nightly`: after the embedded YOLO hint fix | `b05a7bf` — 2026-12-29 17:26 | Release: 880 passed, 0 failed, 0 skipped; 55 min 42 s. A separate rerun of the new hint test and ImageLoader tests: 2 passed, 0 failed |
| `stage5-nightly`: after sdkfix, before the YOLO hint fix | `b05a7bf` — 2026-12-29 17:26 | Release: 875 passed, 0 failed, 0 skipped; about 1 h 2 min. Subset covering SdkFix, CPU threads, DETR docs, and SAM: 26 passed, 0 failed |

## Failures and Reruns

| Round | Details |
| --- | --- |
| `stage5-nightly2` | Existing test `RustLabChroma_Performance_Release_Cpu_Under5Ms` failed: median 5.37 ms at 782×582, against a 5 ms limit. Three reruns of the same test all passed. |
| `stage5-cudafix2` | Existing test `RepVgg_CpuInferenceSpeed_BeforeAndAfterReparam_AndVsStandardUNet` failed; the original notes attributed this to cloud scheduling jitter affecting the 256×256 speed comparison. Two reruns both passed. |
| Earlier `stage5-nightly` | The first native build failed because the variable `far` conflicted with a Windows macro; it was renamed `farDist`. The previously failing `VzNativeBridge_SetAndGetCpuThreads_Works` was fixed in `c9cc978` and did not fail in subsequent full runs. |

## Other Test Suites

| Round | `ClassWeight` | `YoloTests` | `HeadlessTests` | `CoreHostTests` | `CpuShare.Tests` | Additional passed subsets |
| --- | --- | --- | --- | --- | --- | --- |
| `nightly3` | 8 | 4 | 21; 1 skipped (CUDA) | 7 | 8 | Isolation 5; SAM/worker 26; flow templates 14 |
| `nightly2` | 8 | 4 | 20; 1 skipped (CUDA) | 7 | 8 | Isolation 5; SAM/worker 26 |
| `cudafix2` | 8 | 4 | 20 | 7 | 8 | — |
| `nightly`: cudafix + testfix | 8 | 4 | 20 | 7 | 8 | Isolation 5 |
| `nightly`: compare-fix + latency (each of Debug and Release) | 8 | 4 | 20 | 7 | 8 | — |
| `nightly`: sdkfix | 8 | 4 | 9 | 7 | 8 | — |

Unless noted otherwise, the numbers are passed counts. CUDA comparison tests were skipped because CPU LibTorch was used.

## Builds, CPU Fallback, and Other Checks

| Round | Result |
| --- | --- |
| `nightly3` | Native CPU Release rebuilt successfully; native DLL version `0.1.0.0`. C# solution and ClassWeight.Tests Release: 0 errors. Without `nvcuda.dll`, FlowCli `--help` exited normally, and SamWorker printed usage when given no arguments without crashing. The nightly3 and nightly2 verification scripts with `-SkipBuild -SkipFullTests`: cuda and tests passed, samworker skipped because nvcuda was absent, exit code 0. |
| `nightly2` | Native CPU Release rebuilt successfully; DLL 1,790,464 bytes. C# solution and ClassWeight.Tests Release: 0 errors, 0 warnings. `cudaAvailable=false`. Verification script (`-SkipBuild -SkipFullTests`): cuda and tests passed, samworker skipped, exit code 0. |
| `cudafix2` | Native CPU Release build succeeded; C# Release: 0 errors, 0 warnings. Without `nvcuda.dll`, device probing exited with code 0 and the process did not crash. The real user data directory did not exist before or after testing, and models were neither created nor deleted. |
| `nightly`: cudafix + testfix | Native CPU Release DLL: 1,773,056 bytes. C# and additional test projects, Release: 0 errors, 0 warnings. `SdkFixVerify` net472: exit code 0; CPU training for 6 epochs, `lastLoss=0.820939`. |
| `nightly`: compare-fix + latency | Native and C# Debug and Release builds: 0 errors. `IncrementalReplay_StratifiedDeterministic_AndPreventsForgettingOnCpu` passed 3 consecutive times. `SdkFixVerify` net472 exited with 0; CPU training for 6 epochs, `lastLoss=0.799115`. |
| `nightly`: sdkfix | `SdkFixVerify` net472 exited with 0; CPU training for 6 epochs, `lastLoss=0.886868`. |

## DETR Native CPU Self-Test

Run on Windows CPU with synthetic data; exit code 0. Training used 20 epochs and batch size 4. All four cases passed the gradient check, with decreasing loss, bestIoU ≥ 0.3, logitDiff < 1e-3, and unchanged `running_mean`.

| Architecture | Channels | firstLoss | lastLoss | bestIoU | logitDiff |
| --- | --- | --- | --- | --- | --- |
| RtDetrR18 | Color | 1207.3 | 379.986 | 0.855222 | 2.38419e-07 |
| RtDetrR18 | Gray | 1187.54 | 589.509 | 0.774674 | 4.76837e-06 |
| DFineN | Color | 1767.66 | 1242.01 | 0.92408 | 0.000124931 |
| DFineN | Gray | 2138.1 | 1218.28 | 0.932645 | 8.84533e-05 |

## CPU Segmentation Training and WPF Checks

A synthetic demo project used the flow view conversion → segmentation → combined decision, and trained SmallDefect for 4 epochs on CPU. The app detected no CUDA and automatically switched to CPU; loss decreased from 1.0503 to 0.9282. Both `FlowCli export-flow` and `FlowCli compare --device cpu` exited with 0. Comparing 2 images found 0 mismatches; maximum object and defect rectangle differences were 0 px, and minimum mask IoU was 1.

During the same period, UI Automation was used to operate WPF and capture the main window, gallery, live log, training settings, and missing-weight messages. The embedded segmentation training tab lacked a message for missing YOLO weights; this was added in `ceb371e`. Combined decision after background BMP loading had failed because of thread ownership; this was fixed in `166f201`.
