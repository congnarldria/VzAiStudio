# 2027-01-02 Evening RTX 2080 Ti GPU Acceptance

[繁體中文](2027-01-02-rtx-2080-ti-gpu-acceptance.md) · [English](2027-01-02-rtx-2080-ti-gpu-acceptance.en.md) · [日本語](2027-01-02-rtx-2080-ti-gpu-acceptance.ja.md)

[Back to the test report index](README.en.md)

- Time: 2027-01-02 17:45–18:36 (Taipei time, UTC+8)
- Commit under test: `main` `fa07760` (`fa07760816e042c9285c2313fc6ce3c1769a715a`)
- Environment: Windows 10, RTX 2080 Ti
- Source: step CSV `gpu_accept_20270102_steps.csv` and timing CSV `gpu_accept_20270102_timing_summary.csv`. Original records stay in the local run directory. This report contains only numbers and text.
- Project: VzAiStudio, developed in-house.

## Conclusion

This evening GPU acceptance run on the RTX 2080 Ti against `main` `fa07760` had 35 steps: 33 passed and 2 failed. The failed steps were `61_sdk_console_rust_fallback` and `61_sdk_viewer_rust_fallback`, both with exit code `-1073741819` (`0xC0000005`). Timing steps all exited 0. Every listed inference had 0 runs over 1 second.

Speed: GPU single-model and dual-model **averages** were all ≤ 50 ms. Single-model GPU thread-damage max was 55.38 ms and red-rust max was 63.04 ms, both above 50 ms. CPU single-model averages were all ≤ 150 ms, and the maxima were also all ≤ 150 ms. When both models ran together on CPU: red-rust auto average was 123.2 ms, meeting the 150 ms hoped target; thread-damage auto average was 229.35 ms and max was 415.28 ms (first call, `FirstMs`), with rest max 318.56 ms. The average exceeded 150 ms, and both the max and the rest max exceeded the 300 ms acceptable limit for thread damage. With 8 threads, red rust averaged 154.4 ms and thread damage averaged 208.02 ms, above the 150 ms hoped target; thread-damage max 296.28 ms remained within 300 ms.

This run has failed steps, listed below. Cause notes follow the records and the event log of that run and are written as “the record shows” or “inferred”. Under `CUDA_VISIBLE_DEVICES=-1`, fallback to CPU completed inference and wrote the CSV, then the process crashed on exit. The crash was intermittent. A fix is in progress on branch `fix/cpu-fallback-exit-crash`, which is not merged; this is an open item.

Compared with the 2027-01-01 acceptance (`8bee3da`), this run went from build and model preparation into the 12/29 follow-up timing, dual-model concurrent inference, 31-minute CUDA stability, and SDK steps. It did not rerun the 1/1 nightly2, DETR self-test, or class-weight steps. The status of the 1/1 failed items in this run is in the comparison section below.

## Speed criteria

| Item | Criterion |
| --- | --- |
| GPU | ≤ 50 ms |
| CPU | Hoped ≤ 150 ms (faster production takt); thread damage within 300 ms is acceptable |
| Single inference | Over 1 second is unacceptable |

Judgement uses both average and max: the average is compared with the target above; a max above the target but not over 1 second is noted separately. If a thread-damage max exceeds 300 ms, it is marked as above the thread-damage acceptable limit even when it is not over 1 second. CSV `AverageWithinTarget` only compares the average with that row’s `TargetMs`.

## Key figures

| Item | Average (ms) | Max (ms) |
| --- | --- | --- |
| GPU single model, thread damage | 17.78 | 55.38 |
| GPU single model, red rust | 9.61 | 63.04 |
| CPU single model, thread damage | 100.01 | 129.77 |
| CPU single model, red rust | 56.75 | 84.92 |
| 31-minute dual-model CUDA, thread damage | 16.44 | 180.7 |
| 31-minute dual-model CUDA, red rust | 13.96 | 178.75 |
| Dual-model CPU concurrent, auto, thread damage | 229.35 | 415.28 |
| Dual-model CPU concurrent, auto, red rust | 123.2 | 234.48 |
| Dual-model CPU concurrent, 8 threads, thread damage | 208.02 | 296.28 |
| Dual-model CPU concurrent, 8 threads, red rust | 154.4 | 192.28 |

31-minute dual-model CUDA: 0 inferences over 1 second. Thread-damage count 112787, red-rust count 132824. Dual-model CPU concurrent, auto, thread damage: first 415.28 ms, rest max 318.56 ms.

## Steps and exit codes

35 steps in total. The table lists every row of the step CSV.

