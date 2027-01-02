# 2027-01-02 Fixes Related to GPU Acceptance

[繁體中文](2027-01-02-gpu-acceptance-fixes.md) · [English](2027-01-02-gpu-acceptance-fixes.en.md) · [日本語](2027-01-02-gpu-acceptance-fixes.ja.md)

[Back to the test report index](README.en.md)

- Time: 2027-01-02 09:41–13:48 (Taipei time, UTC+8; commit times)
- Base: later merged into `main`; current `main` is `fa07760`
- Commits: `7500244`, `44ab28d`, `c9e3951`, `fa07760`
- Environment: the 2080 Ti local verification named in the commit messages was on `DESKTOP-VBD690S` (Windows 10, RTX 2080 Ti)
- Source: the messages and diffs of these four commits on GitHub. This report follows the actual commit content.
- Project: VzAiStudio, developed in-house.

## Conclusion

The four commits address: PowerShell crashing with `0xC0000409` when `verify_cuda` exits; DETR fine-tuning initializing the detection head on CUDA; Windows segmentation training failing to learn heavy rust; and on-screen keyboard WPF tests interfering with each other. Local verification recorded in each commit is listed below. Full-suite results on `fa07760` are in [2027-01-02 fa07760 full test](2027-01-02-fa07760-full-test.en.md).

The `44ab28d` commit message stated that two short class-weight training tests still failed on the 2080 Ti, and that branch was not ready to merge into `main`. Class weights were later fixed by `c9e3951`.

## 1. `7500244`: PowerShell crashed with 0xC0000409 when verify_cuda exited

- Commit time: 2027-01-02 09:41:56 (UTC+8)
- Changed file: `scripts/verify_cuda_2080ti.ps1` (+11/−2)

### Symptom

`powershell.exe` running `verify_cuda_2080ti.ps1` crashed after the summary table was written, as the process exited. The outer layer only saw exit code `-1073740791` (`0xC0000409`), which hid the real test result. The commit message records the same crash at 1/1 20:31, 22:44, and 1/2 08:33.

### Cause

The commit message states this as confirmed: Windows Application event log entries (1000/1001, BEX64) show the crashing process was `powershell.exe` running that script, the faulting module was `ucrtbase.dll`, and the exception code was `0xc0000409`. The script loaded `VzAiStudio.Native.dll` and LibTorch CUDA in-process with `Add-Type`/`DllImport`. After the summary table was written, the process exited normally and the CRT aborted while unloading those DLLs. The CUDA sync and cache clear added in `2bd6e1f` did not fix this. WPF and test processes did not show the same crash in the event log.

The diff shows that the script previously called `vz_release_cuda_runtime()` after writing the summary, then ended with `exit 1` or `exit 0`.

### Fix

Only the acceptance script was changed; product code was not changed. After the summary table is written, output is flushed, then `kernel32` `TerminateProcess` returns the real exit code (0 if all passed, 1 if any failed), skipping the DLL unload that crashed. If `TerminateProcess` fails, the script still falls back to `exit $exitCode`.

### Verification

The commit message records 2080 Ti local verification (1/2, `-SkipBuild -SkipFullTests`, using DLLs built at `f1e145e`): exit code 1, matching “failed item count=1” (`DFineN_Color` CUDA still not passing); no new crash in the event log after the run. At that verification, DETR CUDA had not yet passed via the later commit.

### Scope

Only the exit path of `scripts/verify_cuda_2080ti.ps1`. Product code, WPF, and test processes were not changed. The later full test in report 3 records `verify_cuda_2080ti` as passed.

## 2. `44ab28d`: DETR fine-tuning loads and initializes the detection head on CPU, then moves to the training device

- Commit time: 2027-01-02 09:46:59 (UTC+8)
- Changed file: `src/VzAiStudio.Native/src/vz_detr_torch.cpp` (+3/−1)

### Symptom

The commit message records: D-FINE self-test on the 2080 Ti, with only 2 synthetic images and 20 epochs, never converged. On `f1e145e`, three runs had `bestIoU` 0.130 / 0.220 / 0.151 (threshold 0.3); CPU was 0.944681. First-forward loss was 1608.18 on CUDA and 1816.63 on CPU, already different before any weight update.

