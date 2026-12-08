# YMMProjectManagerの構成とリファクタリング候補

対象は `codex/ymmpm-scene-seek-sync` の再生連動・全体レビュー後の作業ツリー。先行する仕様書と型目録にはR34時点のスナップショットも含まれる。

## 製品の構成

YMM4が `ToolPluginEntry` を発見し、WPFのプロジェクトマネージャーを開く。主画面はプロジェクト一覧・Git・同梱の3タブ。コミット履歴、ツリー、再リンク、シーン比較、サムネイルは用途別の画面を持つ。アルゴリズムや保存処理は機能別のフォルダーに置かれ、複数のタブのコマンドが `ProjectListViewModel` のpartial宣言に接続される。 [プラグイン入口](../../YMMProjectManager/Plugin/ToolPluginEntry.cs) · [主画面](../../YMMProjectManager/Presentation/Views/ProjectListView.xaml) · [ViewModel](../../YMMProjectManager/ProjectList/UI/ProjectListViewModel.cs)

| フォルダー | 担当 |
| --- | --- |
| `Plugin` / `Host` / `Presentation` | プラグインの入口、YMM4のコンテキスト、主画面と共有するWPF部品 |
| `ProjectList` / `Identity` | 登録・分類・保存済みPFの操作、一覧の保存と競合回復、永続IDとファイル実体の照合 |
| `Assets` / `Relinking` | 素材参照とSHA-256、メタデータの版・分岐、素材プール、別名PFへの厳格再リンクと回復 |
| `Generations` | 検証した旧世代の別名PFへの救済 |
| `Git` | Gitプロセス、状態・ツリー・履歴、インデックス操作、Commit、リモート・認証、公開検査とPullの回復 |
| `Ymmpx` | YmmpxLibの反射呼び出し、標準作成、除外設定、展開前の検証と旧PM形式の読取 |
| `Timeline` / `Thumbnails` | シーン比較・時間軸の対応・再生追従、YMM4側の描画境界、保存済み画像の表示 |
| `Settings` / `Infrastructure` / `Shared/Files` | 検索設定と中断回復、ログ、ファイルの所有ハンドル・非上書き公開など |
| `YMMProjectManager.Tests` / `scripts` / `.github/workflows` | .NET実行形式の回帰テスト、隔離ビルドとパッケージ検証、CI |

## 処理の入口と保存境界

- **一覧保存**。画面側で編集内容のスナップショットを取り、保存後に画面と照合する。展開済みPFを登録するときは、照合したPFと親ディレクトリのハンドルを画面に結果を反映するまで保持する。`ProjectListSaveSession` は画面ごとに下書きを引き継ぐ。通常保存では回復可能な基準と編集内容から下書きを用意する。競合回復では確認済みの統合結果を公開し、画面に準備済みの下書きがある場合はその記録を使用する。`JsonProjectRepository` がロックを取り、ディスク上の版を照合して公開する。 [画面の保存・回復](../../YMMProjectManager/ProjectList/UI/ProjectListSaveWorkflow.cs) · [保存セッション](../../YMMProjectManager/ProjectList/ProjectListSaveSession.cs) · [リポジトリ](../../YMMProjectManager/ProjectList/JsonProjectRepository.cs) · [公開記録](../../YMMProjectManager/ProjectList/ProjectListPublications.cs)
- **素材再リンク**。PFを走査して検出順に参照の一覧行を番号付けし、更新できる箇所を特定する。名前で候補を列挙する処理と、保存済みPFに対して元名と完全SHA-256を照合する厳格再リンクの入口がある。別名保存では確認した行だけを更新し、元PFと既存の出力を保全する。 [行と結果](../../YMMProjectManager/Relinking/RelinkModels.cs) · [PFの走査](../../YMMProjectManager/Relinking/RelinkScanService.cs) · [名前による候補探索](../../YMMProjectManager/Relinking/RelinkSearchService.cs) · [厳格再リンク](../../YMMProjectManager/Relinking/UI/RelinkStrictSearch.cs) · [別名保存](../../YMMProjectManager/Relinking/RelinkSaveService.cs) · [参照の更新](../../YMMProjectManager/Relinking/RelinkJsonUpdate.cs)
- **Gitと比較**。選択PFのパスからローカル履歴を調べ、コミット内のPFを比較元シーンとしてYMM4に取り込む。比較ウィンドウが時刻入力・表示・確認を受け持ち、`ComparisonNavigation` が再生・シークの保留、購読と取消を管理する。時刻とFPS・オフセットの対応は比較ワークスペースが扱い、再生中は確認済みのプレイヤー1台を基準に追従する。 [Git履歴](../../YMMProjectManager/Git/UI/ProjectListGitRemote.cs) · [シーンの取込](../../YMMProjectManager/Timeline/Comparison/ComparisonSceneImport.cs) · [再生・シークの調停](../../YMMProjectManager/Timeline/Comparison/ComparisonNavigation.cs) · [再生位置の照合](../../YMMProjectManager/Timeline/Comparison/ComparisonScenePlayheads.cs)
- **YMMPXの受け渡し**。作成は対応するYmmpxLibの標準APIを使用する。展開はPMが構造と参照を検証し、新規ディレクトリへ公開する。旧PM形式は対応する副目録と照合する。 [標準作成](../../YMMProjectManager/Ymmpx/YmmpxStandardPackage.cs) · [展開](../../YMMProjectManager/Ymmpx/YmmpxPackageReader.cs)

