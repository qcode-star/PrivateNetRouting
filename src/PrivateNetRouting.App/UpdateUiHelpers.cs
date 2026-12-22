using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using PrivateNetRouting.App.Localization;

namespace PrivateNetRouting.App;

/// <summary>The detail + hint lines of an update window, surviving a language change.</summary>
internal sealed class DetailHintState(TextBlock detailText, TextBlock hintText)
{
    private string? _detailKey;
    private object?[] _detailArgs = [];
    private string _detailDirect = "";
    private string? _hintKey;
    private object?[] _hintArgs = [];
    private string _hintDirect = "";

    public void SetDetailKey(string key, params object?[] args)
    {
        _detailKey = key;
        _detailArgs = args;
        _detailDirect = "";
        Refresh();
    }

    public void SetDetailDirect(string text)
    {
        _detailKey = null;
        _detailDirect = text;
        Refresh();
    }

    public void SetHintKey(string key, params object?[] args)
    {
        _hintKey = key;
        _hintArgs = args;
        _hintDirect = "";
        Refresh();
    }

    public void SetHintDirect(string text)
    {
        _hintKey = null;
        _hintDirect = text;
        Refresh();
    }

    public void Refresh()
    {
        detailText.Inlines.Clear();
        if (_detailKey is not null)
        {
            detailText.Inlines.AddRange(FormattedRuns.Build(_detailKey, _detailArgs));
        }
        else
        {
            detailText.Inlines.Add(new Run(_detailDirect));
        }

        hintText.Text = _hintKey is not null ? Loc.F(_hintKey, _hintArgs) : _hintDirect;
    }
}

/// <summary>The progress bar + percentage of an update window.</summary>
internal static class UpdateProgressUi
{
    public static void Show(ProgressBar progress, TextBlock text, FrameworkElement area, bool visible)
    {
        _ = progress;
        _ = text;
        area.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public static void Set(ProgressBar progress, TextBlock text, double percent)
    {
        progress.IsIndeterminate = false;
        progress.Value = percent;
        text.Text = $"{percent:0} %";
    }

    public static void SetUnknown(ProgressBar progress, TextBlock text)
    {
        progress.IsIndeterminate = true;
        text.Text = "";
    }
}

/// <summary>The auto-close countdown after a successful installation.</summary>
internal sealed class AutoCloseCountdown
{
    private readonly TextBlock _target;
    private readonly int _seconds;
    private readonly Action _expired;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _left;

    public AutoCloseCountdown(TextBlock target, int seconds, Action expired)
    {
        _target = target;
        _seconds = seconds;
        _expired = expired;
        _timer.Tick += (_, _) => Tick();
    }

    public bool IsRunning => _timer.IsEnabled;

    public void Start()
    {
        _left = _seconds;
        _timer.Start();
        Refresh();
    }

    public void Cancel()
    {
        if (!_timer.IsEnabled)
        {
            return;
        }

        _timer.Stop();
        Refresh();
    }

    public void Stop() => _timer.Stop();

    public void Refresh()
    {
        _target.Visibility = IsRunning ? Visibility.Visible : Visibility.Collapsed;
        if (IsRunning)
        {
            _target.Inlines.Clear();
            _target.Inlines.AddRange(FormattedRuns.Build("Update.AutoCloseFmt", FormattedRuns.Pad(_left, 2)));
        }
    }

    private void Tick()
    {
        _left--;
        if (_left <= 0)
        {
            _timer.Stop();
            _expired();
            return;
        }

        Refresh();
    }
}