| Step | Content | Exit code | Status |
| --- | --- | --- | --- |
| `00_snapshot_before` | Record original project and weight snapshot | 0 | Passed |
| `01_build_native_cuda` | VS 18 Insiders build of the CUDA native DLL | 0 | Passed |
| `02_build_managed` | Build C# solution, class-weight tests, and SDK samples (Release) | 0 | Passed |
| `03_prepare_models` | Copy existing thread-damage and red-rust models to this run’s output | 0 | Passed |
| `30_thread_gpu` | 12/29 follow-up: thread-damage GPU single-model timing | 0 | Passed |
| `31_rust_gpu` | 12/29 follow-up: red-rust GPU single-model timing | 0 | Passed |
| `32_thread_cpu` | 12/29 follow-up: thread-damage CPU single-model timing | 0 | Passed |
| `33_rust_cpu` | 12/29 follow-up: red-rust CPU single-model timing | 0 | Passed |
| `40_concurrent_cuda_auto` | Dual-model CUDA auto, 50 runs per model | 0 | Passed |
| `41_concurrent_cuda_8` | Dual-model CUDA 8 threads, 50 runs per model | 0 | Passed |
| `42_concurrent_cpu_auto` | Dual-model CPU auto, 50 runs per model | 0 | Script exit code 0; thread-damage average exceeded 150 ms and max exceeded 300 ms, see the timing table |
| `43_concurrent_cpu_8` | Dual-model CPU 8 threads, 50 runs per model | 0 | Script exit code 0; thread-damage and red-rust averages exceeded 150 ms, see the timing table |
| `44_concurrent_cuda_2min` | Dual-model CUDA concurrent inference for 2 minutes | 0 | Passed |
| `50_stability_cuda_31min` | Dual-model CUDA long-running stability test, 31 minutes | 0 | Passed, 0 inferences over 1 second |
| `60_sdk_prepare` | Prepare SDK images (including grayscale and color BMP whose width is not a multiple of 4) | 0 | Passed |
| `61_sdk_console_thread_cpu` | SDK console: thread damage cpu | 0 | Passed |
| `61_sdk_console_thread_cuda` | SDK console: thread damage cuda | 0 | Passed |
| `61_sdk_console_thread_fallback` | SDK console: thread damage fallback | 0 | Passed |
| `62_sdk_console_thread_selftest` | SDK console: thread damage self-test | 0 | Passed |
| `61_sdk_console_rust_cpu` | SDK console: red rust cpu | 0 | Passed |
| `61_sdk_console_rust_cuda` | SDK console: red rust cuda | 0 | Passed |
| `61_sdk_console_rust_fallback` | SDK console: red rust fallback | -1073741819 | Failed |
| `62_sdk_console_rust_selftest` | SDK console: red rust self-test | 0 | Passed |
| `61_sdk_viewer_thread_cpu` | SDK viewer: thread damage cpu | 0 | Passed |
| `61_sdk_viewer_thread_cuda` | SDK viewer: thread damage cuda | 0 | Passed |
| `61_sdk_viewer_thread_fallback` | SDK viewer: thread damage fallback | 0 | Passed |
| `62_sdk_viewer_thread_selftest` | SDK viewer: thread damage self-test | 0 | Passed |
| `61_sdk_viewer_rust_cpu` | SDK viewer: red rust cpu | 0 | Passed |
| `61_sdk_viewer_rust_cuda` | SDK viewer: red rust cuda | 0 | Passed |
| `61_sdk_viewer_rust_fallback` | SDK viewer: red rust fallback | -1073741819 | Failed |
| `62_sdk_viewer_rust_selftest` | SDK viewer: red rust self-test | 0 | Passed |
| `63_sdk_thread_dispose` | SDK thread-damage CUDA: repeated load and memory after Dispose | 0 | Passed |
| `64_sdk_rust_dispose` | SDK red-rust CUDA: repeated load and memory after Dispose | 0 | Passed |
| `65_sdk_sample_tests` | SDK sample automated tests | 0 | Passed |
| `90_snapshot_after` | Confirm original project and weights unchanged | 0 | Passed |

## Failed steps

The notes below follow the records and the event log of that run. The root cause of the exit crash has not been confirmed by a merged fix.

### `61_sdk_console_rust_fallback` and `61_sdk_viewer_rust_fallback`: red-rust fallback crashed on process exit

- Step CSV: both steps exited `-1073741819`, that is `0xC0000005`. Console red-rust fallback ran 18:31:25–18:31:35; viewer red-rust fallback ran 18:33:43–18:33:49.
- The record shows: under `CUDA_VISIBLE_DEVICES=-1`, the run fell back to CPU automatically. Inference completed and the CSV was written, then the process crashed on exit.
- The event log shows: crash module `nvdxgdmal64.dll_unloaded`, offset `0x8190`.
- Same-run comparison: thread-damage console/viewer fallback exited 0 and passed. Red-rust cpu, cuda, and self-test exited 0 and passed.
- Intermittent: in separate reproduction, red rust crashed 1 of 3 times; thread damage did not crash in 2 runs.
- The same items (SDK fallback) passed in the 2027-01-01 acceptance.
- Follow-up: a fix is in progress on branch `fix/cpu-fallback-exit-crash`, not merged. This report does not treat that branch as verified on `main`.

