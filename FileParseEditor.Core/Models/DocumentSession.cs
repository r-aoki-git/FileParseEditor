using FileParserLib;

namespace FileParseEditor.Core.Models;

/// <summary>
/// 編集中の文書と、ファイルのパス・ファイルの診断情報・保存済みの内容・元に戻す履歴をまとめて管理する（基本設計書 7-3、7-5）。
/// 文書を変更する操作は、このクラスを通して行う（直前の状態を元に戻す履歴に記録するため）。
/// </summary>
internal sealed class DocumentSession
{
    // エラーを含むファイルも開けるよう、例外を送出させずに読み込む（要件定義書 4-3）
    private static readonly LfcLoadOptions LoadOptions = new() { ThrowOnError = false };

    private readonly EditHistory _history = new();

    // パスを比べるときの規則。Windows のファイルシステムは大文字・小文字を区別しないため、それに合わせる
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // 開いた・新規作成した・保存した時点の ToText() の結果。「変更あり」の判定に使う（基本設計書 6-11）
    private string _savedText;

    // Error を含む状態で開き、まだ上書き保存していないファイルの絶対パス。それ以外は null（基本設計書 6-8）
    private string? _fileWithUnsavedErrorLines;

    /// <summary>空の文書（新規作成と同じ状態）で始める。</summary>
    internal DocumentSession()
    {
        Document = LfcDocument.CreateEmpty();
        FileDiagnostics = Array.Empty<LfcDiagnostic>();
        CurrentText = Document.ToText();
        _savedText = CurrentText;
    }

    /// <summary>編集中の文書。変更する場合は、このクラスの編集用のメソッドを使う。</summary>
    internal LfcDocument Document { get; private set; }

    /// <summary>開いたファイルの絶対パス。新規作成した文書は null。</summary>
    internal string? FilePath { get; private set; }

    /// <summary>
    /// 開いた・保存したファイルの内容の診断情報（基本設計書 3-4-5）。新規作成した文書は0件。
    /// 編集・元に戻すでは変わらない。保存すると、保存した内容の診断情報になる（エラーの行は保存されないため、通常は0件）。
    /// </summary>
    internal IReadOnlyList<LfcDiagnostic> FileDiagnostics { get; private set; }

    /// <summary>現在の文書の ToText() の結果（保存イメージ・「変更あり」の判定に使う）。</summary>
    internal string CurrentText { get; private set; }

    /// <summary>保存していない変更があるか（基本設計書 6-11）。元に戻して開いた時点と同じ内容になれば false に戻る。</summary>
    internal bool IsModified => CurrentText != _savedText;

    /// <summary>元に戻せる履歴があるか。</summary>
    internal bool CanUndo => _history.CanUndo;

    /// <summary>
    /// ファイルを開く（基本設計書 6-1）。エラーを含むファイルも例外にせずに開き、診断情報を <see cref="FileDiagnostics"/> に保持する。
    /// 大きなファイルでも画面が止まらないよう、読み込みと保存イメージの作成は別のスレッドで行う（基本設計書 7-6）。
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> が null。</exception>
    /// <remarks>
    /// ファイルの読み込みに失敗した場合（ファイルがない、アクセス権がない等）は、ライブラリの例外がそのまま伝わり、現在の状態は変わらない。
    /// 状態の置き換えは、呼び出し元のスレッド（画面のスレッド）に戻ってから行う。
    /// </remarks>
    internal async Task OpenFileAsync(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        var loaded = await Task.Run(() =>
        {
            var document = LfcDocument.Load(path, LoadOptions);
            return (Document: document, FullPath: Path.GetFullPath(path), Text: document.ToText());
        });
        ReplaceDocument(loaded.Document, loaded.FullPath, loaded.Document.Diagnostics, loaded.Text);

        // エラーの行は読み込まれていないため、このファイルに上書きするとエラーの行が失われる（要件定義書 4-3）
        _fileWithUnsavedErrorLines = HasErrors(loaded.Document.Diagnostics) ? loaded.FullPath : null;
    }

