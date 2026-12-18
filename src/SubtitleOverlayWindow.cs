using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

namespace GameTranslator
{
    /// <summary>
    /// Broadcast-style outlined text element (crisp stroke + fill, zero background box)
    /// so bilingual overlay text stays razor-sharp over both dark and bright game scenes.
    /// </summary>
    public class OutlinedTextBlock : FrameworkElement
    {
        public string Text { get { return _text; } set { _text = value ?? ""; InvalidateMeasure(); InvalidateVisual(); } }
        public double FontSize { get { return _fontSize; } set { _fontSize = value; InvalidateMeasure(); InvalidateVisual(); } }
        public FontWeight FontWeight { get { return _fontWeight; } set { _fontWeight = value; InvalidateMeasure(); InvalidateVisual(); } }
        public System.Windows.Media.Brush Fill { get { return _fill; } set { _fill = value; InvalidateVisual(); } }
        public System.Windows.Media.Brush Stroke { get { return _stroke; } set { _stroke = value; InvalidateVisual(); } }
        public double StrokeThickness { get { return _strokeThickness; } set { _strokeThickness = value; InvalidateVisual(); } }
        public TextAlignment TextAlignment { get { return _alignment; } set { _alignment = value; InvalidateVisual(); } }
        public double MaxTextWidth { get { return _maxTextWidth; } set { _maxTextWidth = value; InvalidateMeasure(); InvalidateVisual(); } }

        private string _text = "";
        private double _fontSize = 24;
        private FontWeight _fontWeight = FontWeights.Bold;
        private System.Windows.Media.Brush _fill = System.Windows.Media.Brushes.White;
        private System.Windows.Media.Brush _stroke = System.Windows.Media.Brushes.Black;
        private double _strokeThickness = 3.5;
        private TextAlignment _alignment = TextAlignment.Left;
        private double _maxTextWidth = 1000;

        private FormattedText CreateFormatted(double constraintWidth)
        {
            var tf = new Typeface(new System.Windows.Media.FontFamily("Microsoft JhengHei UI"), FontStyles.Normal, _fontWeight, FontStretches.Normal);
            double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var ft = new FormattedText(_text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, tf, _fontSize, _fill, ppd);
            ft.TextAlignment = _alignment;
            double avail = double.IsInfinity(constraintWidth) ? _maxTextWidth : (constraintWidth - _strokeThickness * 2);
            double maxW = Math.Max(40, Math.Min(_maxTextWidth, avail));
            ft.MaxTextWidth = maxW;
            ft.LineHeight = _fontSize * 1.32;
            return ft;
        }

        protected override System.Windows.Size MeasureOverride(System.Windows.Size availableSize)
        {
            if (string.IsNullOrEmpty(_text)) return new System.Windows.Size(0, 0);
            var ft = CreateFormatted(availableSize.Width);
            return new System.Windows.Size(Math.Ceiling(ft.WidthIncludingTrailingWhitespace + _strokeThickness * 2), Math.Ceiling(ft.Height + _strokeThickness * 2));
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (string.IsNullOrEmpty(_text)) return;
            var ft = CreateFormatted(ActualWidth > 0 ? ActualWidth : _maxTextWidth);
            double x = _strokeThickness;
            var geom = ft.BuildGeometry(new System.Windows.Point(x, _strokeThickness));
            if (_strokeThickness > 0 && _stroke != null)
            {
                var pen = new System.Windows.Media.Pen(_stroke, _strokeThickness * 2.0);
                pen.LineJoin = PenLineJoin.Round;
                dc.DrawGeometry(null, pen, geom);
            }
            dc.DrawGeometry(_fill, null, geom);
        }
    }

