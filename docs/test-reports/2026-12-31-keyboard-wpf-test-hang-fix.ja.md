# 2026-12-31 スクリーンキーボード WPF テストのハング修正

[繁體中文](2026-12-31-keyboard-wpf-test-hang-fix.md) · [English](2026-12-31-keyboard-wpf-test-hang-fix.en.md) · [日本語](2026-12-31-keyboard-wpf-test-hang-fix.ja.md)

[テスト報告一覧に戻る](README.ja.md)

- 日時：2026-12-31 10:48–10:53（台北時間 UTC+8）
- ベース：`origin/main` `677e0c2`
- ブランチ：`test/fix-keyboard-wpf-hang`
- テスト対象の修正コミット：`5df13e0`
- Windows での検証：**未実施**

## 発生した問題

Windows 10 PC `DESKTOP-VBD690S` で `tests/VzAiStudio.Tests` を実行したところ、最初の 21 件は成功しました。最後に成功したのは `VzAiStudio.Tests.OnScreenKeyboardModeWpfTests.DraggingAndRefocusingSameInput_PreservesModeAndShift(mode: ChineseZhuyin, detached: True)`（826 ms）です。同じ Theory の 2 番目のケースは完了せず、3 分間の無動作後に blame-hang がダンプを収集しました。今回の分析時にはダンプが残っていなかったため、以下の原因はテストと製品のコード、および WPF `.NET 10` のソースコードから判断しました。

## 根本原因

1. キーボードモードテストの最初のケースは、新しい STA スレッドで `Application` を作成しました。終了時に自身のウィンドウを閉じ、一時ディレクトリーを削除しましたが、`Application` と `Dispatcher` を終了しないままスレッドが終了していました。
2. `Application.Current` はそのアプリケーションを参照し続けていました。後続のケースは `HasShutdownStarted`／`HasShutdownFinished` だけを確認し、スレッドが生存しているかを確認せず、タイムアウトのない `existing.Invoke(Execute)` を呼び出していました。そのため、もうメッセージを処理しない Dispatcher を無期限に待ち続けました。従来の 60 秒のタイムアウトは、スレッドを作成したケースにしか適用されませんでした。
3. 同じプロジェクトの他の WPF テスト（`FlowCardInteractionWpfTests` を含む）もそれぞれ STA スレッドを作成し、多くは終了時に Dispatcher を停止していましたが、同じ `Application` は残っていました。このため、実行順序によってテストクラス同士が影響し合いました。これらのテストの多くは、時間制限のない `Join()` を使用していました。
4. 製品の `OnScreenKeyboardService` はアプリ起動時にメイン UI スレッドで開始されます。テストではケースごとにキーボードサービスを作成します。今回のハングを引き起こす製品コードの問題は見つからなかったため、製品コードとネイティブ C++ は変更していません。

## 修正内容

- `tests/VzAiStudio.Tests/TestSupport/WpfTestHost.cs` を追加しました。WPF では AppDomain ごとに `Application` を一度しか作成できず、終了後に再作成することもできません。そのため、ケースごとに新しい STA スレッドを作るのではなく、`Dispatcher.Run()` を継続実行する 1 本のバックグラウンド STA スレッドですべての WPF テストを順番に実行します。実際のアプリが単一の UI スレッドを使う点とも一致します。
- 各ケースの成功・失敗にかかわらず、終了後にマウスキャプチャを解除し、フォーカスをクリアし、残ったウィンドウを閉じ、遅延メッセージを処理して、アプリケーションのリソースとプロパティをリセットします。テストプロセスの終了時には Application と Dispatcher を終了します。
- 各ケースは待機、実行、後片付けを合わせて最大 60 秒です。タイムアウト時は、テスト名と停止していた段階を含む `TimeoutException` がスローされます。その後、共有テスト環境は無効になり、後続の WPF テストは理由を示して直ちに失敗するため、待機の継続や相互干渉を防ぎます。メッセージポンプ自体にも 15 秒の上限があります。
- 同じプロジェクトの他の WPF テストもすべてこの仕組みに移行し、元のテスト内容とアサーションは維持しました。`ImageLoaderCrossThreadTests` は異なる 2 つのスレッドを必要とするため、独立した STA スレッドを維持し、バックグラウンドスレッドにして 60 秒のタイムアウトを追加しました。
- 成功したケースと失敗したケースの後片付けを確認する `WpfTestHostTests.ConsecutiveCases_CleanUpWindowsAndResources_EvenAfterFailure` を追加しました。

## Linux でのビルドとテスト

環境：Linux、.NET SDK 10.0.405。`EnableWindowsTargeting=true` はコマンドラインでのみ指定し、ターゲットフレームワークは変更していません。Linux では一時的な `powershell` の代替コマンドを使い、Windows ネイティブ DLL をコピーするビルド後の処理を省略しました。ビルドファイルは変更していません。

```bash
dotnet build tests/VzAiStudio.Tests/VzAiStudio.Tests.csproj -c Debug -p:EnableWindowsTargeting=true
dotnet test tests/VzAiStudio.CoreHostTests/VzAiStudio.CoreHostTests.csproj -c Debug -p:EnableWindowsTargeting=true --no-build
dotnet test tests/VzAiStudio.HeadlessTests/VzAiStudio.HeadlessTests.csproj -c Debug -p:EnableWindowsTargeting=true --no-build
```

| ビルド | エラー | 警告 |
| --- | --- | --- |
| `VzAiStudio.Tests` | 0 | 0（増分ビルド。初回ビルドでは既存プロジェクトのプラットフォーム警告が 17 件） |
| `VzAiStudio.CoreHostTests` | 0 | 0 |
| `VzAiStudio.HeadlessTests` | 0 | 0 |

| テスト | 結果 |
| --- | --- |
| `VzAiStudio.CoreHostTests` | 39 件成功、0 件失敗、0 件スキップ |
| `VzAiStudio.HeadlessTests` | 79 件成功、11 件失敗、1 件スキップ（計 91 件） |

ベースラインと一致しました。11 件の失敗はすべて、Linux に LibTorch を含む `VzAiStudio.Native` がないことが原因です。内訳は `WorkstationSdkParityTests` 6 件、`LatencySizeAndCompareTests` 4 件、`MultiModelStressTests` 1 件です。スキップされた 1 件は CUDA テストです。

## Windows での検証（未実施）

Linux では WPF を実行できないため、修正後の WPF テストはまだ Windows で実行していません。デスクトップを使用していない時間帯、またはクラウドの Windows 環境で実行してください。

```powershell
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Debug --filter "FullyQualifiedName~OnScreenKeyboardModeWpfTests|FullyQualifiedName~OnScreenKeyboardEditingWpfTests|FullyQualifiedName~FlowCardInteractionWpfTests|FullyQualifiedName~ImageSourceMemoryTrainTests.GrayColorGuard_DefaultCancel_AndConfirmDialog|FullyQualifiedName~SegmentationToolbarSplitterTests|FullyQualifiedName~UiVendorStringScanTests|FullyQualifiedName~SegmentationGalleryReloadTests|FullyQualifiedName~FlowTemplateUiTests|FullyQualifiedName~P0ProjectSwitchAndWindowRegressionTests|FullyQualifiedName~ProductVersionTests.AboutDialog_ShowsAssemblyVersion|FullyQualifiedName~PersistentFlowEmbeddedWorkspaceTests|FullyQualifiedName~ImageLoaderCrossThreadTests|FullyQualifiedName~WpfTestHostTests" --logger "console;verbosity=normal" --blame-hang --blame-hang-timeout 3m
```
