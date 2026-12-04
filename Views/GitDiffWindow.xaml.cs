using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using HotKeyCommandApp.Services;
using HotKeyCommandApp.Views.Controls;
using LibGit2Sharp;

namespace HotKeyCommandApp.Views
{
    public partial class GitDiffWindow : Window
    {
        private const string TabReorderDataFormat = "HotKeyCommandApp.GitDiffRepositoryTab";
        private static readonly string PlacementPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "git_diff_window_placement.json");
        private static readonly string SessionPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "git_diff_session.json");
        private int _diffFontSize;
        private bool _suspendSessionSave = true;
        private bool _closingLastTab;
        private Point _tabDragStartPoint;
        private TabItem _draggedTab;
        private WindowState _lastNonMinimizedWindowState = WindowState.Normal;
        private GitDiffRepositoryView ActiveView => (RepositoryTabs.SelectedItem as TabItem)?.Content as GitDiffRepositoryView;
        private IEnumerable<GitDiffRepositoryView> RepositoryViews =>
            RepositoryTabs.Items.Cast<TabItem>().Select(tab => (GitDiffRepositoryView)tab.Content);

        public static void ShowForRepository(string repositoryPath, double movementSpeed = 1200.0)
        {
            var window = Application.Current.Windows.OfType<GitDiffWindow>().FirstOrDefault();
            if (window == null)
            {
                window = new GitDiffWindow(repositoryPath, movementSpeed);
                window.Show();
            }
            else
            {
                window.SelectRepository(repositoryPath, movementSpeed);
            }
            window.FocusWindow();
        }

        public static void FocusOrRestore(double movementSpeed = 1200.0)
        {
            var window = Application.Current.Windows.OfType<GitDiffWindow>().FirstOrDefault();
            if (window == null)
            {
                window = CreateRestoredWindow(movementSpeed);
                window?.Show();
            }
            window?.FocusWindow();
        }

        public static void RestoreSession()
        {
            if (Application.Current.Windows.OfType<GitDiffWindow>().Any()) return;
            CreateRestoredWindow()?.Show();
        }

        private static GitDiffWindow CreateRestoredWindow(double? movementSpeed = null)
        {
            var session = LoadSession();
            if (session.Repositories.Length == 0) return null;
            double speed = movementSpeed ?? session.MovementSpeed;
            return new GitDiffWindow(session, null, double.IsFinite(speed) && speed > 0 ? speed : 1200.0);
        }

        public GitDiffWindow(string repositoryPath, double movementSpeed = 1200.0)
            : this(LoadSession(), repositoryPath, movementSpeed) { }

        private GitDiffWindow(DiffSession session, string repositoryPath, double movementSpeed)
        {
            InitializeComponent();
            RestorePlacement();
            _lastNonMinimizedWindowState = WindowState;
            StateChanged += (_, _) => { if (WindowState != WindowState.Minimized) _lastNonMinimizedWindowState = WindowState; };
            _diffFontSize = Math.Clamp(session.FontSize, 8, 32);
            foreach (string path in session.Repositories) GetOrAddRepository(path, movementSpeed);
            if (repositoryPath != null) SelectRepository(repositoryPath, movementSpeed);
            else if (FindRepositoryTab(session.SelectedRepository) is { } selected) RepositoryTabs.SelectedItem = selected;
            else RepositoryTabs.SelectedIndex = 0;
            _suspendSessionSave = false;
            SaveSession();
            ContentRendered += (_, _) => FocusActiveViewIfNeeded();
            Activated += async (_, _) =>
            {
                bool modalWasOpen = ActiveView?.IsModalDialogOpen == true;
                var viewsToRefresh = RepositoryViews.Where(view => view.IsRefreshReady).ToArray();
                await Task.Delay(150);
                while (IsActive && Mouse.LeftButton == MouseButtonState.Pressed) await Task.Delay(50);
                if (!modalWasOpen && IsActive && IsVisible && ActiveView?.IsModalDialogOpen != true)
                    foreach (var view in viewsToRefresh) view.RequestRefreshOnActivation();
                if (IsActive && IsVisible) _ = Dispatcher.BeginInvoke(FocusActiveViewIfNeeded, System.Windows.Threading.DispatcherPriority.Loaded);
            };
            Closed += (_, _) =>
            {
                foreach (var view in RepositoryViews) view.Dispose();
            };
        }

        private sealed record WindowPlacement(double Left, double Top, double Width, double Height, bool Maximized);
        private sealed record DiffSession
        {
            public int FontSize { get; init; } = GitDiffRepositoryView.DefaultDiffFontSize;
            public string[] Repositories { get; init; } = Array.Empty<string>();
            public string SelectedRepository { get; init; }
            public double MovementSpeed { get; init; } = 1200.0;
        }

        private static DiffSession LoadSession()
        {
            try
            {
                if (!File.Exists(SessionPath)) return new DiffSession();
                var session = JsonSerializer.Deserialize<DiffSession>(File.ReadAllText(SessionPath)) ?? new DiffSession();
                return session with { Repositories = (session.Repositories ?? Array.Empty<string>()).Where(IsAvailableRepository).ToArray() };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Logger.Log($"[GitDiff] セッションを読み込めませんでした: {ex.GetType().Name}");
                return new DiffSession();
            }
        }

        private static bool IsAvailableRepository(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !Directory.Exists(path)) return false;
            try { return Repository.IsValid(path); }
            catch (Exception ex) when (ex is LibGit2SharpException or IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        }

        private void SaveSession()
        {
            if (_suspendSessionSave) return;
            var session = new DiffSession
            {
                FontSize = _diffFontSize,
                Repositories = _closingLastTab ? Array.Empty<string>() : RepositoryViews.Select(view => view.RepositoryPath).ToArray(),
                SelectedRepository = _closingLastTab ? null : ActiveView?.RepositoryPath,
                MovementSpeed = ActiveView?.ViewModel.MovementSpeed ?? 1200.0
            };
            try
            {
                string temporaryPath = SessionPath + ".tmp";
                File.WriteAllText(temporaryPath, JsonSerializer.Serialize(session));
                File.Move(temporaryPath, SessionPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Log($"[GitDiff] セッションを保存できませんでした: {ex.GetType().Name}");
            }
        }

        private void RestorePlacement()
        {
            try
            {
                if (!File.Exists(PlacementPath)) return;
                var placement = JsonSerializer.Deserialize<WindowPlacement>(File.ReadAllText(PlacementPath));
                if (placement == null || !double.IsFinite(placement.Left) || !double.IsFinite(placement.Top) ||
                    !double.IsFinite(placement.Width) || !double.IsFinite(placement.Height) ||
                    placement.Width < MinWidth || placement.Height < MinHeight) return;

                Width = placement.Width;
                Height = placement.Height;
                var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                    SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
                var titleArea = new Rect(placement.Left, placement.Top, placement.Width, Math.Min(32, placement.Height));
                titleArea.Intersect(screen);
                if (!titleArea.IsEmpty && titleArea.Width >= 80 && titleArea.Height >= 16)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    Left = placement.Left;
                    Top = placement.Top;
                }
                if (placement.Maximized) WindowState = WindowState.Maximized;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
        }

        private void SavePlacement()
        {
            Rect bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
            if (bounds.IsEmpty || !double.IsFinite(bounds.Left) || !double.IsFinite(bounds.Top) ||
                !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height) || bounds.Width < MinWidth || bounds.Height < MinHeight) return;
            try
            {
                File.WriteAllText(PlacementPath, JsonSerializer.Serialize(new WindowPlacement(
                    bounds.Left, bounds.Top, bounds.Width, bounds.Height, _lastNonMinimizedWindowState == WindowState.Maximized)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private void FocusActiveViewIfNeeded()
        {
            if (!IsActive || ActiveView == null || ActiveView.IsKeyboardFocusWithin ||
                OwnedWindows.Cast<Window>().Any(window => window.IsActive)) return;
            ActiveView.FocusFileList();
        }

        private TabItem FindRepositoryTab(string repositoryPath) => RepositoryTabs.Items.Cast<TabItem>().FirstOrDefault(item =>
            string.Equals(((GitDiffRepositoryView)item.Content).RepositoryPath, repositoryPath, StringComparison.OrdinalIgnoreCase));

        private void SelectRepository(string repositoryPath, double movementSpeed)
        {
            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryPath));
            RepositoryTabs.SelectedItem = GetOrAddRepository(fullPath, movementSpeed);
        }

        private TabItem GetOrAddRepository(string repositoryPath, double movementSpeed)
        {
            if (FindRepositoryTab(repositoryPath) is { } existing) return existing;
            var view = new GitDiffRepositoryView(repositoryPath, movementSpeed);
            view.SetDiffFontSize(_diffFontSize);
            view.DiffFontSizeChanged += OnDiffFontSizeChanged;
            var tab = new TabItem { Header = view.ViewModel, Content = view, ToolTip = view.RepositoryPath };
            RepositoryTabs.Items.Add(tab);
            return tab;
        }

        private void OnDiffFontSizeChanged(int size)
        {
            _diffFontSize = size;
            foreach (var view in RepositoryViews) view.SetDiffFontSize(size);
            SaveSession();
        }

        private void FocusWindow()
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            var target = OwnedWindows.Cast<Window>().LastOrDefault(window => window.IsVisible) ?? this;
            target.Activate();
            target.Focus();
            if (target == this)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    FocusActiveViewIfNeeded();
                }, System.Windows.Threading.DispatcherPriority.Input);
            }
        }

        private void RepositoryTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.Source != RepositoryTabs) return;
            DataContext = ActiveView?.ViewModel;
            SaveSession();
            var selected = ActiveView;
            Dispatcher.BeginInvoke(() =>
            {
                if (IsActive && ReferenceEquals(ActiveView, selected)) selected?.ProcessActivationRefresh();
            }, System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private void CloseTabButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: TabItem tab }) CloseTab(tab);
            e.Handled = true;
        }

        private void CloseTab(TabItem tab)
        {
            if (tab.Content is not GitDiffRepositoryView view || view.ViewModel.IsOperating) return;
            if (RepositoryTabs.Items.Count == 1)
            {
                _closingLastTab = true;
                try { Close(); }
                finally { _closingLastTab = false; }
                return;
            }
            RepositoryTabs.Items.Remove(tab);
            view.Dispose();
            SaveSession();
        }

        private void TabHeader_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _draggedTab = null;
            for (var element = e.OriginalSource as DependencyObject; element != null && element != sender;
                 element = VisualTreeHelper.GetParent(element))
            {
                if (element is ButtonBase) return;
            }
            if (sender is FrameworkElement { Tag: TabItem tab })
            {
                _tabDragStartPoint = e.GetPosition(this);
                _draggedTab = tab;
            }
        }

        private void TabHeader_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed) { _draggedTab = null; return; }
            if (_draggedTab == null || sender is not FrameworkElement header) return;
            Vector offset = e.GetPosition(this) - _tabDragStartPoint;
            if (Math.Abs(offset.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(offset.Y) < SystemParameters.MinimumVerticalDragDistance) return;

            var tab = _draggedTab;
            _draggedTab = null;
            DragDrop.DoDragDrop(header, new DataObject(TabReorderDataFormat, tab), DragDropEffects.Move);
            e.Handled = true;
        }

        private void TabHeader_DragOver(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(TabReorderDataFormat)) return;
            e.Effects = e.Data.GetData(TabReorderDataFormat) is TabItem tab && RepositoryTabs.Items.Contains(tab)
                ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        }

        private void TabHeader_Drop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(TabReorderDataFormat) ||
                e.Data.GetData(TabReorderDataFormat) is not TabItem source ||
                sender is not FrameworkElement { Tag: TabItem target } header) return;

            int sourceIndex = RepositoryTabs.Items.IndexOf(source);
            int targetIndex = RepositoryTabs.Items.IndexOf(target);
            if (sourceIndex < 0 || targetIndex < 0) return;
            int insertionIndex = targetIndex + (e.GetPosition(header).X >= header.ActualWidth / 2 ? 1 : 0);
            if (sourceIndex < insertionIndex) insertionIndex--;
            MoveRepositoryTab(source, insertionIndex);
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            WindowHelper.DisableSystemMenu(this);
            WindowHelper.EnableWindowMoveShortcut(this);
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (RepositoryViews.Any(view => view.ViewModel.IsOperating)) { e.Cancel = true; return; }
            base.OnClosing(e);
            if (!e.Cancel)
            {
                SavePlacement();
                SaveSession();
            }
        }

        private void MoveRepositoryTab(TabItem tab, int targetIndex)
        {
            _suspendSessionSave = true;
            bool moved;
            try { moved = RepositoryTabs.MoveTab(tab, targetIndex); }
            finally { _suspendSessionSave = false; }
            if (moved) SaveSession();
        }

        private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (ActiveView?.TryCopyDiffSelection(e) == true) return;
            if (Keyboard.Modifiers == ModifierKeys.None && e.Key is Key.Up or Key.Down &&
                (Keyboard.FocusedElement == null || ReferenceEquals(Keyboard.FocusedElement, this) ||
                 ReferenceEquals(Keyboard.FocusedElement, ActiveView) || Keyboard.FocusedElement is TabItem or TabControl ||
                 ActiveView?.IsEmptyFileListFocused == true))
            {
                ActiveView?.FocusFromEmptyArrow();
                e.Handled = true;
                return;
            }
            if (Keyboard.Modifiers == ModifierKeys.None && e.Key is Key.PageUp or Key.PageDown)
            {
                ActiveView?.SwitchDiffMode(e.Key == Key.PageDown ? 1 : -1);
                e.Handled = true;
                return;
            }
            if (Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (e.Key is Key.PageUp or Key.PageDown)
                {
                    RepositoryTabs.MoveSelection(e.Key == Key.PageDown ? 1 : -1);
                    ActiveView?.FocusFileList();
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.W && RepositoryTabs.SelectedItem is TabItem tab)
                {
                    CloseTab(tab);
                    e.Handled = true;
                    return;
                }
            }
            if (e.Key == Key.F5)
            {
                e.Handled = true;
                if (ActiveView != null) await ActiveView.RefreshAsync();
                return;
            }
            if (ActiveView?.IsDiffTextFocused == true &&
                Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
                return;
            if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                if (e.Key is Key.PageUp or Key.PageDown)
                {
                    if (RepositoryTabs.SelectedItem is TabItem tab)
                        MoveRepositoryTab(tab, Math.Clamp(RepositoryTabs.SelectedIndex + (e.Key == Key.PageDown ? 1 : -1), 0, RepositoryTabs.Items.Count - 1));
                    ActiveView?.FocusFileList();
                    e.Handled = true;
                    return;
                }
                const double step = 10.0;
                if (e.Key == Key.Left) { Width = Math.Clamp(Width - step, MinWidth, MaxWidth); e.Handled = true; }
                else if (e.Key == Key.Right) { Width = Math.Clamp(Width + step, MinWidth, MaxWidth); e.Handled = true; }
                else if (e.Key == Key.Up) { Height = Math.Clamp(Height - step, MinHeight, MaxHeight); e.Handled = true; }
                else if (e.Key == Key.Down) { Height = Math.Clamp(Height + step, MinHeight, MaxHeight); e.Handled = true; }
                return;
            }
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
            {
                if (!e.IsRepeat)
                {
                    // 描画前にキーを離す単押しでも、ウィンドウを確実に移動する。
                    double step = (ActiveView?.ViewModel.MovementSpeed ?? 1200.0) / 60.0;
                    Left += e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0;
                    Top += e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0;
                }
                e.Handled = true;
            }
        }
    }
}
