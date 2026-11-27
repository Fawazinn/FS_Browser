using FSBrowser.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Security.Credentials.UI;
using WinRT.Interop;

namespace FSBrowser;

/// <summary>
/// Windows Hello is asked only to view saved passwords (like Chrome). Everything else stays open.
/// </summary>
public sealed partial class MainWindow
{
    private static async Task<bool> IsHelloAvailableAsync()
    {
        try
        {
            return await UserConsentVerifier.CheckAvailabilityAsync() == UserConsentVerifierAvailability.Available;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Windows Hello prompt (face, fingerprint or PIN). Callers check that Hello is set up first;
    /// if verification fails or is cancelled, access is denied.
    /// </summary>
    private async Task<bool> VerifyWindowsHelloAsync(string message)
    {
        try
        {
            IntPtr hwnd = WindowNative.GetWindowHandle(this);
            UserConsentVerificationResult result =
                await UserConsentVerifierInterop.RequestVerificationForWindowAsync(hwnd, message);
            return result == UserConsentVerificationResult.Verified;
        }
        catch
        {
            return false;
        }
    }

    private async void ViewPasswordsButton_Click(object sender, RoutedEventArgs e)
    {
        SettingsFlyout.Hide();

        if (!await IsHelloAvailableAsync())
        {
            await ShowMessageAsync("Set up Windows Hello first",
                "To view saved passwords, add a PIN, face or fingerprint in Windows Settings, then Accounts, then Sign-in options.");
            return;
        }

        if (!await VerifyWindowsHelloAsync("Verify it's you to view saved passwords"))
        {
            return;
        }

        List<SavedLogin> logins;
        try
        {
            logins = await Task.Run(PasswordStore.ReadAll);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Could not read saved passwords", ex.Message);
            return;
        }

        await ShowPasswordsDialogAsync(logins);
        logins.Clear(); // drop decrypted values as soon as the dialog closes
    }

    private async Task ShowMessageAsync(string title, string text)
    {
        var dlg = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "OK",
            XamlRoot = Content.XamlRoot
        };
        await dlg.ShowAsync();
    }

    private async Task ShowPasswordsDialogAsync(List<SavedLogin> logins)
    {
        var secondary = (Brush)Application.Current.Resources["FsTextSecondaryBrush"];
        var muted = (Brush)Application.Current.Resources["FsTextMutedBrush"];
        var list = new StackPanel { Spacing = 2 };
        var search = new TextBox { PlaceholderText = "Search sites or usernames", Margin = new Thickness(0, 0, 0, 8) };

        void Render()
        {
            list.Children.Clear();
            string q = search.Text.Trim();
            foreach (SavedLogin login in logins.Where(l =>
                         q.Length == 0 ||
                         l.Site.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                         l.Username.Contains(q, StringComparison.OrdinalIgnoreCase)))
            {
                list.Children.Add(BuildRow(login, secondary, muted));
            }

            if (list.Children.Count == 0)
            {
                list.Children.Add(new TextBlock
                {
                    Text = logins.Count == 0 ? "No saved passwords yet." : "No matches.",
                    Foreground = secondary,
                    Margin = new Thickness(4, 8, 0, 8)
                });
            }
        }

        search.TextChanged += (_, _) => Render();
        Render();

        var content = new StackPanel { Width = 520 };
        content.Children.Add(search);
        content.Children.Add(new ScrollViewer { Content = list, MaxHeight = 380 });

        var dlg = new ContentDialog
        {
            Title = $"Saved passwords ({logins.Count})",
            Content = content,
            CloseButtonText = "Close",
            XamlRoot = Content.XamlRoot
        };
        await dlg.ShowAsync();
    }

    private Grid BuildRow(SavedLogin login, Brush secondary, Brush muted)
    {
        const string Mask = "••••••••••";
        var row = new Grid { Padding = new Thickness(4, 6, 4, 6), ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        string host = Uri.TryCreate(login.Site, UriKind.Absolute, out Uri? u) ? u.Host : login.Site;
        var who = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        who.Children.Add(new TextBlock { Text = host, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis });
        who.Children.Add(new TextBlock { Text = login.Username, FontSize = 11, Foreground = muted, TextTrimming = TextTrimming.CharacterEllipsis });
        row.Children.Add(who);

        if (login.Unreadable)
        {
            var bad = new TextBlock { Text = "Can't decrypt", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = muted };
            Grid.SetColumn(bad, 1);
            row.Children.Add(bad);
            return row;
        }

        var pwd = new TextBlock { Text = Mask, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = secondary, IsTextSelectionEnabled = true };
        Grid.SetColumn(pwd, 1);
        row.Children.Add(pwd);

        var show = new Button { Content = new FontIcon { Glyph = "", FontSize = 12 }, Padding = new Thickness(8, 4, 8, 4) };
        ToolTipService.SetToolTip(show, "Show for 20 seconds");
        int reveal = 0; // bumps on every click so an older timer never hides a newer reveal early
        show.Click += async (_, _) =>
        {
            int mine = ++reveal;
            if (pwd.Text != Mask)
            {
                pwd.Text = Mask;
                return;
            }

            pwd.Text = login.Password;
            await Task.Delay(TimeSpan.FromSeconds(20));
            if (mine == reveal)
            {
                pwd.Text = Mask; // hide again automatically
            }
        };
        Grid.SetColumn(show, 2);
        row.Children.Add(show);

        var copy = new Button { Content = new FontIcon { Glyph = "", FontSize = 12 }, Padding = new Thickness(8, 4, 8, 4) };
        ToolTipService.SetToolTip(copy, "Copy password (cleared from clipboard after 30 seconds)");
        copy.Click += async (_, _) =>
        {
            var package = new DataPackage();
            package.SetText(login.Password);
            // Keep it out of Win+V clipboard history and cloud clipboard sync.
            Clipboard.SetContentWithOptions(package, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false });
            await Task.Delay(TimeSpan.FromSeconds(30));
            try
            {
                DataPackageView now = Clipboard.GetContent();
                if (now.Contains(StandardDataFormats.Text) && await now.GetTextAsync() == login.Password)
                {
                    Clipboard.Clear();
                }
            }
            catch
            {
                // Clipboard busy: leave it.
            }
        };
        Grid.SetColumn(copy, 3);
        row.Children.Add(copy);

        return row;
    }
}
