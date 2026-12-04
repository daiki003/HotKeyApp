using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using HotKeyCommandApp.Models;
using HotKeyCommandApp.Services;

namespace HotKeyCommandApp.Views.Controls
{
    public sealed class GitDiffTextView : Grid
    {
        private const double LineLinkColumnWidth = 24;
        private const double DefaultGutterWidth = 144;
        private readonly TextBox _textBox;
        private readonly DiffBackground _background;
        private readonly Canvas _lineLinks;
        private readonly Dictionary<int, Button> _lineLinkButtons = new();
        private readonly Style _lineLinkStyle = CreateLineLinkStyle();
        private bool _canOpenLines;
        private bool _rowsDirty;
        private bool _updatePending;
        private CancellationTokenSource _highlightCts;
        private string _fileKey;
        private HwndSource _source;
        private GitDiffTextView _scrollPeer;
        private (int Start, int Length)? _searchSelection;
        private enum DiffSide { Unified, Before, After }
        private int _selectionAnchor;
        private int _selectionAnchorEnd;
        private bool _selectingWords;
        private bool _selectingText;
        public bool HasTextSelection => _textBox.SelectionLength > 0;
        public string SelectedText => _textBox.SelectedText;
        public event EventHandler TextMouseInteraction;
        public event EventHandler SelectionChanged;
        public event Action<int> LineOpenRequested;

