# SaruCodex アイコン

利用者が添付したSarulabサイトの配色に合わせ、OpenAI Blossom の線を **上半分は白 / `#FFFFFF`、下半分は鮮やかな青 / RGB(0, 0, 255) / `#0000FF`** としたアイコンです。線に囲まれた内側は **上半分が黒 / `#000000`、下半分が白 / `#FFFFFF`**、ロゴの外側は透明です。青は添付画像の青帯・ロゴ下半分で実ピクセルを確認した値です。

- `SaruCodex.svg`: 公式 SVG の path 形状を維持し、中央で白と青を切り替える塗り、上半分が黒・下半分が白の外周シルエットと余白（viewBox）を設定した生成物。
- `SaruCodex.png`: 256×256 の表示確認用画像。
- `SaruCodex.ico`: Windows 用。16、24、32、48、64、128、256 px を格納。
- `source/openai-blossom.svg`: 取得した公式原本。変更しない。
- `generate-icons.ps1`: 上記3ファイルを原本から再生成するスクリプト。ネットワーク通信なし。

## 原本の由来

2026-12-07 に [OpenAI Design Guidelines](https://openai.com/brand/) が案内する [公式ロゴ ZIP](https://cdn.openai.com/brand/openai-logos.zip) から、`OpenAI-logos/SVGs/OAI_OpenAI-Blossom_Black.svg` を取得しました。

原本 SVG の SHA-256: `75c1e9fffa5e8c437bec1d67197a73992bca45d166c6ff23215185dea8fae92a`

ロゴの権利は OpenAI に帰属します。この色変更版は OpenAI の公式ロゴ・承認済みロゴではなく、SaruCodex も OpenAI 公式アプリではありません。公式ガイドラインは Blossom の色変更や独自の主要ブランドへの組み込みを認めていません。利用者指定の配色であり、このリポジトリへの収録はロゴの権利や利用許諾を付与するものではありません。

## 再生成

Windows 標準の WPF 描画機能を使用。原本のハッシュを検査し、最初の閉じた contour（外周）を上半分が黒・下半分が白の下地として描画した上に、変更していない元の path を白・青で描画します。SVGとWPFは同じ座標の中央（y=358）で、線と下地の色をぼかさず切り替えます。外側は透明です。各サイズの PNG フレームを含む ICO を生成します。色と描画方法の変更は `generate-icons.ps1` に加え、生成物だけを手修正しないでください。

```powershell
$env:CI="true"
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File assets/generate-icons.ps1
```

通常の .NET ビルドは生成済み ICO を使用します。再生成にも Python や追加パッケージは不要です。
