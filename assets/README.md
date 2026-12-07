# SaruCodex アイコン

利用者の指定により、OpenAI Blossom の形状を Sarulab 色 **RGB(0, 0, 127) / `#00007F`** にした SaruCodex のアイコンです。背景は透明です。

- `SaruCodex.svg`: 公式 SVG の path 形状を維持し、fill と余白（viewBox）を変更した作業用原本。
- `SaruCodex.png`: 256×256 の表示確認用画像。
- `SaruCodex.ico`: Windows 用。16、24、32、48、64、128、256 px を格納。
- `source/openai-blossom.svg`: 取得した公式原本。変更しない。
- `generate-icons.ps1`: 上記3ファイルを原本から再生成するスクリプト。ネットワーク通信なし。

## 原本の由来

2026-12-07 に [OpenAI Design Guidelines](https://openai.com/brand/) が案内する [公式ロゴ ZIP](https://cdn.openai.com/brand/openai-logos.zip) から、`OpenAI-logos/SVGs/OAI_OpenAI-Blossom_Black.svg` を取得しました。

原本 SVG の SHA-256: `75c1e9fffa5e8c437bec1d67197a73992bca45d166c6ff23215185dea8fae92a`

ロゴの権利は OpenAI に帰属します。この色変更版は OpenAI の公式ロゴ・承認済みロゴではなく、SaruCodex も OpenAI 公式アプリではありません。公式ガイドラインは Blossom の色変更や独自の主要ブランドへの組み込みを認めていません。利用者指定の配色であり、このリポジトリへの収録はロゴの権利や利用許諾を付与するものではありません。

## 再生成

Windows 標準の WPF 描画機能を使用。原本のハッシュを検査し、SVG の path を各サイズで描画して PNG フレームを含む ICO を生成します。塗りは `#00007F` です。

```powershell
$env:CI="true"
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File assets/generate-icons.ps1
```

通常の .NET ビルドは生成済み ICO を使用します。再生成にも Python や追加パッケージは不要です。
