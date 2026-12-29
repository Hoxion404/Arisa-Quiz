using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Media;
using System.Windows;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private SoundPlayer? _correctSound;

    private void PlayCorrectSound()
    {
        if (!_settings.CorrectSoundEnabled || !IsActive || WindowState == WindowState.Minimized || _closeAttemptRunning) return;
        try
        {
            if (_correctSound is null)
            {
                using var embedded = typeof(MainWindow).Assembly.GetManifestResourceStream("QuizApp.Desktop.Resources.Correct.wav");
                if (embedded is null) return;
                using var buffer = new MemoryStream();
                embedded.CopyTo(buffer);
                _correctSound = new SoundPlayer(new MemoryStream(buffer.ToArray()));
            }
            _correctSound.Play();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception or TimeoutException)
        {
            Trace.TraceWarning("Correct answer sound could not play: {0}", error.Message);
        }
    }
}
