# ChatGPT Web履歴の自動同期調査

確認日: 2026-12-07（日本時間）。対象は、既存Codexを使い続けながら、独立したWindowsアプリのSaruCodexへChatGPTのチャット一覧を追加する方法です。調査時のSaruCodexはv0.1.2です。アプリへの実装・インストール変更は行っていません。

**実装追補:** その後のユーザー指示により、v0.1.4でこのキャッシュの定期取得を実装しました。[現在の連携実装](codex-integration.md#chatgptキャッシュの実装)と[利用方法](../README.md#chatgpt-webのチャット)を参照してください。以下は実装前の調査結果と制約の記録です。

## 結論

**現在のPCでは、既存Codexが同期したChatGPTのローカル一覧キャッシュを読み取る経路が成立しました。** 第一候補は、このキャッシュをSaruCodexから定期的に読み取り、Codexの保存履歴と統合する方式です。SaruCodexがChatGPTへ直接ログインしたり、認証情報を転用したりする必要はありません。

一方、これは「既存Codexが取得した最近の一覧」の取り込みです。**SaruCodex単体でChatGPTクラウドの全履歴を、既存Codexの起動・同期状態に依存せず完全同期できたわけではありません。** 継続的な更新追従と、削除・アーカイブ・アカウント切替の反映は未検証です。

前回まで調査していた `state_*.sqlite` とapp-toolsパイプとは別に、`<Codexホーム>/sqlite/codex.db` の `local_thread_catalog` が見つかりました。以下は内部実装の観測であり、安定した外部APIの保証ではありません。

## 実機で確認したローカルキャッシュ

外部Nodeプロセスで `CODEX_*` 環境変数をすべて除去し、SQLiteを `readOnly: true` と `PRAGMA query_only=ON` で開きました。ネットワーク・IPC・認証情報・会話本文の読み取りは使用していません。診断出力はスキーマ・件数・日時などの集計だけです。

2026-12-07 14:57 JSTの観測:

| 項目 | 結果 |
| --- | --- |
| ChatGPT由来の行 | 159件。全履歴件数とは扱わない |
| ID・タイトル・更新日時 | 全159件に存在。IDはUUID形状 |
| プロジェクトID | 152件に存在。プロジェクト名の取得は未検証 |
| 更新日時の範囲 | 2026-11-07 20:13〜2026-12-07 14:37 JST |
| 更新が30日より古い行 | 0件 |
| `missing_candidate` | 159件とも0 |
| ChatGPTのhost区分 | 1件。アカウント・ユーザーを区分する形式の識別子を使用 |
| `initial_build_complete` | 1。全Web履歴の取得完了とは解釈しない |
| `history_coverage` | ChatGPTに対応する行は0件。全件到達の根拠なし |
| 明示的なアーカイブ・削除列 | 一覧テーブルには見つからない |
| 通常独立起動の条件 | `codexEnvironmentPresent:false`、`queryOnly:true` |

読み取る対象は `local_thread_catalog` と `local_thread_catalog_hosts` です。最低限 `host_kind='chatgpt'`、`source_kind='chatgpt'` の対応を検査し、`host_id` と `thread_id` を区別します。`display_title`、`source_updated_at`、`project_id` が一覧の候補です。`source_updated_at` はUnix秒（小数あり）です。

`local_thread_catalog_sync_state` の `watermark_updated_at` はソース上の更新日時の境界であり、SaruCodexがクラウドへ照会した時刻ではありません。今回の `last_full_reconciled_at` は2026-11-02の値でした。DBを今読めたことやファイル更新時刻だけで「ChatGPTと最新同期済み」と表示してはいけません。

同梱実装のChatGPT catalog sourceでは、既存Codex自身が認証済みの一覧取得を行っていました。ChatGPT向けに `maxHistoryAgeMs:2592e6`（30日）、失敗時の待機に `failureBackoffMs:3e5`（5分）の設定がありました。更新日時が30日より古い範囲で走査を止め、起動時と1時間ごとに古いキャッシュを除く実装です。120秒は背景でのページ取得間隔であり、全体が必ず2分ごとに最新になるという保証ではありません。アーカイブ・一時チャット・日時が無効な項目は一覧候補から除かれる処理がありました。

静的な処理の追跡では、既存CodexのChatGPT表示側の開始・アカウント変更時にsourceを有効化して同期を要求し、終了時には無効化する構造でした。既存Codexが受けたWebSocketの更新通知は再取得、削除・アーカイブ通知は削除／再確認につながります。これはソース上の確認であり、通知が届かない条件を含む実機の反映時間保証ではありません。成功後30秒の値も再要求の抑制値であって、固定同期周期ではありません。

調査時のWindows packageは `26.1111.9664.0`、`app.asar` 内packageは `26.1111.71704`。同梱ソースは `.vite/build/early-bootstrap-781-be00fa72e47df91a.js` で、account/user区分は行1239付近、catalogの設定と同期管理は行1485付近、ChatGPT sourceの取得処理は行1529付近です。表示側の開始処理は `webview/assets/async/195836.c6296fd869.js`、更新通知は `webview/assets/async/907538.0c31293919.js` の関連箇所を確認しました。minifyされた内部ファイルのため、今後の版ではパス・行・形式とも変わり得ます。非公開HTTP経路をSaruCodexから直接呼び出す設計には使用しません。

## 経路の比較

| 経路 | 確認できた範囲 | 判断 |
| --- | --- | --- |
| **既存Codexのローカルcatalog** | 独立プロセスでChatGPT由来159件のメタデータを読み取り成功 | **第一候補**。最近の未アーカイブ一覧。鮮度・網羅性は既存Codex側に依存 |
| Codex内部の `list_threads(source:chatgpt)` | この会話の正規ツールから1件取得成功、次ページcursorあり | 独立SaruCodex用callerの発行・登録は未確認。会話IDの流用で代用しない |
| Sign in with ChatGPT | identity scopesとResponses API scopesは会話へのアクセスを与えないと明記 | ログイン機能だけでは履歴同期できない。[公式Quickstart](https://developers.openai.com/siwc/quickstart#understand-scopes) |
| 通常のConversations API | Responses APIの会話状態を保存する用途 | ChatGPT Webの既存履歴APIとしては確認できない。[Conversation state](https://developers.openai.com/api/docs/guides/conversation-state) |
| Chrome／Edge拡張のDOM観測 | 実ブラウザーの表示済みリンク・タイトルを読み取り可能 | 次善の技術候補。見えていない履歴・更新時刻は保証できない |
| ブラウザーのHistory DB | Chrome主プロファイルとEdgeは`SQLITE_BUSY`。別プロファイルは対象0件 | 今回は実チャット取得未成立。訪問済みページに限られる |
| WebView2 | アプリ専用のブラウザーデータ領域を持つ | 別のログイン・セッション管理が必要。DOM方式の網羅性問題も残る。[Microsoft資料](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/user-data-folder) |
| Enterprise／Edu Compliance | 組織workspaceの監査ログを継続収集する正式経路 | 権限と用途が異なる。個人用一覧の標準経路には採用しない |
| 公式エクスポート | 会話JSONを含むZIPを利用者が取得できる | 初期履歴の補完候補。クラウドからの継続差分同期ではない。[公式案内](https://help.openai.com/en/articles/7260999-exporting-your-chatgpt-history-and-data) |

ComplianceはEnterprise／Edu workspaceが対象で、会話メッセージへの権限はworkspace Ownerが付与する必要があります。公式の用途は監査・法務・ガバナンス等であり、個人用の生産性ダッシュボード向けではありません。対象契約・管理者権限・利用目的を確認せず、個人履歴取得の代替キーとして使えません。[Compliance Platform](https://help.openai.com/en/articles/9261474-openai-compliance-platform-for-enterprise-and-edu-customers)、[用途と継続収集](https://learn.chatgpt.com/docs/enterprise/compliance-api)

## ブラウザー方式の実測と制約

開いていたChatGPTのChromeタブで、チャットのリンク要素と属性だけを読み取りました。入力・送信・ページ移動・設定変更はしていません。診断用ファイルに会話本文・実タイトル・ID・URLを保存していません。

- 読み込み済みの会話リンク: 25、IDによる重複排除後: 20。
- タイトル付きリンク: 25。プロジェクト内のURL形式にも対応する必要がある。
- 検査したリンクの親要素内に `time`／`datetime` 要素: 0。
- 複数箇所に同じチャットが表示されているため、DOM順やリンク数を全チャット数と扱えない。
- 全履歴・アーカイブ・折りたたまれたプロジェクトの網羅は未確認。公式ヘルプも、検索で通常・アーカイブの会話を探す仕組みを説明している。[検索と履歴](https://help.openai.com/en/articles/10056348-finding-your-chats-projects-and-files-in-chatgpt)

拡張を作る場合の技術構成は `ChatGPTのDOM → content script → service worker → Native Messaging → SaruCodex用ローカル保存` です。ブラウザー標準のNative Messagingは標準入出力でネイティブホストと通信でき、インターネット向け待受は不要です。サイト権限を `https://chatgpt.com/*` に限定し、Cookie・トークン・ネットワーク傍受を使わない設計が可能です。ただし拡張の導入・ネイティブホスト登録・一連の同期処理は今回実施していません。[Content scripts](https://developer.chrome.com/docs/extensions/develop/concepts/content-scripts)、[Native Messaging](https://developer.chrome.com/docs/extensions/develop/concepts/native-messaging)

ブラウザーやタブが閉じている間は新しいDOMを観測できません。バックグラウンドの停止・破棄やservice worker終了も考慮する必要があります。観測時刻を会話の更新日時に置き換えず、見えなくなった行を削除済みと推測しない設計が必要です。[Worker lifecycle](https://developer.chrome.com/docs/extensions/develop/concepts/service-workers/lifecycle)、[Tabs API](https://developer.chrome.com/docs/extensions/reference/api/tabs)

また、OpenAIの個人向け利用規約には自動・プログラムによるデータ抽出を制限する条項があります。DOM・非公開APIを継続巡回する製品を常用・配布する場合の許容範囲は、この技術調査では確認できていません。「自分の会話だから自動抽出は許可される」とは断定しません。[利用規約「Using our Services」](https://openai.com/policies/terms-of-use/)

ブラウザー履歴の `lastVisitTime` も訪問時刻であり、会話更新時刻ではありません。公式history APIは閲覧履歴を対象とし、利用には広い `history` 権限が必要です。[Chrome History API](https://developer.chrome.com/docs/extensions/reference/api/history)

## SaruCodexへ追加する場合の設計

以下は実装案であり、v0.1.2にはまだ追加していません。

1. **ChatGPT catalog用の読み取り専用providerを追加する。** 既存のCodex履歴providerと分離し、DBの検出とスキーマ確認を毎回行う。UIを止めないタイムアウト、キャンセル、ページング、パラメーター化した検索を使う。
2. **30〜60秒間隔でローカル差分を確認する。** SaruCodexからクラウドへ認証・取得を行わず、既存Codexが更新した行を取り込む。間隔はSaruCodex側の設計値で、クラウド同期の保証値ではない。
3. **取得元とアカウント範囲を識別する。** 重複排除・選択・固定キーは `Source + AccountScope/Host + ThreadId` にする。現在のCodex単独ID形式の星設定を移行する。複数アカウントの古いhostを無条件に混ぜない。
4. **範囲と鮮度を表示する。** 「ChatGPTのローカル履歴」「キャッシュ確認時刻」「全件取得未確認」を区別する。新鮮さを判定できない場合はそのまま明示し、取得失敗時に最新であるように扱わない。
5. **元チャットはブラウザーで開く。** 検証済みChatGPT ID／URLを許可したHTTPSのホスト・パスへ限定し、WindowsのURL処理へ渡す。Codexの行は従来の `codex://threads/...` を保持する。
6. **未取得項目を補完しない。** ChatGPTの作業フォルダーは未適用。プロジェクトIDだけからプロジェクト名を作らない。アーカイブ・削除・実行状態はキャッシュの行数や日時から推測しない。

導入後の検証では、ユーザーが通常のChatGPT画面で新規作成・返信・改名・アーカイブした結果が、既存CodexのキャッシュとSaruCodexへいつ反映されるか測る必要があります。既存Codexの停止・再起動を伴う条件は今回行っていません。キャッシュが存在しないPC、異なるCodex版、全過去履歴、削除反映、アカウント切替は追加検証事項です。

## 再現用プローブ

[`scripts/probe-chatgpt-catalog.mjs`](../scripts/probe-chatgpt-catalog.mjs) は、`node:sqlite` 対応Nodeで動く読み取り専用診断です。引数は実際のCodexホーム下の `sqlite/codex.db` を指定します。`CODEX_*` が残っている場合は実行を拒否します。既存ファイルだけを開き、値ではなくスキーマと集計を出力します。

PowerShell 7の子プロセスだけから会話用環境変数を除く例（`ArgumentList` を使うためWindows PowerShell 5.1は対象外）:

```powershell
$env:CI = 'true'
$node = (Get-Command node -ErrorAction Stop).Source
$probe = (Resolve-Path '.\scripts\probe-chatgpt-catalog.mjs').Path
$database = Join-Path $env:USERPROFILE '.codex\sqlite\codex.db'
$start = [Diagnostics.ProcessStartInfo]::new($node)
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.ArgumentList.Add($probe)
$start.ArgumentList.Add($database)
@($start.Environment.Keys) | Where-Object { $_ -like 'CODEX_*' } |
    ForEach-Object { [void]$start.Environment.Remove($_) }
$process = [Diagnostics.Process]::Start($start)
if (-not $process.WaitForExit(15000)) { throw 'Catalog probe exceeded deadline' }
if ($process.ExitCode -ne 0) { throw 'Catalog probe failed' }
```

このコマンドはSaruCodexの機能を有効化するものではありません。ChatGPT／Codexの起動、認証、設定、保存データを変更せず、調査時点でローカルに存在する一覧メタデータを確認します。
