# TIF編集（TifEdit）

スキャンした書類・FAX・図面の TIF から、汚れや個人情報・社外秘を**白で消す** Windows アプリです。
消した部分は画素そのものを書き換え、保存時にファイル全体を作り直すので、消す前の内容は残りません。

![メイン画面](docs/images/main.png)

## できること
- **消しゴム**：ドラッグした部分を白にする（太さ mm 指定、丸／四角）
- **範囲削除**：四角で囲んだ内側、または外側を白にする（画像サイズは変えない）
- **自動の汚れ取り**：細かい黒い点を探して印をつけ、確認してから消す。文字のそばの点（句読点・濁点など）は対象外
- **回転**：スキャンの向きが違うページを、左右90°・180°に回す（このページ／すべてのページ）
- **書き込み**：文字入れ・四角・ペン（色を選べる。ペンは半透明で下の文字が見える）。文字は行間を選べ、保存するまではクリックで直す・ドラッグで動かすことができる。白黒のページに色をつけたときは、そのページだけカラーで保存
- **印刷**：プレビュー、原寸／用紙に合わせる、ページ指定、A4・A3
- **元に戻す／やり直し**：変更したタイル（256×256）だけを記録
- **保存**：色・bit 数・dpi・圧縮形式は元のまま。縮小画像と XMP などは削除、文書名・作成者などの付加情報は確認して削除できる

![自動の汚れ取り](docs/images/auto-clean.png)

## 対応している TIF
| 種類 | 対応 |
|---|---|
| 白黒 1bit（G3・G4・LZW・PackBits・ZIP・圧縮なし） | 編集・保存 |
| グレー 8bit / RGB 8bit（LZW・ZIP・JPEG など） | 編集・保存（JPEG は LZW での保存も選べる） |
| 透明度つき（RGB＋α 8bit×4、グレー＋α） | 編集・保存（見た目のまま不透明で書く） |
| 古い形式のJPEG（圧縮6） | 編集・保存（LZW か新しい形式のJPEGで書く） |
| 複数ページ、縦横で dpi が違う FAX（204×98dpi など） | 正しい比率で表示 |
| パレット・16bit・CMYK・レイヤーつき | 表示と印刷のみ（「編集できません」と表示） |

## インストール
[Releases](../../releases) から `TifEdit_Setup_x.y.z.exe` をダウンロードして実行します（管理者権限は不要）。
zip 版は、展開して `TifEdit.exe` を起動するだけで使えます。

## 動作環境
- Windows 10 / 11（64bit）
- 配布用 exe は .NET 10 を同梱しているため、事前のインストールは不要

## ビルド
[.NET 10 SDK](https://dotnet.microsoft.com/download) が必要です。

```powershell
# テスト（サンプルTIFを作って読み書きを確かめる）
dotnet run --project tests/CoreTest -c Release

# 開発用に起動
dotnet run --project src/TifEdit

# 配布物（テスト → 単一 exe → zip → インストーラー）を dist に作る（インストーラーには Inno Setup 6 が必要）
./build.ps1
```

## 構成
```
src/TifEdit/Core/     TIF の読み書き・画素バッファ・元に戻す・汚れの検出・保存（画面に依存しない）
src/TifEdit/          画面（WPF）
src/TifEdit/Dialogs/  上書き確認・印刷・メッセージの画面
tests/CoreTest/       サンプルTIFを作って Core を確かめるテスト
docs/                 操作説明・配布手順
installer/            インストーラー（Inno Setup）
assets/               アイコン（make-icon.ps1 で作り直せる）
```

## 資料
- [操作説明](docs/操作説明.md)
- [配布手順](docs/配布手順.md)

## 利用しているライブラリ
- [LibTiff.Net](https://bitmiracle.github.io/libtiff.net/)（BitMiracle.LibTiff.NET）— BSD 形式のライセンス。著作権表示は [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) を参照
