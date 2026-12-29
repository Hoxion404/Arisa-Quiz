using System.Windows.Controls;
using Microsoft.Win32;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private async Task ExportAllDataAsync(Button button)
    {
        if (!_practiceTransitionGate.Wait(0)) return;
        button.IsEnabled = false;
        try
        {
            var dialog = new SaveFileDialog
            {
                Title = L("导出全部数据", "Export all data", "すべてのデータをエクスポート"),
                Filter = "ZIP (*.zip)|*.zip", DefaultExt = ".zip", AddExtension = true,
                FileName = $"Arisa-Quiz-Data-{DateTime.Now:yyyyMMdd-HHmm}.zip"
            };
            if (dialog.ShowDialog(this) != true) return;
            var result = await _services.Export.ExportDataAsync(dialog.FileName);
            if (result.IsSuccess)
                ShowMessage(result.Data!, L("数据已导出", "Data exported", "エクスポートが完了しました"));
            else ShowError(result.Error!);
        }
        finally
        {
            button.IsEnabled = true;
            _practiceTransitionGate.Release();
        }
    }
}
