# 2027-01-01 RTX 2080 Ti GPU Acceptance

[繁體中文](2027-01-01-rtx-2080-ti-gpu-acceptance.md) · [English](2027-01-01-rtx-2080-ti-gpu-acceptance.en.md) · [日本語](2027-01-01-rtx-2080-ti-gpu-acceptance.ja.md)

[Back to the test report index](README.en.md)

- Time: 2027-01-01 17:44–18:45 (Taipei time, UTC+8)
- Commit under test: `main` `8bee3da` (`8bee3da9072fb054de1785a6be362aef2f645abd`)
- Environment: Windows 10, RTX 2080 Ti
- Source: acceptance run excerpt and the full timing table. Original records stay in the local run directory. This report contains only numbers and text.
- Project: VzAiStudio, developed in-house.

## Conclusion

This run on the RTX 2080 Ti completed the build, model preparation, single-model and dual-model timing, 31-minute CUDA stability, and most SDK steps. Timing steps all exited 0. None of the listed inferences exceeded 1 second.

Speed: GPU single-model and dual-model **averages** were all ≤ 50 ms. Single-model GPU thread-damage max was 68.65 ms, and dual-model CUDA maxima exceeded 50 ms. CPU single-model averages were all ≤ 150 ms. CPU single-model thread-damage max was 222.61 ms, within 300 ms. When both models ran together on CPU, thread-damage auto average was 220.3 ms; with 8 threads, thread-damage was 208.85 ms and red rust was 166.48 ms, above the 150 ms hoped target. Thread-damage maxima in those CPU concurrent runs remained within 300 ms.

This run did not pass in full. Failed steps are listed below. Cause notes are inferred from the logs of that run and are written as “the log shows” or “inferred”, not as confirmed root causes. Steps 14–16 and 20–21 were later fixed by `44ab28d` and `c9e3951` on 2027-01-02, and the full test on `fa07760` passed (see [2027-01-02 fa07760 full test](2027-01-02-fa07760-full-test.en.md)).

## Speed criteria

| Item | Criterion |
| --- | --- |
| GPU | ≤ 50 ms |
| CPU | Hoped ≤ 150 ms (faster production takt); thread damage within 300 ms is acceptable |
| Single inference | Over 1 second is unacceptable |

Judgement uses both average and max: the average is compared with the target above; a max above the target but not over 1 second is noted separately. CSV `AverageWithinTarget` only compares the average with that row’s `TargetMs`.

## Key figures

| Item | Average (ms) | Max (ms) |
| --- | --- | --- |
| GPU single model, thread damage | 17.32 | 68.65 |
| GPU single model, red rust | 9.43 | 20.58 |
| CPU single model, thread damage | 100.47 | 222.61 |
| CPU single model, red rust | 57.35 | 279.15 |
| 31-minute dual-model CUDA, thread damage | 15.30 | 124.72 |
| 31-minute dual-model CUDA, red rust | 14.54 | 126.95 |
| Dual-model CPU concurrent, auto, thread damage | 220.3 | 291.94 |
| Dual-model CPU concurrent, 8 threads, thread damage | 208.85 | 258.96 |
| Dual-model CPU concurrent, 8 threads, red rust | 166.48 | 196.97 |

31-minute dual-model CUDA: 0 inferences over 1 second. Thread-damage count 121240, red-rust count 127569.

## Steps and exit codes

