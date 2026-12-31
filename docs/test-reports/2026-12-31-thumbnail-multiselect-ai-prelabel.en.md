# 2026-12-31 Segmentation Thumbnail Multi-Select, AI Pre-label, and Clear Selected Annotations

[繁體中文](2026-12-31-thumbnail-multiselect-ai-prelabel.md) · [English](2026-12-31-thumbnail-multiselect-ai-prelabel.en.md) · [日本語](2026-12-31-thumbnail-multiselect-ai-prelabel.ja.md)

[Back to the test report index](README.en.md)

- Time: 2026-12-31 12:22–12:40 (Taipei time, UTC+8)
- Base: `origin/main` `a8f23b0`
- Branch: `ui/thumbnail-multiselect-prelabel` (this branch only; no pull request; `main` unchanged)
- Tested commits: `ae5c04c`, `e8f0b6f`
- Environment: cloud Windows Server, CPU only, 1024×768 display; .NET SDK 10.0.405; `net10.0-windows`; CPU LibTorch

## Scope

- The segmentation thumbnail list uses `SelectionMode=Extended`: Ctrl toggles, Shift selects a range, and a plain click still selects one image and shows it on the canvas.
- The list context menu adds 「AI 預標」 and 「清除選中圖片的標註」. Right-clicking an unselected item selects that item alone first.
- The pre-label dialog adds 「清單中已選的 N 張」. Opening from the context menu selects this mode by default. Opening from the toolbar selects it by default only when more than one image is selected.
- The toolbar 「AI 預標」 control is now an icon plus text. The command and tooltip are unchanged.
- Clearing selected annotations shows the exact count, defaults to Cancel, backs up the node labels into the project `backup` folder (same location as clearing all annotations on the node), then clears only the selected images. Workspace Ctrl+Z restores from that backup.
- After accepting an AI pre-label draft, the thumbnail list reloads so the badge changes from 「未標注」 to 「NG」.
- Native C++ was not changed.

