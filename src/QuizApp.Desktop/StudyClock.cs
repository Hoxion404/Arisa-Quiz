using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using QuizApp.Contracts;

namespace QuizApp.Desktop;

public partial class MainWindow
{
    private readonly Stopwatch _studyWatch = new();
    private readonly Dictionary<(string Session, DateOnly Day), long> _studyPending = [];
    private DispatcherTimer? _studyTimer;
    private string? _studySession;
    private bool _writingStudyTime;

    private void RefreshStudyClock()
    {
        var next = IsActive && WindowState != WindowState.Minimized && _page == "练习" && !_readOnlyHistory && !_closeAttemptRunning
            && _activeSession?.Session is { State: SessionState.InProgress, ExamDeadlineUtc: null } session ? session.SessionId : null;
        if (next == _studySession) return;
        CollectStudyTime();
        _studySession = next;
        if (next is not null)
        {
            _studyWatch.Restart();
            if (_studyTimer is null)
            {
                _studyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                _studyTimer.Tick += async (_, _) => { CollectStudyTime(); await SaveStudyTimeAsync(); };
            }
            _studyTimer.Start();
        }
        else _studyWatch.Reset();
    }

    private void CollectStudyTime()
    {
        if (_studySession is not { } id || !_studyWatch.IsRunning) return;
        var elapsed = Math.Min(_studyWatch.ElapsedMilliseconds, 10_000);
        _studyWatch.Restart();
        var end = DateTimeOffset.UtcNow;
        var cursor = end.AddMilliseconds(-elapsed);
        while (elapsed > 0)
        {
            var day = DateOnly.FromDateTime(cursor.LocalDateTime);
            var nextMidnight = day.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime();
            var part = Math.Clamp((long)(nextMidnight - cursor.UtcDateTime).TotalMilliseconds, 1, elapsed);
            var key = (id, day);
            _studyPending[key] = _studyPending.GetValueOrDefault(key) + part;
            elapsed -= part;
            cursor = cursor.AddMilliseconds(part);
        }
    }

    private async Task SaveStudyTimeAsync()
    {
        if (_writingStudyTime) return;
        _writingStudyTime = true;
        try
        {
            foreach (var (key, time) in _studyPending.ToArray())
            {
                var result = await _services.Records.RecordPracticeTimeAsync(new(key.Session, key.Day, time));
                if (result.IsSuccess)
                {
                    var remaining = _studyPending.GetValueOrDefault(key) - time;
                    if (remaining > 0) _studyPending[key] = remaining;
                    else _studyPending.Remove(key);
                }
            }
        }
        finally
        {
            _writingStudyTime = false;
            if (_studySession is null && _studyPending.Count == 0) _studyTimer?.Stop();
        }
    }

    private static string ClockDuration(long milliseconds)
    {
        var seconds = Math.Max(0, milliseconds / 1000);
        return string.Create(CultureInfo.InvariantCulture, $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}");
    }
}