| Step | Content | Exit code | Status |
| --- | --- | --- | --- |
| `00_snapshot_before` | Record original project and weight snapshot | 0 | Passed |
| `01_build_native_cuda` | Build CUDA native DLL | 0 | Passed |
| `02_build_managed` | Build C# solution, class-weight tests, and SDK samples (Release) | 0 | Passed |
| `03_prepare_models` | Copy thread-damage and red-rust models | 0 | Passed |
| `10_nightly2_cuda` | verify_nightly2: CUDA diagnostics, YOLO BN, DETR | 1 | Failed |
| `11_nightly2_tests` | Workstation and SDK comparison, class weights | 1 | Failed |
| `12_nightly2_samworker` | SAM worker CUDA | 1 | Failed |
| `13_detr_detection_tests` | DetrDetectionTests | 0 | Passed |
| `14`/`15`/`16_detr_self_cuda_1..3` | vz_detr_self_test CUDA three times (including grayscale) | 4 | Failed |
| `17_detr_self_cpu` | CPU comparison | 0 | Passed |
| `20_classweight_main` | VzAiStudio.Tests class weights | 1 | Failed: 7 of 8 passed, 1 failed |
| `21_classweight_suite` | ClassWeight.Tests | 1 | Failed |
| `30`–`33` | Single-model timing GPU/CPU | 0 | Passed |
| `40`–`44` | Dual-model concurrent inference (CUDA auto, CUDA 8 threads, CPU auto, CPU 8 threads, CUDA 2 minutes) | 0 | Script exit code 0; some CPU concurrent averages exceeded 150 ms, see the timing table |
| `50_stability_cuda_31min` | Dual-model CUDA 31 minutes | 0 | Passed, 0 inferences over 1 second |
| `60_sdk_prepare` | Prepare SDK images (including grayscale and color BMP whose width is not a multiple of 4) | 0 | Passed |
| `61_sdk_console/viewer_*_cpu` (thread damage and red rust, 4 items) | SDK console/viewer cpu mode | 4 | Failed |
| `61_sdk_*_cuda`, `*_fallback`, `62_*_selftest` (console and viewer, thread damage and red rust) | SDK CUDA, fallback, and self-test | 0 | Passed |
| `63`/`64_sdk_*_dispose` | CUDA repeated load and memory after Dispose | 0 | Passed |
| `65_sdk_sample_tests` | SDK sample automated tests | 0 | Passed |
| `90_snapshot_after` | Confirm original project and weights unchanged | 0 | Passed |

## Failed steps

The notes below are inferred from the logs of that run. They are not confirmed root causes.

### Steps 10–12: acceptance script failed to create verification-script copies

- The log shows: `10_nightly2_cuda` exited 1. The record states that the acceptance script could not create verification-script copies that use this run’s output directory, at `run_all.ps1` line 122.
- `11_nightly2_tests` and `12_nightly2_samworker` also exited 1 and ended in 0 seconds.
- Inferred: this was an acceptance-script problem. CUDA diagnostics, workstation and SDK comparison, class weights, and SAM worker CUDA for nightly2 did not run at that time.

### Steps 14–16: DETR CUDA self-test

- The log shows: `vz_detr_self_test` ran three times on CUDA, each with exit code 4, and the message “RtDetrR18_Gray found no boxes after training on synthetic data”. CUDA was available and the DLL loaded normally.
- Step 17 CPU comparison exited 0 and passed. Step 13 `DetrDetectionTests` exited 0 and passed.
- Inferred: the failure was on the CUDA self-test path; the CPU comparison passed at that time.
- Follow-up: fixed on 2027-01-02 by `44ab28d`, and the full test on `fa07760` passed (see report 3). Git history also has `d3273da` (2027-01-01) after `8bee3da`, which changed DETR grayscale channels; that commit stated that the local machine had no GPU and CUDA was not rerun. This report does not treat `d3273da` as verified on the 2080 Ti.

### Steps 20–21: class-weight tests

- The log shows: `20_classweight_main` exited 1, with 7 of 8 passed and 1 failed. `21_classweight_suite` exited 1.
- Inferred: the two steps were the same class of problem.
- Follow-up: fixed on 2027-01-02 by `c9e3951`, and the full test on `fa07760` passed (see report 3).

### Step 61: SDK console/viewer cpu mode (4 items)

- The log shows: four items for thread-damage and red-rust console and viewer exited 4. All results were written correctly (6 records), but the judgement was “device mismatch: … Cpu”. Max time 256.28 ms (console thread-damage cpu).
- Inferred: the acceptance script’s expected device did not match cpu mode; this was a judgement-condition issue. Result output itself was normal.
- 256.28 ms did not exceed 1 second. The value is above the 150 ms hoped CPU target; for thread damage it is still within 300 ms.

## Full timing and per-row judgement

The table lists all 16 rows of the timing CSV. Times are in ms.