The 2027-01-01 acceptance steps 14–16 logged “RtDetrR18_Gray found no boxes after training on synthetic data” (see report 1). This commit message and its verification numbers mainly describe D-FINE/DETR detection-head initialization, and after the fix they list IoU for RtDetrR18 Color/Gray and DFineN Color/Gray.

### Cause

The commit message states this as confirmed: `train_detr` previously loaded TorchScript directly on CUDA, and the detection head rebuilt by `adapt_loaded_module` was initialized with the CUDA random generator. `apply_training_seed` also set a CUDA seed, but CUDA and CPU random sequences differ, so the same Seed produced different initial detection heads on CPU and CUDA. D-FINE is sensitive to initial values.

The diff shows the previous call was `load_module(load_path, choice.device)`, changed to load first with `torch::Device(torch::kCPU)`.

### Fix

Always load and adapt the module on CPU first, then follow the existing flow and move it to the training device with `move_script_module_to_device`. The new detection head is initialized with the seeded CPU random generator so CPU and CUDA start from the same point. The threshold stayed 0.3; it was not relaxed, and tests were not skipped.

### Verification

The commit message records 2080 Ti local verification (1/2, CUDA native DLL rebuilt):

- First-forward loss: CUDA 1817.112183, CPU 1816.625244 (only floating-point difference left)
- Diagnostics: `DFineN_Color` CUDA `bestIoU` 0.866261, CPU 0.944681; `RtDetrR18_Color` CUDA 0.905794
- `verify_cuda_2080ti` (`-SkipBuild -SkipFullTests`): exit code 0, failed item count 0; `RtDetrR18` Color/Gray 0.905623 / 0.90563, `DFineN` Color/Gray 0.869566 / 0.869356

The same commit message also stated that two short segmentation class-weight training tests still failed on the 2080 Ti, unrelated to this change.

### Scope

The device used to load the module in `train_detr`. This affects DETR fine-tuning and self-tests that use that path. Class weights are outside this commit. The later full test in report 3 records DETR CUDA as passed.

## 3. `c9e3951`: segmentation training uses a cross-platform shuffle

- Commit time: 2027-01-02 09:52:47 (UTC+8)
- Changed file: `src/VzAiStudio.Native/src/vz_seg_torch.cpp` (+19/−1)

### Symptom

Two short-training tests in `SegmentationClassWeightTests` kept failing on Windows (MSVC build). After weighted training, heavy-rust IoU was 0 and `predCount=[8560,1680,0]`. The same code passed on Linux (libstdc++), with weighted heavy-rust IoU about 0.72. Epoch 1 numbers matched on both sides; they diverged from epoch 2. The 2027-01-01 acceptance steps 20–21 were class-weight tests with 1 of 8 failed (see report 1).

### Cause

The commit message states this as the root cause: each epoch, `vz_seg_torch.cpp` reshuffled sample order with `std::shuffle(order, std::mt19937)`. The C++ standard specifies only the `mt19937` output sequence; how `std::shuffle` maps random values to positions is left to each standard library, so the same Seed produced different sample orders on MSVC and libstdc++. The test has only 10 synthetic images and 2 heavy-rust images; the MSVC order happened to keep heavy rust from being learned within 16 epochs.

### Fix

Added `portable_bounded` and `portable_shuffle`: Fisher–Yates shuffle using only the raw 32-bit output of `mt19937`, with rejection sampling to avoid modulo bias. The training loop now calls `portable_shuffle` instead of `std::shuffle`. The same Seed yields the same shuffle order on Windows and Linux.

### Verification

The commit message records (`DESKTOP-VBD690S`, RTX 2080 Ti, CUDA native DLL, training specified as CPU):

- Short-training heavy-rust IoU: unweighted 0, weighted 0.69697; Recall unweighted 0, weighted 0.766667
- Weighted epoch 16 `classIoU` `[0.999533,0.985401,0.612903]`; inference `predCount=[8559,1629,52]`
- Class-weight tests in both `VzAiStudio.ClassWeight.Tests` and `VzAiStudio.Tests` passed

### Scope

Only sample-order shuffling in segmentation training `vz_seg_torch.cpp`. The commit message notes that other trainers such as `vz_cls` / `det` / `loc` / `ocr` / `yolo` still use `std::shuffle` and `std::*_distribution`, with the same cross-platform inconsistency; only segmentation was fixed this time, and the rest is left for a later change (open item). The later full test in report 3 records `ShortCpuTrain_WeightedMinorityClass_HasHigherIoUThanUnweighted` as passed in both `VzAiStudio.Tests` and `ClassWeight.Tests`.