## Build

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-windows.ps1 -Configuration Debug
```

| Result | Errors | Warnings |
| --- | --- | --- |
| Native DLL and `VzAiStudio.sln` Debug | 0 | 1 (existing `NU1702` on the `VzAiStudio.SdkSample.Tests` project reference) |

## Automated tests

```powershell
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Debug --no-build --filter "FullyQualifiedName~ThumbnailMultiSelectPreLabelWpfTests|FullyQualifiedName~ClearSelectedAnnotationsTests|FullyQualifiedName~ImageListSelectionLogicTests"
dotnet test tests\VzAiStudio.CoreHostTests\VzAiStudio.CoreHostTests.csproj -c Debug --no-build
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Debug --no-build --filter "FullyQualifiedName~OnScreenKeyboard|FullyQualifiedName~FlowCardInteraction|FullyQualifiedName~Segmentation|FullyQualifiedName~ThumbnailMultiSelect|FullyQualifiedName~ClearSelected|FullyQualifiedName~ImageListSelection|FullyQualifiedName~AutoLabeling|FullyQualifiedName~PersistentFlowEmbeddedWorkspace|FullyQualifiedName~WpfTestHost"
```

| Tests | Passed | Failed | Skipped | Total |
| --- | --- | --- | --- | --- |
| New multi-select / clear / badge tests | 19 | 0 | 0 | 19 |
| `VzAiStudio.CoreHostTests` | 41 | 0 | 0 | 41 |
| Requested WPF / segmentation / keyboard / flow-card filter | 318 | 3 | 0 | 321 |

The new tests cover Ctrl/Shift/plain-click selection rules, the dialog mode receiving selected image IDs, the toolbar entry, unchanged single-click behavior, the confirm-text count, clearing only selected images, writing the backup, restoring from backup, the badge changing from 「未標注」 to 「NG」 after accepting a draft, the toolbar button being wider than an icon-only button, and the 「AI 預標」 button remaining visible at logical sizes that correspond to 1920×1080 / 1600×900 and 100% / 120% scaling.

The 3 failures also reproduce on `main` in this VM and are unrelated to this branch:

- `PersistentFlowEmbeddedWorkspaceTests.EmbeddedWorkspaces_ConstructAndLayout_WithoutExceptionsOrBindingErrors`: Expander `HeaderSite` `IsChecked` binding errors.
- `OnScreenKeyboardTests.Keyboard_FitsAndDoesNotCoverField_OnTargetDisplays(1600, 900, 1.2)`: the keyboard covers the input field.
- `OnScreenKeyboardModeWpfTests.DraggingAndRefocusingSameInput_PreservesModeAndShift(ChineseZhuyin, detached: False)`: 24.116 versus 24.

## GUI verification

Project 「縮圖多選實測」, 3 sample images on the segmentation node. The window was maximized.

| Step | Result |
| --- | --- |
| Toolbar 「AI 預標」 | Icon plus the text 「AI 預標」 |
| Ctrl multi-select of 001 / 002 / 003 | All three selected |
| Context menu | Contains 「AI 預標」 and 「清除選中圖片的標註」 |
| Dialog opened from the context menu | Defaults to 「清單中已選的 3 張」 |
| 「自動像素標記（免訓練，CPU）」 | Drafts for all 3 images; green mask on the canvas |
| Accept drafts | Disk status became `Ng` and masks were saved. Before the fix, the left-list badges still showed 「未標注」 because the list was not reloaded after accept; the write itself succeeded |
| Reopen the project after the fix | All three badges show 「NG」 |
| Clear 001, pre-label, then accept after the fix | Before accept, 001 showed 「未標注」; after accept it immediately showed 「NG」, while 002 / 003 stayed 「NG」 |
| Clear confirmation | With 2 images selected, the text was 「將清除 2 張圖片的標註，清除前會先備份到工程內的 backup 資料夾。可用 Ctrl+Z 復原。確定要清除嗎？」; Enter closed the dialog and all three images remained `Ng` |
| Confirm clearing 001 / 002 | 001 / 002 became 「未標注」 and 003 stayed 「NG」; backup directory `backup\labels-877ba561ca9b4e0c9df37587eef308ed-20261230-202505` |
| Ctrl+Z | Status text 「已復原 2 張圖片的標註。」; all three badges returned to 「NG」 and the green mask returned |

Undo level: canvas strokes still use the existing per-image undo stack. After clearing selected images, workspace Ctrl+Z restores those images from that backup. The backup folder remains on disk and can also be recovered manually.

## Screenshots

- Multi-selected list: `/opt/cursor/artifacts/02-thumbnail-multiselect.png`
- Context menu: `/opt/cursor/artifacts/03-context-menu-clear-and-prelabel.png`
- Dialog defaulting to 「清單中已選的 3 張」: `/opt/cursor/artifacts/04-dialog-list-selected-3.png`
- Pre-label draft: `/opt/cursor/artifacts/05-prelabel-result.png`
- Before the fix, badges still 「未標注」 after accept: `/opt/cursor/artifacts/05b-after-accept-drafts.png`
- Clear confirmation: `/opt/cursor/artifacts/06-clear-selected-confirm.png`
- After clear: `/opt/cursor/artifacts/07-after-clear.png`
- After Ctrl+Z: `/opt/cursor/artifacts/08-after-undo.png`
- After reopen, badges NG and toolbar 「AI 預標」: `/opt/cursor/artifacts/11-badges-after-reload-ng.png`
- Before accept, 001 「未標注」: `/opt/cursor/artifacts/13-draft-before-accept.png`
- After accept, 001 immediately 「NG」: `/opt/cursor/artifacts/14-badge-ng-after-accept.png`
- Recording: `/opt/cursor/artifacts/thumbnail-multiselect-clear-and-badge-refresh.mp4`

## Limitations

- This VM display is 1024×768. GUI checks used a maximized window. 1920×1080, 1600×900, and 120% scaling were covered by WPF layout tests, not by operating the app at those physical resolutions.
- The UI text is Traditional Chinese. The project has no English or Japanese UI resources, so the toolbar stays 「AI 預標」.
- Import succeeded for 3 sample images; multi-select GUI checks used those 3 images.
- Native C++ was not changed.
