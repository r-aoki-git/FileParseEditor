using System.ComponentModel;
using FileParseEditor.Core.Mvvm;
using FileParseEditor.Core.Services;
using FileParseEditor.Core.ViewModels;
using FileParseEditor.Tests.Helpers;

namespace FileParseEditor.Tests.Mvvm;

/// <summary>
/// WindowClosingGuard：ウィンドウを閉じる前の確認と Closing イベントの扱いのテスト（基本設計書 8-5）。
/// WPF と同じく「Closing イベントの処理中に Close を呼ぶと例外」になる偽のウィンドウ（<see cref="FakeWindow"/>）で確認する。
/// </summary>
public class WindowClosingGuardTests : IDisposable
{
    private readonly TemporaryDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    // ---- 確認の結果がその場で決まる場合 ----

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ImmediateAnswer_DecidesInSameClosingEvent_WithoutCallingClose(bool canClose, bool expectedCancel)
    {
        var window = new FakeWindow(() => Task.FromResult(canClose));

        await window.CloseAsync();

        Assert.Equal(expectedCancel, window.LastCancel);
        Assert.Equal(0, window.CloseRequestCount);   // Closing の中で Close を呼ばない
        Assert.Equal(!expectedCancel, window.IsClosed);
    }

    // ---- 保存などを待つ場合 ----

    [Fact]
    public async Task PendingAnswer_CancelsFirst_ThenClosesAfterConfirmation_WithoutAskingAgain()
    {
        var gate = new TaskCompletionSource<bool>();
        var confirmations = 0;
        var window = new FakeWindow(() => { confirmations++; return gate.Task; });

        var closing = window.CloseAsync();
        Assert.True(window.LastCancel);           // いったん閉じるのを取り消す
        Assert.False(window.IsClosed);

        gate.SetResult(true);
        await closing;

        Assert.Equal(1, window.CloseRequestCount);   // 確認が終わってから、改めて閉じる
        Assert.True(window.IsClosed);
        Assert.Equal(1, confirmations);              // 改めて閉じるときは確認しない
    }

    [Fact]
    public async Task PendingAnswer_False_StaysOpen()
    {
        var gate = new TaskCompletionSource<bool>();
        var window = new FakeWindow(() => gate.Task);

        var closing = window.CloseAsync();
        gate.SetResult(false);
        await closing;

        Assert.True(window.LastCancel);
        Assert.Equal(0, window.CloseRequestCount);
        Assert.False(window.IsClosed);
    }

    [Fact]
    public async Task StayedOpen_AsksAgainNextTime()
    {
        var answers = new Queue<bool>(new[] { false, true });
        var window = new FakeWindow(() => Task.FromResult(answers.Dequeue()));

        await window.CloseAsync();
        Assert.False(window.IsClosed);

        await window.CloseAsync();
        Assert.True(window.IsClosed);
    }

