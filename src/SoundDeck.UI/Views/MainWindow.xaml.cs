using System;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using SoundDeck.Core.Models;
using SoundDeck.UI.Localization;
using SoundDeck.UI.ViewModels;
using Forms = System.Windows.Forms;

namespace SoundDeck.UI.Views
{
    public partial class MainWindow : Window
    {
        private const string SoundCardDragFormat = "SoundDeck.SoundId";

        private readonly MainViewModel _viewModel;
        private Forms.NotifyIcon _trayIcon;
        private Forms.ContextMenuStrip _trayMenu;
        private Forms.ToolStripMenuItem _trayOpenItem;
        private Forms.ToolStripMenuItem _trayPauseItem;
        private Forms.ToolStripMenuItem _trayStopAllItem;
        private Forms.ToolStripMenuItem _trayMicOutputItem;
        private Forms.ToolStripMenuItem _trayMuteItem;
        private Forms.ToolStripMenuItem _trayExitItem;
        private System.Drawing.Icon _trayIconDefault;
        private System.Drawing.Icon _trayIconPlaying;
        private System.Drawing.Icon _trayIconMuted;
        private bool _forceExit;
        private bool _hwndInitialized;
        private bool _isScrubbingProgress;
        private WindowState _stateBeforeMinimize = WindowState.Normal;
        private System.Windows.Point _cardDragStartPoint;
        private string _cardDragSoundId;

        public MainWindow(MainViewModel viewModel)
        {
            InitializeComponent();
            _viewModel = viewModel;
            DataContext = _viewModel;

            RestoreWindowBounds();
            InitializeTrayIcon();

            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            Loc.LanguageChanged += OnLanguageChanged;
            SourceInitialized += OnSourceInitialized;
            StateChanged += OnWindowStateChanged;
            PreviewKeyDown += OnWindowPreviewKeyDown;
            PreviewMouseLeftButtonUp += OnWindowPreviewMouseLeftButtonUp;
            Closing += OnWindowClosing;
            Closed += OnWindowClosed;
        }

        public static void ApplyDarkTitleBar(Window window)
        {
            if (window == null) return;
            window.SourceInitialized += delegate
            {
                IntPtr hwnd = new WindowInteropHelper(window).Handle;
                EnableDarkTitleBar(hwnd);
            };
        }

        public void PrepareForSystemShutdown()
        {
            _forceExit = true;
        }

        public void StartHiddenInTray()
        {
            // Ensure HWND is created so global hotkeys register immediately even when starting minimized
            var helper = new WindowInteropHelper(this);
            IntPtr hwnd = helper.EnsureHandle();
            EnsureHwndInitialized(hwnd);
            _viewModel.SetMeteringActive(false);
            Hide();
        }

        private void EnsureHwndInitialized(IntPtr hwnd)
        {
            if (_hwndInitialized || hwnd == IntPtr.Zero)
            {
                return;
            }
            _hwndInitialized = true;
            EnableDarkTitleBar(hwnd);
            _viewModel.InitializeHotkeys(hwnd);
        }

        private void RestoreWindowBounds()
        {
            Rect work = SystemParameters.WorkArea;
            double w = _viewModel.WindowWidth;
            double h = _viewModel.WindowHeight;
            if (!double.IsNaN(w) && !double.IsInfinity(w) && w >= MinWidth)
            {
                Width = Math.Min(w, Math.Max(MinWidth, work.Width));
            }
            if (!double.IsNaN(h) && !double.IsInfinity(h) && h >= MinHeight)
            {
                Height = Math.Min(h, Math.Max(MinHeight, work.Height));
            }

            double left = _viewModel.WindowLeft;
            double top = _viewModel.WindowTop;
            if (!double.IsNaN(left) && !double.IsNaN(top) && !double.IsInfinity(left) && !double.IsInfinity(top))
            {
                double vLeft = SystemParameters.VirtualScreenLeft;
                double vTop = SystemParameters.VirtualScreenTop;
                double vRight = vLeft + SystemParameters.VirtualScreenWidth;
                double vBottom = vTop + SystemParameters.VirtualScreenHeight;
                if (left + 80 > vLeft && left < vRight - 80 && top + 40 > vTop && top < vBottom - 80)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    Left = left;
                    Top = top;
                }
            }