        public GitDiffTextView()
        {
            Background = Brushes.Transparent;
            _textBox = new TextBox
            {
                Margin = new Thickness(DefaultGutterWidth, 0, 0, 0),
                Padding = new Thickness(0, 2, 16, 2),
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = Brushes.Transparent,
                CaretBrush = Brushes.Transparent,
                SelectionBrush = Brushes.Transparent,
                Focusable = false,
                IsReadOnly = true,
                IsReadOnlyCaretVisible = true,
                IsInactiveSelectionHighlightEnabled = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            _background = new DiffBackground(_textBox);
            _lineLinks = new Canvas { Width = LineLinkColumnWidth, HorizontalAlignment = HorizontalAlignment.Left, ClipToBounds = true };
            Children.Add(_background);
            Children.Add(_textBox);
            Children.Add(_lineLinks);
            _textBox.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnScrollChanged));
            _textBox.SizeChanged += (_, _) => RequestRowsUpdate();
            _textBox.Loaded += (_, _) => RequestRowsUpdate();
            _textBox.IsVisibleChanged += (_, _) => RequestRowsUpdate();
            _textBox.LayoutUpdated += (_, _) => { if (_rowsDirty) QueueRowsUpdate(); };
            _textBox.SelectionChanged += (_, _) => { _background.InvalidateVisual(); SelectionChanged?.Invoke(this, EventArgs.Empty); };
            _textBox.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(TextMouseDown), true);
            _textBox.AddHandler(Mouse.PreviewMouseMoveEvent, new MouseEventHandler(TextMouseMove), true);
            _textBox.AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler(TextMouseUp), true);
            PreviewMouseWheel += OnPreviewMouseWheel;
            Loaded += (_, _) =>
            {
                _source = PresentationSource.FromVisual(this) as HwndSource;
                _source?.AddHook(OnWindowMessage);
            };
            Unloaded += (_, _) => { _source?.RemoveHook(OnWindowMessage); _source = null; };
        }

        private void TextMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            for (var element = e.OriginalSource as DependencyObject; element != null && element != _textBox; element = VisualTreeHelper.GetParent(element))
                if (element is System.Windows.Controls.Primitives.ScrollBar or System.Windows.Controls.Primitives.Thumb) return;
            int index = _textBox.GetCharacterIndexFromPoint(e.GetPosition(_textBox), true);
            if (index < 0) return;
            TextMouseInteraction?.Invoke(this, EventArgs.Empty);
            if (e.ClickCount >= 2 && _textBox.Text.Length > 0)
            {
                (_selectionAnchor, _selectionAnchorEnd) = WordBounds(_textBox.Text, index);
                _textBox.Select(_selectionAnchor, _selectionAnchorEnd - _selectionAnchor);
                _selectingWords = true;
            }
            else
            {
                _selectionAnchor = index;
                _selectionAnchorEnd = index;
                _selectingWords = false;
                _textBox.Select(index, 0);
            }
            _selectingText = true;
            _textBox.CaptureMouse();
            e.Handled = true;
        }

        private static (int Start, int End) WordBounds(string text, int index)
        {
            int position = Math.Clamp(index, 0, text.Length - 1);
            int start = position, end = position + 1;
            if (char.IsLetterOrDigit(text[position]) || text[position] == '_')
            {
                while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] == '_')) start--;
                while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_')) end++;
            }
            return (start, end);
        }

        private static (int Start, int Length) WordDragRange(string text, int anchorStart, int anchorEnd, int index)
        {
            if (index >= anchorStart && index <= anchorEnd) return (anchorStart, anchorEnd - anchorStart);
            var word = WordBounds(text, index);
            int start = Math.Min(anchorStart, word.Start), end = Math.Max(anchorEnd, word.End);
            return (start, end - start);
        }

        private void TextMouseMove(object sender, MouseEventArgs e)
        {
            if (!_selectingText || e.LeftButton != MouseButtonState.Pressed) return;
            int index = _textBox.GetCharacterIndexFromPoint(e.GetPosition(_textBox), true);
            if (index >= 0)
            {
                var range = _selectingWords && _textBox.Text.Length > 0
                    ? WordDragRange(_textBox.Text, _selectionAnchor, _selectionAnchorEnd, index)
                    : (Math.Min(index, _selectionAnchor), Math.Abs(index - _selectionAnchor));
                _textBox.Select(range.Item1, range.Item2);
            }
            e.Handled = true;
        }

        private void TextMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left || !_selectingText) return;
            _selectingText = false;
            _textBox.ReleaseMouseCapture();
            e.Handled = true;
        }

        public void SetLines(IReadOnlyList<GitDiffLine> lines, GitDiffFile file = null, string repositoryPath = null)
        {
            if (_scrollPeer is { } before)
            {
                _scrollPeer = null;
                before._scrollPeer = null;
                before.SetRows(Array.Empty<GitDiffLine>(), null, null, DiffSide.Before);
            }
            SetRows(lines, file, repositoryPath, DiffSide.Unified);
            StartHighlighting(lines, file, repositoryPath);
        }

        public void SetSplitLines(IReadOnlyList<GitDiffLine> lines, GitDiffFile file, string repositoryPath, GitDiffTextView before)
        {
            var left = new List<int>();
            var right = new List<int>();
            for (int i = 0; i < lines.Count;)
            {
                if (lines[i].Kind is not (GitDiffLineKind.Deleted or GitDiffLineKind.Added))
                {
                    left.Add(i);
                    right.Add(i++);
                    continue;
                }

                // 連続する変更行を左右に振り分け、行数の差だけ空行で補う。
                int beforeNotice = -1, afterNotice = -1;
                while (i < lines.Count)
                {
                    var kind = lines[i].Kind;
                    if (kind is not (GitDiffLineKind.Deleted or GitDiffLineKind.Added)) break;
                    (kind == GitDiffLineKind.Deleted ? left : right).Add(i);
                    i++;
                    if (i < lines.Count && lines[i].Kind == GitDiffLineKind.Notice && lines[i].Text.StartsWith("\\ ", StringComparison.Ordinal))
                    {
                        if (kind == GitDiffLineKind.Deleted) beforeNotice = i;
                        else afterNotice = i;
                        i++;
                    }
                }
                while (left.Count < right.Count) left.Add(-1);
                while (right.Count < left.Count) right.Add(-1);
                if (beforeNotice >= 0 || afterNotice >= 0)
                {
                    left.Add(beforeNotice);
                    right.Add(afterNotice);
                }
            }

            before.SetRows(lines, file, repositoryPath, DiffSide.Before, left.ToArray());
            SetRows(lines, file, repositoryPath, DiffSide.After, right.ToArray());
            before._scrollPeer = this;
            _scrollPeer = before;
            StartHighlighting(lines, file, repositoryPath, before);
        }

        private void SetRows(IReadOnlyList<GitDiffLine> lines, GitDiffFile file, string repositoryPath, DiffSide side, int[] rowIndices = null)
        {
            bool preservePosition = file != null && file.Key == _fileKey && side == _background.Side;
            int selectionStart = _textBox.SelectionStart, selectionLength = _textBox.SelectionLength;
            double verticalOffset = _textBox.VerticalOffset, horizontalOffset = _textBox.HorizontalOffset;
            _fileKey = file?.Key;
            _canOpenLines = file != null && repositoryPath != null && System.IO.File.Exists(System.IO.Path.Combine(repositoryPath, file.Path));
            _background.Lines = lines;
            _background.Side = side;
            _background.RowIndices = rowIndices;
            _background.Syntax = Array.Empty<IReadOnlyList<GitDiffSyntaxSpan>>();
            _background.Changes = Array.Empty<IReadOnlyList<GitDiffChangeSpan>>();
            _background.SearchMatch = null;
            _searchSelection = null;
            _background.ClearRows();
            ClearLineLinks();
            UpdateGutterWidth();
            // 両ペインの表示領域を揃えるため、左右比較では横スクロールバーの高さを固定する。
            _textBox.HorizontalScrollBarVisibility = side == DiffSide.Unified ? ScrollBarVisibility.Auto : ScrollBarVisibility.Visible;
            _textBox.VerticalScrollBarVisibility = side switch
            {
                DiffSide.Before => ScrollBarVisibility.Hidden,
                DiffSide.After => ScrollBarVisibility.Visible,
                _ => ScrollBarVisibility.Auto
            };
            _textBox.Text = rowIndices == null
                ? string.Join("\r\n", lines.Select(line => line.Text))
                : string.Join("\r\n", rowIndices.Select(index => index < 0 ? string.Empty : lines[index].Text));
            if (preservePosition)
            {
                int start = Math.Min(selectionStart, _textBox.Text.Length);
                _textBox.Select(start, Math.Min(selectionLength, _textBox.Text.Length - start));
                _textBox.ScrollToVerticalOffset(verticalOffset);
                _textBox.ScrollToHorizontalOffset(horizontalOffset);
            }
            else
            {
                _textBox.Select(0, 0);
                _textBox.ScrollToHome();
            }
            RequestRowsUpdate();
        }

        private void StartHighlighting(IReadOnlyList<GitDiffLine> lines, GitDiffFile file, string repositoryPath, GitDiffTextView before = null)
        {
            CancelHighlighting();
            if (lines.Count == 0 || file == null) return;
            _highlightCts = new CancellationTokenSource();
            _ = HighlightChangesAsync(lines, before, _highlightCts.Token);
            _ = HighlightAsync(lines, file, repositoryPath, before, _highlightCts.Token);
        }

        public void CancelHighlighting()
        {
            _highlightCts?.Cancel();
            _highlightCts?.Dispose();
            _highlightCts = null;
        }

        private async Task HighlightAsync(IReadOnlyList<GitDiffLine> lines, GitDiffFile file, string repositoryPath, GitDiffTextView before, CancellationToken token)
        {
            try
            {
                var syntax = await Task.Run(() => GitDiffSyntaxHighlighter.Highlight(lines, file.Path, token, repositoryPath, file), token);
                if (token.IsCancellationRequested) return;
                _background.Syntax = syntax;
                _background.InvalidateVisual();
                if (before != null)
                {
                    before._background.Syntax = syntax;
                    before._background.InvalidateVisual();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception) { }
        }

        private async Task HighlightChangesAsync(IReadOnlyList<GitDiffLine> lines, GitDiffTextView before, CancellationToken token)
        {
            try
            {
                var changes = await Task.Run(() => GitDiffIntralineHighlighter.Highlight(lines, token), token);
                if (token.IsCancellationRequested) return;
                _background.Changes = changes;
                _background.InvalidateVisual();
                if (before != null)
                {
                    before._background.Changes = changes;
                    before._background.InvalidateVisual();
                }
            }
            catch (OperationCanceledException) { }
        }

        private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            RequestRowsUpdate();
            if (e.VerticalChange != 0 && _scrollPeer is { IsVisible: true } peer && peer._textBox.VerticalOffset != e.VerticalOffset)
                peer._textBox.ScrollToVerticalOffset(e.VerticalOffset);
        }

        private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) == 0) return;
            _textBox.ScrollToHorizontalOffset(_textBox.HorizontalOffset - e.Delta / 120.0 * 48);
            e.Handled = true;
        }

        private IntPtr OnWindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int mouseHorizontalWheel = 0x020E;
            if (message != mouseHorizontalWheel || !IsVisible) return IntPtr.Zero;
            long position = lParam.ToInt64();
            var point = PointFromScreen(new Point(unchecked((short)(position & 0xffff)), unchecked((short)((position >> 16) & 0xffff))));
            if (!new Rect(RenderSize).Contains(point)) return IntPtr.Zero;
            int delta = unchecked((short)(((long)wParam >> 16) & 0xffff));
            _textBox.ScrollToHorizontalOffset(_textBox.HorizontalOffset + delta / 120.0 * 48);
            handled = true;
            return IntPtr.Zero;
        }

        private int? GetLineNumber(int index)
        {
            if (index < 0 || index >= _background.Lines.Count) return null;
            var line = _background.Lines[index];
            if (line.Kind is GitDiffLineKind.Hunk or GitDiffLineKind.Notice) return null;
            if (int.TryParse(line.NewNumber, out int number)) return number;
            for (int i = index + 1; i < _background.Lines.Count; i++)
            {
                if (_background.Lines[i].Kind == GitDiffLineKind.Hunk) break;
                if (int.TryParse(_background.Lines[i].NewNumber, out number)) return number;
            }
            for (int i = index - 1; i >= 0; i--)
            {
                if (_background.Lines[i].Kind == GitDiffLineKind.Hunk) break;
                if (int.TryParse(_background.Lines[i].NewNumber, out number)) return number + 1;
            }
            return int.TryParse(line.OldNumber, out number) ? Math.Max(1, number) : null;
        }

        public void SetFontSize(double fontSize)
        {
            _textBox.SetCurrentValue(Control.FontSizeProperty, fontSize);
            UpdateGutterWidth();
            _background.ClearRows();
            ClearLineLinks();
            RequestRowsUpdate();
        }

        private void UpdateGutterWidth()
        {
            int digits = Math.Max(3, _background.Lines.Select(line => Math.Max(line.OldNumber?.Length ?? 0, line.NewNumber?.Length ?? 0))
                .DefaultIfEmpty(0).Max());
            bool unified = _background.Side == DiffSide.Unified;
            double numberWidth = Math.Max(unified ? 48 : 34, Math.Ceiling(_textBox.FontSize * 0.65 * digits) + 9);
            double markerWidth = Math.Max(unified ? 24 : 16, Math.Ceiling(_textBox.FontSize * 1.4));
            _background.NumberColumnWidth = numberWidth;
            _background.MarkerColumnWidth = markerWidth;
            _textBox.Margin = new Thickness(LineLinkColumnWidth + numberWidth * (unified ? 2 : 1) + markerWidth, 0, 0, 0);
        }

        public IReadOnlyList<int> GetSelectedLineIndices()
        {
            if (_textBox.LineCount <= 0) return Array.Empty<int>();
            int start = _textBox.SelectionStart;
            int end = start + Math.Max(0, _textBox.SelectionLength - 1);
            int first = _textBox.GetLineIndexFromCharacterIndex(start);
            int last = _textBox.GetLineIndexFromCharacterIndex(end);
            last = Math.Min(last, _background.RowCount - 1);
            if (first < 0 || last < first) return Array.Empty<int>();
            return Enumerable.Range(first, last - first + 1).Select(_background.GetSourceIndex).Where(index => index >= 0).ToArray();
        }

        private void RequestRowsUpdate()
        {
            _rowsDirty = true;
            QueueRowsUpdate();
        }

        public void SelectSearchMatch(GitDiffSearchResult result)
        {
            _textBox.UpdateLayout();
            int row = _background.GetRowIndex(result.LineIndex);
            if (row < 0 || row >= _textBox.LineCount) return;
            int start = _textBox.GetCharacterIndexFromLineIndex(row);
            if (start < 0 || start + result.Start + result.Length > _textBox.Text.Length) return;
            _scrollPeer?.ClearSearchSelection();
            int matchStart = start + result.Start;
            _searchSelection = (matchStart, result.Length);
            _textBox.Select(matchStart, result.Length);
            _textBox.ScrollToLine(row);
            SetSearchHighlight(result);
        }

        private void ClearSearchSelection()
        {
            if (_searchSelection is { } match && _textBox.SelectionStart == match.Start && _textBox.SelectionLength == match.Length)
                _textBox.Select(match.Start, 0);
            _searchSelection = null;
        }

        public void SetSearchHighlight(GitDiffSearchResult result)
        {
            _background.SearchMatch = result;
            _background.InvalidateVisual();
        }

        public void ClearSearchMatch()
        {
            ClearSearchSelection();
            SetSearchHighlight(null);
        }

        public void SetSearchText(string text)
        {
            _background.SearchText = text ?? string.Empty;
            _background.InvalidateVisual();
        }

        public int FirstVisibleSourceLine
        {
            get
            {
                int row = _textBox.GetFirstVisibleLineIndex();
                for (; row >= 0 && row < _background.RowCount; row++)
                {
                    int index = _background.GetSourceIndex(row);
                    if (index >= 0) return index;
                }
                return -1;
            }
        }

        public void ScrollToSourceLine(int lineIndex)
        {
            int row = _background.GetRowIndex(lineIndex);
            if (row >= 0 && row < _textBox.LineCount) _textBox.ScrollToLine(row);
        }

        private void QueueRowsUpdate()
        {
            if (_updatePending) return;
            _updatePending = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                _updatePending = false;
                if (_rowsDirty)
                {
                    _rowsDirty = !_background.UpdateRows();
                    if (!_rowsDirty) UpdateLineLinks();
                }
            });
        }

        private void ClearLineLinks()
        {
            _lineLinks.Children.Clear();
            _lineLinkButtons.Clear();
        }

        private void UpdateLineLinks()
        {
            var visible = new HashSet<int>();
            if (_canOpenLines)
            {
                foreach (var row in _background.VisibleRows)
                {
                    int? line = GetLineNumber(row.Index);
                    if (!line.HasValue) continue;
                    visible.Add(row.Index);
                    if (!_lineLinkButtons.TryGetValue(row.Index, out var button))
                    {
                        button = new Button
                        {
                            Name = "OpenDiffLineButton", Content = "↗", Style = _lineLinkStyle,
                            Width = LineLinkColumnWidth, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0),
                            Focusable = false, Cursor = Cursors.Hand, FontSize = 11, Foreground = Brushes.LightSkyBlue
                        };
                        button.Click += (_, args) => { args.Handled = true; LineOpenRequested?.Invoke((int)button.Tag); };
                        _lineLinkButtons.Add(row.Index, button);
                        _lineLinks.Children.Add(button);
                    }
                    button.Tag = line.Value;
                    button.ToolTip = $"VS Code の {line.Value} 行目を開く";
                    System.Windows.Automation.AutomationProperties.SetName(button, (string)button.ToolTip);
                    button.Height = row.Bounds.Height;
                    Canvas.SetTop(button, row.Bounds.Top);
                }
            }
            foreach (int index in _lineLinkButtons.Keys.Where(index => !visible.Contains(index)).ToArray())
            {
                _lineLinks.Children.Remove(_lineLinkButtons[index]);
                _lineLinkButtons.Remove(index);
            }
        }

        private static Style CreateLineLinkStyle()
        {
            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
            content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            var border = new FrameworkElementFactory(typeof(Border));
            border.SetBinding(Border.BackgroundProperty, new Binding(nameof(Button.Background)) { RelativeSource = RelativeSource.TemplatedParent });
            border.AppendChild(content);
            var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
            var style = new Style(typeof(Button));
            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
            var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(Color.FromRgb(38, 79, 120))));
            style.Triggers.Add(hover);
            return style;
        }

        private sealed class DiffBackground : FrameworkElement
        {
            private static readonly Brush DefaultBackground = Brush("#1E1E1E");
            private static readonly Brush AddedBackground = Brush("#183D2A");
            private static readonly Brush DeletedBackground = Brush("#4B2428");
            private static readonly Brush AddedChangeBackground = Brush("#2D6D43");
            private static readonly Brush DeletedChangeBackground = Brush("#873B40");
            private static readonly Brush HunkBackground = Brush("#20364B");
            private static readonly Brush NumberForeground = Brush("#999999");
            private static readonly Brush MarkerForeground = Brush("#C8C8C8");
            private static readonly Brush TextForeground = Brush("#D4D4D4");
            private readonly TextBox _textBox;
            private readonly Dictionary<string, Brush> _syntaxBrushes = new(StringComparer.OrdinalIgnoreCase);
            private IReadOnlyList<VisibleRow> _rows = Array.Empty<VisibleRow>();
            public double NumberColumnWidth { get; set; } = 48;
            public double MarkerColumnWidth { get; set; } = 24;
            public DiffSide Side { get; set; }
            public int[] RowIndices { get; set; }
            public int RowCount => RowIndices?.Length ?? Lines.Count;
            public int GetSourceIndex(int row) => RowIndices == null ? row : RowIndices[row];
            public int GetRowIndex(int sourceIndex) => sourceIndex < 0 ? -1 : RowIndices == null ? sourceIndex : Array.IndexOf(RowIndices, sourceIndex);

            private readonly record struct VisibleRow(GitDiffLine Line, Rect Bounds, int Index, int CharacterIndex);

            public DiffBackground(TextBox textBox) => _textBox = textBox;
            public IReadOnlyList<GitDiffLine> Lines { get; set; } = Array.Empty<GitDiffLine>();
            public IEnumerable<(int Index, Rect Bounds)> VisibleRows => _rows.Select(row => (row.Index, row.Bounds));
            public IReadOnlyList<GitDiffSyntaxSpan>[] Syntax { get; set; } = Array.Empty<IReadOnlyList<GitDiffSyntaxSpan>>();
            public IReadOnlyList<GitDiffChangeSpan>[] Changes { get; set; } = Array.Empty<IReadOnlyList<GitDiffChangeSpan>>();
            public GitDiffSearchResult SearchMatch { get; set; }
            public string SearchText { get; set; } = string.Empty;
            private static readonly Brush SearchBackground = Brush("#D98B13");
            private static readonly Brush SearchOtherBackground = Brush("#695527");
            private static readonly Brush SelectionBackground = Brush("#264F78");

            public void ClearRows()
            {
                _rows = Array.Empty<VisibleRow>();
                InvalidateVisual();
            }

            public bool UpdateRows()
            {
                if (!_textBox.IsLoaded || !_textBox.IsVisible || !_textBox.IsMeasureValid || !_textBox.IsArrangeValid) return false;
                if (Lines.Count == 0) { ClearRows(); return true; }

                try
                {
                    int lineCount = _textBox.LineCount;
                    int first = _textBox.GetFirstVisibleLineIndex();
                    int last = Math.Min(_textBox.GetLastVisibleLineIndex(), Math.Min(lineCount, RowCount) - 1);
                    if (lineCount <= 0 || first < 0 || last < first) return false;

                    var rows = new List<VisibleRow>();
                    for (int i = first; i <= last; i++)
                    {
                        int sourceIndex = GetSourceIndex(i);
                        if (sourceIndex < 0) continue;
                        int index = _textBox.GetCharacterIndexFromLineIndex(i);
                        if (index < 0) continue;
                        Rect rect = _textBox.GetRectFromCharacterIndex(index);
                        if (!rect.IsEmpty) rows.Add(new VisibleRow(Lines[sourceIndex], rect, sourceIndex, index));
                    }
                    _rows = rows;
                    InvalidateVisual();
                    return true;
                }
                catch (ArgumentOutOfRangeException)
                {
                    // テキスト更新直後は WPF の表示行情報が古い場合があるため、次のレイアウト後に再取得する。
                    return false;
                }
            }

            protected override void OnRender(DrawingContext drawingContext)
            {
                drawingContext.DrawRectangle(DefaultBackground, null, new Rect(RenderSize));
                if (_rows.Count == 0) return;
                double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
                var typeface = new Typeface(_textBox.FontFamily, _textBox.FontStyle, _textBox.FontWeight, _textBox.FontStretch);

                foreach (var row in _rows)
                {
                    var line = row.Line;
                    Rect rect = row.Bounds;
                    Brush background = line.Kind switch
                    {
                        GitDiffLineKind.Added => AddedBackground,
                        GitDiffLineKind.Deleted => DeletedBackground,
                        GitDiffLineKind.Hunk => HunkBackground,
                        _ => DefaultBackground
                    };
                    drawingContext.DrawRectangle(background, null, new Rect(0, rect.Top, ActualWidth, rect.Height));
                    double firstNumberRight = LineLinkColumnWidth + NumberColumnWidth;
                    if (Side == DiffSide.Unified)
                        DrawText(drawingContext, line.OldNumber, NumberForeground, typeface, pixelsPerDip, firstNumberRight - 9, rect.Top, false);
                    double lastNumberRight = Side == DiffSide.Unified ? firstNumberRight + NumberColumnWidth : firstNumberRight;
                    DrawText(drawingContext, Side == DiffSide.Before ? line.OldNumber : line.NewNumber, NumberForeground, typeface, pixelsPerDip, lastNumberRight - 9, rect.Top, false);
                    DrawText(drawingContext, line.Marker, MarkerForeground, typeface, pixelsPerDip, lastNumberRight + MarkerColumnWidth / 2, rect.Top, true);
                    if (string.IsNullOrEmpty(line.Text)) continue;
                    var text = new FormattedText(line.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                        typeface, _textBox.FontSize, TextForeground, pixelsPerDip);
                    if (row.Index < Syntax.Length)
                    {
                        foreach (var span in Syntax[row.Index])
                        {
                            if (!_syntaxBrushes.TryGetValue(span.Color, out var brush))
                                _syntaxBrushes[span.Color] = brush = Brush(span.Color);
                            text.SetForegroundBrush(brush, span.Start, span.Length);
                        }
                    }
                    drawingContext.PushClip(new RectangleGeometry(new Rect(_textBox.Margin.Left, 0,
                        Math.Max(0, ActualWidth - _textBox.Margin.Left), ActualHeight)));
                    var origin = new Point(_textBox.Margin.Left + rect.Left, rect.Top);
                    if (row.Index < Changes.Length)
                    {
                        var changeBrush = line.Kind == GitDiffLineKind.Added ? AddedChangeBackground : DeletedChangeBackground;
                        foreach (var span in Changes[row.Index])
                            drawingContext.DrawGeometry(changeBrush, null, text.BuildHighlightGeometry(origin, span.Start, span.Length));
                    }
                    if (!string.IsNullOrWhiteSpace(SearchText) && line.Kind is not (GitDiffLineKind.Hunk or GitDiffLineKind.Notice))
                    {
                        for (int start = 0; start <= line.Text.Length - SearchText.Length;)
                        {
                            int found = line.Text.IndexOf(SearchText, start, StringComparison.OrdinalIgnoreCase);
                            if (found < 0) break;
                            drawingContext.DrawGeometry(SearchOtherBackground, null, text.BuildHighlightGeometry(origin, found, SearchText.Length));
                            start = found + SearchText.Length;
                        }
                    }
                    int lineStart = row.CharacterIndex;
                    int selectionStart = Math.Max(_textBox.SelectionStart, lineStart);
                    int selectionEnd = Math.Min(_textBox.SelectionStart + _textBox.SelectionLength, lineStart + line.Text.Length);
                    if (lineStart >= 0 && selectionEnd > selectionStart)
                        drawingContext.DrawGeometry(SelectionBackground, null, text.BuildHighlightGeometry(origin, selectionStart - lineStart, selectionEnd - selectionStart));
                    if (SearchMatch is { } match && match.LineIndex == row.Index && match.Start + match.Length <= line.Text.Length)
                        drawingContext.DrawGeometry(SearchBackground, null, text.BuildHighlightGeometry(origin, match.Start, match.Length));
                    drawingContext.DrawText(text, origin);
                    drawingContext.Pop();
                }
            }

            private void DrawText(DrawingContext context, string value, Brush brush, Typeface typeface, double pixelsPerDip,
                double rightOrCenter, double top, bool centered)
            {
                if (string.IsNullOrEmpty(value)) return;
                var text = new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    typeface, _textBox.FontSize, brush, pixelsPerDip);
                context.DrawText(text, new Point(rightOrCenter - (centered ? text.Width / 2 : text.Width), top));
            }

            private static Brush Brush(string color)
            {
                var brush = (Brush)new BrushConverter().ConvertFromString(color);
                brush.Freeze();
                return brush;
            }
        }
    }
}
