using System.Windows;

namespace Purgo.Views;

public partial class DialogWindow : Window
{
    public DialogWindow()
    {
        InitializeComponent();
        FlowDirection = Core.L.Flow;
    }

    public string InputText => Input.Text;

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;
    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}

public enum DialogKind { Info, Warning, Danger, Success }

public static class Dialogs
{
    private static Window? Owner =>
        Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w is not DialogWindow)
        ?? Application.Current?.MainWindow;

    private static DialogWindow Create(string title, string message, DialogKind kind, string confirm, string? cancel)
    {
        // Literal English text is translated here; already-formatted text passes through unchanged.
        title = Core.L.T(title);
        message = Core.L.T(message);
        confirm = Core.L.T(confirm);
        if (cancel != null) cancel = Core.L.T(cancel);

        var d = new DialogWindow();
        var owner = Owner;
        if (owner != null && owner.IsLoaded && !ReferenceEquals(owner, d)) d.Owner = owner;
        else d.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        d.Title = title;
        d.TitleText.Text = title;
        d.MessageText.Text = message;
        d.MessageText.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        d.ConfirmButton.Content = confirm;
        if (cancel == null) d.CancelButton.Visibility = Visibility.Collapsed;
        else d.CancelButton.Content = cancel;

        (string glyph, string bg, string fg) = kind switch
        {
            DialogKind.Warning => ("", "Brush.WarningSubtle", "Brush.Warning"),
            DialogKind.Danger => ("", "Brush.DangerSubtle", "Brush.Danger"),
            DialogKind.Success => ("", "Brush.SuccessSubtle", "Brush.Success"),
            _ => ("", "Brush.AccentSubtle", "Brush.AccentText"),
        };
        d.IconGlyph.Text = glyph;
        d.IconHost.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, bg);
        d.IconGlyph.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, fg);
        if (kind == DialogKind.Danger) d.ConfirmButton.Style = (Style)Application.Current.FindResource("Btn.Danger");
        return d;
    }

    public static bool Confirm(string title, string message, string confirm = "Continue", DialogKind kind = DialogKind.Warning) =>
        Create(title, message, kind, confirm, "Cancel").ShowDialog() == true;

    public static void Info(string title, string message, DialogKind kind = DialogKind.Info) =>
        Create(title, message, kind, "OK", null).ShowDialog();

    public static void Error(string message, string title = "Something went wrong") =>
        Create(title, message, DialogKind.Danger, "OK", null).ShowDialog();

    public static string? Prompt(string title, string message, string initial = "", string confirm = "OK")
    {
        var d = Create(title, message, DialogKind.Info, confirm, "Cancel");
        d.Input.Visibility = Visibility.Visible;
        d.Input.Text = initial;
        d.Loaded += (_, _) => { d.Input.Focus(); d.Input.SelectAll(); };
        return d.ShowDialog() == true ? d.InputText.Trim() : null;
    }
}
