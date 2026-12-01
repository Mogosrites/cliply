using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace Cliply.App.Infrastructure;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected void RaiseAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}

public sealed class RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null) : ICommand
{
    public RelayCommand(Action execute) : this(_ => execute()) { }
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => canExecute?.Invoke(parameter) ?? true;
    public void Execute(object? parameter) => execute(parameter);
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>Formatting helpers for the UI (culture aware).</summary>
public static class Fmt
{
    public static string Bytes(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        int u = 0;
        while (bytes >= 1024 && u < units.Length - 1) { bytes /= 1024; u++; }
        return u <= 1 ? $"{bytes:0} {units[u]}" : bytes >= 100 ? $"{bytes:0} {units[u]}" : $"{bytes:0.0} {units[u]}";
    }

    public static string Duration(double seconds)
    {
        if (seconds <= 0) return "0:00";
        var t = TimeSpan.FromSeconds(Math.Round(seconds));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
    }

    public static string Date(DateTime d)
    {
        var today = DateTime.Today;
        string time = d.ToString("t", CultureInfo.CurrentCulture);
        if (d.Date == today) return (Strings.IsGerman ? "Heute, " : "Today, ") + time;
        if (d.Date == today.AddDays(-1)) return (Strings.IsGerman ? "Gestern, " : "Yesterday, ") + time;
        return d.ToString("d", CultureInfo.CurrentCulture) + ", " + time;
    }

    public static string Percent(double v) => $"{v:0} %";

    public static string Count(int clips) => clips == 1 ? "1 Clip" : $"{clips:N0} Clips";
}
