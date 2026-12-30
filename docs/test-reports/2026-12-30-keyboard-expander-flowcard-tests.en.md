# 2026-12-30 On-Screen Keyboard, Dark Expander, and Flow-Card Interaction Tests

[繁體中文](2026-12-30-keyboard-expander-flowcard-tests.md) · **English** · [日本語](2026-12-30-keyboard-expander-flowcard-tests.ja.md)

[Back to test report index](README.en.md)

**Conclusion:** All 28 Windows tests for the on-screen keyboard and dark expanders passed. All 18 new headless flow-card tests passed. The 9 new flow-card WPF control tests compiled and were queued to run locally after the CPU stress test; this report contains no execution result for them.

Test date: 2026-12-30 (UTC+8). The times listed below are commit times, not test execution times.

## On-Screen Keyboard and Dark Expanders

| Commit | Commit time (UTC+8) | Details |
| --- | --- | --- |
| `e831036` | 2026-12-30 17:02 | Feature changes and fixes. |
| `9f00d13` | 2026-12-30 17:06 | Test fix: specified the dark style to fix the offline ComboBox and Expander WPF unit tests. Before this fix, the newly added WPF control test had errored because the offline `ComboBox.Template` was `null`. |

| Item | Scope |
| --- | --- |
| Dark expanders | Global dark `Expander` style added to `DarkTheme.xaml`. |
| Backspace | Zhuyin, English, symbol, and numeric layouts use a vector left-delete icon; the Zhuyin, English, and symbol layouts place Backspace at the far right of the first row. |
| Zhuyin candidate selection | Added `選字 ↓`, `1–9`, and `◀ / ▶` paging. |
| Suppress unwanted keyboard popups | The brush-size `ComboBox` and non-editable or read-only `ComboBox` and `TextBox` controls no longer open the on-screen keyboard automatically. |
| Application shutdown | Closing `MainWindow` also closes the hidden keyboard window to prevent a lingering background process. |

Verified commit: `9f00d13`. Environment: physical Windows 10 computer `DESKTOP-VBD690S`.

```powershell
dotnet test tests/VzAiStudio.Tests/VzAiStudio.Tests.csproj -c Debug --no-restore --filter OnScreenKeyboardEditing
```

Result: **28/28 passed, 0 failed, 0 skipped**, in **534 ms**; build had 0 errors.

## Flow-Card Single-Click Dragging and Double-Click Switching

Tested commit: `42ef52f`, committed 2026-12-30 at 17:28 (UTC+8).

| Item | Expected behavior |
| --- | --- |
| Single click and drag | A single click selects the card. Moving more than 3 canvas units drags it; the drag is undoable and does not switch the embedded workspace. |
| Double click | Switches the embedded workspace. Paired cards can open the left or right side individually and move together when dragged. |
| Card action icons | A single click still triggers the action icons on a card. |

| Test | Result |
| --- | --- |
| New headless flow-card unit tests | **18/18 passed** |
| Combined flow and keyboard headless tests | **51/51 passed** |
| App and `VzAiStudio.Tests` builds | 0 errors |
| 9 new WPF control tests, `FlowCardInteractionWpfTests` | **Pending**: compiled and queued to run on Windows `DESKTOP-VBD690S` after the CPU stress test finishes. |

In the later cloud UI test that evening, double-clicking a flow card correctly opened the embedded workspace. That test also found that dragging the on-screen keyboard in English mode switched it back to Chinese/Zhuyin. See the cloud Windows UI test report.

[Cloud Windows UI test](2026-12-30-cloud-windows-ui-test.en.md)