    /// <summary>
    /// 文書をファイルに保存する（基本設計書 6-8）。文字コード・改行コードはライブラリの仕様（UTF-8 BOMなし、LF）による。
    /// 大きな文書でも画面が止まらないよう、書き込みは別のスレッドで行う（基本設計書 7-6）。
    /// 保存すると、保存先を <see cref="FilePath"/> とし、「変更あり」を解除し、診断情報を保存した内容のものにする。元に戻す履歴は変えない。
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> が null。</exception>
    /// <remarks>
    /// 書き込みに失敗した場合（フォルダがない、アクセス権がない等）は、ライブラリの例外がそのまま伝わり、現在の状態は変わらない。
    /// 書き込み中は文書を変更しないこと（呼び出し元は、保存中に編集できないようにする）。
    /// </remarks>
    internal async Task SaveFileAsync(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        var document = Document;
        var text = CurrentText;
        var (fullPath, diagnostics) = await Task.Run(() =>
        {
            document.Save(path);

            // 保存した内容を読み込んだときの診断情報。開いたときのエラーの行は保存されていないため、
            // 開いた時点の診断情報を残すと、ファイルにないエラーを表示し続けてしまう（基本設計書 6-8）
            var savedDiagnostics = LfcDocument.Parse(text, LoadOptions).Diagnostics;
            return (Path.GetFullPath(path), savedDiagnostics);
        });

        FilePath = fullPath;
        FileDiagnostics = diagnostics;
        _savedText = text;
        if (_fileWithUnsavedErrorLines is not null && IsSamePath(fullPath, _fileWithUnsavedErrorLines))
        {
            // 上書きしたことで、元のファイルからエラーの行はすでに失われている。以降は確認しない
            _fileWithUnsavedErrorLines = null;
        }
    }

    /// <summary>
    /// 保存先 <paramref name="path"/> に保存すると、エラーを含む状態で開いた元のファイルからエラーの行が失われるか（基本設計書 6-8、M03）。
    /// エラーを含むファイルを開いた後、まだそのファイルに上書き保存していない場合に true。
    /// </summary>
    internal bool NeedsErrorLossConfirmation(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return _fileWithUnsavedErrorLines is not null && IsSamePath(Path.GetFullPath(path), _fileWithUnsavedErrorLines);
    }

    /// <summary>空の文書を作る（基本設計書 6-2）。</summary>
    internal void CreateNewDocument()
    {
        var document = LfcDocument.CreateEmpty();
        ReplaceDocument(document, null, Array.Empty<LfcDiagnostic>(), document.ToText());
    }