## 4. `fa07760`: on-screen keyboard WPF tests no longer switch the system IME; DefectSynth smoke test uses the correct Python

- Commit time: 2027-01-02 13:48:30 (UTC+8)
- Changed files: keyboard service and IME backend, related tests, DefectSynth smoke test (commit stats +95/−11)

### Symptom

The commit message records: during the full test on the 2080 Ti, `DraggingAndRefocusingSameInput_PreservesModeAndShift(ChineseZhuyin, detached)` hung until the 60-second timeout several times; afterwards the shared WPF Application could not be rebuilt, and more than thirty WPF tests failed. Running that test class alone passed. When two test processes ran together, failures such as “expected English, actual ChineseZhuyin” reproduced (3 of 8 runs).

Separately: `DefectSynthTests.PythonSmoke_MockTrainAndInfer_SmallImages` hard-coded `python` from PATH. On the 2080 Ti machine this resolved to Python 3.10 bundled with other software and without Pillow, and `smoke_test.py` failed to import PIL.

### Cause

The commit message states this as the root cause: `OnScreenKeyboardService` called `WindowsBopomofoIme` directly, which used `ActivateKeyboardLayout` to switch the keyboard layout, `PostMessage` to the foreground window, `ImmSetOpenStatus` / `ImmSetConversionStatus` and TSF, and could send real keystrokes. Tests therefore depended on the machine-wide IME and foreground-window state, and could be affected by other programs or concurrently running tests. IMM/TSF calls waiting on the IME service in native code could stall the STA thread (the 15-second Pump timeout could not recover), and running tests changed the current IME on the user’s machine.

For DefectSynth: `python` on PATH is not necessarily the environment used for defect-image synthesis that includes Pillow.

### Fix

- Added the `IZhuyinImeBackend` interface and the production implementation `WindowsZhuyinImeBackend` (still calls `WindowsBopomofoIme`; production behaviour unchanged).
- `OnScreenKeyboardService` now talks to the IME through `_ime`; the original public constructor is kept, and an `internal` constructor was added for test injection.
- Tests added `FakeZhuyinImeBackend` (records calls only, does not touch the system). `OnScreenKeyboardModeWpfTests` and `OnScreenKeyboardEditingWpfTests` now use it. The source-scan test now checks `_ime.IsAvailable()`.
- Product fix: when switching back to English, `WM_INPUTLANGCHANGEREQUEST` is sent to the window that owns the input field, not to the current foreground window. `ActivateEnglish` now accepts a target window handle; if none is given, it still falls back to the foreground window.
- The DefectSynth smoke test now matches the product (`DefectSynthPythonInpainter.FindSystemPython`): prefer the dedicated defect-synthesis venv (`DefectSynthPaths.VenvPython()`, default `D:\Models\DefectSynth\venv`, with Pillow 11.1), and fall back to `python` on PATH only if that file is missing. No third-party Python environment was modified.

### Verification

The commit message records (`DESKTOP-VBD690S`):

- Release solution build: 0 errors.
- Two test processes run together, 5 rounds (`OnScreenKeyboard*` and `DefectSynthTests`, 84 items each time): all 10 runs passed. Before the fix, 3 of 8 similar parallel runs failed.
- HeadlessTests OnScreenKeyboard source-scan tests: 45 passed.

The later full test on `fa07760` had 0 failures; see report 3.

### Scope

The IME call path of the on-screen keyboard service, the target window of the English-switch message, related WPF tests and source scans, and the Python used by the DefectSynth smoke test. Production runs still use `WindowsZhuyinImeBackend`. `std::shuffle` in other trainers is outside this commit.

## Open items

- After `c9e3951`, classification, detection, localization, OCR, YOLO, and other trainers still use `std::shuffle` and `std::*_distribution`; cross-platform shuffling has not been changed to `portable_shuffle`.

## Not run

- The 2080 Ti was not rerun while writing this report. Figures come from the four commit messages and diffs, and from the run records cited in reports 1 and 3.
- This report does not attach images, weights, or model files.
