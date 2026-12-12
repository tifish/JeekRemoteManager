using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Jeek.Avalonia.Localization;

namespace JeekRemoteManager.Views;

/// <summary>
/// A single password-entry dialog used for every master-password interaction
/// (first-time setup, day-to-day unlock, and changing). Two password boxes are
/// shown and must match before <paramref name="submit"/> is consulted — typing
/// the password twice is intentionally required everywhere, since the cost of a
/// silent typo (locking yourself out, or corrupting stored secrets by re-saving
/// under a slightly-wrong key) outweighs the small cost of re-typing.
/// </summary>
public static class MasterPasswordDialog
{
    private const char Mask = '●';

    /// <summary>
    /// Shows the dialog. <paramref name="submit"/> validates/acts on the entered
    /// password and returns whether it was accepted. Returns true once accepted,
    /// false if the user cancelled. <paramref name="owner"/> may be null at startup.
    /// </summary>
    public static Task<bool> ShowAsync(Window? owner, string title, string prompt, Func<string, bool> submit) =>
        ShowAsync(owner, title, prompt, pw => Task.FromResult(submit(pw)));

    /// <summary>
    /// Async overload of <see cref="ShowAsync(Window?, string, string, Func{string, bool})"/>
    /// that disables dialog controls while <paramref name="submitAsync"/> runs.
    /// </summary>
    public static async Task<bool> ShowAsync(Window? owner, string title, string prompt, Func<string, Task<bool>> submitAsync)
    {
        var newBox = new TextBox { PasswordChar = Mask };
        var confirmBox = new TextBox { PasswordChar = Mask };
        var reveal = new CheckBox { Content = Localizer.Get("MasterShowPassword") };
        reveal.IsCheckedChanged += (_, _) =>
        {
            var show = reveal.IsChecked == true;
            newBox.RevealPassword = show;
            confirmBox.RevealPassword = show;
        };

        var error = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
        };
        error[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("DangerBrush");

        var ok = new Button { Content = Localizer.Get("DialogOk"), MinWidth = 88, IsDefault = true };
        var cancel = new Button { Content = Localizer.Get("DialogCancel"), MinWidth = 88, IsCancel = true };
        ok.Classes.Add("accent");

        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = owner is null
                ? WindowStartupLocation.CenterScreen
                : WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(20),
                Spacing = 12,
                Children =
                {
                    DialogHeading.Create("\uE72E", prompt),
                    new StackPanel
                    {
                        Spacing = 4,
                        Children =
                        {
                            new TextBlock { Text = Localizer.Get("MasterNewPassword"), Classes = { "label" } },
                            newBox,
                        },
                    },
                    new StackPanel
                    {
                        Spacing = 4,
                        Children =
                        {
                            new TextBlock { Text = Localizer.Get("MasterConfirmPassword"), Classes = { "label" } },
                            confirmBox,
                        },
                    },
                    reveal,
                    error,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Avalonia.Thickness(0, 4, 0, 0),
                        Spacing = 8,
                        Children = { ok, cancel },
                    },
                },
            },
        };

        TaskCompletionSource<bool>? modelessTcs = owner is null ? new TaskCompletionSource<bool>() : null;
        var submitting = false;

        ok.Click += async (_, _) =>
        {
            if (submitting)
                return;

            var pw = newBox.Text ?? "";
            if (pw.Length == 0)
            {
                Fail(error, Localizer.Get("MasterErrorEmpty"));
                return;
            }
            if (pw != (confirmBox.Text ?? ""))
            {
                Fail(error, Localizer.Get("MasterErrorMismatch"));
                return;
            }

            submitting = true;
            ok.IsEnabled = false;
            cancel.IsEnabled = false;
            newBox.IsEnabled = false;
            confirmBox.IsEnabled = false;
            reveal.IsEnabled = false;
            try
            {
                if (await submitAsync(pw))
                {
                    modelessTcs?.TrySetResult(true);
                    dialog.Close(true);
                }
                else
                {
                    Fail(error, Localizer.Get("MasterErrorWrong"));
                    newBox.Text = "";
                    confirmBox.Text = "";
                    newBox.Focus();
                }
            }
            catch (Exception ex)
            {
                Fail(error, ex.Message);
            }
            finally
            {
                submitting = false;
                ok.IsEnabled = true;
                cancel.IsEnabled = true;
                newBox.IsEnabled = true;
                confirmBox.IsEnabled = true;
                reveal.IsEnabled = true;
            }
        };
        cancel.Click += (_, _) => { modelessTcs?.TrySetResult(false); dialog.Close(false); };
        dialog.Opened += (_, _) => newBox.Focus();

        if (owner is not null)
            return await dialog.ShowDialog<bool>(owner);

        dialog.Closed += (_, _) => modelessTcs!.TrySetResult(false);
        dialog.Show();
        return await modelessTcs!.Task;
    }

    /// <summary>
    /// Shows a single-field master-password prompt used for verification
    /// (e.g. unlocking "Show password" in the editor). <paramref name="verify"/>
    /// checks the entered password and returns whether it matched. Returns true
    /// on a successful verify, false if the user cancelled.
    /// </summary>
    public static async Task<bool> ShowVerifyAsync(Window? owner, string title, string prompt, Func<string, bool> verify)
    {
        var passwordBox = new TextBox { PasswordChar = Mask };
        var reveal = new CheckBox { Content = Localizer.Get("MasterShowPassword") };
        reveal.IsCheckedChanged += (_, _) =>
            passwordBox.RevealPassword = reveal.IsChecked == true;

        var error = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
        };
        error[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("DangerBrush");

        var ok = new Button { Content = Localizer.Get("DialogOk"), MinWidth = 88, IsDefault = true };
        var cancel = new Button { Content = Localizer.Get("DialogCancel"), MinWidth = 88, IsCancel = true };
        ok.Classes.Add("accent");

        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = owner is null
                ? WindowStartupLocation.CenterScreen
                : WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(20),
                Spacing = 12,
                Children =
                {
                    DialogHeading.Create("\uE72E", prompt),
                    new StackPanel
                    {
                        Spacing = 4,
                        Children =
                        {
                            new TextBlock { Text = Localizer.Get("MasterNewPassword"), Classes = { "label" } },
                            passwordBox,
                        },
                    },
                    reveal,
                    error,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Avalonia.Thickness(0, 4, 0, 0),
                        Spacing = 8,
                        Children = { ok, cancel },
                    },
                },
            },
        };

        TaskCompletionSource<bool>? modelessTcs = owner is null ? new TaskCompletionSource<bool>() : null;

        ok.Click += (_, _) =>
        {
            var pw = passwordBox.Text ?? "";
            if (pw.Length == 0)
            {
                Fail(error, Localizer.Get("MasterErrorEmpty"));
                return;
            }

            if (verify(pw))
            {
                modelessTcs?.TrySetResult(true);
                dialog.Close(true);
            }
            else
            {
                Fail(error, Localizer.Get("MasterErrorWrong"));
                passwordBox.Text = "";
                passwordBox.Focus();
            }
        };
        cancel.Click += (_, _) => { modelessTcs?.TrySetResult(false); dialog.Close(false); };
        dialog.Opened += (_, _) => passwordBox.Focus();

        if (owner is not null)
            return await dialog.ShowDialog<bool>(owner);

        dialog.Closed += (_, _) => modelessTcs!.TrySetResult(false);
        dialog.Show();
        return await modelessTcs!.Task;
    }

    private static void Fail(TextBlock error, string message)
    {
        error.Text = message;
        error.IsVisible = true;
    }
}