## Full timing and per-row judgement

The table lists all 16 rows of the timing CSV. Times are in ms.

| Step | Model | Device | Count | Average | Max | First | Rest max | Over 1 s | Target | Average within CSV target | Judgement against the speed criteria |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `30_thread_gpu` | Thread damage | Cuda | 6731 | 17.78 | 55.38 | 34.95 | 55.38 | 0 | 50 | Yes | Average ≤ 50 ms, meets GPU target; max 55.38 ms exceeds 50 ms; none over 1 second |
| `31_rust_gpu` | Red rust | Cuda | 12447 | 9.61 | 63.04 | 20.72 | 63.04 | 0 | 50 | Yes | Average ≤ 50 ms, meets GPU target; max 63.04 ms exceeds 50 ms; none over 1 second |
| `32_thread_cpu` | Thread damage | Cpu | 1200 | 100.01 | 129.77 | 111.79 | 129.77 | 0 | 150 | Yes | Average ≤ 150 ms, meets hoped CPU target; max 129.77 ms is within 300 ms for thread damage; none over 1 second |
| `33_rust_cpu` | Red rust | Cpu | 2113 | 56.75 | 84.92 | 64.96 | 84.92 | 0 | 150 | Yes | Average and max both ≤ 150 ms, meets hoped CPU target; none over 1 second |
| `40_concurrent_cuda_auto` | Red rust | Cuda | 50 | 18.76 | 145.95 | 145.95 | 119.58 | 0 | 50 | Yes | Average ≤ 50 ms; max 145.95 ms exceeds 50 ms; none over 1 second |
| `40_concurrent_cuda_auto` | Thread damage | Cuda | 50 | 18.63 | 144.44 | 144.44 | 112.4 | 0 | 50 | Yes | Average ≤ 50 ms; max 144.44 ms exceeds 50 ms; none over 1 second |
| `41_concurrent_cuda_8` | Red rust | Cuda | 50 | 17.87 | 159.66 | 159.66 | 117.53 | 0 | 50 | Yes | Average ≤ 50 ms; max 159.66 ms exceeds 50 ms; none over 1 second |
| `41_concurrent_cuda_8` | Thread damage | Cuda | 50 | 17.94 | 159.63 | 159.63 | 128.64 | 0 | 50 | Yes | Average ≤ 50 ms; max 159.63 ms exceeds 50 ms; none over 1 second |
| `42_concurrent_cpu_auto` | Red rust | Cpu | 50 | 123.2 | 234.48 | 234.48 | 157.99 | 0 | 150 | Yes | Average ≤ 150 ms, meets hoped CPU target; max 234.48 ms exceeds 150 ms; none over 1 second |
| `42_concurrent_cpu_auto` | Thread damage | Cpu | 50 | 229.35 | 415.28 | 415.28 | 318.56 | 0 | 150 | No | Average 229.35 ms exceeds the 150 ms hoped target; max 415.28 ms is the first call `FirstMs` and exceeds the 300 ms acceptable limit for thread damage; rest max 318.56 ms still exceeds 300 ms; none over 1 second |
| `43_concurrent_cpu_8` | Red rust | Cpu | 50 | 154.4 | 192.28 | 192.28 | 183.28 | 0 | 150 | No | Average 154.4 ms exceeds the 150 ms hoped target; max 192.28 ms also exceeds 150 ms; none over 1 second |
| `43_concurrent_cpu_8` | Thread damage | Cpu | 50 | 208.02 | 296.28 | 238.19 | 296.28 | 0 | 150 | No | Average 208.02 ms exceeds the 150 ms hoped target; max 296.28 ms is within 300 ms for thread damage and acceptable; none over 1 second |
| `44_concurrent_cuda_2min` | Red rust | Cuda | 9352 | 12.79 | 130.4 | 130.4 | 57.36 | 0 | 50 | Yes | Average ≤ 50 ms; max 130.4 ms exceeds 50 ms; none over 1 second |
| `44_concurrent_cuda_2min` | Thread damage | Cuda | 7936 | 15.08 | 130.37 | 130.37 | 59.93 | 0 | 50 | Yes | Average ≤ 50 ms; max 130.37 ms exceeds 50 ms; none over 1 second |
| `50_stability_cuda_31min` | Red rust | Cuda | 132824 | 13.96 | 178.75 | 156.56 | 178.75 | 0 | 50 | Yes | Average ≤ 50 ms; max 178.75 ms exceeds 50 ms; 0 inferences over 1 second |
| `50_stability_cuda_31min` | Thread damage | Cuda | 112787 | 16.44 | 180.7 | 180.7 | 150.18 | 0 | 50 | Yes | Average ≤ 50 ms; max 180.7 ms exceeds 50 ms; 0 inferences over 1 second |