## 実施した分割と次の候補

| 状態 | 対象 | 責務 | 維持する契約 |
| --- | --- | --- | --- |
| 実施済み | `ProjectComparisonWindow` | ネイティブ通知、手動操作の優先、再生追従・取消の状態を `ComparisonNavigation` に分離 | 旧結果の破棄、Sceneの所有確認、UIスレッド描画、FPSとオフセット |
| 実施済み | プロジェクト一覧 | 画面の保存・競合回復を同じpartialに集め、下書きの引継ぎと公開は画面ごとの保存セッションに分離 | 保存中の追加編集の識別、下書きの世代順、展開済みPFの保護、既存のJSON形式 |
| 実施済み | 再リンク | 行モデル、PF走査、候補探索、別名保存の4ファイルに既存型を配置 | 公開型、旧回復記録の行番号、未知項目の保持、元名と完全SHA-256 |
| 次の候補 | `JsonProjectRepository` | 未知フィールドを含むJSONの変換と、ファイルの公開・回復を個別に読める構成にする | 未知項目の保持、競合時の外部版と回復証拠の保全 |
| 次の候補 | `GitRepository` / `YmmpxPackageReader` / `Thumbnails` | Gitの読取りと変更操作、YMMPXの検証と公開、現行のキャッシュ表示と旧ライブ診断を個別に整理 | Gitの承認対象と書込みロック、展開ファイルの所有証拠、旧キャッシュの互換性 |

実装を変更するときは、先に正常・取消・競合時の振る舞いをテストで固定する。公開型名、WPFリソース名、保管形式を変更する場合は呼び出し元と後方互換性を確認する。 [設計思想](../architecture/DESIGN_PHILOSOPHY.md) · [製品の型目録](05-product-types.md) · [試験の型目録](06-test-tool-types.md)

## 運用上の境界

- Gitの比較履歴は現在のPFパスを使う。ブランチ切替や作業ファイルを変えるPullの前に、YMM4で対象PFを閉じる。Stage・Commit時に選択PFと関連素材情報を読み取れない場合は安全停止する。
- 再生連動は対応するYMM4の確認済みプレイヤー状態を使用する。比較範囲外は状態を表示し、最後に取得できた画像を維持する。複数の再生元を観測した場合は追従を待つ。
- 実ユーザープロジェクトと実GitHubを使った受入は、隔離試験と別に記録する。旧YMMPXの検証には真正な旧版fixtureが必要。
