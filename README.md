<p align="center">
  <img src="docs/images/logo.png" width="96" alt="Mail Client のロゴ">
</p>

<h1 align="center">Mail Client</h1>

<p align="center">
  IMAP / SMTP に対応した、Windows 向けのデスクトップメールクライアント（WinUI 3）。<br>
  サイドバー・メール一覧・閲覧ペインの3ペイン構成で、ライト / ダークの両テーマに対応しています。
</p>

<p align="center">
  <img src="docs/images/light.png" width="49%" alt="ライトテーマの画面イメージ">
  <img src="docs/images/dark.png" width="49%" alt="ダークテーマの画面イメージ">
</p>

> 上の画像は、架空のサンプルデータで描いた**画面イメージ**です（実際のメールが写らないようにしています）。生成方法は [docs/preview](docs/preview) を参照してください。

## 主な機能

- **受信・同期**: IMAP（IDLE によるライブ更新、非対応サーバーはポーリング）。アカウント追加時に受信トレイの全履歴を取得
- **添付ファイル**: 受信メールの PDF などを一覧表示し、既定のアプリで開く / 名前を付けて保存 / まとめて保存。送信時はファイルを添付（ドラッグ＆ドロップも可）でき、転送では元の添付を引き継ぎます
- **送信**: 新規作成 / 返信 / 全員に返信 / 転送（HTML メールは表・色・画像などの書式を残して引用。設定で文字だけにもできます。外部から読み込む画像は引用に含めません）。送信キュー（Outbox）経由で、オフライン時も取りこぼさず、つながりしだい自動で再送します。送信できなかったメールは通知し、「下書き・未送信」から再送・編集・取り消しできます
- **作成**: Bcc、下書きの自動保存（この PC 内）、過去のメールからの宛先補完、アカウントごとの署名、返信済みの印。「書式を使う」で太字・リンク・箇条書き・本文中の画像
- **検索**: SQLite FTS5 による全フォルダ横断の全文検索（日本語の途中の語や 1〜2 文字の語にも対応）。件名・差出人と本文が対象で、まだ開いていないメールの本文も裏で少しずつ取り込みます（設定でオフにできます）。差出人・期間・場所・添付の有無で絞り込めます
- **サインイン**: Google・Microsoft のアカウントはブラウザーのサインインで追加できます（最初に[クライアント ID の登録](docs/sign-in.md)が必要）
- **定型文**: よく使う文章を登録しておき、作成画面の「定型文」からカーソルの位置に挿入
- **添付忘れの確認**: 本文に「添付」とあるのにファイルがないときは、送信前に確認します
- **送信予約**: 日時を決めて送信（その時刻にアプリが動いていないときは、次の起動時に送信）
- **仕分けルール**: 送信者・宛先・件名・本文の条件で、新着メールを自動でフォルダへ移動・既読・フラグ付け
- **フォルダの管理**: サイドバーで作成・名前の変更・削除（中のメールはゴミ箱へ。Gmail ではラベルだけを削除）
- **見た目**: 送信元ロゴ（BIMI / 企業ロゴ、設定でオン・オフ）、メール一覧のプレビュー、ライト / ダーク / システム連動のテーマ切り替え
- **まとめて操作**: 一覧で Ctrl / Shift を押しながら複数選択し、右クリックまたはキーボードで削除・移動・アーカイブ・既読・フラグ
- **使い勝手**: ワンタイムパスワードを検出して自動でクリップボードにコピー、デスクトップ通知、タスクトレイ常駐、フォルダのドラッグ並べ替え
- **プライバシー**: 外部サーバーの画像などは既定でブロック（トラッキング対策、差出人ごとに許可できます）。本文のリンクは既定のブラウザーで開き、表示と行き先が違うときは警告します。メールマガジンは「配信を停止」から解除できます。パスワードは Windows の資格情報ロッカーに保存
- **すべての受信トレイ**: アカウントが2つ以上あるとき、全アカウントの受信トレイをまとめて表示
- **会話ごとの表示**: 一覧上部の「会話」で、同じ話題のやり取りを自分の返信も含めて1行にまとめます
- **印刷**: 開いているメールの印刷と PDF 保存
- **取り消し**: 削除・移動は10秒間元に戻せ、送信も10秒間は取り消せます
- **更新のお知らせ**: 新しいバージョンが公開されると、サイドバーでお知らせします（設定でオフにできます）
- **ゴミ箱・迷惑メール**: 完全な削除、ゴミ箱を空にする、迷惑メールへの振り分けと解除

