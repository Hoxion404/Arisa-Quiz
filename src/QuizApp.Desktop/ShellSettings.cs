using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private string L(string chinese, string english, string? japanese = null) => _settings.Language switch
    {
        "ja" => japanese ?? UiStrings.Text(chinese), "en" => english, _ => chinese
    };
    private static string InterfaceText(string source) => UiStrings.Text(source);

    private void ApplyShellControls()
    {
        UiStrings.Language = _settings.Language;
        ArisaToggle.IsChecked = _settings.ShowArisa;
        ArisaToggle.IsEnabled = LanguageButton.IsEnabled = TimerButton.IsEnabled = _settingsAvailable;
        ArisaToggle.Content = L("显示 Arisa", "Show Arisa");
        LanguageButton.Content = L("语言", "Language");
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(L("zh-CN", "en-US", "ja-JP"));
        Title = "Arisa Quiz";
        AppSubtitle.Text = L("离线练习工作台", "Offline practice");
        LocalModeLabel.Text = L("本地模式", "Local mode");
        LocalModeDetail.Text = L("题目与练习数据保存在此设备。", "Question banks and practice data stay on this device.");
        foreach (var button in Navigation.Children.OfType<Button>())
        {
            var section = (string)button.Tag;
            var icon = ((string)button.Content)[0];
            button.Content = $"{icon}　{InterfaceText(section)}";
            AutomationProperties.SetName(button, InterfaceText(section));
        }
        UpdateArisaSidebar();
        UpdatePomodoroDisplay();
    }

    private void UpdateArisaSidebar()
    {
        ArisaSidebarPortrait.Visibility = _settings.ShowArisa && _page is not ("练习" or "开始刷题")
            ? Visibility.Visible : Visibility.Collapsed;
        UpdatePageDecoration();
    }

    private async void ArisaToggle_Click(object sender, RoutedEventArgs e)
    {
        var show = ArisaToggle.IsChecked == true;
        await _practiceTransitionGate.WaitAsync();
        try
        {
            if (_closeAttemptRunning) return;
            var saved = await SaveSettingsAsync(_settings with { ShowArisa = show });
            if (saved.IsSuccess) _settings = saved.Data!;
            else
            {
                ArisaToggle.IsChecked = _settings.ShowArisa;
                ShowError(saved.Error!);
            }
            UpdateArisaSidebar();
        }
        finally { _practiceTransitionGate.Release(); }
    }

    private void LanguageButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = LanguageButton, Placement = PlacementMode.Bottom };
        foreach (var (code, label) in new[] { ("zh-CN", "简体中文"), ("en", "English"), ("ja", "日本語") })
        {
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = _settings.Language == code };
            item.Click += async (_, _) => await ChangeLanguageAsync(code);
            menu.Items.Add(item);
        }
        LanguageButton.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private async Task ChangeLanguageAsync(string code)
    {
        await _practiceTransitionGate.WaitAsync();
        try
        {
            if (_closeAttemptRunning || _settings.Language == code) return;
            if (_page == "练习" && !_readOnlyHistory && !await FlushDraftAsync()) return;
            var saved = await SaveSettingsAsync(_settings with { Language = code });
            if (!saved.IsSuccess) { ShowError(saved.Error!); return; }
            _settings = saved.Data!;
            ApplyTheme();
            ApplyShellControls();
            if (_conversionGuideOpen) ShowContent(BuildManualConversionGuidePage());
            else await ShowPageAsync(_page, focusContent: false);
        }
        finally { _practiceTransitionGate.Release(); }
    }
}
