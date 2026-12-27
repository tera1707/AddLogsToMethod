# AddLogsToMethod

もとのC#コードに手を入れずに、全メソッドを通ったときにログを出すようにするプロジェクト

## 使い方

ログを残したいC#プロジェクトを含むソリューションファイル(.sln)と同じ階層(ソリューションのルートフォルダ)に、以下のファイル/フォルダをコピーする。

- Directory.Build.targets ファイル
- BuildTools フォルダ

コピーしたら、ソリューションをビルドする。

ビルドすると、ソリューション配下のC#プロジェクトがビルドするときに BuildTools フォルダの中にある MethodCallWeaver プロジェクトがビルド/dll作成される。
そのdllを使って、C#プロジェクトの中のcsファイルにログが挿入され、objファイルに保存される。

それを使って、C#プロジェクトがビルドされるという仕組み。

## 仕様

- `Directory.Build.targets` により、すべての `.csproj` の Debug ビルド時に、コンパイル前のソースへログ処理を挿入します。  
  - ログ挿入処理 `MethodCallWeaver` 自身を除く。
- `Directory.Build.targets` が適用される配下の `.vcxproj` は、Debugビルド時にClang ASTで関数定義を解析し、各 `ClCompile` 項目の言語標準、プリプロセッサ定義、追加インクルードパスなどをClangに渡します。ログを挿入したソースは中間フォルダ以下でコンパイルします。LLVM/Clangが必要で、既定の実行ファイル位置は `C:\Program Files\LLVM\bin\clang-cl.exe` です（`CppMethodCallWeaverClangPath` で変更可能）。
- C++のログもデスクトップの `Log\MethodExecuteLog.log` とデバッガー出力に記録し、名前付きWindows Mutexでファイル書き込みを直列化します。
- ログ対象はメソッド、コンストラクター、ローカル関数です。ラムダ式、匿名メソッド、プロパティアクセサー、演算子などは対象外です。
- ログには実行時刻（`HH:mm:ss.fff`）と名前空間・型・メソッド名を含め、`Debug.WriteLine` とデスクトップの `Log\MethodExecuteLog.log` に出力します。ファイルには実行のたびに追記し、名前付き `Mutex` で書き込みを直列化します。
- サンプルの `Main` は、自身を含む8プロセスで `LogMethod` を実行し、並行したログ出力を確認します。
- 元の `.cs` ファイルは変更せず、ログを挿入したソースをプロジェクトの `obj` 以下（ウィーバーのPJ内のobjではなく、元のビルド対象PJ内のobjフォルダ）に生成してコンパイルします。自動生成ソースは処理しません。
- `obj` 以下の `MethodCallWeaver` フォルダに、ウィーバーが使うファイル一覧を生成します。`input-files.txt` は元のコンパイル対象ソースの一覧、`compile-files.txt` はウィーバー処理後に実際にコンパイルするソースの一覧です。
  - ログ挿入が不要なファイルは、元のパスのまま後者に含まれます。
- Release ビルドとデザイン時ビルド（コードを編集中にVisualStudioが自動的に行うビルド）ではログ処理を挿入しません。