            if (_viewModel.IsWindowMaximized)
            {
                _stateBeforeMinimize = WindowState.Maximized;
                WindowState = WindowState.Maximized;
            }
        }

        private sealed class DarkTrayColorTable : Forms.ProfessionalColorTable
        {
            private static readonly System.Drawing.Color Bg = System.Drawing.Color.FromArgb(0x16, 0x1A, 0x24);
            private static readonly System.Drawing.Color Hover = System.Drawing.Color.FromArgb(0x26, 0x2F, 0x44);
            private static readonly System.Drawing.Color Border = System.Drawing.Color.FromArgb(0x2E, 0x36, 0x4A);
            private static readonly System.Drawing.Color Accent = System.Drawing.Color.FromArgb(0x5B, 0x7C, 0xFA);

            public override System.Drawing.Color ToolStripDropDownBackground { get { return Bg; } }
            public override System.Drawing.Color ImageMarginGradientBegin { get { return Bg; } }
            public override System.Drawing.Color ImageMarginGradientMiddle { get { return Bg; } }
            public override System.Drawing.Color ImageMarginGradientEnd { get { return Bg; } }
            public override System.Drawing.Color MenuBorder { get { return Border; } }
            public override System.Drawing.Color MenuItemBorder { get { return Accent; } }
            public override System.Drawing.Color MenuItemSelected { get { return Hover; } }
            public override System.Drawing.Color MenuItemSelectedGradientBegin { get { return Hover; } }
            public override System.Drawing.Color MenuItemSelectedGradientEnd { get { return Hover; } }
            public override System.Drawing.Color SeparatorDark { get { return Border; } }
            public override System.Drawing.Color SeparatorLight { get { return Bg; } }
            public override System.Drawing.Color CheckBackground { get { return Hover; } }
            public override System.Drawing.Color CheckSelectedBackground { get { return Accent; } }
        }

        private sealed class DarkTrayRenderer : Forms.ToolStripProfessionalRenderer
        {
            public DarkTrayRenderer() : base(new DarkTrayColorTable())
            {
                RoundedEdges = false;
            }

            protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
            {
                e.TextColor = e.Item.Enabled
                    ? System.Drawing.Color.FromArgb(0xEC, 0xF0, 0xF8)
                    : System.Drawing.Color.FromArgb(0x6E, 0x78, 0x90);
                base.OnRenderItemText(e);
            }
        }

        private void InitializeTrayIcon()
        {
            try
            {
                _trayMenu = new Forms.ContextMenuStrip
                {
                    Renderer = new DarkTrayRenderer(),
                    BackColor = System.Drawing.Color.FromArgb(0x16, 0x1A, 0x24),
                    ForeColor = System.Drawing.Color.FromArgb(0xEC, 0xF0, 0xF8),
                    Font = new Font("Segoe UI", 9.5f)
                };
                _trayOpenItem = new Forms.ToolStripMenuItem(Loc.Get("Str_Tray_Open"), null, (s, e) => RestoreFromTray());
                _trayMenu.Items.Add(_trayOpenItem);
                _trayMenu.Items.Add(new Forms.ToolStripSeparator());

                _trayPauseItem = new Forms.ToolStripMenuItem(Loc.Get("Str_Tray_Pause"), null, (s, e) =>
                {
                    if (_viewModel.PauseOrResumeCommand.CanExecute(null))
                    {
                        _viewModel.PauseOrResumeCommand.Execute(null);
                    }
                });
                _trayMenu.Items.Add(_trayPauseItem);
                _trayStopAllItem = new Forms.ToolStripMenuItem(Loc.Get("Str_Tray_StopAll"), null, (s, e) => _viewModel.StopAllCommand.Execute(null));
                _trayMenu.Items.Add(_trayStopAllItem);
                _trayMenu.Items.Add(new Forms.ToolStripSeparator());

                _trayMicOutputItem = new Forms.ToolStripMenuItem(Loc.Get("Str_Tray_MicOut"), null, (s, e) =>
                {
                    _viewModel.EnableVirtualOutput = !_viewModel.EnableVirtualOutput;
                }) { Checked = _viewModel.EnableVirtualOutput };
                _trayMenu.Items.Add(_trayMicOutputItem);

                _trayMuteItem = new Forms.ToolStripMenuItem(Loc.Get("Str_Tray_Mute"), null, (s, e) =>
                {
                    _viewModel.IsMicrophoneMuted = !_viewModel.IsMicrophoneMuted;
                }) { Checked = _viewModel.IsMicrophoneMuted };
                _trayMenu.Items.Add(_trayMuteItem);

                _trayMenu.Items.Add(new Forms.ToolStripSeparator());
                _trayExitItem = new Forms.ToolStripMenuItem(Loc.Get("Str_Tray_Exit"), null, (s, e) => ExitApplication());
                _trayMenu.Items.Add(_trayExitItem);

                _trayIconDefault = CreateTrayIcon(null);
                _trayIconPlaying = CreateTrayIcon(System.Drawing.Color.FromArgb(0x10, 0xB9, 0x81));
                _trayIconMuted = CreateTrayIcon(System.Drawing.Color.FromArgb(0xEF, 0x44, 0x44));

                _trayIcon = new Forms.NotifyIcon
                {
                    Text = "SoundDeck — Студийный саундборд",
                    Icon = _trayIconDefault ?? SystemIcons.Application,
                    ContextMenuStrip = _trayMenu,
                    Visible = true
                };
                _trayIcon.MouseClick += (s, e) =>
                {
                    if (e.Button == Forms.MouseButtons.Left)
                    {
                        RestoreFromTray();
                    }
                };
                UpdateTrayVisualState();
            }
            catch
            {
                DisposeTrayResources();
            }
        }

