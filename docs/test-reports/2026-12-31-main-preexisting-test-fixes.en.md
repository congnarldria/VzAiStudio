# 2026-12-31 Fixes for Four Preexisting Test Failures on main

[繁體中文](2026-12-31-main-preexisting-test-fixes.md) · [English](2026-12-31-main-preexisting-test-fixes.en.md) · [日本語](2026-12-31-main-preexisting-test-fixes.ja.md)

[Back to the test report index](README.en.md)

- Time: 2026-12-31 15:10–17:20 (Taipei time, UTC+8)
- Base: `origin/main` `d4ab2d8`
- Branch: `test/fix-main-preexisting-failures`
- Product fix commit: `19880c3`
- Environment: cloud Windows, CPU only, display 1024×768 (work area 1024×728), .NET SDK 10.0.405, LibTorch CPU

## Scope

Fixed four preexisting failures that reproduce on `main`. No test was skipped or deleted, and the vendor-mark scan scope was not narrowed. Native C++ was not changed.

## Cause and fix for each failure

### 1. `UiVendorStringScanTests.UiAndUserFacingFiles_DoNotContainVendorMarks`

The baseline failure hit only three user-facing test reports:

- `docs/test-reports/2026-12-31-old-branches-merge-and-name-cleanup.md`
- `docs/test-reports/2026-12-31-old-branches-merge-and-name-cleanup.en.md`
- `docs/test-reports/2026-12-31-old-branches-merge-and-name-cleanup.ja.md`

The hits were internal file names written in those reports. The names contain a legacy annotation mark from the scan list. These reports live under `docs`, which is scanned in full, so the test failed. UI strings, `README.md`, and product string literals did not match.

Fix: replace those internal file names in the reports with neutral descriptions such as “legacy annotation import service” and “Labelme and legacy annotation import tests”. The forbidden list and scan scope are unchanged. `README.en.md` and `README.ja.md` also still named the old model extension; that wording was removed to match `README.md`. Internal type names and format detection remain, because `.cs` files are scanned only for string literals.

### 2. `OnScreenKeyboardModeWpfTests.DraggingAndRefocusingSameInput_PreservesModeAndShift(ChineseZhuyin, detached: False)`

Baseline failure: `Expected: 24.11666666666656,87`, `Actual: 24,87`. The Zhuyin full keyboard nearly fills this VM’s 1024-wide work area, so the automatic Left is clamped to a fractional value. WPF snaps `Window.Left` / `Top` to device pixels. The service stored the unsnapped computed point as the automatic position. After a short drag, the snap-back assertion read the already snapped window coordinates, and the two values differed by less than 1 DIP. The input mode itself was not lost at that assertion.

Fix: after placement and after a drag, store the window’s actual `Left` / `Top`. This is a product coordinate-recording bug, not a test-environment false failure.

### 3. `OnScreenKeyboardTests.Keyboard_FitsAndDoesNotCoverField_OnTargetDisplays(1600, 900, 1.2)`

Baseline failure: `鍵盤覆蓋輸入欄：scale=1.2 field=(666.67,355) kb=(573.33,230,760,480)`. At 1600×900 and 120%, the work area is about 1333×710. The full keyboard estimate is 760×480. A centered field has no room for that keyboard on either side. Keeping height 480 leaves the keyboard overlapping the field.

Fix: when a centered field cannot sit beside the keyboard, shrink the height to the space above or below the field, and keep the width large enough for the first Dachen row. The real keyboard window applies a `ScaleTransform` to that estimated size. If nearby placements do not fit, `PlaceNearField` also tries work-area corners and edges. This is a product placement bug.

This VM has only a 1024×768 display and cannot switch to 1600×900. The 1600×900 / 120% case is covered by the unit test. On the real 1024×768 screen, opening New Project showed the Zhuyin keyboard fully inside the work area at 558×356, without covering the project name field.

### 4. `PersistentFlowEmbeddedWorkspaceTests.EmbeddedWorkspaces_ConstructAndLayout_WithoutExceptionsOrBindingErrors`

The baseline failure was three copies of `BindingExpression path error: 'IsChecked' property not found on 'object' ''Expander'`. The dark expander header template bound the arrow conditions to `{Binding IsChecked, RelativeSource TemplatedParent}`. The TemplatedParent of that template is the `Expander`, not the inner `ToggleButton`, so the binding failed. The affected controls are two expanders on the segmentation training tab and one expander in the judgment workspace.

Fix: bind the arrow conditions to the ancestor `Expander.IsExpanded`. This is a product binding bug. On the real UI, the segmentation training tab expander opens and shows real options such as vertical flip and horizontal flip.

## Build and tests

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-windows.ps1 -Configuration Debug
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Debug --no-build
dotnet test tests\VzAiStudio.CoreHostTests\VzAiStudio.CoreHostTests.csproj -c Debug
```

| Item | Before (`d4ab2d8`) | After (`19880c3`) |
| --- | --- | --- |
| `scripts/build-windows.ps1 -Configuration Debug` | Succeeded, 0 errors | Succeeded, 0 errors |
| `VzAiStudio.Tests` | 1160 passed, 6 failed, 0 skipped, 1166 total, 54 m 38 s | 1166 passed, 0 failed, 0 skipped, 1166 total, 56 m 52 s |
| `VzAiStudio.CoreHostTests` | 47 passed, 0 failed, 0 skipped | 47 passed, 0 failed, 0 skipped |

The six baseline failures were:

1. The four preexisting failures listed above
2. `DefectSynthTests.PythonSmoke_MockTrainAndInfer_SmallImages`: Pillow was missing, `ModuleNotFoundError: No module named 'PIL'`. Pillow 13.0.0 was installed for the current user only after the baseline run. The later full-suite pass of this test is an environment fix, not a result of this product change.
3. `P0ProjectSwitchAndWindowRegressionTests.SwitchActiveProject_DoesNotOverwriteNewProjectFlowOrArchiveItsNodes`: failed in the full baseline run with 「工程 B 的判定檔被封存」. A solo rerun on the same baseline passed. It passed in the post-fix full run. It is outside the four requested tests, and its product code was not changed.

After the fix, the related targeted tests first passed 17/17, then the full suites in the table were run.

After these report files were written, `UiVendorStringScanTests.UiAndUserFacingFiles_DoNotContainVendorMarks` was run again and passed 1/1.

## Live UI

- The flow bar stays at the top, the segmentation node opens in the embedded workspace, and there is no 「返回主流程」 button.
- At 1024×768, the Zhuyin keyboard for New Project is fully visible and does not cover the name field.
- 「資料增強設定」 on the segmentation training tab expands and shows real checkboxes.
- This VM cannot show a physical 1600×900 or 120% display. That size is covered by the unit test.

## Not run

- Physical 1600×900, 1920×1080, and 120% display interaction
- Native C++ changes (none in this work)