    /// <summary>セクションが文書に存在するか（グローバルセクションは、キーを持つ場合などに存在する）。</summary>
    internal bool SectionExists(string section)
    {
        ArgumentNullException.ThrowIfNull(section);

        foreach (var name in Document.Sections)
        {
            if (name == section)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>キーが文書に存在するか。</summary>
    internal bool KeyExists(string section, string key) => Document.TryGet(section, key, out _);

    /// <summary>
    /// 既存のキーの値を置き換える（基本設計書 6-3）。キーの位置とコメントは維持される。
    /// </summary>
    /// <exception cref="KeyNotFoundException">セクションまたはキーが存在しない。</exception>
    /// <exception cref="ArgumentException">値が0件、または LFC として書き出せない値（NaN 等）。文書は変わらない。</exception>
    internal void SetValue(string section, string key, IReadOnlyList<LfcValue> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (!KeyExists(section, key))
        {
            throw new KeyNotFoundException($"セクション '{section}' にキー '{key}' がありません。");
        }

        var array = CopyToArray(values);
        ApplyEditWithHistory(document => document.Set(section, key, array));
    }

    /// <summary>
    /// キーをセクションの末尾に追加する（基本設計書 6-4）。セクションがなければ作成する。
    /// </summary>
    /// <exception cref="InvalidOperationException">同じ名前のキーが既にある（ライブラリの Set は上書きしてしまうため、追加としては扱わない）。</exception>
    /// <exception cref="ArgumentException">LFC として書き出せない名前・値。文書は変わらない。</exception>
    internal void AddKey(string section, string key, IReadOnlyList<LfcValue> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (KeyExists(section, key))
        {
            throw new InvalidOperationException($"セクション '{section}' にキー '{key}' は既に存在します。");
        }

        var array = CopyToArray(values);
        ApplyEditWithHistory(document => document.Set(section, key, array));
    }

    /// <summary>キーを、付いていたコメントごと削除する（基本設計書 6-5）。</summary>
    /// <returns>削除した場合は true。キーがなかった場合は false（文書も履歴も変わらない）。</returns>
    internal bool RemoveKey(string section, string key)
    {
        if (!KeyExists(section, key))
        {
            return false;
        }

        ApplyEditWithHistory(document => document.Remove(section, key));
        return true;
    }

    /// <summary>セクションを末尾に追加する（基本設計書 6-6）。</summary>
    /// <returns>追加した場合は true。既にあった場合は false（文書も履歴も変わらない）。</returns>
    /// <exception cref="ArgumentException">LFC として書き出せない名前。文書は変わらない。</exception>
    internal bool AddSection(string section)
    {
        if (SectionExists(section))
        {
            return false;
        }

        ApplyEditWithHistory(document => document.AddSection(section));
        return true;
    }

    /// <summary>セクションを、含まれる全てのキーごと削除する（基本設計書 6-7）。</summary>
    /// <returns>削除した場合は true。セクションがなかった場合は false（文書も履歴も変わらない）。</returns>
    internal bool RemoveSection(string section)
    {
        if (!SectionExists(section))
        {
            return false;
        }

        ApplyEditWithHistory(document => document.RemoveSection(section));
        return true;
    }

    /// <summary>
    /// 直前の編集を元に戻す（基本設計書 6-9）。履歴のテキストから文書を作り直すため、
    /// 削除したキー・セクションも、元の位置とコメントを含めて戻る。診断情報は変えない。
    /// </summary>
    /// <exception cref="InvalidOperationException">元に戻せる履歴がない。</exception>
    internal void UndoLastEdit()
    {
        var text = _history.TakeLatestText();
        Document = LfcDocument.Parse(text, LoadOptions);
        CurrentText = Document.ToText();
    }

    /// <summary>
    /// 現在の文書を履歴に記録してから変更する。ライブラリが例外を送出した場合（文書は変わらない）は、記録した履歴を取り消す。
    /// </summary>
    private void ApplyEditWithHistory(Action<LfcDocument> change)
    {
        _history.AddTextBeforeEdit(CurrentText);
        try
        {
            change(Document);
        }
        catch
        {
            _history.TakeLatestText();
            throw;
        }
        CurrentText = Document.ToText();
    }

    private void ReplaceDocument(LfcDocument document, string? filePath, IReadOnlyList<LfcDiagnostic> diagnostics, string text)
    {
        Document = document;
        FilePath = filePath;
        FileDiagnostics = diagnostics;
        CurrentText = text;
        _savedText = text;
        _fileWithUnsavedErrorLines = null;
        _history.ClearAll();
    }

    private static bool HasErrors(IReadOnlyList<LfcDiagnostic> diagnostics)
    {
        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.Severity == LfcDiagnosticSeverity.Error)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsSamePath(string fullPath1, string fullPath2) => string.Equals(fullPath1, fullPath2, PathComparison);

    private static LfcValue[] CopyToArray(IReadOnlyList<LfcValue> values)
    {
        var array = new LfcValue[values.Count];
        for (var i = 0; i < array.Length; i++)
        {
            array[i] = values[i];
        }
        return array;
    }
}