CSV model file names are `ThreadDamage_2Stage_20261229.vzmodel` (thread damage) and `RedRust_2Stage_20261229.vzmodel` (red rust). This report does not attach model files.

All 16 timing rows have 0 inferences over 1 second.

## Comparison of key figures with the 2027-01-01 acceptance

Comparison source: [2027-01-01 RTX 2080 Ti GPU Acceptance](2027-01-01-rtx-2080-ti-gpu-acceptance.en.md) (`main` `8bee3da`). This run is `main` `fa07760`. Times are in ms.

| Item | 2027-01-01 average | 2027-01-01 max | 2027-01-02 evening average | 2027-01-02 evening max |
| --- | --- | --- | --- | --- |
| GPU single model, thread damage | 17.32 | 68.65 | 17.78 | 55.38 |
| GPU single model, red rust | 9.43 | 20.58 | 9.61 | 63.04 |
| CPU single model, thread damage | 100.47 | 222.61 | 100.01 | 129.77 |
| CPU single model, red rust | 57.35 | 279.15 | 56.75 | 84.92 |
| 31-minute dual-model CUDA, thread damage | 15.30 | 124.72 | 16.44 | 180.7 |
| 31-minute dual-model CUDA, red rust | 14.54 | 126.95 | 13.96 | 178.75 |
| Dual-model CPU concurrent, auto, thread damage | 220.3 | 291.94 | 229.35 | 415.28 |
| Dual-model CPU concurrent, 8 threads, thread damage | 208.85 | 258.96 | 208.02 | 296.28 |
| Dual-model CPU concurrent, 8 threads, red rust | 166.48 | 196.97 | 154.4 | 192.28 |

Counts and inferences over 1 second:

| Item | 2027-01-01 | 2027-01-02 evening |
| --- | --- | --- |
| 31-minute CUDA, thread-damage count | 121240 | 112787 |
| 31-minute CUDA, red-rust count | 127569 | 132824 |
| 31-minute CUDA, over 1 second | 0 | 0 |
| Step result | Several steps failed (see the 1/1 report) | 33 of 35 passed, 2 failed |

On 1/1, thread-damage dual-model CPU auto max was 291.94 ms, within 300 ms. In this run the same row had max 415.28 ms and rest max 318.56 ms, both above 300 ms.

## Status of 2027-01-01 failed items in this run

| 2027-01-01 failed item | Status in this run (2027-01-02 evening, `fa07760`) |
| --- | --- |
| Steps 10–12: acceptance script failed to create verification-script copies; nightly2 did not finish | This run’s step list did not include 10–12; they were not rerun. The same-day 14:11 [fa07760 full test](2027-01-02-fa07760-full-test.en.md) recorded `nightly2` exit code 0 and failed item count 0 |
| Steps 14–16: DETR CUDA self-test failed | This run’s step list did not include 14–16; they were not rerun. Later fixed by `44ab28d`, and the `fa07760` full test passed |
| Steps 20–21: class-weight tests failed | This run’s step list did not include 20–21; they were not rerun. Later fixed by `c9e3951`, and the `fa07760` full test passed (ClassWeight 9/9) |
| Step 61: 4 SDK console/viewer cpu-mode items, exit code 4, “device mismatch” | In this run the 4 cpu-mode items for thread-damage and red-rust console and viewer all exited 0 and passed |

The new failures in this run are the two red-rust fallback process-exit crashes. SDK fallback passed on 1/1.

## Open items

- After automatic fallback to CPU with `CUDA_VISIBLE_DEVICES=-1`, red-rust SDK console/viewer crashed on process exit (`0xC0000005`, event-log module `nvdxgdmal64.dll_unloaded`, offset `0x8190`). Fix branch `fix/cpu-fallback-exit-crash` is not merged.
- Dual-model CPU concurrent auto: thread-damage average 229.35 ms exceeds the 150 ms hoped target; max 415.28 ms and rest max 318.56 ms exceed the 300 ms acceptable limit for thread damage.
- Dual-model CPU concurrent 8 threads: red-rust average 154.4 ms and thread-damage average 208.02 ms exceed the 150 ms hoped target.

## Not run or not completed in this round

- This run’s step list did not include 2027-01-01 steps 10–21 (nightly2, DETR self-test, class weights).
- The two red-rust fallback steps failed in this round and were not reclassified as passed.
- This report does not attach images, weights, or model files, and does not list individual image file names.