    [Fact]
    public async Task ExceptionInConfirmation_IsPropagated()
    {
        var window = new FakeWindow(() => throw new InvalidOperationException("確認で失敗"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => window.CloseAsync());
    }

    [Fact]
    public void NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => new WindowClosingGuard(null!, () => { }));
        Assert.Throws<ArgumentNullException>(() => new WindowClosingGuard(() => Task.FromResult(true), null!));
    }

    // ---- MainViewModel と組み合わせた場合（機能テスト F-23 の不具合） ----

    [Theory]
    [InlineData(SaveChangesChoice.Discard, true)]   // 「いいえ」：保存せずに閉じる
    [InlineData(SaveChangesChoice.Cancel, false)]   // 「キャンセル」：閉じない
    public async Task MainViewModel_ModifiedDocument_DiscardOrCancel_DoesNotCallCloseDuringClosing(SaveChangesChoice choice, bool expectedClosed)
    {
        var (viewModel, messages, path) = await CreateModifiedViewModelAsync();
        messages.SaveChangesAnswers.Enqueue(choice);
        var window = new FakeWindow(viewModel.ConfirmCloseWindowAsync);

        await window.CloseAsync();   // 修正前は、Closing の中で Close を呼んで例外になっていた

        Assert.Equal(expectedClosed, window.IsClosed);
        Assert.Equal(0, window.CloseRequestCount);
        Assert.Equal("[S]\nK = 1\n", await File.ReadAllTextAsync(path));   // 保存していない
    }

    [Fact]
    public async Task MainViewModel_UnmodifiedDocument_ClosesWithoutAsking()
    {
        var viewModel = new MainViewModel(new FakeFileDialogService(), new FakeMessageService(), new FakeInputDialogService());
        var window = new FakeWindow(viewModel.ConfirmCloseWindowAsync);

        await window.CloseAsync();

        Assert.True(window.IsClosed);
    }

    [Fact]
    public async Task MainViewModel_ModifiedDocument_Save_ClosesAfterSaving()
    {
        var (viewModel, messages, path) = await CreateModifiedViewModelAsync();
        messages.SaveChangesAnswers.Enqueue(SaveChangesChoice.Save);
        var window = new FakeWindow(viewModel.ConfirmCloseWindowAsync);

        await window.CloseAsync();

        Assert.True(window.IsClosed);
        Assert.Equal("[S]\nK = 2\n", await File.ReadAllTextAsync(path));
    }

    private async Task<(MainViewModel ViewModel, FakeMessageService Messages, string Path)> CreateModifiedViewModelAsync()
    {
        var messages = new FakeMessageService();
        var viewModel = new MainViewModel(new FakeFileDialogService(), messages, new FakeInputDialogService());
        var path = _dir.WriteText("a.lfc", "[S]\nK = 1\n");
        await viewModel.OpenDroppedFilesAsync(new[] { path });
        viewModel.SelectedSection = viewModel.Sections.Single(s => s.Name == "S");
        viewModel.SelectedKey = viewModel.Keys.Single();
        viewModel.EditingValueText = "2";
        viewModel.ApplyEditingValueCommand.Execute(null);
        return (viewModel, messages, path);
    }

    /// <summary>
    /// WPF の Window と同じく、Closing イベントの処理中に Close を呼ぶと例外になる偽のウィンドウ。
    /// 改めて閉じる依頼（requestClose）は、Closing イベントが終わってから実行する。
    /// </summary>
    private sealed class FakeWindow
    {
        private readonly WindowClosingGuard _guard;
        private bool _inClosingEvent;

        internal FakeWindow(Func<Task<bool>> confirmCloseAsync)
        {
            _guard = new WindowClosingGuard(confirmCloseAsync, () =>
            {
                CloseRequestCount++;
                if (_inClosingEvent)
                {
                    throw new InvalidOperationException("Closing イベントの処理中に Close を呼ぶことはできません（WPF と同じ）");
                }
                _pendingClose = CloseAsync();
            });
        }

        private Task? _pendingClose;

        internal bool LastCancel { get; private set; }

        internal int CloseRequestCount { get; private set; }

        internal bool IsClosed { get; private set; }

        /// <summary>閉じるボタンを押したとき（Close の呼び出し）と同じ流れ：Closing イベントを発生させ、取り消されなければ閉じる。</summary>
        internal async Task CloseAsync()
        {
            var e = new CancelEventArgs();
            _inClosingEvent = true;
            Task handling;
            try
            {
                handling = _guard.HandleClosingAsync(e);   // Closing イベントの処理（最初の await まで）
            }
            finally
            {
                _inClosingEvent = false;
            }

            LastCancel = e.Cancel;
            if (!e.Cancel)
            {
                IsClosed = true;
            }

            await handling;   // 確認・保存の残りの処理（Closing イベントの後で続く）
            if (_pendingClose is not null)
            {
                await _pendingClose;
            }
        }
    }
}
