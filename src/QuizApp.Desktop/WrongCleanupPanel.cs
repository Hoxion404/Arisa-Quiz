using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using QuizApp.Contracts;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private async Task<StackPanel> BuildWrongCleanupAsync(SessionView session, Func<Task>? onChanged = null)
    {
        var panel = new StackPanel { Name = "ReviewCleanup", Margin = new Thickness(0,8,0,10) };
        var tools = new WrapPanel();
        var status = FeedbackText("");
        status.Foreground = (Brush)FindResource("MutedBrush");
        var remove = new Button { Name = "RemoveCorrect", Style = (Style)FindResource("PrimaryButton"),
            Margin = new Thickness(0,0,10,6), IsEnabled = false };
        var undo = new Button { Name = "UndoCleanup", Margin = remove.Margin, Visibility = Visibility.Collapsed };
        tools.Children.Add(remove);
        tools.Children.Add(undo);
        panel.Children.Add(tools);
        panel.Children.Add(status);
        void Refresh(WrongCleanup counts)
        {
            int n = counts.Eligible, u = counts.Undoable;
            remove.Content = L($"移除本轮答对的错题（{n}）",$"Remove correct answers from Mistakes ({n})",$"今回正解した問題をノートから外す（{n}）");
            remove.IsEnabled = n > 0;
            undo.Content = L($"撤销移除（{u}）",$"Undo removal ({u})",$"元に戻す（{u}）");
            undo.Visibility = u > 0 ? Visibility.Visible : Visibility.Collapsed;
            status.Text = u > 0
                ? L($"已从错题本移除 {u} 题，作答记录已保留。",$"Removed {u} from Mistakes. Answer history kept.",$"{u} 問を外しました。解答履歴は残っています。")
                : n > 0 ? L("只从错题本移除，保留作答记录。","Only removes entries from Mistakes. Answer history is kept.","解答履歴は残ります。")
                : L("本轮没有可移除的错题。","No eligible mistakes in this round.","今回外せる問題はありません。");
        }

        async Task Apply(WrongCleanupAction action)
        {
            if (!panel.IsEnabled || _closeAttemptRunning || !_practiceTransitionGate.Wait(0)) return;
            panel.IsEnabled = false;
            try
            {
                var result = await _services.Practice.CleanupWrongAsync(session.SessionId,action);
                if (!result.IsSuccess)
                {
                    status.Text = L("未能更新错题本，请重新打开本轮结果。","Could not update Mistakes. Reopen these results.","更新できませんでした。結果を開き直してください。");
                    return;
                }
                Refresh(result.Data!);
                if (action == WrongCleanupAction.Undo && result.Data!.Changed > 0)
                    status.Text = L("已撤销移除，错题已恢复。","Removal undone. Mistakes restored.","元に戻しました。");
                if (result.Data!.Changed > 0 && onChanged is not null)
                    await onChanged();
            }
            finally { panel.IsEnabled = true; _practiceTransitionGate.Release(); }
        }
        remove.Click += async (_,_) => await Apply(WrongCleanupAction.Remove);
        undo.Click += async (_,_) => await Apply(WrongCleanupAction.Undo);
        var preview = await _services.Practice.CleanupWrongAsync(session.SessionId,WrongCleanupAction.Preview);
        Refresh(preview.Data ?? new WrongCleanup(0,0,0));
        if (!preview.IsSuccess) status.Text = L("无法核对错题，请重新打开本轮结果。","Could not check Mistakes. Reopen these results.","確認できませんでした。結果を開き直してください。");
        return panel;
    }
}
