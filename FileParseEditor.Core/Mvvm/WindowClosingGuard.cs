using System.ComponentModel;

namespace FileParseEditor.Core.Mvvm;

/// <summary>
/// ウィンドウを閉じる前の確認（非同期）と、ウィンドウの Closing イベントの扱い（基本設計書 8-5）。
/// </summary>
/// <remarks>
/// WPF では、Closing イベントの処理中に Close を呼ぶと例外（InvalidOperationException）になる。
/// 確認の結果がその場で決まった場合（変更なし、「いいえ」「キャンセル」）は、同じ Closing イベントの中で
/// 閉じる・閉じないを決め、Close は呼ばない。保存のように時間のかかる処理を待つ場合だけ、いったん閉じるのを取り消し、
/// 終わってから改めて閉じるよう依頼する（そのときの Closing イベントでは、もう確認しない）。
/// </remarks>
public sealed class WindowClosingGuard
{
    private readonly Func<Task<bool>> _confirmCloseAsync;
    private readonly Action _requestClose;

    // 確認が済み、閉じてよいと分かったか（改めて閉じるときの Closing イベントで、もう一度確認しないため）
    private bool _closeConfirmed;

    /// <param name="confirmCloseAsync">閉じてよいかを確認する処理。閉じてよい場合は true を返す。</param>
    /// <param name="requestClose">
    /// 改めてウィンドウを閉じる処理。Closing イベントの処理が終わってから閉じるよう、
    /// 画面のスレッドに後で実行させる形（WPF では Dispatcher.InvokeAsync）で渡す。
    /// </param>
    public WindowClosingGuard(Func<Task<bool>> confirmCloseAsync, Action requestClose)
    {
        ArgumentNullException.ThrowIfNull(confirmCloseAsync);
        ArgumentNullException.ThrowIfNull(requestClose);
        _confirmCloseAsync = confirmCloseAsync;
        _requestClose = requestClose;
    }

    /// <summary>
    /// ウィンドウの Closing イベントから呼び出す。<paramref name="e"/> の Cancel は、最初の await より前（Closing イベントの中）で決まる。
    /// </summary>
    /// <returns>確認（と保存）が終わるまでを表す Task。確認中の例外は、この Task から伝わる。</returns>
    public async Task HandleClosingAsync(CancelEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);

        if (_closeConfirmed)
        {
            return;   // 確認が済んだ後に、改めて閉じているところ
        }

        var confirmation = _confirmCloseAsync();
        if (confirmation.IsCompleted)
        {
            // 結果がその場で決まった場合は、この Closing イベントのまま閉じる・閉じないを決める（Close は呼ばない）
            e.Cancel = !await confirmation;
            return;
        }

        // 保存などを待つ場合は、いったん閉じるのを取り消し、終わってから改めて閉じる
        e.Cancel = true;
        if (await confirmation)
        {
            _closeConfirmed = true;
            _requestClose();
        }
    }
}
