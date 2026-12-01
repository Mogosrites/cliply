using Cliply.App.Infrastructure;
using Cliply.Core.Hotkeys;
using Cliply.Core.Interop;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace Cliply.App.Controls;

/// <summary>
/// Records a global hotkey: click, press the combination. Del clears, Esc cancels.
/// While recording, Cliply's own hotkeys are suspended so the current combination can be re-entered.
/// </summary>
public sealed partial class HotkeyBox : UserControl
{
    public static readonly DependencyProperty GestureProperty =
        DependencyProperty.Register(nameof(Gesture), typeof(string), typeof(HotkeyBox), new PropertyMetadata("", (d, _) => ((HotkeyBox)d).UpdateText()));

    private readonly Button _button = new() { MinWidth = 200, HorizontalContentAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _text = new();
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 260, Visibility = Visibility.Collapsed };
    private bool _listening;

    public string Gesture { get => (string)GetValue(GestureProperty); set => SetValue(GestureProperty, value); }
    public HotkeyAction Action { get; set; }
    /// <summary>Returns the name of another action already using the gesture (or null).</summary>
    public Func<string, string?>? DuplicateCheck { get; set; }

    public HotkeyBox()
    {
        var keyIcon = new FontIcon { Glyph = "", FontSize = 14 };
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(keyIcon);
        content.Children.Add(_text);
        _button.Content = content;
        _button.Click += (_, _) => StartListening();
        _button.PreviewKeyDown += OnKeyDown;
        _button.LostFocus += (_, _) => { if (_listening) StopListening(); };
        _error.Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        _error.Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
        var panel = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
        panel.Children.Add(_button);
        panel.Children.Add(_error);
        Content = panel;
        UpdateText();
    }

    private void StartListening()
    {
        _listening = true;
        _error.Visibility = Visibility.Collapsed;
        AppHost.SuspendHotkeys();
        _text.Text = Strings.Get("Set.HotkeyListening");
        _button.Focus(FocusState.Programmatic);
    }

    private void StopListening()
    {
        _listening = false;
        AppHost.ApplyHotkeys();
        UpdateText();
    }

    private void UpdateText()
    {
        if (_listening) return;
        _text.Text = HotkeyGesture.Parse(Gesture).ToDisplayString(Strings.IsGerman);
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_listening) return;
        e.Handled = true;
        var key = e.Key;
        if (key == VirtualKey.Escape) { StopListening(); return; }
        if (key is VirtualKey.Delete or VirtualKey.Back)
        {
            Gesture = "";
            StopListening();
            return;
        }

        uint mods = 0;
        if (IsDown(VirtualKey.Control)) mods |= Native.MOD_CONTROL;
        if (IsDown(VirtualKey.Menu)) mods |= Native.MOD_ALT;
        if (IsDown(VirtualKey.Shift)) mods |= Native.MOD_SHIFT;
        if (IsDown(VirtualKey.LeftWindows) || IsDown(VirtualKey.RightWindows)) mods |= Native.MOD_WIN;

        if (HotkeyGesture.IsModifierKey((uint)key) || key is VirtualKey.LeftWindows or VirtualKey.RightWindows)
        {
            _text.Text = new HotkeyGesture(mods, 0).ToDisplayString(Strings.IsGerman).Replace(Strings.IsGerman ? " + Nicht belegt" : " + Not set", " + …");
            return;
        }

        bool isFunctionKey = key >= VirtualKey.F1 && key <= VirtualKey.F24;
        if (mods == 0 && !isFunctionKey)
        {
            ShowError(Strings.Get("Set.HotkeyNeedsModifier"));
            return;
        }

        var gesture = new HotkeyGesture(mods, (uint)key);
        string text = gesture.ToString();
        string? duplicate = DuplicateCheck?.Invoke(text);
        if (duplicate != null)
        {
            ShowError(duplicate);
            return;
        }
        if (!AppHost.Hotkeys.IsAvailable(gesture, Action))
        {
            ShowError(Strings.Get("Set.HotkeyTaken"));
            return;
        }
        Gesture = text;
        StopListening();
    }

    private void ShowError(string message)
    {
        _error.Text = message;
        _error.Visibility = Visibility.Visible;
    }
}