## キーボード操作

| キー | 操作 |
| --- | --- |
| Ctrl+N | 新規メール |
| Ctrl+R / Ctrl+Shift+R | 返信 / 全員に返信 |
| Ctrl+Shift+F | 転送 |
| J / K（または ↓ / ↑） | 次 / 前のメール |
| Delete / Ctrl+E | 削除（ゴミ箱の中では完全に削除） / アーカイブ |
| Ctrl+P | 印刷 / PDF に保存 |
| Ctrl+Z | 直前の移動や送信の取り消し |
| Ctrl+U / Ctrl+G | 既読・未読 / フラグの切り替え |
| Ctrl+F | 検索 |
| Ctrl+Enter | 送信（作成画面） |

HTML メールの本文をクリックした直後は、本文側がキー入力を受け取るため効きません。一覧をクリックすると戻ります。

## インストール

[Releases](../../releases) から最新の `MailClient.App_<バージョン>_x64_Test.zip` をダウンロードし、展開して `Add-AppDevPackage.ps1` を実行するか、`.msix` を `Add-AppxPackage` で入れます。

署名は自己署名の証明書（`CN=MasatoToda`）です。初回は同梱の `.cer` を「信頼されたユーザー」に登録する必要があります（スクリプトが案内します）。アップグレードでは、メールや設定のローカルデータは保持されます。

## ビルド

`MailClient.App` は WinUI 3 の MSIX パッケージで、Windows 上でのみビルドできます。

1. **前提**: Visual Studio 2022 以降、ワークロード「.NET デスクトップ開発」「Windows App SDK C# テンプレート」「C++ によるデスクトップ開発」（XAML コンパイラが MSVC ツールセットを要求します）
2. `MailClient.sln` を開き、`MailClient.App` をスタートアッププロジェクトにして `Debug | x64` で実行
3. `Package.appxmanifest` の `Version` を上げてからビルドして、通常の `Add-AppxPackage` でアップグレードインストールします（同一バージョンの再インストールは拒否されます）

テスト（Windows 非依存の部分）:

```
dotnet test tests/MailClient.Data.Tests
dotnet test tests/MailClient.Infrastructure.Tests
dotnet test tests/MailClient.ViewModels.Tests
```

プルリクエストと `master` への push では、GitHub Actions が Windows 上でテストとアプリのビルドを実行します。

`v*` タグを push すると、GitHub Actions（[.github/workflows](.github/workflows)）が署名済み MSIX をビルドして Release に載せます。

## 構成

```
MailClient.sln
├── src/MailClient.App/            # WinUI 3 ヘッド（packaged, net8.0-windows10.0.19041.0）
├── src/MailClient.ViewModels/     # MVVM ViewModel（net8.0, WinUI 非依存）
├── src/MailClient.Core/           # ドメインモデル + サービスインターフェース（net8.0）
├── src/MailClient.Data/           # SQLite（WAL）+ FTS5 の永続化（net8.0）
├── src/MailClient.Mail/           # MailKit 統合（IMAP / SMTP / 同期エンジン）（net8.0）
├── src/MailClient.Platform/       # 資格情報ロッカー / 通知 / クリップボード（net8.0-windows）
├── src/MailClient.Infrastructure/ # DI 合成ルート・送信元ロゴ取得（net8.0）
├── tests/                         # xUnit テスト
├── tools/GenerateIcons.ps1        # アプリアイコン一式をベクター定義から生成
└── docs/                          # 実装計画、README 用の画面イメージ
```

設計の詳細は [docs/implementation-plan.md](docs/implementation-plan.md) を参照してください。

## ロゴとフォント

- ロゴ（青い角丸タイルに白い封筒）は `tools/GenerateIcons.ps1` で生成します。色や形を変えたら再実行してください
- フォントは [Inter](https://github.com/rsms/inter) と [Noto Sans JP](https://fonts.google.com/noto/specimen/Noto+Sans+JP) をアプリに同梱しています（いずれも SIL Open Font License。ライセンス全文は `src/MailClient.App/Assets/Fonts/OFL-*.txt`）
