# SaruCodex

既存の Windows 版 Codex の保存チャットと、Codexが保持するChatGPT Webの一覧キャッシュを検索し、元のチャットへ移動するための外付けWindowsアプリです。日本語 UI、C# / .NET 10 / WPF で実装しています。

最新版は **[v0.1.6](https://github.com/sarulab-ou/SaruCodex/releases/tag/v0.1.6)** です。ChatGPTから取得した行のプロジェクト欄を「ChatGPT Web」に変更しました。v0.1.4以降の「ヘルプ(H) → 更新を確認」からZIP方式で更新できます。

**初版は保存履歴の閲覧・検索・元チャットへの移動に集中します。** 実行状態の取得・表示は行わず、利用できない絞り込みや未対応の常時表示も出しません。連携調査の結果と制約は [Codex 連携方式](docs/codex-integration.md) を参照してください。

会話・作業実行・外部接続・認証・承認は既存 Codex が担当します。SaruCodex は新しい app-server を起動せず、既存 Codex の設定や保存履歴を書き換えません。メッセージ送信、作業開始、承認、削除、アーカイブ変更、名前変更の操作はありません。

## インストール・起動

[Windows x64 インストーラーをダウンロード](https://github.com/sarulab-ou/SaruCodex/releases/download/v0.1.6/SaruCodex_0.1.6_x64-setup.exe) · [ZIP版](https://github.com/sarulab-ou/SaruCodex/releases/download/v0.1.6/SaruCodex_0.1.6_win-x64.zip) · [SHA256SUMS.txt](https://github.com/sarulab-ou/SaruCodex/releases/download/v0.1.6/SHA256SUMS.txt) · [リリース一覧](https://github.com/sarulab-ou/SaruCodex/releases)

ダウンロードした `SaruCodex_0.1.6_x64-setup.exe` を使用します。ローカルでビルドする場合はソースのバージョンに対応する `SaruCodex_<version>_x64-setup.exe` が `artifacts/installer/` に生成されます。

1. インストーラーを実行します。既定では現在のユーザーの `%LOCALAPPDATA%\Programs\SaruCodex` にインストールされ、管理者権限は不要です。
2. スタートメニューの **SaruCodex** から開きます。デスクトップのショートカットはインストール完了画面で任意に作成できます。
3. 初回は保存履歴を読み込みます。必要なら「履歴フォルダ…」から別の保存先を選びます。

既存版を上書きする場合は、トレイの「SaruCodexを終了」で終了してから実行してください。インストーラーは実行中のアプリを強制終了しません。Windows の「インストールされているアプリ」からアンインストールできます。アンインストール後も SaruCodex の設定は保持し、既存 Codex の保存データや URL 関連付けには触れません。

### インストールせず起動

ZIP版をフォルダーへ展開し、`SaruCodex.exe` をダブルクリックします。ローカルでビルドした場合は `artifacts/win-x64/SaruCodex.exe` を使用します。PowerShell からは、リポジトリで次を実行できます。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\run.ps1
```

対象は Windows 10 / 11 の x64 です。成果物は .NET ランタイムを含み、起動先に .NET SDK をインストールする必要はありません。コピーする場合は **`artifacts/win-x64` フォルダー全体**を保持してください。SQLite は Windows 標準の `winsqlite3.dll` を利用します。インストーラーとアプリは署名なしです。上記の `ExecutionPolicy Bypass` はこの PowerShell プロセスだけに適用され、Windows の実行ポリシーを変更しません。

## ヘルプから更新

**ヘルプ → 更新を確認**から GitHub の公開済みバージョンを確認できます。現在より新しい正式版 `vX.Y.Z` が対象で、ドラフトとプレリリースは対象外です。まだ公開版がない場合や接続できない場合は、その状況を表示します。

上部は「ファイル(F)」「表示(V)」「ヘルプ(H)」の通常のメニューバーです。「ヘルプ(H) → 更新を確認」はアプリのアップデートを指し、チャット一覧の再取得は「表示(V) → 一覧を再読み込み」またはF5で行います。

インストール済みの版と公開版が同じ場合は、新しい更新はないことを表示します。

v0.1.4以降は **更新ZIPをダウンロード → 検証 → SaruCodexを終了 → バイナリを差し替え → 再起動**します。セットアップ画面は開きません。取得元・サイズ・GitHub の SHA-256 digest・`SHA256SUMS.txt` を照合し、ZIPのパス・内容も検証してから差し替えます。更新を実行するかは利用者が選び、自動確認・無断更新は行いません。

差し替え中は元の配布ファイルをバックアップし、失敗時は復元します。ユーザー設定・固定チャット・履歴保存先、および既存Codexのファイルや実行中チャットには触れません。管理者権限が必要な保存先やファイルが使用中の場合は更新を中止します。初回インストールには引き続きNSISインストーラーを利用できます。

更新後はウィンドウの初期化通知を確認します。新しいプロセスが動作しているのに通知が届かない場合は、強制終了や動作中ファイルの復元を行わず、復旧用バックアップを保持します。ZIP・展開物・バックアップ・結果は `%LOCALAPPDATA%\SaruCodex\updates\<更新ごとのID>` に残します。現版では自動清掃や電源断後の自動復旧は行いません。

**v0.1.3以前のアプリにはZIP更新機能がないため、そこから新方式へ移る際は一度だけ新しい配布版へ切り替える必要があります。** 新しい版のフォルダー全体を配置するか、初回用インストーラーを使用してください。以後のヘルプからの更新はバイナリの差し替えです。公開リリースを使ったダウンロードから再起動までの実機検証範囲は [検証記録](docs/validation.md) を参照してください。

## ビルドとテスト

Windows 側に .NET 10 SDK が必要です。実装に追加の NuGet パッケージは使用していません。初回の発行では、SDK にランタイムパックがなければ復元のためネットワーク接続が必要です。

リポジトリの PowerShell で実行します。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\build.ps1
```

このスクリプトは UTF-8 / 非対話設定を行い、Release ビルド、テスト、Windows x64 用のアプリと更新ヘルパーの自己完結型発行、更新ZIP作成を順に実施します。ビルドまたはテストに失敗した場合は発行を中止します。アプリは `artifacts/win-x64/`、更新ZIPは `artifacts/installer/` に出力され、Git の対象外です。

インストーラーも作る場合は Windows 版 [NSIS 3 Unicode](https://nsis.sourceforge.io/Download) が必要です。インストール済みの NSIS、`NSIS_HOME`、`PATH`、または `artifacts/tools/nsis-*/makensis.exe` を検出します。公式ポータブル ZIP を `artifacts/tools/` に展開すれば、コンパイラーを Windows にインストールする必要はありません。

```powershell
# ビルド・テスト・発行・インストーラー作成をまとめて実行
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\build.ps1 -Installer

# 常駐中の成果物を上書きせず、別フォルダーへビルドする場合
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\build.ps1 -Installer -PublishDirectory artifacts/review/win-x64

# 発行済み成果物からインストーラーだけ作成
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\package-installer.ps1
```

コンパイラーの場所は `-NsisCompiler "C:\path\to\makensis.exe"` でも指定できます。`-Installer` の出力は `artifacts/installer/SaruCodex_<version>_x64-setup.exe`、`SaruCodex_<version>_win-x64.zip` と両方を記載した `SHA256SUMS.txt` です。更新ZIPには配布ファイルごとのサイズとハッシュを持つ `SaruCodex.update.json` を同梱します。ビルドスクリプトはローカル作成のみで、GitHub へのアップロードはしません。新しいヘルプの更新機能は、同じ正式版リリースにZIPとチェックサム、GitHub asset digestが揃っていることを要求します。旧版向けに初回用インストーラーも併せて配布します。

テストだけを実行する場合:

```powershell
$env:PYTHONUTF8 = '1'
$env:PYTHONIOENCODING = 'utf-8'
$env:CI = 'true'
dotnet run --project .\tests\SaruCodex.Tests\SaruCodex.Tests.csproj --configuration Release
dotnet run --project .\tests\SaruCodex.App.Tests\SaruCodex.App.Tests.csproj --configuration Release
```

テストは実際の Codex の履歴を書き換えず、一時フォルダー内の模擬 DB と模擬パイプを使います。Git / GitHub CLI 操作には WSL を使用してください。このビルドスクリプトは commit、push、GitHub Release 公開を行いません。

## 一覧と検索

- 標準の列順は **星 / プロジェクト / タイトル / 取得元 / 作業フォルダ / 更新日時** です。行の高さは36で、説明・種類の列はありません。星以外の列幅調整、列並べ替え、列のソート、ウィンドウサイズ変更ができます。
- **☆をクリックすると上に固定、★をクリックすると解除**します。固定した行は常に先頭に並び、固定した行同士・それ以外の行同士では選択した並び順を使います。固定は即時保存され、再起動後も保たれます。最近100件に含まれない固定チャットも読み込みます。検索・アーカイブ・補助エージェント・最近更新の条件は固定した行にも適用されます。削除済みなど保存DBに見つからないIDは表示しません。
- 初期表示は固定した行を先に置き、それぞれ更新日時の新しい順で、見出しに降順マークが付きます。見出しをクリックして選んだ並び順は、自動・手動更新と次ページの追加取得後も保たれます。ソート対象は読み込み済みの行で、追加取得は引き続き更新日時順です。アプリを起動し直すと更新日時の降順に戻ります。
- タイトルは保存されている `name` をそのまま表示し、空の場合のみ `title` を使用します。実在する 4 チャットについて、この `name` が Codex 内部一覧のタイトルと一致しました。
- 説明は選択時の詳細に表示します。保存 DB の `preview` を使用し、入力文を含む場合があるため表示は 180 字までに省略します。会話全履歴・rollout 本文は読み込みません。新しい AI 契約や API キーは不要です。
- 検索対象はタイトル、説明、作業フォルダーです。検索は読み込んだ最近の行だけでなく、DB 内の条件に該当する履歴を対象にします。
- 1 ページは取得元ごとに100件です。「次のページを取得」でそれぞれの続きを取得し、取得元・アカウント区分・IDで重複を除きます。表示件数・読み込んだ件数は **全チャット件数ではありません**。
- 「すべて（未アーカイブ）」「最近更新（7日以内）」「アーカイブ」で絞り込めます。補助エージェントは初期状態では非表示で、チェックを入れると表示されます。
- Codex行の「プロジェクト」は保存 DB の `projects` と `project_roots` を読み取り専用で照合します。Windows パスの区切り・大文字小文字・末尾区切り・拡張パス表記を正規化し、作業フォルダーが一意に完全一致する場合だけ保存名を表示します。子フォルダーは一致とせず、未一致・複数候補・未対応形式は「未取得」です。**現在の所属を保証する情報ではありません。** 見出しと各セルのツールチップに明示します。作業フォルダーとは別の列です。
- 実行状態の列や未対応バナーは表示しません。「実行中」「対応待ち・承認待ち」の絞り込みもありません。Codex側のピン留め、未読、実行状態をDBから推測しません。SaruCodexでの星による固定はCodexのピン留めとは独立しています。

一覧の自動更新は任意で 60 秒間隔に設定できます。同じ検索条件での更新では、すでに読み込んだ範囲を保って取り直します。ウィンドウの最下部に履歴の最終取得時刻と保存元を表示し、失敗した場合だけ上部にエラーと前回の履歴であることを示します。通常起動・更新時に内部ライブ経路への接続確認は行いません。

### ChatGPT Webのチャット

起動時、F5、60秒ごとの自動更新で、Codexの保存先にある `sqlite/codex.db` のChatGPT一覧キャッシュを読み取り専用で取得します。新たなログイン・APIキー・ブラウザー拡張は不要です。既存Codexがこのキャッシュを更新できる状態である必要があります。SaruCodexからChatGPTクラウドへの通信は行いません。

- 「Codex + ChatGPT」「Codexのみ」「ChatGPTのみ」で表示を絞れます。タイトル・更新日時を保持し、同じ日時順と星による固定を利用できます。
- ChatGPTの対象は、調査したCodex版では **最近約30日に更新された未アーカイブ会話**です。全過去履歴・アーカイブ・一時チャットの同期ではありません。Codexが同期していない間は、保存された日時が現在から30日以内とは限りません。キャッシュから消えた行は次回成功した更新で一覧から除きますが、削除されたのか、古くなって対象外になったのかは推測しません。
- アカウント別キャッシュが1件なら自動選択します。複数ある場合は「ChatGPTキャッシュ」で表示対象を選びます。識別用のラベルはログイン名ではなく、複数範囲を勝手に混ぜません。保存した選択先が消えても別アカウントへ自動切替しません。
- ChatGPTの行はダブルクリック・Enter・「ChatGPTで開く」で既定ブラウザーの元チャットへ移動します。右クリックのURLコピーも `https://chatgpt.com/c/<thread-id>` になります。リンク先では該当アカウントへのログインが必要です。
- 作業フォルダーは「—」、プロジェクト欄は「ChatGPT Web」と表示します。これは取得元の表示で、ChatGPT内の個別プロジェクト名ではありません。キャッシュ内のプロジェクトIDから名前や現在の所属を推測しません。会話本文・最終メッセージ・実行状態は取得しません。
- 下部の時刻は **ローカルキャッシュを読み取った時刻**です。クラウドと最新同期済みであることは保証しません。取得元ごとに失敗を分離し、前回の行を残す場合は取得元に「前回」と表示します。

キャッシュが存在しない場合や形式が変わった場合もCodexの履歴は引き続き利用できます。条件と調査根拠は [ChatGPT同期調査](docs/chatgpt-sync-research.md) を参照してください。

## キーボードとトレイ

| 操作 | 動作 |
| --- | --- |
| `Ctrl + F` / `Ctrl + L` | 検索欄へ移動して全選択 |
| 検索欄で `↓` / `Enter` | 先頭の結果を選択 / 開く |
| `F5` / 表示 → 一覧を再読み込み | 保存履歴を再取得 |
| 行を選択して `Enter` | 取得元に応じてCodexまたはChatGPTで開く |
| 星ボタンを選択して `Space` / `Enter` | 上部固定・解除（元チャットは開かない） |
| 行をダブルクリック / 「Codexで開く」「ChatGPTで開く」 | 取得元の元チャットを開く |
| 行を右クリック → 「URLをコピー」 | その行のCodex URLまたはChatGPT URLをクリップボードへコピー |
| 表示 → トレイへ格納 / ウィンドウの最小化 | ウィンドウをトレイへ格納 |
| トレイをクリック / 右クリックから「一覧を表示」 | ウィンドウを復帰 |
| `Ctrl + Alt + C` | 有効化した場合のみ一覧を最前面に最大化して表示し、検索欄へ移動 |
| 二重起動 | 既存の SaruCodex ウィンドウを復帰 |
| ウィンドウの `×` / `Esc` | トレイへ格納して常駐を続ける |
| ファイル → 終了 / トレイの「SaruCodexを終了」 | SaruCodex を終了 |

グローバルショートカットは初期状態では無効です。下部の「Ctrl + Alt + C で最前面・最大化」で有効化できます。他アプリが使用中の場合は登録できない理由を表示します。Ctrl+Alt+Cは隠れた状態・最小化した状態からも最大化して前面へ戻し、検索欄へ移動して文字列を選択します。常に最前面へ固定する設定ではありません。トレイや二重起動による復帰では既存のサイズを保ちます。SaruCodex の終了は、Codex やそこで実行中のチャットを終了しません。

「Windowsサインイン時に常駐」は任意で有効化できます。有効にすると現在のユーザーの Windows 自動起動に SaruCodex だけを登録し、ログイン時はトレイで待機します。初期状態は無効です。`SaruCodex.exe --background` でもトレイへ格納して起動できます。

元チャットへの移動は、取得済み ID から `codex://threads/<thread-id>` を作成し、Windows の URL 起動処理へ渡します。コマンド文字列は実行しません。Codex の URL ハンドラーが利用できない場合は、Codex のインストール・起動を確認する案内を表示します。

行の右クリックメニューの「URLをコピー」は、以前の選択行ではなく、右クリックした行のURLをコピーします。行にフォーカスがある場合は `Shift + F10` / メニューキーでも利用できます。コピー操作ではCodexを起動せず、クリップボードを使用できない場合は再試行の案内を表示します。

## 設定とデータ

初期の保存履歴フォルダーは `%USERPROFILE%\.codex` です。別の場所を使う場合は「履歴フォルダ…」で指定します。`state_*.sqlite` を毎回検出し、バージョン番号を固定せずスキーマを確認します。新しい形式が未対応で旧 DB を参照した場合は、その旨を取得元情報に表示します。

SaruCodex の設定は `%LOCALAPPDATA%\SaruCodex\settings.json` に保存します。履歴フォルダー、ウィンドウサイズ、列幅、自動更新、ショートカットなどが対象です。列幅は列の識別子ごとに保存し、旧設定からは残る列の幅だけを移行します。削除した説明・種類の幅は新しいプロジェクト列へ引き継ぎません。チャット本文や認証情報を永続保存・診断出力しません。`CODEX_THREAD_ID`、`CODEX_TURN_ID`、`CODEX_APP_TOOLS_PIPE_PATH` など、会話実行環境の情報を使わず動作します。インターネット向けの待受ポートを作りません。

星による固定も同じ設定ファイルに保存します。既存のCodex固定は `PinnedThreadIds` をそのまま保持し、ChatGPT固定は取得元・アカウント区分を含む `PinnedChatGptKeys` に分けます。選択したキャッシュ区分も保存します。既存Codexの設定・DB・ピン留めは変更しません。設定を保存できない場合は固定操作を取り消して理由を表示します。

## 制約と検証記録

- ライブの実行状態取得は未対応です。`idle` や `notLoaded` を業務完了とは扱いません。
- app-tools の名前付きパイプと保存 DB は内部実装に依存し、将来の Codex 更新で使えなくなる可能性があります。形式変更は取得不能として表示します。
- 既存 Codex の終了、再起動、更新、実行中チャットの中断を伴う検証は実施していません。
- 実装・模擬試験・実機確認の違いと結果は [検証記録](docs/validation.md) に記載します。

主な構成:

```text
src/SaruCodex.App/      WPF UI、トレイ、単一起動、Windows URL 起動、設定
src/SaruCodex.Core/     モデル、状態の鮮度管理、交換可能な取得インターフェース
src/SaruCodex.Core/History/  読み取り専用 SQLite 履歴取得
src/SaruCodex.Core/Live/     診断用の内部パイプ接続確認（通常UIでは未使用）
src/SaruCodex.Core/Updates/ ZIP検証・配布ファイル差し替え・復元
src/SaruCodex.Updater/      自アプリの正常終了を待つ独立更新ヘルパー
tests/SaruCodex.Tests/  外部テストフレームワーク不要の検証プログラム
tests/SaruCodex.App.Tests/  WPFのソート・列表示・幅設定の検証
scripts/               ビルド・起動
installer/             現在のユーザー用の NSIS セットアップ定義
docs/                  連携方式と検証記録
```

README・ユーザー別インストール・手動更新の流れは [SaruMD](https://github.com/sarulab-ou/SaruMD)、×/Escでの格納と検索欄へ戻る常駐操作は [SaruTask](https://github.com/sarulab-ou/saruTask) を参考にしています。アイコンの色は指定の RGB(0, 0, 127) です。原本・再生成方法は [assets/README.md](assets/README.md) に記録しています。
