using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace xBackup
{
    public sealed class DarkMessageBox : Window
    {
        private MessageBoxResult _result = MessageBoxResult.None;

        private DarkMessageBox(
            Window? owner,
            string message,
            string title,
            MessageBoxButton buttons,
            MessageBoxImage icon)
        {
            Title = string.IsNullOrWhiteSpace(title) ? "xBackup" : title;
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = owner == null || !owner.IsVisible;
            SizeToContent = SizeToContent.Height;
            Width = 460;
            MinWidth = 380;
            MaxWidth = 540;
            MaxHeight = Math.Min(560, SystemParameters.WorkArea.Height - 32);
            Background = BrushFrom("#121214");
            Foreground = BrushFrom("#F4F4F5");
            FontFamily = new FontFamily("Segoe UI");

            if (owner != null && owner.IsVisible)
            {
                Owner = owner;
                WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            try
            {
                var appIcon = Application.Current?.MainWindow?.Icon;
                if (appIcon != null) Icon = appIcon;
            }
            catch { }

            SourceInitialized += (_, _) =>
            {
                DwmThemeHelper.ApplyDarkWindowChrome(this);
                ClampToWorkArea();
            };

            KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    _result = buttons switch
                    {
                        MessageBoxButton.OK => MessageBoxResult.OK,
                        MessageBoxButton.YesNo => MessageBoxResult.No,
                        _ => MessageBoxResult.Cancel
                    };
                    Close();
                }
            };

            Content = BuildContent(message, buttons, icon);
        }

        private void ClampToWorkArea()
        {
            var wa = SystemParameters.WorkArea;
            if (Width > wa.Width - 16) Width = wa.Width - 16;
            if (ActualHeight > wa.Height - 16) Height = wa.Height - 16;
            if (Left < wa.Left) Left = wa.Left + 8;
            if (Top < wa.Top) Top = wa.Top + 8;
            if (Left + Width > wa.Right) Left = Math.Max(wa.Left, wa.Right - Width - 8);
            if (Top + ActualHeight > wa.Bottom) Top = Math.Max(wa.Top, wa.Bottom - ActualHeight - 8);
        }

        private UIElement BuildContent(string message, MessageBoxButton buttons, MessageBoxImage icon)
        {
            var root = new Grid { Background = BrushFrom("#121214") };
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Body
            var bodyBorder = new Border
            {
                Padding = new Thickness(20, 20, 20, 18),
                Background = BrushFrom("#121214")
            };

            var bodyGrid = new Grid();
            bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var badge = CreateIconBadge(icon);
            if (badge != null)
            {
                badge.Margin = new Thickness(0, 0, 16, 0);
                badge.VerticalAlignment = VerticalAlignment.Top;
                Grid.SetColumn(badge, 0);
                bodyGrid.Children.Add(badge);
            }

            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = 360,
                Focusable = false
            };

            var txt = new TextBlock
            {
                Text = message ?? string.Empty,
                TextWrapping = TextWrapping.Wrap,
                Foreground = BrushFrom("#F4F4F5"),
                FontSize = 13,
                LineHeight = 20,
                VerticalAlignment = VerticalAlignment.Center
            };
            scroll.Content = txt;
            Grid.SetColumn(scroll, 1);
            bodyGrid.Children.Add(scroll);

            bodyBorder.Child = bodyGrid;
            Grid.SetRow(bodyBorder, 0);
            root.Children.Add(bodyBorder);

            // Footer button bar
            var footer = new Border
            {
                Background = BrushFrom("#151518"),
                BorderBrush = BrushFrom("#2C2C33"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(18, 12, 18, 12)
            };

            var btnPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };

            void AddButton(string text, MessageBoxResult res, bool isPrimary, bool isDefault, bool isCancel)
            {
                var btn = new Button
                {
                    Content = text,
                    MinWidth = 88,
                    Padding = new Thickness(16, 7, 16, 7),
                    Margin = new Thickness(8, 0, 0, 0),
                    IsDefault = isDefault,
                    IsCancel = isCancel,
                    Cursor = Cursors.Hand,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 12.5
                };

                if (isPrimary)
                {
                    btn.Background = BrushFrom("#F38020");
                    btn.BorderBrush = BrushFrom("#F38020");
                    btn.Foreground = BrushFrom("#121214");
                }
                else
                {
                    btn.Background = BrushFrom("#222227");
                    btn.BorderBrush = BrushFrom("#2C2C33");
                    btn.Foreground = BrushFrom("#F4F4F5");
                }

                btn.Click += (_, _) =>
                {
                    _result = res;
                    Close();
                };
                btnPanel.Children.Add(btn);
            }

            switch (buttons)
            {
                case MessageBoxButton.OK:
                    AddButton("OK", MessageBoxResult.OK, isPrimary: true, isDefault: true, isCancel: true);
                    break;
                case MessageBoxButton.OKCancel:
                    AddButton("Cancel", MessageBoxResult.Cancel, isPrimary: false, isDefault: false, isCancel: true);
                    AddButton("OK", MessageBoxResult.OK, isPrimary: true, isDefault: true, isCancel: false);
                    break;
                case MessageBoxButton.YesNo:
                    AddButton("No", MessageBoxResult.No, isPrimary: false, isDefault: false, isCancel: true);
                    AddButton("Yes", MessageBoxResult.Yes, isPrimary: true, isDefault: true, isCancel: false);
                    break;
                case MessageBoxButton.YesNoCancel:
                    AddButton("Cancel", MessageBoxResult.Cancel, isPrimary: false, isDefault: false, isCancel: true);
                    AddButton("No", MessageBoxResult.No, isPrimary: false, isDefault: false, isCancel: false);
                    AddButton("Yes", MessageBoxResult.Yes, isPrimary: true, isDefault: true, isCancel: false);
                    break;
            }

            footer.Child = btnPanel;
            Grid.SetRow(footer, 1);
            root.Children.Add(footer);

            return root;
        }

        private static FrameworkElement? CreateIconBadge(MessageBoxImage icon)
        {
            if (icon == MessageBoxImage.None) return null;

            string bgHex;
            string borderHex;
            string fgHex;
            string glyph;

            switch (icon)
            {
                case MessageBoxImage.Error: // also Hand, Stop
                    bgHex = "#331417";
                    borderHex = "#EF4444";
                    fgHex = "#EF4444";
                    glyph = "✕";
                    break;
                case MessageBoxImage.Warning: // also Exclamation
                    bgHex = "#2B1B0E";
                    borderHex = "#F38020";
                    fgHex = "#FAAD3F";
                    glyph = "!";
                    break;
                case MessageBoxImage.Question:
                    bgHex = "#2B1B0E";
                    borderHex = "#F38020";
                    fgHex = "#FAAD3F";
                    glyph = "?";
                    break;
                default: // Information / Asterisk
                    bgHex = "#0E2918";
                    borderHex = "#22C55E";
                    fgHex = "#22C55E";
                    glyph = "i";
                    break;
            }

            return new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(18),
                Background = BrushFrom(bgHex),
                BorderBrush = BrushFrom(borderHex),
                BorderThickness = new Thickness(1.5),
                Child = new TextBlock
                {
                    Text = glyph,
                    Foreground = BrushFrom(fgHex),
                    FontSize = 17,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }

        private static SolidColorBrush BrushFrom(string hex) =>
            (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;

        public static MessageBoxResult Show(
            string message,
            string title = "xBackup",
            MessageBoxButton buttons = MessageBoxButton.OK,
            MessageBoxImage icon = MessageBoxImage.None)
        {
            Window? activeOwner = null;
            try
            {
                if (Application.Current != null)
                {
                    foreach (Window w in Application.Current.Windows)
                    {
                        if (w.IsActive && w.IsVisible) { activeOwner = w; break; }
                    }
                    activeOwner ??= Application.Current.MainWindow is { IsVisible: true } mw ? mw : null;
                }
            }
            catch { }

            return Show(activeOwner, message, title, buttons, icon);
        }

        public static MessageBoxResult Show(
            Window? owner,
            string message,
            string title = "xBackup",
            MessageBoxButton buttons = MessageBoxButton.OK,
            MessageBoxImage icon = MessageBoxImage.None)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                return dispatcher.Invoke(() => ShowInternal(owner, message, title, buttons, icon));
            }
            return ShowInternal(owner, message, title, buttons, icon);
        }

        private static MessageBoxResult ShowInternal(
            Window? owner,
            string message,
            string title,
            MessageBoxButton buttons,
            MessageBoxImage icon)
        {
            var dlg = new DarkMessageBox(owner, message, title, buttons, icon);
            dlg.ShowDialog();
            if (dlg._result == MessageBoxResult.None)
            {
                return buttons switch
                {
                    MessageBoxButton.OK => MessageBoxResult.OK,
                    MessageBoxButton.YesNo => MessageBoxResult.No,
                    _ => MessageBoxResult.Cancel
                };
            }
            return dlg._result;
        }
    }
}