    /// <summary>
    /// Click-through, capture-excluded (WDA_EXCLUDEFROMCAPTURE) transparent WPF overlay aligned
    /// dynamically to the target game window's ClientRect.
    /// Modes:
    ///   - "secondary": hidden (primary monitor stays 100% clean)
    ///   - "bilingual": pure outlined text directly above dialogue / choice bars (NO background box),
    ///                  with width clamping to avoid choices and automatic scrollable reading panel on overflow
    ///   - "cover": native-style opaque/gradient panels directly covering original dialogue & choice buttons
    /// Documents ("doc:"): always presented in a pure-transparent scrollable reading panel with a slim scrollbar.
    /// </summary>
    public class SubtitleOverlayWindow : Window
    {
        private readonly Canvas _canvas;
        private readonly IntPtr _companionHwnd;
        private GameProfile _profile;

        private string _mode = "bilingual";
        private SceneVisualState _scene = new SceneVisualState();
        private string _speakerZh = "";
        private string _dialogueZh = "";
        private List<string> _choicesZh = new List<string>();
        private bool _isPaused;
        private bool _dialoguePending;
        private bool _wgcActive;
        private bool _isDocAffinity;
        private Rectangle _lastPlacedRect = Rectangle.Empty;

        // Reusable visual containers
        private readonly Grid _bilingualDlgHost;
        private readonly OutlinedTextBlock _biSpeaker;
        private readonly OutlinedTextBlock _biBody;

        // Pure-transparent scrollable reading panel (used for doc: letters/files & long overflowing bilingual text)
        private readonly Border _scrollReaderHost;
        private readonly ScrollViewer _scrollViewer;
        private readonly OutlinedTextBlock _scrollSpeaker;
        private readonly OutlinedTextBlock _scrollBody;
        private readonly DispatcherTimer _hoverTimer;
        private bool _scrollActive;
        private bool _isClickThrough = true;
        private Rectangle _scrollScreenRect = Rectangle.Empty;
        private string _lastScrollText = "";

        private readonly Border _coverDlgPanel;
        private readonly Grid _coverDlgGrid;
        private readonly TextBlock _coverSpeaker;
        private readonly Border _coverDivider;
        private readonly TextBlock _coverBody;

        private readonly Canvas _choicesLayer;

        public string DisplayMode { get { return _mode; } }

