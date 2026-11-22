using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DNVViewer.Core;

namespace DNVViewer.Views;

internal sealed record PasswordAnswer(string Password, bool Remember, bool ReadOnly);

/// <summary> Okna dialogowe jako nakładka w oknie głównym (spójny wygląd, bez osobnych okien systemowych) </summary>
internal static class Dialogs
{
    private static Border Frame(Control content, double width = 460) => new()
    {
        Width = width,
        MaxWidth = 640,
        Background = Ui.B("#282C2F"),
        CornerRadius = new CornerRadius(8),
        BoxShadow = BoxShadows.Parse("0 16 48 0 #8C000000"),
        Padding = new Thickness(20),
        Child = content,
    };

    public static Task<PasswordAnswer?> PasswordAsync(MainWindow window, string path, string? error, bool readOnlyDefault)
    {
        return window.ShowOverlayAsync<PasswordAnswer?>(done =>
        {
            var box = new TextBox { PasswordChar = '•', Classes = { "mono" } };
            AutomationLabel(box, "Hasło");
            var reveal = new ToggleButton { Content = Kit.Icon("M1.5 8S4 3.5 8 3.5 14.5 8 14.5 8 12 12.5 8 12.5 1.5 8 1.5 8z M8 6a2 2 0 1 0 0.001 0z", 15), Classes = { "icon" } };
            ToolTip.SetTip(reveal, "Pokaż hasło");
            reveal.IsCheckedChanged += (_, _) => box.RevealPassword = reveal.IsChecked == true;
            box.InnerRightContent = reveal;

            bool canRemember = PasswordStore.Supported && AppSettings.Current.PasswordMode != PasswordMode.Never;
            var remember = new CheckBox
            {
                IsChecked = PasswordStore.Supported && AppSettings.Current.PasswordMode == PasswordMode.Always,
                IsEnabled = canRemember,
                Content = Kit.Col(2,
                    Kit.T("Zapamiętaj hasło na tym komputerze"),
                    Kit.T(PasswordStore.Supported
                        ? AppSettings.Current.PasswordMode == PasswordMode.Never ? "Wyłączone w ustawieniach (zapamiętywanie: nigdy)." : "Szyfrowane przez Windows — odczyta je tylko Twoje konto."
                        : "Na tym systemie zapamiętywanie haseł nie jest dostępne.", "secondary small")),
            };
            var readOnly = new CheckBox { IsChecked = readOnlyDefault, Content = "Otwórz tylko do odczytu" };
            var errorText = Kit.T(error ?? "", "orange small");
            errorText.IsVisible = error != null;
            if (error != null)
                box.Classes.Add("error");

            var open = Kit.Btn("Otwórz", () => { }, "primary");
            open.IsEnabled = false;
            box.TextChanged += (_, _) => open.IsEnabled = !string.IsNullOrEmpty(box.Text);
            void Submit()
            {
                if (!string.IsNullOrEmpty(box.Text))
                    done(new PasswordAnswer(box.Text!, remember.IsChecked == true && canRemember, readOnly.IsChecked == true));
            }
            open.Click += (_, _) => Submit();
            box.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) { Submit(); e.Handled = true; }
                else if (e.Key == Key.Escape) { done(null); e.Handled = true; }
            };
            Dispatcher.UIThread.Post(() => box.Focus(), DispatcherPriority.Input);

            return Frame(Kit.Col(14,
                Kit.Col(4, Kit.T("Hasło do " + System.IO.Path.GetFileName(path), "h2"), Kit.T(path, "secondary mono")),
                Kit.Col(6, Kit.T("Hasło", "section"), box, errorText),
                remember,
                readOnly,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { Kit.Btn("Anuluj", () => done(null), "quiet"), open } }));
        });
    }

    /// <summary> Pytanie z przyciskami; zwraca indeks wybranego przycisku albo -1 (Esc) </summary>
    public static Task<int> ChooseAsync(MainWindow window, string title, string text, params string[] buttons)
    {
        return window.ShowOverlayAsync<int>(done =>
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
            for (int i = 0; i < buttons.Length; i++)
            {
                int index = i;
                var b = Kit.Btn(buttons[i], () => done(index), i == 0 ? "primary" : "quiet");
                row.Children.Add(b);
                if (i == 0)
                    Dispatcher.UIThread.Post(() => b.Focus(), DispatcherPriority.Input);
            }
            var content = Frame(Kit.Col(14, Kit.T(title, "h2"), Kit.T(text, "secondary"), row));
            content.KeyDown += (_, e) => { if (e.Key == Key.Escape) { done(-1); e.Handled = true; } };
            return content;
        }, -1);
    }

    public static Task<string?> TextAsync(MainWindow window, string title, string label, string initial = "", Func<string, string?>? validate = null)
    {
        return window.ShowOverlayAsync<string?>(done =>
        {
            var box = new TextBox { Text = initial };
            AutomationLabel(box, label);
            var err = Kit.T("", "orange small");
            err.IsVisible = false;
            void Submit()
            {
                string value = box.Text?.Trim() ?? "";
                string? problem = validate?.Invoke(value) ?? (value.Length == 0 ? "Podaj wartość." : null);
                if (problem != null) { err.Text = problem; err.IsVisible = true; return; }
                done(value);
            }
            box.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) { Submit(); e.Handled = true; }
                else if (e.Key == Key.Escape) { done(null); e.Handled = true; }
            };
            Dispatcher.UIThread.Post(() => { box.Focus(); box.SelectAll(); }, DispatcherPriority.Input);
            return Frame(Kit.Col(14, Kit.T(title, "h2"), Kit.Col(6, Kit.T(label, "section"), box, err),
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { Kit.Btn("Anuluj", () => done(null), "quiet"), Kit.Btn("Zapisz", Submit, "primary") } }));
        });
    }

    public static Task MessageAsync(MainWindow window, string title, string text) => ChooseAsync(window, title, text, "OK");

    private static void AutomationLabel(Control c, string name) => Avalonia.Automation.AutomationProperties.SetName(c, name);
}
