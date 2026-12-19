# ECSave

導入、保存・復元、移行、Editor の操作は [ユーザーズガイド](UserGuide.md) を参照してください。保存枠の設定とゲームへの組み込みは [Platform Toolkit で保存する](UserGuide.md#platform-toolkit-で保存する) に掲載しています。

利用者の asmdef が直接参照する ECSave アセンブリは `ECSave.Runtime` です。使用する ECS コンポーネントと Unity パッケージのアセンブリも参照してください。

ECSave の非同期 API と内部実行は、UPM で UniTask 2.5.11 以降が導入されていれば UniTask、未導入なら Unity Awaitable を使います。Scripting Define Symbols に `ECSAVE_USE_AWAITABLE` を追加すると Unity 標準に固定できます。独自 asmdef で UniTask 構成を使う場合は `ECSave.Runtime` と `UniTask` を参照してください。独自のストリーミングプロバイダーを実装する場合は、選択した構成と `IBaseSourceStreamingProvider.LoadAsync` の戻り値型を揃えてください。

ソースジェネレータの DLL は `Plugins/Analyzers/` に置き、`RoslynAnalyzer` ラベルを付けます。
