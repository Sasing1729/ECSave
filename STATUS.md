# 実装状況

各 WP の実装範囲と残件を1行で記録する。「受入済」は固有条件をローカルで確認済み。正式完了には実装手順 §7 の共通条件も必要。

| WP | 状態 | 概要 |
| :-- | :-- | :-- |
| WP-00 | 完了 | 依存 IL 検査と D1・D3・D4・D8 の違反検出が [通常 CI](https://github.com/Sasing1729/ECSave/actions/runs/46538217337) で通過。 |
| WP-01 | 受入済 | ErrorCode 25値、PI の unmanaged 制約と4項目の比較、凍結契約のコンパイルを確認。 |
| WP-10 | 受入済 | SHA-256 4ベクタ、SchemaHash、TypeKey、lock v5 往復と v3・v4 移行を確認。 |
| WP-11 | 受入済 | FixedString の V-18 全15ケースを Burst 有無で比較。Fixed 値の正規化・長さ超過を確認。 |
| WP-12 | 受入済 | 1 MiB 境界とチェックサム欄のゼロ扱いを、同じゴールデンで Burst 有無とも確認。 |
| WP-13 | 受入済 | 出力長の上限、高圧縮・途中切断、IL2CPP Player での複数ブロック往復を確認。 |
| WP-14 | 受入済 | Seed／Sequence、重複回避、PI の順序、リーク検出下で100万件の登録・回収を確認。 |
| WP-15 | 受入済 | 全 Op、隣接 Copy の結合、世代をまたぐ Load が逐次変換と同じ丸めになることを確認。 |
| WP-16 | 受入済 | 25値の結果変換、警告の集約、資源解放の冪等性、キャンセル締切を確認。 |
| WP-17 | 受入済 | 独立した参照ライターで正常データと Magic・Length・順序・参照範囲などの違反を生成。 |
| WP-18 | 受入済 | ECS の取得・適用・追跡を Burst 有無で検証。D8 の IL 検査も通過。 |
| WP-19 | 受入済 | 先行プローブ23件、実 SubScene・Prefab、LZ4・xxHash3 の Burst AOT を確認。 |
| WP-20 | 受入済 | 不可能なセクション数を確保前に拒否。作業領域を入力長で制限。不正データ検証とファズ CI が通過。 |
| WP-21 | 受入済 | 同期との結果一致、予算超過での Yield、完了通知1回、スレッド復帰とキャンセル締切を確認。 |
| WP-22 | 受入済 | 逆順 Undo、RollbackFailure、可逆列が不可逆手順を型で拒否することを確認。 |
| WP-23 | 受入済 | ジェネレータ59件通過。`TrackedSteps` のキャッシュと登録モデルの Roslyn シンボル非保持を確認。 |
| WP-24 | 受入済 | IL2CPP Player で生成 Component／Buffer の往復、参照・有効状態、層3 Migration を確認。 |
| WP-25 | 受入済 | CLI 6コマンド、終了コード 0〜4、baseline、release、確認済み lock と競合の扱いを確認。 |
| WP-30 | 受入済 | 全4種別、同一 Poll、V-08、件数不整合時の範囲外書き込み防止を確認。 |
| WP-31 | 受入済 | 全4種別で参照出力と一致。チャンク移動と FixedString の未使用領域で保存バイトが変わらないことを確認。 |
| WP-32 | 受入済 | 4種別と有効状態の復元、参照解決を確認。適用ジョブの具象型を登録し、Buffer の Burst 実行を確認。 |
| WP-33 | 完了 | 登録の一括検証、層3計画照合、生成成功後の凍結を Editor で確認。 |
| WP-34 | 受入済 | 自動回収、V-06 の Cleanup、世代・複製、容量、World の生存・破棄済み両方の終了処理を確認。 |
| WP-40 | 受入済 | Save・SnapshotHandle／Reader・S1b を接続。Player 通過、WP-52 の Save 性能目標を達成。 |
| WP-41 | 受入済 | 通常 Load と取り消しを接続。Player と WP-52 の失敗注入・取り消し検証が通過。 |
| WP-42 | 受入済 | UnityCLI から schema CLI で生成した lock を組み込み、公開 `SaveSystem` の往復を確認。 |
| WP-50 | 完了 | 公開 Save／Load の Base Source 統合、Strict 照合、Prefab 復元・取り消しを実装。EditMode／PlayMode／Player 受入は全通過（利用者報告）。 |
| WP-51 | 完了 | Inspector の形式区分・診断 ID と修正案・PidForm の生成コード表示を実装。EditMode 467件、PlayMode 27件通過（Burst 無効で1件スキップ）。ファイル選択ダイアログで検証用 SaveData を開いて確認。 |
| WP-52 | 完了 | 更新版 Player 3回とも p99 2 ms 達成。Save 1.291〜1.440 ms、Load 適用区間外1.528〜1.821 ms。通常 CI と [ファズ CI](https://github.com/Sasing1729/ECSave/actions/runs/46532663090) が通過。 |
| WP-53 | 完了 | XChaCha20-Poly1305、平文移行、異常時の非適用・コミット中止。EditMode 540件、PlayMode 49件、Windows x64 IL2CPP Player 49件通過。失敗0件。 |
| WP-54 | 完了 | Inspector で暗号化ファイルを識別し、鍵を一回使って認証・表示。EditMode 544件、PlayMode 49件通過、失敗0件。実ウィンドウを使う既存テスト2件はバッチ実行でスキップ。 |
| WP-55 | 対象外 | Survival Sample 削除に伴い、配布・受入確認の対象外。 |
| WP-56 | 対象外 | 削除済み Survival Sample の追加シナリオと配布検証を取り下げ。 |
| WP-57 | 旧仕様 | FileSaveStorage は WP-96 で廃止。保存先との統合は Toolkit 試験へ移行。 |
| WP-58 | 受入済 | Save Schema は状態列付きの選択式一覧と右側詳細を使用。交互配色と移行承認の定位置表示を追加。Inspector の導線を更新。EditMode 592件、PlayMode 72件通過。画面の手動確認は未実施。 |
| WP-59 | 受入済 | 旧版セーブと対応 lock を同梱。Migration と Snapshot の例を CLI で実行し、Base Source は Strict 復元テストで確認。 |
| WP-60 | 受入済 | 逆順復元を含め Player 通過。Editor 計測で配置と明示キーは各 364 B、暗黙キーは 356 B。 |
| WP-61 | 受入済 | ストリーミング中断・既存ルート維持を含め Player 通過。Editor 計測で実行時採番 364 B、全方式の Base State 実データ 240 B。 |
| WP-62 | 受入済 | Editor 受入・性能比較済み。EditMode 584件・PlayMode 141件・修正後の Player 全件通過。部分 Load の範囲外警告は仕様どおり。 |
| WP-63 | 受入済 | Runtime 単独参照、生成コード、Save Schema を統合。EditMode 584件・PlayMode 142件・ジェネレータ 60件通過。手動 Player テスト全件通過。 Windows のスキーマ置換回復を追加し、実プロジェクト更新・EditMode／PlayMode 通過。 |
| WP-64 | Player 確認待ち | WorldJourneyDemo のダンジョン実体・報酬再取得防止・未ロード地区・ストリーミング待機・v1 移行を確認。EditMode 586件、PlayMode 148件通過。 |
| WP-65 | 受入済 | Runtime 全体の非同期型を切替。導入あり EditMode 586件・PlayMode 144件、未導入は両モード、Awaitable 固定は型検査と PlayMode 13件通過。外部設計と内部設計02を現行実装から再構成。IL2CPP／UniTask Player 71件通過。承認済みの Player 受入条件を達成。 |
| WP-66 | 受入済 | 変更前の依存検査6件通過。非同期 Save／Load の比較値を取得。 |
| WP-67 | 受入済 | Schema の共通処理と CLI・GUI を分離。承認後の変更を拒否するテスト通過。 |
| WP-68 | 受入済 | Base Source の復元計画・参照解決・再バインドを分離。実体ごとの競合検査通過。 |
| WP-69 | 受入済 | 保存形式の検証を領域別に分割。固定データ・破損入力のテスト通過。 |
| WP-70 | 受入済 | S2 の取得・確保と S6 の配置・符号化を分離。保存・復元テスト通過。 |
| WP-71 | 受入済 | 登録設定・追跡観測・Inspector 解析を分離。Editor から Codec・Dod への内部アクセスを廃止。 |
| WP-72 | 検証中 | EditMode 596件（依存検査8件含む）・PlayMode 72件・生成器60件・IL2CPP Player 72件通過（20261212_185313）。Player p99 は Save 1.156 ms、Load 適用外 2.138 ms（目標2 ms超過）。GUI 限定2件・CI 未確認。 |
| WP-73 | 検証中 | Load の索引・取り消し領域をワーカーで準備し型除去走査を削減。EditMode 603件（GUI 2件スキップ）・PlayMode 72件・IL2CPP Player 72件通過（20261212_193806）。Player 適用外 p99 1.126 ms。L4 計測追加後の Editor 全体で中央値 5.938秒中、処理間隔 4.814秒。Player の内訳・ピークメモリ・Save p99 超過は要再検証。 |
| WP-74 | 検証中 | L4 並列取得・ワーカー照合。EditMode 608件（GUI 2件スキップ）・PlayMode 73件・IL2CPP Player 73件通過（20261212_211519）。Player Load 中央値347.470 ms、Save p99 1.588 ms。Load 適用外 p99 2.069 ms（59フレーム、目標2 ms超過）。 |
| WP-75 | 受入済 | 既存 PI の並列再検証・Component 一括退避。EditMode 612件通過・2件スキップ、PlayMode・IL2CPP Player 各73件通過（20261212_213401）。Player 適用最大198.016→24.652 ms。適用外 p99 3.470 ms は要調査。 |
| WP-76 | 受入済 | 適用外計測・A4 並列照合・A0 索引共有。EditMode 617件通過・GUI 2件スキップ、PlayMode・IL2CPP Player 各73件通過（20261213_000002）。Player 適用最大14.487 ms、適用外 p99 1.787 ms。Save p99 3.124 ms は要調査。 |
| WP-77 | 受入済 | SaveAsync の PI 配列を事前確保。EditMode 620件通過・2件スキップ、PlayMode・IL2CPP Player 各73件通過（20261213_005906）。Player Save p99 1.421 ms、総時間中央値150.080 ms。 |
| WP-78 | 受入済 | EntityTable 読み出し先をワーカー確保。EditMode 620件通過・2件スキップ、PlayMode・IL2CPP Player 各73件通過（20261213_022049）。Player 対応表準備最大0.002 ms。 |
| WP-79 | 受入済 | L0 全域取得の並列化・重複コピー削減・解析準備のワーカー移行。EditMode 625件通過・2件スキップ、PlayMode・IL2CPP Player 各73件通過（20261213_022049）。Player L0 最大1.214 ms、適用外 p99 1.229 ms。 |
| WP-80 | 受入済 | 全件更新時の構造変更の再走査を省略。EditMode 628件通過・GUI 2件スキップ、PlayMode・IL2CPP Player 各73件通過（20261213_032202）。適用最大7.915 ms。適用外 p99 2.209 ms は目標超過（L4）。 |
| WP-81 | 受入済 | L4 の連続スロット取得と計測内訳を追加。ECSave EditMode 632件通過・GUI 2件スキップ、PlayMode・IL2CPP Player 各73件通過（20261213_040329）。Player L4 実行時 p99 1.360 ms、適用外 p99 1.144 ms。 |
| WP-82 | 受入済 | 非同期Loadの待機・L6内訳を計測。EditMode 632件通過・GUI 2件スキップ、PlayMode・IL2CPP Player 各73件通過（20261213_062012）。適用外p99 4.357 ms（L0）、L4実行時p99 1.840 msは目標超過。 |
| WP-83 | 受入済 | PI複製・領域索引の並行処理、L4観測状態、L6索引再利用と解放待機を改善。EditMode 636件通過・GUI 2件スキップ、PlayMode・IL2CPP Player 各73件通過（20261213_151757）。Player Load平均161.474 ms、適用外p99 1.189 ms、適用最大7.317 ms。 |
| WP-84 | 受入済 | PI索引の先行作成、全列一致時の写しと保存順の対応情報の再利用。EditMode 641件通過・GUI 2件スキップ、PlayMode・IL2CPP Player 各73件通過（20261213_164144）。Player Load平均117.410 ms、適用外p99 0.980 ms、適用最大7.241 ms。 |
| WP-85 | 性能目標一部未達 | EntityTable検証と復号の統合、自動対応の並列化、復帰待ち短縮。EditMode 650件通過・GUI 2件スキップ、PlayMode・Player 各74件通過（20261213_201741）。Player Load平均71.519 ms。適用外p99 3.902 msでL0に課題。 |
| WP-86 | 性能目標一部未達 | L0 の PI 配列再利用と全域取得の並列化。EditMode 653件通過・GUI 2件スキップ、PlayMode・Player 各74件通過（20261213_221458）。Player L0 p99 0.715 ms。適用外 p99 3.262 ms、L4実行時 p99 2.774 ms、適用最大11.957 ms。 |
| WP-87 | 監査完了 | L2 の検証前確保、L4 の一時配列の寿命、EntityTable 再走査を優先課題として記録。実装修正・新規計測は対象外。 |
| WP-88 | 修正・検証完了 | L2 検証順序・導出 PI 集計、L4 候補管理・早期解放。EditMode 656件通過・GUI 2件スキップ、PlayMode・Player 各74件通過（20261213_232600）。解放最大0.028 ms。Load 平均68.912 ms、適用外 p99 3.631 ms は目標未達。 |
| WP-89 | 完了 | EditMode 656件通過・GUI 2件スキップ、PlayMode 74件通過。19/8ワーカー比較で既定維持。5回とも Save・Load 適用外 p99 は2 ms以内。残件は Load 平均119.716 ms（全体実行）。 |
| WP-90 | 計画生成の改善完了 | 型一覧共有・PI 一括照合・削除走査省略。対象2回の計画生成平均36.613→16.145 ms。EditMode 667件通過・GUI 2件スキップ、PlayMode 74件×2通過。Load 平均100 ms未満は4回中2回、適用外 p99 2 ms以内は3回。 |
| WP-91 | 読取改善・一部未達 | 直接読取・PI 辞書の遅延生成・小規模検証のジョブ待ち省略。EditMode 674件通過・GUI 2件スキップ、PlayMode 74件×2通過。Load 平均85.588 ms。復帰待ちは変動、適用外 p99 2.736〜3.499 ms。 |
| WP-92 | L0 全域取得完了 | 配列再利用で領域平均 1.087→0.397 ms。EditMode 675件通過・2件スキップ、PlayMode 74件×2通過。適用外 p99 は 1.807〜2.771 ms、L4・L6 同一フレームが残件。 |
| WP-93 | 部分改善 | L4 一致時の追加ジョブ・L6 復旧配列の初期化を省略。直近の Load 計測は WP-95。 |
| WP-94 | 対照計測完了 | Editor 160回。単体平均83.258 ms、全体86.191 ms。実行間は対照時間と連動、GC 観測時は全8組でワーカー時間増。EditMode 678件通過・2件スキップ、PlayMode 74件×4通過。 |
| WP-95 | 受入済 | Editor で Buffer 8,192 行の GC.Alloc 318→290 回。10 万件の完了通知平均 93.5〜97.9 ms、従来計測 109.1〜113.3 ms、適用外 p99 1.32〜1.35 ms。EditMode 680件通過・2件スキップ、PlayMode 98件×2通過、Player 通過。 |
| WP-96 | 受入済 | 変換 API、v5、旧形式互換、Base Source 整理。EditMode 678件（2件スキップ）、PlayMode 95件、Player の Toolkit 統合6件通過。 |

UnityCLI は EditMode 523件、PlayMode 121件通過。失敗0件、スキップは順に2件、14件。直近の手動 IL2CPP Player は48件通過、失敗0件、公開 lock 専用1件スキップ。

通常 CI の ECSave 対象テストは EditMode 522件、PlayMode 48件通過。失敗0件、スキップは順に2件、1件。

Windows の開発 Player 型カタログの DLL 置換を修正。再検証は EditMode 542件、PlayMode 49件、Player 49件通過、失敗0件。ビルド時の警告の有無は未確認。

§7 の確認（2026-12-05）: CI と同じフィルターのローカル実行で EditMode 583件・PlayMode 69件通過。依存テスト（D1〜D4・D8）と v4 固定データの読み書きバイト一致を確認。現作業ツリーのリモート CI と、D5〜D7 など残る共通条件の証跡は未確定。

| 2026-12-22 | 修正・ビルド確認済 | `CompilationPipeline.GetAssemblies` と `GetAssemblyDefinitionFilePathFromAssemblyName` の利用箇所を解消し、プロジェクト情報を `GetProjects(ProjectTarget)` から取得。`.asmref` に必要な Runtime asmdef GUID は対応アセットから解決。全ワークスペースのビルド成功、該当 API 呼び出し残存なし。EditMode テストは Visual Studio ランナーが Unity テストコンテナを検出できず未実行。 |
| 2026-12-22 | 修正・ビルド確認済 | `IProcessSceneWithReport` を `AssetPostprocessor.OnProcessScene(Scene, SceneImportContext)` に移行。BuildPipeline の Player/Content build 中に限って SubScene 配置を検証する。全ワークスペースのビルド成功。関連 EditMode テストは Visual Studio ランナーが Unity テストコンテナを検出できず未実行。 |
| 2026-12-22 | CS0649 全件対応・ビルド確認済 | 変更前にUnity対象プロジェクトを強制再ビルドし、未対応フィールドを明示初期化で解消。不要なタグを削除し、生成コードが書く値はテスト入力で明示し、Reflection／レジストリ／メタデータfixtureには既定値を持つコンストラクターを追加。CS0649サプレッサーは使用せず、`ECSave.Tests.EditMode` と `Assembly-CSharp` のビルド成功。EditModeテストはテスト一覧で検出できず未実行。 |
| 2026-12-22 | 修正・ビルド確認済 | `PlacedSubSceneIdentities.UpdateScene` の prefab stage 判定を `?.` からUnityオブジェクトに対応した明示nullチェックへ変更し、UNT0008 を解消。全ワークスペースのビルド成功。 |
| 2026-12-22 | UAL0010/0013 IdentityTypeTable 修正・ビルド確認済 | `IdentityTypeTable` の明示的な静的状態寿命属性とContractsの `Unity.Scripting.dll` 限定参照を維持。Unity Editorの `OnGeneratedCSProject` で再生成後も参照が欠落しないようにし、Contractsプロジェクトだけへロード済みUnity.Scriptingの実パスで参照を追加（既存時は変更せず）。再生成後のcsprojで参照1件・DLL存在を確認。Contracts、Editor、EditModeプロジェクトのビルド成功。参照境界と生成処理の冪等性テストは追加・コンパイル済みだが、Visual Studioのテスト一覧で検出されず未実行。 |
| 2026-12-22 | 依存境界テスト修正・ビルド確認済 | `ECSave.Dod.asmdef` で許可される UnityEngine 型参照を D3 違反から除外し、許可を固定する回帰テストを追加。EditMode プロジェクトのビルド成功。Visual Studio ランナーが Unity テストコンテナを検出できず、テストは未実行。 |
| 2026-12-22 | SourceGenerator 修正・PlayMode確認待ち | `Unity.Entities.Entity` の Runtime alignment を4から8へ修正し、int→Entity→FixedListの offset 0/8/16 を固定する回帰テストを追加。ジェネレーター62件通過、Release build成功、Unity Analyzer DLL更新、PlayModeプロジェクトbuild成功。Visual Studio Test Explorerでは対象PlayModeテストがコンテナ未検出で0件のため、Unity Test Runnerでの実行は残件。 |
| 2026-12-22 | PlayMode ECS group warning 修正・実行確認待ち | テスト用 World の `SimulationSystemGroup` に `LateSimulationSystemGroup` を追加してから EndSimulation ECB を登録し、Unity Entities の要求する UpdateAfter 順序を成立させた。関連 PlayMode プロジェクト build 成功。Unity Editor が同一プロジェクトで起動中かつ CLI から到達不能だったため、バッチテストは起動せず、既存 Editor も閉じていない。 |
