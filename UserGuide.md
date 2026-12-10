# ECSave ユーザーズガイド

ECSave は Unity Entities のデータを保存・復元するライブラリです。最初は [保存と復元を試す](#1-保存と復元を試す) から始めてください。既に使っている場合は [保存の設計](#3-ゲームに合わせて保存を設計する)、[公開済みセーブとの互換性](#4-公開済みのセーブを引き継ぐ)、[セーブファイルの調査](#5-セーブファイルを調べる) へ直接進めます。問題が出たら [困ったとき](#6-困ったとき) を参照してください。

## 1. 保存と復元を試す

### 導入

Unity 6000.6 以降のプロジェクトで **Window → Package Management → Package Manager** を開き、**＋ → Install package from git URL…** を選びます。配布元の ECSave Git URL を入力してインストールします。ECSave のパッケージ ID は `com.ecsave.core` で、依存する Unity Entities 6.6.0 は Package Manager が解決します。

更新するときは配布元が案内する新しい版の URL を指定します。以前に ECSave を `Assets` へコピーして導入した場合は、二重登録を避けるため、既存のライブラリをプロジェクトのバックアップを取ったうえで取り除いてからインストールします。`ECSave.lock.json` は利用側プロジェクトに保持します。

ゲーム側の asmdef は `ECSave.Runtime`、`Unity.Entities`、`Unity.Collections` を参照し、保存宣言や登録型を含むアセンブリで **Allow 'unsafe' Code** を有効にします。

以下の 2 ファイルを、ゲーム用の同じアセンブリに置きます。通常のゲームで既存の進行 Entity を使う場合は、例の作成処理をゲームの初期化処理に置き換えます。

### 保存する型とスコープを宣言する

`CampaignSaveScope.cs`

```csharp
using ECSave;
using Unity.Entities;
using UnityEngine;

namespace MyGame
{
    public struct PlayerProgress : IComponentData
    {
        public int Score;
    }

    [CreateAssetMenu(menuName = "My Game/Campaign Save Scope")]
    public sealed class CampaignSaveScope : SaveScope
    {
        protected override void Configure(ISaveDefinitionBuilder builder)
        {
            builder.GameDataVersion(1);
            builder.RegisterComponent<PlayerProgress>().RestoreToExistingSingleton();
        }
    }
}
```

この例では、保存元と復元先にそれぞれ 1 個ずつある `PlayerProgress` を対応させます。この Entity 用の手書き ID は不要です。

### Save Schema で準備する

1. プロジェクトウィンドウから **Create → My Game → Campaign Save Scope** でアセットを作ります。
2. コンパイル後に **Window → ECSave → Save Schema** を開きます。左の一覧から `CampaignSaveScope` を選びます。候補が 1 件なら自動で選ばれます。
3. 右側に初回登録の差分が出たら、内容を確認して **Update schema** を押します。**Ready to use.** と出ていれば、そのスコープは準備済みです。更新ボタンを押す操作はありません。
4. 更新できない場合は、右側の理由を確認します。Play Mode 中なら Edit Mode に戻り、コンパイル中なら完了を待ちます。コンパイルエラーや移行の診断が出た場合は、表示された対象を修正します。

`ECSave.lock.json` はプロジェクトルートに置かれます。プレイヤーの進行を保存するファイルとは用途が異なり、保存対象のスキーマ履歴を管理します。

### ゲームから呼び出す

`CampaignSaveExample.cs`

```csharp
using System;
using System.IO;
using ECSave;
using Unity.Entities;
using UnityEngine;

namespace MyGame
{
    public sealed class CampaignSaveExample : MonoBehaviour
    {
        [SerializeField] private CampaignSaveScope scope;

        private World _world;
        private Entity _progress;
        private SaveSystem _saves;
        private FileSaveStorage _storage;

        private void Start()
        {
            _world = World.DefaultGameObjectInjectionWorld;
            if (_world == null || !_world.IsCreated || scope == null)
                throw new InvalidOperationException("A live ECS World and a CampaignSaveScope are required.");

            var manager = _world.EntityManager;
            using var query = manager.CreateEntityQuery(ComponentType.ReadOnly<PlayerProgress>());
            int count = query.CalculateEntityCount();
            if (count > 1)
                throw new InvalidOperationException("PlayerProgress must be unique in this World.");

            _progress = count == 0
                ? manager.CreateEntity(typeof(PlayerProgress))
                : query.GetSingletonEntity();

            string file = Path.Combine(Application.persistentDataPath, "Saves", "campaign-01.ecsave");
            _storage = new FileSaveStorage(file);
            _saves = new SaveSystem(_world, scope, new WorldIdentity("my-game-campaign"));
        }

        [ContextMenu("Set score to 42 and save")]
        private void SaveExample()
        {
            RequireSession();
            _world.EntityManager.SetComponentData(_progress, new PlayerProgress { Score = 42 });
            var result = _saves.Save(_storage);
            Debug.Log($"Save {result.Kind}. File: {_storage.Path}");
        }

        [ContextMenu("Reset score and load")]
        private void LoadExample()
        {
            RequireSession();
            _world.EntityManager.SetComponentData(_progress, new PlayerProgress());
            var result = _saves.Load(_storage, RestoreRegion.All(DeletePolicy.Merge));
            if (result.IsSuccess)
                Debug.Log($"Restored score: {_world.EntityManager.GetComponentData<PlayerProgress>(_progress).Score}");
            else
                Debug.LogError($"Load {result.Kind}: {result.FailureKind}");
        }

        private void RequireSession()
        {
            if (_saves == null || !_world.IsCreated)
                throw new InvalidOperationException("Start Play Mode and wait for the session to initialize.");
        }

        private void OnDestroy()
        {
            _saves?.Dispose();
        }
    }
}
```

空の GameObject に `CampaignSaveExample` を追加し、Scope 欄に作成したアセットを割り当てます。Play Mode に入り、コンポーネントのコンテキストメニューから **Set score to 42 and save**、続けて **Reset score and load** を実行します。Console で `Restored score: 42` を確認します。保存ファイルの実パスは Save のログに表示されます。

## 2. 実際のゲームに組み込む

- ゲームのセッションから `SaveSystem` を 1 World に 1 つ所有します。セーブ枠を増やす場合は、枠ごとのパスを渡した `FileSaveStorage` を使います。
- セーブを呼ぶ前に、報酬・受領済み状態・帰還位置など、一緒に復元すべき変更をゲーム側で完了します。Load 中は、同じ状態を書き換えるゲーム処理を止めます。
- UI から呼ぶ場合は `await system.SaveAsync(storage, ct: token)` と `await system.LoadAsync(storage, region, ct: token)` を使えます。メインスレッドから呼び出し、完了を待ってから同じ World の次の操作を始めます。
- UniTask 2.5.11 以降を UPM で導入した場合は UniTask、未導入時は Unity Awaitable です。`ECSAVE_USE_AWAITABLE` で Awaitable に固定できます。UniTask 構成を利用する独自 asmdef は `UniTask` も参照します。
- 結果は `IsSuccess` で判定し、警告と診断も確認します。`RollbackFailure` の場合はその World で続行せず、World を再構築します。

### 保存先の選び方と暗号化

`FileSaveStorage` は一時ファイルに書き込み、確定時に最終パスを置換します。セーブ枠はゲーム側で管理し、枠ごとに別のファイルを使います。旧版用・障害調査用のコピーは、同じ枠で何度も上書きする前に別の場所へ残します。保存先の権限や容量不足などは `StorageFailed` で確認できます。

暗号化する場合は、保存と復元の両方で `EncryptedSaveStorage` を渡します。次は同期処理の例です。`key` は保存データに対応する **32 バイトの秘密鍵**です。

```csharp
using var storage = new EncryptedSaveStorage(new FileSaveStorage(path), key);
SaveResult saved = system.Save(storage);
```

非同期処理でも、操作の完了まで暗号化ストレージを破棄しないでください。既存の平文枠を段階移行する場合は `allowLegacyUnencryptedReads: true` で旧データを読み込めます。その構成で保存する新しいデータは暗号化されます。先に旧ファイルのコピーを確保し、暗号化後の復元も確認します。鍵の保存、供給、世代管理はゲーム側で行います。圧縮は別の設定で、必要なら `builder.ConfigureAdvanced(options => options.Compression())` を使います。

別の保存先を使う場合は、対応するストレージを Save／Load に渡します。ローカルのファイルを使う場合は付属の FileSaveStorage を使えます。

### キャンセルと結果の扱い

キャンセルされたかどうかはトークンの状態とあわせて `result.IsCanceled` を確認します。保存の確定が始まった後のキャンセルでは、保存が成立し、成功結果が返ることがあります。UI は `IsSuccess`、`IsCanceled`、`IsRollbackFailed` を結果から判定します。`SuccessWithWarnings` も成功なので、警告のある項目だけ補完や案内を行えます。`Diagnostics` と `Warnings` を利用者向けの画面に出す場合は、保存先の内部情報などを表示する範囲も決めておきます。

## 3. ゲームに合わせて保存を設計する

### 一緒に復元したいものをまとめる

フィールド、ダンジョン、ミニゲームが一つの進行として結び付くなら、一つの World とスコープから始められます。各モードに独立した World とセーブがあり、別々に開始・復元できる場合は、複数のスコープを定義できます。複数 World のファイルを一緒に確定する方法はゲーム側で設計します。

- 固有のプレイヤー進行には、先に Entity を用意して `RestoreToExistingSingleton()` を使えます。
- 保存・復元したい Entity 参照は `SelectEntityReference<T>` で宣言します。未解決の参照があったときの帰還先などはゲーム側で決めます。
- SubScene の基準状態と差分を保存する場合は Base Source を使用します。新しいダンジョン実体を開く操作と、保存済みの実体を `PrepareSubSceneAsync` で準備する操作を分けます。
- アンロード済みの地域でも保持すべき進行は、常駐 Entity に記録する設計も使えます。「地域を離れてからセーブし、再起動後に戻る」手順で確認してください。

### どの Entity に復元するか選ぶ

`RestoreRegion.All` で全体、`RestoreRegion.Where` で型条件を指定できます。例の `Merge` は、保存外の Entity を通常の差分削除から保護したい場合に使います。既定の `FullRestore` は対象領域で登録条件に該当する保存外の Entity を削除候補に含めます。`FullReplace` は領域全体を対象にするため、常駐の管理 Entity などを含む場合は対象領域を先に確認してください。

### 型の登録と ID の選び方

- 通常の Component は `RegisterComponent<T>()`、Dynamic Buffer は `RegisterBuffer<T>()`、共有値は `RegisterSharedComponent<T>()`、Chunk Component は `RegisterChunkComponent<T>()` で登録します。保存する型は unmanaged で、生成器が正準化できるフィールド構成が必要です。生成器の診断が出たら、対象の型とフィールドを確認します。
- Component と Buffer の `WithAll`、`WithAny`、`WithNone` は、対象行を型ごとに絞り込む設定です。型の有効状態を保存することと、フィルター条件に一致することを区別してテストします。
- 自動追跡と自動採番を利用できます。明示的な外部 ID で対応付ける必要がある場合は、`DeclareIdentity<T>()` と `PersistentId.FromExplicit<T>(value)` を使い、`Tracking.Track(entity, id)` などで登録します。Unity の `Entity.Index` や列挙順で永続 ID を作らないでください。保存・復元後に PI で Entity を探すには `Tracking.TryGetEntity` を使います。
- 登録漏れを調べたい場合は `new SaveOptions(detectUnregisteredTypes: true)` を渡します。検出の可否は実行環境にも依存するため、結果の警告を確認します。

### ストリーミングを伴う復元

Base Source を使うスコープは `builder.ConfigureAdvanced(options => options.UseBaseSource(source => source.SubSceneValidation(SubSceneValidation.Strict)))` のように宣言します。ゲーム側で `IBaseSourceStreamingProvider` を実装して `system.BaseSource.SetStreamingProvider(provider)` に渡します。次は Awaitable 構成での最小の接続例です。

```csharp
using System.Collections.Generic;
using System.Threading;
using ECSave;
using UnityEngine;

public sealed class CampaignStreamingProvider : IBaseSourceStreamingProvider
{
    private readonly BaseSourceService _baseSource;

    public CampaignStreamingProvider(BaseSourceService baseSource)
    {
        _baseSource = baseSource;
    }

    public async Awaitable LoadAsync(
        IReadOnlyList<SubSceneLoadRequest> requests, CancellationToken cancellationToken)
    {
        foreach (var request in requests)
            await _baseSource.PrepareSubSceneAsync(request, cancellationToken);
    }
}
```

UniTask 構成では同じ実装の戻り値を `Cysharp.Threading.Tasks.UniTask` にします。新規のダンジョン攻略には `LoadNewSubSceneInstance`、保存済みの攻略には Load が発行した要求を使います。同じ SubScene の複数実体は GUID だけでは区別できないので、復元時は要求の実体とセクションを維持します。

### 現在値をファイルに書かずに取得する

ツールや後続ジョブから登録済みの値を読みたい場合は、公開スナップショットを使えます。以下はメインスレッドから取得を開始して完了後に値を読む例です。

```csharp
using var snapshot = SaveSnapshot.Create(system);
snapshot.ScheduleCapture(dependency: default).Complete();
var reader = snapshot.Reader;
var capture = reader.GetCaptureResult();
if (capture.Status != SnapshotCaptureStatus.Succeeded)
    throw new InvalidOperationException($"Snapshot failed: {capture.ErrorCode}");

var progress = reader.GetComponents<PlayerProgress>();
for (int i = 0; i < progress.Length; i++)
    UnityEngine.Debug.Log(progress[i].Score);
```

`SnapshotHandle` は 1 回の取得に使います。読み取りビューはハンドルの寿命内で使い、読み取りジョブをスケジュールした場合はその依存を `Dispose(lastReadDependency)` に渡します。`GetPersistentIdStates()` は `Create` 時点の写しです。Component や Buffer の値はスケジュールした取得時点のデータです。

## 4. 公開済みのセーブを引き継ぐ

1. 公開したゲームの `ECSave.lock.json` と復元確認用の旧セーブを履歴に残します。
2. 保存型を変更したら Save Schema で対象を選び、右側の差分と影響先を確認します。共有型を使う他のスコープは影響先リンクから確認できます。
3. フィールドを改名した場合は登録ハンドルの `Rename` で旧名と新名の対応を宣言します。必要な場合は既定値や Migration を追加します。復元先を既存 Singleton に変える旧データの扱いは、右側の **Restore migration** で対象と差分を確認します。
4. **Update schema** で適用し、旧セーブを実際に Load します。値、追加フィールドの初期値、Entity 参照、再ロード時の重複報酬など、影響を受ける挙動を確かめます。

### 変更ごとの手順

例えば `PlayerProgress.Score` を `TotalScore` に改名し、追加した `Lives` の旧セーブでの初期値を 3 にする場合は、型の変更と一緒に次の宣言を行います。

```csharp
builder.RegisterComponent<PlayerProgress>()
    .RestoreToExistingSingleton()
    .Rename("Score", "TotalScore")
    .Default(progress => progress.Lives, 3);
```

- 後方互換のある型拡張でも、必要に応じて `AllowWidening<TOld, TNew>` を宣言します。
- 意味が変わる変換、複数フィールドの組み合わせなどは、対応する登録に `AddMigration<TOld, TNew, TStep>()` と `IMigrationStep<TOld, TNew>` の実装を追加します。
- スキーマを変更したら、公開済みのデータをロードするテストと最新スキーマの往復テストを両方行います。新しいフィールドが既定値になることに加え、旧フィールドの値が失われていないことも検査します。固定長値の破損を許容したくない読み込みでは `new LoadOptions(FixedTypeRepairMode.Fail)` を指定できます。

## 5. セーブファイルを調べる

1. **Window → ECSave → Save Data Inspector** を開き、**Open SaveData** からゲームが書き出したファイルを選びます。
2. 暗号化されている場合は、保存時の 32 バイト鍵を 64 桁の 16 進数で入力して **Unlock and inspect** を押します。
3. 検査結果、形式版、ゲームデータ版、World 識別子、セクションと件数を確認します。移行情報が必要なら該当するセクションを選び、**Migration details** を開きます。
4. ファイル構造が検査に通った場合も、対象 World、必要な SubScene、移行処理を含めた復元の可否は、実際の Load で確認します。

Save Schema が扱うのはゲームの保存仕様です。Save Data Inspector が扱うのは、ゲームが書き出した個別ファイルです。

## 6. 困ったとき

- **Save Schema にスコープが出ない** — 導入手順を確認し、Unity のコンパイルが終わってからウィンドウを開き直します。表示が戻らない場合は、Save Schema のメッセージと Console の最初のエラーを確認します。
- **Update schema が表示されない** — `Ready to use.` なら準備済みです。右側に更新不可の理由が出ていればその問題を先に解消します。Play Mode 中は Edit Mode に戻ります。
- **ファイルを選べない、または開けない** — Save が成功したときの `FileSaveStorage.Path` を確認します。 `Application.persistentDataPath` の実際の場所はプロジェクト・環境で異なります。暗号化済みファイルには保存時の鍵が必要です。
- **`SchemaMigrationFailed` や `VersionMismatch`** — ファイルを生成したゲーム版とロック履歴を確認します。Save Schema の差分と移行経路を確認してから、元のセーブのコピーを使って Load を再試行します。
- **`WorldIdentityMismatch` や `OutOfRegionMapping`** — どの World・復元領域向けの枠かを確認します。World の識別子付きで保存したファイルには同じ識別子を使います。部分 Load を使う場合は、復元対象 Entity がクエリ条件に入っているか確認します。
- **`ConcurrentExecution`** — 同じ World の前の Save／Load が完了してから再試行します。
- **`BaseStateUnavailable` や `BaseSourceUnresolved`** — 対象 SubScene／Prefab の基準状態が利用できるか、Load が要求した実体とセクションをプロバイダーで準備しているかを確認します。
- **`RollbackFailure`** — 上書き保存を止め、ゲームのセッションを終了します。元のセーブを残したまま、ゲームを再起動して読み込み直してください。