        private void DisposeTrayResources()
        {
            if (_trayIcon != null)
            {
                try { _trayIcon.Visible = false; _trayIcon.Dispose(); } catch { }
                _trayIcon = null;
            }
            if (_trayMenu != null)
            {
                try { _trayMenu.Dispose(); } catch { }
                _trayMenu = null;
            }
            if (_trayIconDefault != null) { try { _trayIconDefault.Dispose(); } catch { } _trayIconDefault = null; }
            if (_trayIconPlaying != null) { try { _trayIconPlaying.Dispose(); } catch { } _trayIconPlaying = null; }
            if (_trayIconMuted != null) { try { _trayIconMuted.Dispose(); } catch { } _trayIconMuted = null; }
        }

        private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == "ActiveVoicesCount" ||
                e.PropertyName == "IsMicrophoneMuted" ||
                e.PropertyName == "EnableVirtualOutput" ||
                e.PropertyName == "IsPaused")
            {
                UpdateTrayVisualState();
            }
        }

        private void OnLanguageChanged(object sender, EventArgs e)
        {
            UpdateTrayVisualState();
        }

        private void UpdateTrayVisualState()
        {
            if (_trayIcon == null) return;
            try
            {
                if (_trayOpenItem != null) _trayOpenItem.Text = Loc.Get("Str_Tray_Open");
                if (_trayStopAllItem != null) _trayStopAllItem.Text = Loc.Get("Str_Tray_StopAll");
                if (_trayMicOutputItem != null)
                {
                    _trayMicOutputItem.Text = Loc.Get("Str_Tray_MicOut");
                    _trayMicOutputItem.Checked = _viewModel.EnableVirtualOutput;
                }
                if (_trayMuteItem != null)
                {
                    _trayMuteItem.Text = Loc.Get("Str_Tray_Mute");
                    _trayMuteItem.Checked = _viewModel.IsMicrophoneMuted;
                }
                if (_trayExitItem != null) _trayExitItem.Text = Loc.Get("Str_Tray_Exit");
                if (_trayPauseItem != null)
                {
                    _trayPauseItem.Text = _viewModel.IsPaused ? Loc.Get("Str_Tray_Resume") : Loc.Get("Str_Tray_Pause");
                    _trayPauseItem.Enabled = _viewModel.ActiveVoicesCount > 0;
                }

                if (_viewModel.IsMicrophoneMuted && _trayIconMuted != null)
                {
                    _trayIcon.Icon = _trayIconMuted;
                }
                else if (_viewModel.ActiveVoicesCount > 0 && _trayIconPlaying != null)
                {
                    _trayIcon.Icon = _trayIconPlaying;
                }
                else if (_trayIconDefault != null)
                {
                    _trayIcon.Icon = _trayIconDefault;
                }
            }
            catch { }
        }

        private static System.Drawing.Icon CreateTrayIcon(System.Drawing.Color? badgeColor)
        {
            try
            {
                using (var bmp = new Bitmap(32, 32))
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    using (var bgBrush = new System.Drawing.Drawing2D.LinearGradientBrush(
                        new Rectangle(0, 0, 32, 32),
                        System.Drawing.Color.FromArgb(0x5B, 0x7C, 0xFA),
                        System.Drawing.Color.FromArgb(0x22, 0xD3, 0xEE),
                        45f))
                    {
                        g.FillEllipse(bgBrush, 1, 1, 30, 30);
                    }
                    // Crisp stylized equalizer waveform bars
                    using (var barBrush = new System.Drawing.SolidBrush(System.Drawing.Color.White))
                    {
                        g.FillRectangle(barBrush, 8, 13, 3, 7);
                        g.FillRectangle(barBrush, 13, 8, 3, 16);
                        g.FillRectangle(barBrush, 18, 11, 3, 10);
                        g.FillRectangle(barBrush, 23, 14, 3, 5);
                    }
                    if (badgeColor.HasValue)
                    {
                        using (var borderBrush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(0x0D, 0x0F, 0x14)))
                        using (var dotBrush = new System.Drawing.SolidBrush(badgeColor.Value))
                        {
                            g.FillEllipse(borderBrush, 19, 19, 13, 13);
                            g.FillEllipse(dotBrush, 21, 21, 9, 9);
                        }
                    }
                    IntPtr hIcon = bmp.GetHicon();
                    try
                    {
                        using (System.Drawing.Icon temp = System.Drawing.Icon.FromHandle(hIcon))
                        {
                            return (System.Drawing.Icon)temp.Clone();
                        }
                    }
                    finally
                    {
                        DestroyIcon(hIcon);
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private static void EnableDarkTitleBar(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                int useDark = 1;
                if (DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int)) != 0)
                {
                    DwmSetWindowAttribute(hwnd, 19, ref useDark, sizeof(int));
                }
            }
            catch
            {
            }
        }

        public void RestoreFromTray()
        {
            Show();
            if (WindowState == WindowState.Minimized)
            {
                WindowState = _stateBeforeMinimize == WindowState.Maximized
                    ? WindowState.Maximized
                    : WindowState.Normal;
            }
            Activate();
            Topmost = true;
            Topmost = false;
            Focus();
            _viewModel.SetMeteringActive(true);
        }

        private void ExitApplication()
        {
            _forceExit = true;
            Close();
        }

        // --- Custom Window Chrome Button Handlers ---
        private void OnMinimizeWindowClick(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void OnMaximizeRestoreWindowClick(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }

        private void OnCloseWindowClick(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void OnDeveloperTelegramClick(object sender, RoutedEventArgs e)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://t.me/drunwww") { UseShellExecute = true });
            }
            catch
            {
            }
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            EnsureHwndInitialized(hwnd);
        }

        private void OnWindowStateChanged(object sender, EventArgs e)
        {
            if (WindowState == WindowState.Minimized)
            {
                _viewModel.SetMeteringActive(false);
            }
            else
            {
                _stateBeforeMinimize = WindowState;
                if (IsVisible)
                {
                    _viewModel.SetMeteringActive(true);
                }
            }
        }

        // --- In-App Keyboard Shortcuts (Ctrl+F, Space, F2, Delete, Esc) ---
        private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (!_viewModel.IsSoundPadTab)
                {
                    _viewModel.ActiveTab = MainNavigationTab.SoundPad;
                }
                if (SearchTextBox != null)
                {
                    SearchTextBox.Focus();
                    SearchTextBox.SelectAll();
                    e.Handled = true;
                }
                return;
            }

            IInputElement focused = Keyboard.FocusedElement;
            bool inTextInput = focused is TextBoxBase;
            if (inTextInput)
            {
                if (e.Key == Key.Escape && ReferenceEquals(focused, SearchTextBox) && _viewModel.HasSearchQuery)
                {
                    _viewModel.SearchQuery = string.Empty;
                    e.Handled = true;
                }
                return;
            }

            bool inInteractiveControl = focused is ButtonBase || focused is ComboBox || focused is Slider;

            if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None && !inInteractiveControl)
            {
                if (_viewModel.PauseOrResumeCommand.CanExecute(null))
                {
                    _viewModel.PauseOrResumeCommand.Execute(null);
                    e.Handled = true;
                }
            }
            else if (_viewModel.IsSoundPadTab && e.Key == Key.F2 && Keyboard.Modifiers == ModifierKeys.None)
            {
                if (_viewModel.RenameSelectedSoundCommand.CanExecute(null))
                {
                    _viewModel.RenameSelectedSoundCommand.Execute(null);
                    e.Handled = true;
                }
            }
            else if (_viewModel.IsSoundPadTab && e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
            {
                if (_viewModel.RemoveSelectedSoundCommand.CanExecute(null))
                {
                    _viewModel.RemoveSelectedSoundCommand.Execute(null);
                    e.Handled = true;
                }
            }
        }

        private void OnWindowPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            _cardDragSoundId = null;
        }

        // --- File Drag-and-Drop + Overlay ---
        private void OnWindowDragOver(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                bool supported = _viewModel.IsAnySupportedDropPath(files);
                e.Effects = supported ? DragDropEffects.Copy : DragDropEffects.None;
                _viewModel.IsDragOverFiles = supported;
                e.Handled = true;
            }
            else if (e.Data.GetDataPresent(SoundCardDragFormat))
            {
                e.Effects = DragDropEffects.Move;
            }
            else
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
            }
        }

        private void OnWindowDragLeave(object sender, DragEventArgs e)
        {
            System.Windows.Point pt = e.GetPosition(this);
            if (pt.X <= 1 || pt.Y <= 1 || pt.X >= ActualWidth - 1 || pt.Y >= ActualHeight - 1)
            {
                _viewModel.IsDragOverFiles = false;
            }
        }

        private void OnWindowDrop(object sender, DragEventArgs e)
        {
            _viewModel.IsDragOverFiles = false;
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files != null && files.Length > 0)
                {
                    _viewModel.ActiveTab = MainNavigationTab.SoundPad;
                    _viewModel.ImportFiles(files);
                }
            }
        }

        // --- Sound Card Drag-to-Category / Drag-to-Reorder ---
        private void OnSoundItemPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            var fe = sender as FrameworkElement;
            var card = fe != null ? fe.DataContext as SoundCardViewModel : null;
            if (card != null)
            {
                _viewModel.SelectedSoundCard = card;
                DependencyObject dep = e.OriginalSource as DependencyObject;
                while (dep != null && !ReferenceEquals(dep, sender))
                {
                    if (dep is Slider || dep is CheckBox || dep is ComboBox)
                    {
                        _cardDragSoundId = null;
                        return;
                    }
                    var childFe = dep as FrameworkElement;
                    if (childFe != null && Equals(childFe.Tag, "NoDrag"))
                    {
                        _cardDragSoundId = null;
                        return;
                    }
                    dep = (dep is Visual || dep is System.Windows.Media.Media3D.Visual3D)
                        ? VisualTreeHelper.GetParent(dep)
                        : LogicalTreeHelper.GetParent(dep);
                }
                _cardDragStartPoint = e.GetPosition(this);
                _cardDragSoundId = card.Id;
            }
        }

        private void OnSoundItemPreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || string.IsNullOrEmpty(_cardDragSoundId))
            {
                return;
            }
            System.Windows.Point cur = e.GetPosition(this);
            if (Math.Abs(cur.X - _cardDragStartPoint.X) > 10 || Math.Abs(cur.Y - _cardDragStartPoint.Y) > 10)
            {
                string id = _cardDragSoundId;
                _cardDragSoundId = null;
                var data = new DataObject(SoundCardDragFormat, id);
                DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Move);
            }
        }

        private void OnSoundItemDragOver(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(SoundCardDragFormat))
            {
                e.Effects = DragDropEffects.Move;
                e.Handled = true;
            }
        }

        private void OnSoundItemDrop(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(SoundCardDragFormat))
            {
                string sourceId = e.Data.GetData(SoundCardDragFormat) as string;
                var fe = sender as FrameworkElement;
                var target = fe != null ? fe.DataContext as SoundCardViewModel : null;
                if (!string.IsNullOrEmpty(sourceId) && target != null && sourceId != target.Id)
                {
                    _viewModel.ReorderSoundCards(sourceId, target.Id);
                    e.Handled = true;
                }
            }
        }

        private void OnCategoryItemDragOver(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(SoundCardDragFormat))
            {
                var fe = sender as FrameworkElement;
                var cat = fe != null ? fe.DataContext as SoundCategory : null;
                e.Effects = (cat != null && cat.Id != SoundCategory.AllCategoryId) ? DragDropEffects.Move : DragDropEffects.None;
                e.Handled = true;
            }
        }

        private void OnCategoryItemDrop(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(SoundCardDragFormat))
            {
                string soundId = e.Data.GetData(SoundCardDragFormat) as string;
                var fe = sender as FrameworkElement;
                var cat = fe != null ? fe.DataContext as SoundCategory : null;
                if (!string.IsNullOrEmpty(soundId) && cat != null && cat.Id != SoundCategory.AllCategoryId)
                {
                    _viewModel.MoveSoundByIdToCategory(soundId, cat.Id);
                    e.Handled = true;
                }
            }
        }

        // --- Interactive Click & Drag Progress Bar Scrubbing ---
        private void OnProgressBarMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            var fe = sender as FrameworkElement;
            if (fe == null || fe.ActualWidth <= 0 || _viewModel.ActiveVoicesCount <= 0) return;
            _isScrubbingProgress = true;
            fe.CaptureMouse();
            _viewModel.SeekPrimaryRatio(e.GetPosition(fe).X / fe.ActualWidth);
            e.Handled = true;
        }

        private void OnProgressBarMouseMove(object sender, MouseEventArgs e)
        {
            if (!_isScrubbingProgress) return;
            var fe = sender as FrameworkElement;
            if (fe == null || fe.ActualWidth <= 0 || !fe.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed)
            {
                _isScrubbingProgress = false;
                if (fe != null && fe.IsMouseCaptured) fe.ReleaseMouseCapture();
                return;
            }
            _viewModel.SeekPrimaryRatio(e.GetPosition(fe).X / fe.ActualWidth);
        }

        private void OnProgressBarMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isScrubbingProgress) return;
            _isScrubbingProgress = false;
            var fe = sender as FrameworkElement;
            if (fe != null && fe.IsMouseCaptured) fe.ReleaseMouseCapture();
        }

        private void OnProgressBarLostMouseCapture(object sender, MouseEventArgs e)
        {
            _isScrubbingProgress = false;
        }

        private void OnWindowClosing(object sender, CancelEventArgs e)
        {
            Rect bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            if (!bounds.IsEmpty && bounds.Width >= MinWidth && bounds.Height >= MinHeight)
            {
                _viewModel.WindowWidth = bounds.Width;
                _viewModel.WindowHeight = bounds.Height;
                _viewModel.WindowLeft = bounds.Left;
                _viewModel.WindowTop = bounds.Top;
            }
            _viewModel.IsWindowMaximized = WindowState == WindowState.Maximized
                || (WindowState == WindowState.Minimized && _stateBeforeMinimize == WindowState.Maximized);
            _viewModel.SaveSettings();

            if (!_forceExit && _viewModel.MinimizeToTrayOnClose && _trayIcon != null)
            {
                e.Cancel = true;
                _viewModel.SetMeteringActive(false);
                Hide();
                if (!_viewModel.HasShownTrayMinimizeBalloon)
                {
                    _viewModel.HasShownTrayMinimizeBalloon = true;
                    try
                    {
                        _trayIcon.ShowBalloonTip(
                            3000,
                            "SoundDeck работает в фоне",
                            "Приложение свёрнуто в трей. Горячие клавиши и микрофон продолжают работать.",
                            Forms.ToolTipIcon.Info);
                    }
                    catch { }
                }
                return;
            }
        }

        private void OnWindowClosed(object sender, EventArgs e)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            Loc.LanguageChanged -= OnLanguageChanged;
            DisposeTrayResources();
        }
    }
}
