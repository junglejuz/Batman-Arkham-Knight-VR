using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AkvrLauncher
{
    /// <summary>A small modal message in the launcher's style. Returns the index of the button pressed (-1: closed).</summary>
    internal static class HudDialog
    {
        public static int Show(Window owner, string title, string message, params string[] buttons)
        {
            int result = -1;
            var win = new Window
            {
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                SizeToContent = SizeToContent.WidthAndHeight,
                ShowInTaskbar = owner == null || !owner.IsVisible,
                WindowStartupLocation = owner != null && owner.IsVisible ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
                Title = title,
                Topmost = owner == null || !owner.IsVisible,
            };
            if (owner != null && owner.IsVisible) win.Owner = owner;

            var body = new StackPanel { Width = 460 };
            var msg = Ui.Text(message, 13.5, Theme.B(Theme.Text));
            msg.LineHeight = 20;
            body.Children.Add(msg);
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0) };
            for (int i = 0; i < buttons.Length; i++)
            {
                int idx = i;
                var b = Ui.Button(buttons[i], (s, e) => { result = idx; win.Close(); }, i == 0 ? "HudButtonPrimary" : "HudButton");
                b.Margin = new Thickness(10, 0, 0, 0);
                b.MinWidth = 96;
                if (i == 0) b.IsDefault = true;
                if (i == buttons.Length - 1 && buttons.Length > 1) b.IsCancel = true;
                row.Children.Add(b);
            }
            body.Children.Add(row);

            var frame = new HudFrame { Caption = title, Child = body, Fill = Theme.B(Theme.Bg1, 0.98), Inner = new Thickness(24, 42, 24, 22) };
            var outer = new Border { Child = frame, Margin = new Thickness(14), Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 0, Opacity = 0.8, Color = Colors.Black } };
            win.Content = outer;
            win.MouseLeftButtonDown += (s, e) => { try { win.DragMove(); } catch { } };
            // Escape picks the last (cancel) button, the same as clicking it; a one-button dialog just closes.
            win.PreviewKeyDown += (s, e) =>
            {
                if (e.Key != Key.Escape) return;
                e.Handled = true;
                result = buttons.Length > 1 ? buttons.Length - 1 : -1;
                win.Close();
            };
            win.ShowDialog();
            return result;
        }
    }
}