        public SubtitleOverlayWindow(GameProfile profile, IntPtr companionHwnd)
        {
            _profile = profile;
            _companionHwnd = companionHwnd;

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = System.Windows.Media.Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;

            // Background = null on Canvas so empty overlay areas are never hit-testable;
            // only the scrollable reading panel accepts pointer/wheel input when hovered.
            _canvas = new Canvas { Background = null };

            // --- Bilingual Mode (Pure transparent outlined text, NO background box) ---
            _bilingualDlgHost = new Grid { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
            var biStack = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
            _biSpeaker = new OutlinedTextBlock
            {
                Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(125, 211, 252)),
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(235, 8, 13, 24)),
                StrokeThickness = 2.6,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 2)
            };
            _biBody = new OutlinedTextBlock
            {
                Fill = System.Windows.Media.Brushes.White,
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(240, 8, 13, 24)),
                StrokeThickness = 3.0,
                FontWeight = FontWeights.Bold
            };
            biStack.Children.Add(_biSpeaker);
            biStack.Children.Add(_biBody);
            _bilingualDlgHost.Children.Add(biStack);

            // --- Pure-Transparent Scrollable Reading Panel (for doc: & overflowing dialogue) ---
            _scrollSpeaker = new OutlinedTextBlock
            {
                Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(125, 211, 252)),
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(235, 8, 13, 24)),
                StrokeThickness = 2.6,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 3)
            };
            _scrollBody = new OutlinedTextBlock
            {
                Fill = System.Windows.Media.Brushes.White,
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(242, 8, 13, 24)),
                StrokeThickness = 3.0,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            var scrollStack = new StackPanel
            {
                Margin = new Thickness(2, 2, 10, 4)
            };
            scrollStack.Children.Add(_scrollSpeaker);
            scrollStack.Children.Add(_scrollBody);

            _scrollViewer = new ScrollViewer
            {
                // Alpha = 1/255 is visually 100% transparent while keeping the whole text area hit-testable for mouse wheel
                Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(1, 0, 0, 0)),
                VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = false,
                CanContentScroll = false,
                Content = scrollStack
            };
            ApplySlimScrollBarStyle(_scrollViewer);
            _scrollViewer.PreviewMouseWheel += delegate(object s, MouseWheelEventArgs e)
            {
                double nextOffset = _scrollViewer.VerticalOffset - e.Delta * 0.45;
                if (nextOffset < 0) nextOffset = 0;
                if (nextOffset > _scrollViewer.ScrollableHeight) nextOffset = _scrollViewer.ScrollableHeight;
                _scrollViewer.ScrollToVerticalOffset(nextOffset);
                e.Handled = true;
            };

            _scrollReaderHost = new Border
            {
                Background = System.Windows.Media.Brushes.Transparent,
                BorderThickness = new Thickness(0),
                IsHitTestVisible = true,
                Visibility = Visibility.Collapsed,
                Child = _scrollViewer
            };

            // Lightweight cursor hover check active ONLY while the scrollable reading panel is visible
            _hoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(55) };
            _hoverTimer.Tick += delegate { UpdateHoverHitTest(); };

            // --- Cover Mode (Native Blue Archive-inspired dark gradient panel covering speaker + divider + dialogue) ---
            var coverBg = new LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0, 0),
                EndPoint = new System.Windows.Point(0, 1)
            };
            coverBg.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0, 11, 21, 38), 0.0));
            coverBg.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(235, 11, 21, 38), 0.14));
            coverBg.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(250, 10, 19, 35), 0.45));
            coverBg.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(252, 9, 17, 31), 1.0));
            coverBg.Freeze();

            _coverDlgPanel = new Border
            {
                Background = coverBg,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            _coverDlgGrid = new Grid { IsHitTestVisible = false };
            _coverSpeaker = new TextBlock
            {
                Foreground = System.Windows.Media.Brushes.White,
                FontFamily = new System.Windows.Media.FontFamily("Microsoft JhengHei UI"),
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Bottom,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            _coverDivider = new Border
            {
                Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(165, 195, 212, 232)),
                Height = 1.5,
                VerticalAlignment = VerticalAlignment.Top
            };
            _coverBody = new TextBlock
            {
                Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 248, 252)),
                FontFamily = new System.Windows.Media.FontFamily("Microsoft JhengHei UI"),
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Top
            };
            _coverDlgGrid.Children.Add(_coverSpeaker);
            _coverDlgGrid.Children.Add(_coverDivider);
            _coverDlgGrid.Children.Add(_coverBody);
            _coverDlgPanel.Child = _coverDlgGrid;

            // --- Dynamic Choices Layer (Cover directly over buttons OR pure text above buttons) ---
            _choicesLayer = new Canvas { Background = null, IsHitTestVisible = false };

            _canvas.Children.Add(_coverDlgPanel);
            _canvas.Children.Add(_bilingualDlgHost);
            _canvas.Children.Add(_scrollReaderHost);
            _canvas.Children.Add(_choicesLayer);
            Content = _canvas;

            SourceInitialized += OnSourceInitialized;
            Closed += delegate { if (_hoverTimer != null) _hoverTimer.Stop(); };
        }

        private static void ApplySlimScrollBarStyle(ScrollViewer sv)
        {
            const string xaml =
                "<Style xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
                "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" " +
                "TargetType=\"{x:Type ScrollBar}\">" +
                "<Setter Property=\"Width\" Value=\"6\"/>" +
                "<Setter Property=\"MinWidth\" Value=\"6\"/>" +
                "<Setter Property=\"Margin\" Value=\"6,2,0,2\"/>" +
                "<Setter Property=\"Background\" Value=\"Transparent\"/>" +
                "<Setter Property=\"Template\">" +
                "<Setter.Value>" +
                "<ControlTemplate TargetType=\"{x:Type ScrollBar}\">" +
                "<Grid Background=\"Transparent\">" +
                "<Border Width=\"4\" CornerRadius=\"2\" Background=\"#40FFFFFF\" HorizontalAlignment=\"Center\"/>" +
                "<Track x:Name=\"PART_Track\" IsDirectionReversed=\"True\">" +
                "<Track.DecreaseRepeatButton>" +
                "<RepeatButton Command=\"ScrollBar.PageUpCommand\" Focusable=\"False\">" +
                "<RepeatButton.Template>" +
                "<ControlTemplate TargetType=\"{x:Type RepeatButton}\">" +
                "<Border Background=\"Transparent\"/>" +
                "</ControlTemplate>" +
                "</RepeatButton.Template>" +
                "</RepeatButton>" +
                "</Track.DecreaseRepeatButton>" +
                "<Track.Thumb>" +
                "<Thumb Focusable=\"False\">" +
                "<Thumb.Template>" +
                "<ControlTemplate TargetType=\"{x:Type Thumb}\">" +
                "<Border Width=\"6\" MinHeight=\"24\" CornerRadius=\"3\" Background=\"#CDF0E0B2\"/>" +
                "</ControlTemplate>" +
                "</Thumb.Template>" +
                "</Thumb>" +
                "</Track.Thumb>" +
                "<Track.IncreaseRepeatButton>" +
                "<RepeatButton Command=\"ScrollBar.PageDownCommand\" Focusable=\"False\">" +
                "<RepeatButton.Template>" +
                "<ControlTemplate TargetType=\"{x:Type RepeatButton}\">" +
                "<Border Background=\"Transparent\"/>" +
                "</ControlTemplate>" +
                "</RepeatButton.Template>" +
                "</RepeatButton>" +
                "</Track.IncreaseRepeatButton>" +
                "</Track>" +
                "</Grid>" +
                "</ControlTemplate>" +
                "</Setter.Value>" +
                "</Setter>" +
                "</Style>";
            try
            {
                var style = XamlReader.Parse(xaml) as Style;
                if (style != null)
                    sv.Resources.Add(typeof(ScrollBar), style);
            }
            catch { }
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Native.MakeClickThroughNoActivate(hwnd);
            _isClickThrough = true;
            ApplyCaptureAffinity();
        }

        private void SetOverlayClickThrough(bool clickThrough)
        {
            if (_isClickThrough == clickThrough) return;
            _isClickThrough = clickThrough;
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                    Native.SetClickThrough(hwnd, clickThrough);
            }
            catch { }
        }

        private void UpdateHoverHitTest()
        {
            if (!_scrollActive || !IsVisible || _scrollScreenRect.IsEmpty)
            {
                if (_hoverTimer.IsEnabled) _hoverTimer.Stop();
                SetOverlayClickThrough(true);
                return;
            }
            Native.POINT pt;
            if (!Native.GetCursorPos(out pt)) return;
            bool inside = _scrollScreenRect.Contains(pt.X, pt.Y);
            bool dragging = (Mouse.Captured != null);
            SetOverlayClickThrough(!(inside || dragging));
        }

        private void HideScrollReader()
        {
            _scrollReaderHost.Visibility = Visibility.Collapsed;
            _scrollActive = false;
            _scrollScreenRect = Rectangle.Empty;
            if (_hoverTimer.IsEnabled) _hoverTimer.Stop();
            SetOverlayClickThrough(true);
        }

        private void HideOverlay()
        {
            HideScrollReader();
            if (IsVisible) Hide();
        }

        private void ApplyCaptureAffinity()
        {
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero) return;
                // When WGC per-window capture is active, OCR captures only the game window's own
                // surface and NEVER sees this overlay — so keep WDA_NONE in all modes (bilingual & cover)
                // so user screenshots/recordings always capture the translations.
                // On CopyFromScreen fallback, exclude Cover mode from capture so OCR sees clean game text.
                uint affinity = (!_wgcActive && (_mode == "cover" || _isDocAffinity)) ? Native.WDA_EXCLUDEFROMCAPTURE : Native.WDA_NONE;
                Native.SetWindowDisplayAffinity(hwnd, affinity);
            }
            catch { }
        }

        public void SetProfile(GameProfile profile)
        {
            _profile = profile;
            RefreshLayout();
        }

        public void SetMode(string mode)
        {
            _mode = string.IsNullOrEmpty(mode) ? "bilingual" : mode;
            ApplyCaptureAffinity();
            if (_mode == "secondary")
            {
                HideOverlay();
                return;
            }
            RefreshLayout();
        }

        public void SetPaused(bool paused)
        {
            _isPaused = paused;
            RefreshLayout();
        }

        public void UpdateDialogue(string speakerZh, string zh)
        {
            _speakerZh = speakerZh ?? "";
            _dialogueZh = zh ?? "";
            _dialoguePending = false;
            RefreshLayout();
        }

        public void ClearDialogue()
        {
            _speakerZh = "";
            _dialogueZh = "";
            _lastScrollText = "";
            _dialoguePending = false;
            RefreshLayout();
        }

        public void SetDialoguePending(bool pending)
        {
            if (_dialoguePending == pending) return;
            _dialoguePending = pending;
            RefreshLayout();
        }

        public void UpdateChoices(List<string> choicesZh)
        {
            _choicesZh = choicesZh != null ? new List<string>(choicesZh) : new List<string>();
            RefreshLayout();
        }

        public void ClearChoices()
        {
            _choicesZh.Clear();
            _choicesLayer.Children.Clear();
            RefreshLayout();
        }

        public void UpdateScene(SceneVisualState scene)
        {
            _scene = scene ?? new SceneVisualState();
            if (_scene.WindowAvailable && (_scene.WgcActive != _wgcActive || _scene.IsDocument != _isDocAffinity))
            {
                _wgcActive = _scene.WgcActive;
                _isDocAffinity = _scene.IsDocument;
                ApplyCaptureAffinity();
            }
            RefreshLayout();
        }

        private void RefreshLayout()
        {
            if (_mode == "secondary" || !_scene.WindowAvailable || _scene.ClientRect.Width < 200 || _scene.ClientRect.Height < 150)
            {
                HideOverlay();
                return;
            }

            // Hide overlay if user Alt-Tabbed to another app on primary monitor (keep visible when game or companion UI is active)
            IntPtr fg = Native.GetForegroundWindow();
            bool gameOrCompanionActive = (fg == _scene.GameHwnd) || (_companionHwnd != IntPtr.Zero && fg == _companionHwnd);
            bool hasContent = !_isPaused
                              && ((_scene.HasDialogue && !_dialoguePending && !string.IsNullOrWhiteSpace(_dialogueZh))
                                  || (_scene.HasChoices && _scene.ChoiceRects != null && _scene.ChoiceRects.Count > 0 && _choicesZh.Count > 0));

            if (!gameOrCompanionActive || !hasContent)
            {
                HideOverlay();
                return;
            }

            if (!IsVisible) Show();

            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && _lastPlacedRect != _scene.ClientRect)
            {
                _lastPlacedRect = _scene.ClientRect;
                Native.SetWindowPos(hwnd, Native.HWND_TOPMOST,
                    _scene.ClientRect.Left, _scene.ClientRect.Top,
                    _scene.ClientRect.Width, _scene.ClientRect.Height,
                    Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            }

            // Compute exact physical -> WPF DIP scale for mixed-DPI resolution independence
            double dpiX = 1.0, dpiY = 1.0;
            var src = PresentationSource.FromVisual(this);
            if (src != null && src.CompositionTarget != null)
            {
                dpiX = src.CompositionTarget.TransformToDevice.M11;
                dpiY = src.CompositionTarget.TransformToDevice.M22;
            }
            double dipW = _scene.ClientRect.Width / Math.Max(0.5, dpiX);
            double dipH = _scene.ClientRect.Height / Math.Max(0.5, dpiY);

            RenderDialogue(dipW, dipH, dpiX, dpiY);
            RenderChoices(dipW, dipH, dpiX, dpiY);
        }

        private void ShowScrollReader(double left, double top, double width, double height,
            double spkSize, double bodySize, double dpiX, double dpiY)
        {
            double textMaxW = Math.Max(120, width - 32);
            bool hasSpk = !string.IsNullOrWhiteSpace(_speakerZh);

            _scrollSpeaker.FontSize = spkSize;
            _scrollSpeaker.MaxTextWidth = textMaxW;
            _scrollSpeaker.Text = hasSpk ? _speakerZh : "";
            _scrollSpeaker.Visibility = hasSpk ? Visibility.Visible : Visibility.Collapsed;

            _scrollBody.FontSize = bodySize;
            _scrollBody.MaxTextWidth = textMaxW;
            _scrollBody.Text = _dialogueZh;

            if (_lastScrollText != _dialogueZh)
            {
                _lastScrollText = _dialogueZh;
                _scrollViewer.ScrollToTop();
            }

            Canvas.SetLeft(_scrollReaderHost, left);
            Canvas.SetTop(_scrollReaderHost, top);
            _scrollReaderHost.Width = width;
            _scrollReaderHost.Height = height;
            _scrollReaderHost.Visibility = Visibility.Visible;

            _scrollScreenRect = new Rectangle(
                _scene.ClientRect.Left + (int)Math.Round(left * dpiX),
                _scene.ClientRect.Top + (int)Math.Round(top * dpiY),
                (int)Math.Round(width * dpiX),
                (int)Math.Round(height * dpiY));
            _scrollActive = true;
            if (!_hoverTimer.IsEnabled) _hoverTimer.Start();
            UpdateHoverHitTest();
        }

        private void RenderDialogue(double dipW, double dipH, double dpiX, double dpiY)
        {
            bool showDlg = _scene.HasDialogue && !_dialoguePending && !string.IsNullOrWhiteSpace(_dialogueZh) && !_isPaused;
            if (!showDlg)
            {
                _bilingualDlgHost.Visibility = Visibility.Collapsed;
                _coverDlgPanel.Visibility = Visibility.Collapsed;
                HideScrollReader();
                return;
            }

            // Document reader ("doc:"): pure-transparent scrollable reading panel with slim scrollbar
            // placed in the lower-center dark purple-mist zone (y = 0.48..0.91), keeping upper original text,
            // top-right close star, and bottom-left UID completely clear.
            if (_scene.IsDocument)
            {
                _bilingualDlgHost.Visibility = Visibility.Collapsed;
                _coverDlgPanel.Visibility = Visibility.Collapsed;

                double docLeft = dipW * (_scene.IsMailDocument ? 0.27 : 0.19);
                double docW = dipW * (_scene.IsMailDocument ? 0.56 : 0.62);
                double docTop = dipH * 0.48;
                double docH = dipH * (_scene.IsMailDocument ? 0.36 : 0.43);
                double docBodySize = Math.Max(15, Math.Min(30, dipH * 0.0225));
                double docSpkSize = Math.Max(14, Math.Min(26, dipH * 0.0195));

                ShowScrollReader(docLeft, docTop, docW, docH, docSpkSize, docBodySize, dpiX, dpiY);
                return;
            }

            var spkRoi = (_profile != null && _profile.rois != null && _profile.rois.speaker != null)
                ? _profile.rois.speaker
                : new RoiRect { x = 0.085, y = 0.695, w = 0.50, h = 0.082 };
            var dlgRoi = (_profile != null && _profile.rois != null && _profile.rois.dialogue != null)
                ? _profile.rois.dialogue
                : new RoiRect { x = 0.085, y = 0.785, w = 0.825, h = 0.175 };
            double divYRatio = (_profile != null && _profile.blue_archive != null) ? _profile.blue_archive.divider_y : 0.7825;

            if (_mode == "bilingual")
            {
                _coverDlgPanel.Visibility = Visibility.Collapsed;

                // Constrain bilingual dialogue width so text wraps cleanly instead of spanning edge-to-edge
                double left = dipW * dlgRoi.x;
                double width = dipW * Math.Min(dlgRoi.w, 0.62);

                // Dynamic right-side choice avoidance: keep bilingual text clear of right-side choice buttons & [F] prompts
                if (_scene.HasChoices && _scene.ChoiceRects != null && _scene.ChoiceRects.Count > 0)
                {
                    double minChoiceLeftDip = double.MaxValue;
                    for (int i = 0; i < _scene.ChoiceRects.Count; i++)
                    {
                        double cx = _scene.ChoiceRects[i].Left / Math.Max(0.5, dpiX);
                        if (cx < minChoiceLeftDip) minChoiceLeftDip = cx;
                    }
                    // Only clamp right edge when choices sit on the right half (preserves centered-choice games)
                    if (minChoiceLeftDip < double.MaxValue && minChoiceLeftDip > dipW * 0.42)
                    {
                        double maxRight = minChoiceLeftDip - dipW * 0.08;
                        if (left + width > maxRight)
                        {
                            width = maxRight - left;
                            if (width < dipW * 0.30)
                            {
                                left = Math.Max(dipW * 0.06, maxRight - dipW * 0.38);
                                width = Math.Max(dipW * 0.26, maxRight - left);
                            }
                        }
                    }
                }

                double bottomY = dipH * Math.Max(0.10, spkRoi.y - 0.012);
                double maxStaticH = dipH * 0.21;
                double top = Math.Max(dipH * 0.08, bottomY - maxStaticH);
                double availH = Math.Max(60, bottomY - top);

                double bodySize = Math.Max(16, Math.Min(36, dipH * 0.0255));
                double spkSize = Math.Max(14, Math.Min(28, dipH * 0.0205));
                bool hasSpk = !string.IsNullOrWhiteSpace(_speakerZh);

                _biSpeaker.FontSize = spkSize;
                _biSpeaker.MaxTextWidth = width;
                _biSpeaker.Text = hasSpk ? _speakerZh : "";
                _biSpeaker.Visibility = hasSpk ? Visibility.Visible : Visibility.Collapsed;

                _biBody.FontSize = bodySize;
                _biBody.MaxTextWidth = width;
                _biBody.Text = _dialogueZh;

                // Measure wrapped height; if too many lines overflow availH, switch to scrollable reading panel
                double neededH = 0;
                if (hasSpk)
                {
                    _biSpeaker.Measure(new System.Windows.Size(width, double.PositiveInfinity));
                    neededH += _biSpeaker.DesiredSize.Height + 2;
                }
                _biBody.Measure(new System.Windows.Size(width, double.PositiveInfinity));
                neededH += _biBody.DesiredSize.Height;

                if (neededH > availH + 2)
                {
                    _bilingualDlgHost.Visibility = Visibility.Collapsed;
                    ShowScrollReader(left, top, width, availH, spkSize, bodySize, dpiX, dpiY);
                }
                else
                {
                    HideScrollReader();
                    Canvas.SetLeft(_bilingualDlgHost, left);
                    Canvas.SetTop(_bilingualDlgHost, top);
                    _bilingualDlgHost.Width = width;
                    _bilingualDlgHost.Height = availH;
                    _bilingualDlgHost.Visibility = Visibility.Visible;
                }
            }
            else if (_mode == "cover")
            {
                _bilingualDlgHost.Visibility = Visibility.Collapsed;
                HideScrollReader();

                // Cover bottom dialogue area (avoiding bottom-right Space prompt on far right x > 0.895)
                double panelTop = dipH * Math.Max(0.0, spkRoi.y - 0.032);
                double panelH = dipH - panelTop;
                double panelW = dipW * 0.895;

                Canvas.SetLeft(_coverDlgPanel, 0);
                Canvas.SetTop(_coverDlgPanel, panelTop);
                _coverDlgPanel.Width = panelW;
                _coverDlgPanel.Height = panelH;

                double padL = dipW * (dlgRoi.x + 0.01);
                double padR = dipW * 0.02;
                double divLocalY = dipH * divYRatio - panelTop;

                double spkFontSize = Math.Max(18, Math.Min(42, dipH * 0.031));
                double bodyFontSize = Math.Max(16, Math.Min(34, dipH * 0.0245));

                _coverSpeaker.Text = _speakerZh;
                _coverSpeaker.FontSize = spkFontSize;
                _coverSpeaker.Margin = new Thickness(padL, 0, padR, Math.Max(4, panelH - divLocalY + dipH * 0.01));

                _coverDivider.Margin = new Thickness(padL, Math.Max(2, divLocalY), padR, 0);

                _coverBody.Text = _dialogueZh;
                _coverBody.FontSize = bodyFontSize;
                _coverBody.LineHeight = bodyFontSize * 1.44;
                _coverBody.Margin = new Thickness(padL, Math.Max(6, divLocalY + dipH * 0.016), padR, dipH * 0.02);

                _coverDlgPanel.Visibility = Visibility.Visible;
            }
        }

        private void RenderChoices(double dipW, double dipH, double dpiX, double dpiY)
        {
            _choicesLayer.Children.Clear();
            if (_isPaused || !_scene.HasChoices || _scene.ChoiceRects == null || _scene.ChoiceRects.Count == 0 || _choicesZh.Count == 0)
                return;

            int count = Math.Min(_scene.ChoiceRects.Count, _choicesZh.Count);
            for (int i = 0; i < count; i++)
            {
                string zh = _choicesZh[i];
                if (string.IsNullOrWhiteSpace(zh)) continue;

                Rectangle r = _scene.ChoiceRects[i];
                double x = r.Left / Math.Max(0.5, dpiX);
                double y = r.Top / Math.Max(0.5, dpiY);
                double w = r.Width / Math.Max(0.5, dpiX);
                double h = r.Height / Math.Max(0.5, dpiY);

                if (_mode == "cover")
                {
                    // Directly cover each Blue Archive white choice button (click-through passes clicks straight to game!)
                    double fontSize = Math.Max(14, Math.Min(28, h * 0.44));
                    var btnCover = new Border
                    {
                        Width = w,
                        Height = h,
                        Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 248, 252)),
                        BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(186, 204, 224)),
                        BorderThickness = new Thickness(1.5),
                        CornerRadius = new CornerRadius(Math.Max(4, h * 0.14)),
                        Padding = new Thickness(Math.Max(10, w * 0.03), 2, Math.Max(10, w * 0.03), 2),
                        IsHitTestVisible = false,
                        Child = new TextBlock
                        {
                            Text = zh,
                            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(36, 52, 74)),
                            FontFamily = new System.Windows.Media.FontFamily("Microsoft JhengHei UI"),
                            FontSize = fontSize,
                            FontWeight = FontWeights.Bold,
                            TextAlignment = TextAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            TextWrapping = TextWrapping.Wrap
                        }
                    };
                    Canvas.SetLeft(btnCover, x);
                    Canvas.SetTop(btnCover, y);
                    _choicesLayer.Children.Add(btnCover);
                }
                else if (_mode == "bilingual")
                {
                    // Pure transparent outlined text floating right above each choice button (NO background box)
                    double fontSize = Math.Max(15, Math.Min(26, dipH * 0.021));
                    var ot = new OutlinedTextBlock
                    {
                        Text = zh,
                        FontSize = fontSize,
                        FontWeight = FontWeights.Bold,
                        Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(253, 230, 138)),
                        Stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(240, 8, 13, 24)),
                        StrokeThickness = 2.6,
                        TextAlignment = TextAlignment.Center,
                        MaxTextWidth = w,
                        Width = w,
                        IsHitTestVisible = false
                    };
                    ot.Measure(new System.Windows.Size(w, 200));
                    double textH = ot.DesiredSize.Height;
                    Canvas.SetLeft(ot, Math.Max(0, x));
                    Canvas.SetTop(ot, Math.Max(4, y - textH - 2));
                    _choicesLayer.Children.Add(ot);
                }
            }
        }
    }
}
