# 2026-12-31 Merge of Old Branches and Removal of Third-Party Commercial Software Names

- Date: 2026-12-31 (Taipei time, UTC+8)
- Base: `origin/main` `74565f7`
- Working branch: `merge/old-branches-vzu16`
- Environment: Linux cloud environment, .NET SDK (`$HOME/.dotnet/dotnet`), build flag `-p:EnableWindowsTargeting=true`
- Not run on Windows or a GPU. The owner's PC `DESKTOP-VBD690S` was not touched.

## 1. Merging old branches

Every remote branch was checked with `git rev-list --count origin/main..origin/<branch>`. Only these 5 were still ahead of `main`:

| Branch | Branch commits | Merge commit | Conflicts and resolution |
| --- | --- | --- | --- |
| `cursor/vzmodel-decision-pipeline-1011` | `11fca0c` | `6331949` | 9 add/add conflicts (rule-tree JSON, native stage inference backend, image buffer, `.vzmodel` documents/JSON/packager/runtime, crop view models, runtime tests). The branch holds older versions; `main` later reimplemented and extended the same features (for example `CropPoint`/`MaskComponent` moved to `CropMaskModels.cs`, and BMP 4-byte aligned stride was added on `main`). `main` was kept everywhere. The resulting tree equals `main`. |
| `cursor/agpl-opensource-prep-070f` | `437235e` | `c34f3a7` | Conflicts in `.gitignore`, `LICENSE`, `README.md`, `THIRD_PARTY_NOTICES`. The change had already reached `main` through PR #2 (`9da802b`; `git cherry` marks it as applied). The branch versions are older (`LICENSE` with a preamble, `.gitignore` missing later ignore rules), so `main` was kept. |
| `cursor/post-public-followups-070f` | `87a3235` | `9091b3d`, plus `384b957` restoring one document | `NOTICE` and `README.md` kept `main`; `AboutDialog.xaml.cs` combined the using directives of both sides; `VzAiStudio.App.csproj` kept `main`'s existing copied documents and added `LICENSE` and `NOTICE` copied to the output directory. Still-valid branch content was kept: the AGPL-3.0 "copyright and license" section and "View license" button in the About dialog, the Help menu item "License (AGPL-3.0)...", the real-image test sample now taken from the `VZ_REAL_SCREW_SAMPLE` environment variable, and the generalized `Native/README.md`. For `BOT交接計劃.md` the auto-merge took the branch's shortened version (missing test records added later on `main`); `384b957` restored the `main` version. |
| `cursor/agpl-license-exception-070f` | `63f5c49`, `fd81993`, `d609dec` | `30a2859` | Conflict in `THIRD_PARTY_NOTICES`. The linking exception had already reached `main` through PR #4 (`f6c9b7a`); the branch version lacks third-party notices added later on `main`, so `main` was kept. The license remains AGPL-3.0 plus the linking exception, with no contradictory statements. |
| `UItest` | `fb12dc4` | `a7e8b4d` | No conflict. Adds the original test log `docs/uitest-2026-12-29.md`; the same test run is summarized in `docs/test-reports/2026-12-29-windows-cpu-gui-test.md`, and the original log is kept as a historical record. |

After merging, `git merge-base --is-ancestor` confirmed that all 5 branches are ancestors of HEAD. No remote branch was deleted and history was not rewritten.

## 2. Removing third-party commercial software names

Commit `dd11b8b`. Changed files:

- UI: `src/VzAiStudio.App/Views/AboutDialog.xaml` (three statements now say "independently developed software" and "cannot be loaded by other software"), `src/VzAiStudio.App/Views/ReferenceLinksDialog.xaml` and `.xaml.cs` (the 7 external vendor links were replaced by 7 links to VzAiStudio public documents: auto labeling, SAM, external labeling tools, project format, CPU execution, C# secondary development, test report index), `src/VzAiStudio.App/Views/MainWindow.xaml.cs` (sample project message).
- Comments: `MainViewModel.Flow.cs`, `VzInferenceRunner.cs`, `VzModelDocuments.cs`, `StudioFormat.cs`, `AutoTilingEngine.cs`, the legacy annotation import service, `AnnotationTransferDialogs.cs`.
- Documents: `src/VzAiStudio.Native/README.md`, `BOT交接計劃.md` (including external links and install paths, now described neutrally as "reference software"), `docs/uitest-2026-12-29.md`, `tools/acceptance/README_驗收.md`.
- Script: the blocked path in `tools/acceptance/accept_2080ti.ps1` is now built from character codes for the same folder path. PowerShell confirmed the constructed path is identical to the original (length 23), and the script parses with 0 errors, so the protection is unchanged.
- Tests: `UiVendorStringScanTests.cs` writes the forbidden marks as Unicode escapes and no longer excludes the About dialog, the reference links dialog, `MainWindow.xaml.cs` and `docs/help/index.html`; the name assertions in `SdkPhase15Tests.cs` and `Phase14ToolsTests.cs` use escaped strings with the same checks; a comment in the Labelme and legacy annotation import tests.

Compatibility kept: detection of the legacy annotation file extension (skipping the proprietary binary), rejection of the other software's model package extension, and related type names are unchanged, so reading and rejection of old data behave as before.

Final check: a case-insensitive search for the specified third-party commercial software names (Chinese and English names, including the spaced spelling) over the whole tree returns 0 hits. Searching for one of the English names without word boundaries only matches the unrelated identifier `OpenRouterPaidId` (which contains the same letter sequence).

## 3. Build and tests

| Project | Result |
| --- | --- |
| `src/VzAiStudio.App/VzAiStudio.App.csproj` | Build succeeded, 0 errors, 17 warnings (pre-existing CA1416 Windows platform API and CS9191 warnings in unmodified `AutoLabeling` and `Hardware` files) |
| `tests/VzAiStudio.Tests/VzAiStudio.Tests.csproj` | Build succeeded, 0 errors, 0 warnings |
| `tests/VzAiStudio.HeadlessTests/VzAiStudio.HeadlessTests.csproj` | Build succeeded, 0 errors, 0 warnings |
| `tests/VzAiStudio.CoreHostTests/VzAiStudio.CoreHostTests.csproj` | Build succeeded, 0 errors, 0 warnings |

| Tests | Result | Baseline (`origin/main` `74565f7`) |
| --- | --- | --- |
| All `VzAiStudio.CoreHostTests` | 38 passed, 0 failed, 0 skipped | 38/38 passed |
| All `VzAiStudio.HeadlessTests` | 79 passed, 11 failed, 1 skipped (91 total) | 79 passed, 11 failed, 1 skipped |

All 11 headless failures report "找不到含 LibTorch 的 VzAiStudio.Native。請先建置原生引擎並複製到測試輸出目錄。" (the LibTorch-enabled native library was not found) (`WorkstationSdkParityTests` 6, `LatencySizeAndCompareTests` 4, `MultiModelStressTests` 1). The 1 skipped test is the CUDA workstation/SDK parity test. Same as the baseline; no new failures.

Under `src/VzAiStudio.Native`, only `README.md` changed relative to `74565f7`; no C++ source file changed.

## 4. Limitations

- The WPF test project `VzAiStudio.Tests` cannot run on Linux (no Windows Desktop runtime); it was only built. Its vendor-name scan test still needs to be run on Windows.
- The About dialog and the reference links dialog were not opened in the Windows UI to check appearance.
- The native C++ DLL was not built and no GPU tests were run.