| Step | Model | Device | Count | Average | Max | First | Rest max | Over 1 s | Target | Average within CSV target | Judgement against the speed criteria |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `30_thread_gpu` | Thread damage | Cuda | 6912 | 17.32 | 68.65 | 33.55 | 68.65 | 0 | 50 | Yes | Average ≤ 50 ms, meets GPU target; max 68.65 ms exceeds 50 ms; none over 1 second |
| `31_rust_gpu` | Red rust | Cuda | 12676 | 9.43 | 20.58 | 20.58 | 18.37 | 0 | 50 | Yes | Average and max both ≤ 50 ms, meets GPU target; none over 1 second |
| `32_thread_cpu` | Thread damage | Cpu | 1194 | 100.47 | 222.61 | 111.91 | 222.61 | 0 | 150 | Yes | Average ≤ 150 ms, meets hoped CPU target; max 222.61 ms is within 300 ms for thread damage; none over 1 second |
| `33_rust_cpu` | Red rust | Cpu | 2091 | 57.35 | 279.15 | 65.38 | 279.15 | 0 | 150 | Yes | Average ≤ 150 ms, meets hoped CPU target; max 279.15 ms exceeds 150 ms; none over 1 second |
| `40_concurrent_cuda_auto` | Red rust | Cuda | 50 | 17.11 | 121.53 | 121.53 | 99.33 | 0 | 50 | Yes | Average ≤ 50 ms; max 121.53 ms exceeds 50 ms; none over 1 second |
| `40_concurrent_cuda_auto` | Thread damage | Cuda | 50 | 17.51 | 162.66 | 162.66 | 62.12 | 0 | 50 | Yes | Average ≤ 50 ms; max 162.66 ms exceeds 50 ms; none over 1 second |
| `41_concurrent_cuda_8` | Red rust | Cuda | 50 | 17.3 | 170.4 | 170.4 | 54.71 | 0 | 50 | Yes | Average ≤ 50 ms; max 170.4 ms exceeds 50 ms; none over 1 second |
| `41_concurrent_cuda_8` | Thread damage | Cuda | 50 | 17.24 | 149.25 | 149.25 | 72.66 | 0 | 50 | Yes | Average ≤ 50 ms; max 149.25 ms exceeds 50 ms; none over 1 second |
| `42_concurrent_cpu_auto` | Red rust | Cpu | 50 | 119.56 | 151.1 | 137.27 | 151.1 | 0 | 150 | Yes | Average ≤ 150 ms, meets hoped CPU target; max 151.1 ms slightly exceeds 150 ms; none over 1 second |
| `42_concurrent_cpu_auto` | Thread damage | Cpu | 50 | 220.3 | 291.94 | 273.16 | 291.94 | 0 | 150 | No | Average 220.3 ms exceeds the 150 ms hoped target; max 291.94 ms is within 300 ms for thread damage and acceptable; none over 1 second |
| `43_concurrent_cpu_8` | Red rust | Cpu | 50 | 166.48 | 196.97 | 194.45 | 196.97 | 0 | 150 | No | Average 166.48 ms exceeds the 150 ms hoped target; max 196.97 ms also exceeds 150 ms; none over 1 second |
| `43_concurrent_cpu_8` | Thread damage | Cpu | 50 | 208.85 | 258.96 | 246.71 | 258.96 | 0 | 150 | No | Average 208.85 ms exceeds the 150 ms hoped target; max 258.96 ms is within 300 ms for thread damage and acceptable; none over 1 second |
| `44_concurrent_cuda_2min` | Red rust | Cuda | 9281 | 12.89 | 146.36 | 146.36 | 87.1 | 0 | 50 | Yes | Average ≤ 50 ms; max 146.36 ms exceeds 50 ms; none over 1 second |
| `44_concurrent_cuda_2min` | Thread damage | Cuda | 7383 | 16.21 | 172.57 | 172.57 | 96.01 | 0 | 50 | Yes | Average ≤ 50 ms; max 172.57 ms exceeds 50 ms; none over 1 second |
| `50_stability_cuda_31min` | Red rust | Cuda | 127569 | 14.54 | 126.95 | 126.95 | 121.17 | 0 | 50 | Yes | Average ≤ 50 ms; max 126.95 ms exceeds 50 ms; 0 inferences over 1 second |
| `50_stability_cuda_31min` | Thread damage | Cuda | 121240 | 15.3 | 124.72 | 114.71 | 124.72 | 0 | 50 | Yes | Average ≤ 50 ms; max 124.72 ms exceeds 50 ms; 0 inferences over 1 second |

CSV model file names are `ThreadDamage_2Stage_20261229.vzmodel` (thread damage) and `RedRust_2Stage_20261229.vzmodel` (red rust). This report does not attach model files.

## Not run or not completed in this round

- Steps 10–12 did not produce nightly2 CUDA diagnostics, workstation and SDK comparison, class-weight, or SAM worker CUDA results, because the acceptance script could not create the verification-script copies.
- Steps 14–16, 20–21, and the cpu-mode items in step 61 failed in this round and were not reclassified as passed.
- This report does not attach images, weights, or model files.
