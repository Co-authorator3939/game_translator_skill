using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GameTranslator
{
    public class MainWindow : Window
    {
        private const int HK_SNIP = 9001;
        private const int HK_PAUSE = 9002;
        private const int HK_RESCAN = 9003;
        private const int HK_MODE = 9004;
        private const string EmptyOcrPlaceholder = "(未辨識出文字，仍可輸入問題由 Agent 看截圖回答)";

        private readonly IpcStore _store;
        private readonly OcrEngineService _ocr;
        private readonly WatcherService _watcher;
        private readonly NoteService _noteService;
        private readonly UiPrefs _prefs;
        private readonly string _gamesDir;

        private HwndSource _hwndSource;
        private bool _isSnipping;

        // UI Controls
        private TextBlock _gameBadge;
        private TextBlock _statusBadge;
        private Border _statusPill;
        private TextBlock _ocrBadge;
        private Border _ocrPill;
        private Button _pauseBtn;
        private Button _topmostBtn;
        private ComboBox _backendCombo;
        private List<BackendOption> _backendOptions;
        private bool _suppressBackendEvent;
        private ComboBox _modeCombo;
        private bool _suppressModeEvent;
        private SubtitleOverlayWindow _overlay;
        private static readonly string[] DisplayModeKeys = new string[] { "secondary", "bilingual", "cover" };
        private static readonly string[] DisplayModeLabels = new string[] { "📺 副螢幕（乾淨）", "💬 雙語純字（上方）", "🎭 沉浸覆蓋（原文）" };

        // Glossary Quick-Add Card
        private Border _glossaryCard;
        private TextBox _glossJpBox;
        private TextBox _glossZhBox;
        private TextBlock _glossStatusText;
        private TextBlock _glossPreviewText;

        // Live Dialogue Card
        private TextBlock _speakerText;
        private TextBlock _eventIdText;
        private TextBlock _zhText;
        private TextBox _jpText;

        // Choices Card
        private Border _choicesCard;
        private StackPanel _choicesPanel;
        private int _currentChoicesEventId;

        // Snip & Ask Card
        private Border _snipCard;
        private System.Windows.Controls.Image _snipThumb;
        private TextBox _snipOcrBox;
        private TextBox _snipQuestionBox;
        private TextBlock _snipPlaceholder;
        private TextBox _snipAnswerBox;
        private TextBlock _snipStatusText;
        private SnipResult _lastSnip;
        private int _lastSnipEventId;
        private string _lastSnipKind = "snip";
        private string _lastSnipSpeaker = "";

        // Backlog & Resumable Archive Selector
        private ScrollViewer _backlogScroll;
        private StackPanel _backlogPanel;
        private ComboBox _historyCombo;
        private List<ArchiveInfo> _archiveList = new List<ArchiveInfo>();
        private bool _suppressHistoryEvent;
        private DockPanel _renameBar;
        private TextBox _renameBox;
        private TextBlock _historyHintText;
        private readonly Dictionary<int, BacklogRowRefs> _backlogRows = new Dictionary<int, BacklogRowRefs>();
        private int _currentDialogueEventId;

        // Quick Notebook + Inline Ghost Text
        private Button _noteToggleBtn;
        private Button _noteFileBtn;
        private TextBlock _noteStatusText;
        private Button _noteSendBtn;
        private Border _noteBodyBorder;
        private TextBox _noteInputBox;
        private ScrollViewer _noteGhostScroll;
        private TextBlock _noteGhostTextBlock;
        private Run _noteGhostPrefixRun;
        private Run _noteGhostSuffixRun;
        private TextBlock _notePlaceholder;
        private DispatcherTimer _noteDebounceTimer;
        private string _noteGhostPrefix = "";
        private string _noteGhostSuffix = "";
        private string _noteLastText = "";
        private bool _noteImeComposing;
        private bool _suppressNoteTextChanged;
        private bool _noteScrollHooked;

        // Startup & Switchable Archive Picker Overlay
        private Border _pickerOverlay;
        private TextBlock _pickerGameText;
        private TextBox _pickerNewNameBox;
        private TextBlock _pickerNewNamePlaceholder;
        private TextBlock _pickerErrorText;
        private Button _pickerCancelBtn;
        private TextBlock _pickerListHeader;
        private CheckBox _pickerAllGamesCheck;
        private StackPanel _pickerListPanel;
        private List<ArchiveInfo> _pickerAllArchives = new List<ArchiveInfo>();
        private bool _pickerCanCancel;
        private readonly Dictionary<string, string> _gameDisplayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Theme brushes
        private static readonly SolidColorBrush BgDark = BrushHex(0x0B, 0x11, 0x20);
        private static readonly SolidColorBrush BgCard = BrushHex(0x13, 0x1D, 0x33);
        private static readonly SolidColorBrush BgCardAlt = BrushHex(0x18, 0x24, 0x3E);
        private static readonly SolidColorBrush BorderSubtle = BrushHex(0x27, 0x36, 0x54);
        private static readonly SolidColorBrush AccentCyan = BrushHex(0x38, 0xBD, 0xF8);
        private static readonly SolidColorBrush AccentAmber = BrushHex(0xFB, 0xBF, 0x24);
        private static readonly SolidColorBrush AccentGreen = BrushHex(0x34, 0xD3, 0x99);
        private static readonly SolidColorBrush TextPrimary = BrushHex(0xF8, 0xFA, 0xFC);
        private static readonly SolidColorBrush TextSecondary = BrushHex(0x94, 0xA3, 0xB8);
        private static readonly SolidColorBrush TextMuted = BrushHex(0x64, 0x74, 0x8B);

        private class BacklogRowRefs
        {
            public Border Row;
            public TextBox Speaker;
            public TextBox Zh;
            public TextBox Jp;
            public Button TranslateBtn;
            public HistoryEntry Entry;
        }

        public MainWindow(IpcStore store, OcrEngineService ocr, WatcherService watcher, string gamesDir, NoteService noteService = null)
        {
            _store = store;
            _ocr = ocr;
            _watcher = watcher;
            _noteService = noteService ?? new NoteService(store);
            _gamesDir = gamesDir;
            _prefs = store.LoadPrefs();
            if (!string.IsNullOrWhiteSpace(_prefs.note_file_path))
                _noteService.SetNotebookPath(_prefs.note_file_path);

            Title = "Game Story Translator";
            Background = BgDark;
            Foreground = TextPrimary;
            FontFamily = new System.Windows.Media.FontFamily("Microsoft JhengHei UI");
            Topmost = _prefs.topmost;
            MinWidth = 380;
            MinHeight = 320;

            LoadGameDisplayNames();
            BuildUi();
            ShowArchivePicker(false);

            SourceInitialized += OnSourceInitialized;
            Closing += OnClosing;
            PreviewKeyDown += OnMainWindowPreviewKeyDown;

            _watcher.StatusChanged += delegate(string s) { Dispatcher.BeginInvoke(new Action(delegate { UpdateStatusUi(s); })); };
            _watcher.EventEmitted += delegate(OcrEvent ev, bool skipTrans) { Dispatcher.BeginInvoke(new Action(delegate { OnEventEmitted(ev, skipTrans); })); };
            _watcher.ChoicesCleared += delegate { Dispatcher.BeginInvoke(new Action(delegate { _currentChoicesEventId = 0; _choicesCard.Visibility = Visibility.Collapsed; if (_overlay != null) _overlay.ClearChoices(); })); };
            _watcher.SceneUpdated += delegate(SceneVisualState st) { Dispatcher.BeginInvoke(new Action(delegate { if (_overlay != null) _overlay.UpdateScene(st); })); };
            _watcher.DialoguePendingChanged += delegate(bool pending) { Dispatcher.BeginInvoke(new Action(delegate { if (_overlay != null) _overlay.SetDialoguePending(pending); })); };
            _store.TranslationReceived += delegate(TranslationReply r) { Dispatcher.BeginInvoke(new Action(delegate { OnTranslationReceived(r); })); };
            _store.CommandReceived += delegate(ControlCommand c) { Dispatcher.BeginInvoke(new Action(delegate { OnCommandReceived(c); })); };
            _store.BackendError += delegate(string err) { Dispatcher.BeginInvoke(new Action(delegate { _eventIdText.Text = "⚠ " + err; })); };
            _store.ArchiveListChanged += delegate { Dispatcher.BeginInvoke(new Action(delegate { RefreshArchiveDropdown(); })); };
            _ocr.BackendChanged += delegate(string eng, bool fb, string reason) { Dispatcher.BeginInvoke(new Action(delegate { UpdateOcrBadgeUi(); })); };
            _noteService.CompletionReceived += delegate(NoteCompletionEventArgs args) { Dispatcher.BeginInvoke(new Action(delegate { OnNoteCompletionReceived(args); })); };
            _noteService.WorkerStatusChanged += delegate(bool online) { Dispatcher.BeginInvoke(new Action(delegate { UpdateNoteStatusHint(); })); };
        }

        private void BuildUi()
        {
            var root = new Grid { Margin = new Thickness(10) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 0: Toolbar
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 1: Glossary Quick Bar
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 2: Current Dialogue
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 3: Choices
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 4: Snip Card
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 5: Backlog
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 6: Quick Notebook

            // === Row 0: Toolbar ===
            var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };

            var leftInfo = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _gameBadge = new TextBlock
            {
                Text = _watcher.Profile.name,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = AccentCyan,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            _statusBadge = new TextBlock { Text = "啟動中", FontSize = 11.5, Foreground = AccentGreen };
            _statusPill = new Border
            {
                Background = BrushHex(0x0F, 0x29, 0x22),
                BorderBrush = BrushHex(0x1E, 0x5C, 0x45),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2, 8, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = _statusBadge
            };
            _ocrBadge = new TextBlock { Text = "OCR: " + _ocr.ActiveBackendLabel, FontSize = 11, Foreground = AccentGreen };
            _ocrPill = new Border
            {
                Background = BrushHex(0x0F, 0x29, 0x22),
                BorderBrush = BrushHex(0x1E, 0x5C, 0x45),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = _ocrBadge
            };
            UpdateOcrBadgeUi();
            leftInfo.Children.Add(_gameBadge);
            leftInfo.Children.Add(_statusPill);
            leftInfo.Children.Add(_ocrPill);
            DockPanel.SetDock(leftInfo, Dock.Left);
            topBar.Children.Add(leftInfo);

            var btnPanel = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };

            // Backend / Model Selector Dropdown
            var bCfg = _store.LoadBackendsConfig();
            _backendOptions = bCfg.backends;
            _backendCombo = new ComboBox
            {
                FontSize = 11.5,
                Height = 25,
                MinWidth = 175,
                Margin = new Thickness(6, 0, 4, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                Background = BrushHex(0xE2, 0xE8, 0xF0),
                Foreground = BrushHex(0x0F, 0x17, 0x2A),
                ToolTip = "切換後端翻譯模型（Agent Subagent 階層 或 本地 Strata / Ollama）"
            };
            int selIdx = 0;
            string wantId = !string.IsNullOrEmpty(_prefs.backend_id) ? _prefs.backend_id : bCfg.default_backend;
            for (int bi = 0; bi < _backendOptions.Count; bi++)
            {
                _backendCombo.Items.Add(_backendOptions[bi].label);
                if (string.Equals(_backendOptions[bi].id, wantId, StringComparison.OrdinalIgnoreCase))
                    selIdx = bi;
            }
            _suppressBackendEvent = true;
            _backendCombo.SelectedIndex = selIdx;
            _suppressBackendEvent = false;
            if (_backendOptions.Count > 0) _store.SetBackend(_backendOptions[selIdx], false);
            _backendCombo.SelectionChanged += OnBackendSelectionChanged;

            // Display Mode Selector Dropdown (Secondary / Bilingual Outlined / Immersive Cover)
            _modeCombo = new ComboBox
            {
                FontSize = 11.5,
                Height = 25,
                MinWidth = 148,
                Margin = new Thickness(4, 0, 4, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                Background = BrushHex(0xE2, 0xE8, 0xF0),
                Foreground = BrushHex(0x0F, 0x17, 0x2A),
                ToolTip = "切換翻譯顯示模式：副螢幕乾淨 / 原文上方透明純字 / 沉浸覆蓋原文與選項 (Alt+Shift+M)"
            };
            // Always start in Bilingual Outlined mode ("bilingual") on launch
            int modeIdx = 1;
            _prefs.display_mode = "bilingual";
            for (int mi = 0; mi < DisplayModeKeys.Length; mi++)
            {
                _modeCombo.Items.Add(DisplayModeLabels[mi]);
            }
            _suppressModeEvent = true;
            _modeCombo.SelectedIndex = modeIdx;
            _suppressModeEvent = false;
            _modeCombo.SelectionChanged += OnModeSelectionChanged;

            var snipBtn = MakeButton("✂ 框選提問 (Win+Shift+Q)", BrushHex(0x02, 0x84, 0xC7), System.Windows.Media.Brushes.White);
            snipBtn.Click += delegate { TriggerSnip(); };

            var glossBtn = MakeButton("📖 術語", BgCardAlt, AccentAmber);
            glossBtn.ToolTip = "新增或檢視遊戲專有名詞術語表（即時生效）";
            glossBtn.Click += delegate { ToggleGlossaryCard(); };

            var rescanBtn = MakeButton("↻", BgCardAlt, TextPrimary);
            rescanBtn.ToolTip = "強制重新辨識目前畫面 (Alt+R)";
            rescanBtn.Click += delegate { _watcher.RequestForceRescan(); };

            _pauseBtn = MakeButton("❚❚", BgCardAlt, TextPrimary);
            _pauseBtn.ToolTip = "暫停／開啟自動翻譯（暫停時仍持續記錄日文原文 Log，開啟後不回頭補翻）(Alt+P)";
            _pauseBtn.Click += delegate { TogglePause(); };

            var fontDown = MakeButton("A-", BgCardAlt, TextSecondary);
            fontDown.Click += delegate { AdjustFont(-2); };
            var fontUp = MakeButton("A+", BgCardAlt, TextSecondary);
            fontUp.Click += delegate { AdjustFont(2); };

            _topmostBtn = MakeButton(_prefs.topmost ? "📌" : "置頂", _prefs.topmost ? BrushHex(0x1E, 0x3A, 0x5F) : BgCardAlt, _prefs.topmost ? AccentCyan : TextSecondary);
            _topmostBtn.ToolTip = "切換視窗置頂";
            _topmostBtn.Click += delegate { ToggleTopmost(); };

            var resetPosBtn = MakeButton("↺", BgCardAlt, TextSecondary);
            resetPosBtn.ToolTip = "重置視窗到右側螢幕下方 1/3";
            resetPosBtn.Click += delegate { ResetWindowPosition(); };

            var clearBtn = MakeButton("📄", BgCardAlt, TextSecondary);
            clearBtn.ToolTip = "歸檔目前劇情紀錄並開新一份（無內容則不留空檔）";
            clearBtn.Click += delegate { ClearAll(); };

            btnPanel.Children.Add(_backendCombo);
            btnPanel.Children.Add(_modeCombo);
            btnPanel.Children.Add(snipBtn);
            btnPanel.Children.Add(glossBtn);
            btnPanel.Children.Add(rescanBtn);
            btnPanel.Children.Add(_pauseBtn);
            btnPanel.Children.Add(fontDown);
            btnPanel.Children.Add(fontUp);
            btnPanel.Children.Add(_topmostBtn);
            btnPanel.Children.Add(resetPosBtn);
            btnPanel.Children.Add(clearBtn);
            topBar.Children.Add(btnPanel);

            Grid.SetRow(topBar, 0);
            root.Children.Add(topBar);

            // === Row 1: Glossary Quick-Add Card ===
            _glossaryCard = new Border
            {
                Background = BrushHex(0x17, 0x1E, 0x33),
                BorderBrush = AccentAmber,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 8, 12, 10),
                Margin = new Thickness(0, 0, 0, 8),
                Visibility = Visibility.Collapsed
            };
            var glossStack = new StackPanel();
            var glossHdr = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var glossClose = MakeButton("×", System.Windows.Media.Brushes.Transparent, TextSecondary);
            glossClose.Padding = new Thickness(6, 1, 6, 1);
            glossClose.Click += delegate { _glossaryCard.Visibility = Visibility.Collapsed; };
            DockPanel.SetDock(glossClose, Dock.Right);
            glossHdr.Children.Add(glossClose);

            var glossTitle = new StackPanel { Orientation = Orientation.Horizontal };
            glossTitle.Children.Add(new TextBlock
            {
                Text = "📖 遊戲術語表（新增後立即生效）",
                FontSize = 12.5,
                FontWeight = FontWeights.Bold,
                Foreground = AccentAmber,
                Margin = new Thickness(0, 0, 8, 0)
            });
            _glossStatusText = new TextBlock { Text = "", FontSize = 11.5, Foreground = AccentGreen, VerticalAlignment = VerticalAlignment.Center };
            glossTitle.Children.Add(_glossStatusText);
            glossHdr.Children.Add(glossTitle);
            glossStack.Children.Add(glossHdr);

            var glossRow = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            glossRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            glossRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            glossRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            glossRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            glossRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _glossJpBox = new TextBox
            {
                Background = BgDark,
                Foreground = TextPrimary,
                CaretBrush = AccentAmber,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(7, 4, 7, 4),
                FontSize = 13,
                ToolTip = "原文（例：ワイルドハント）"
            };
            var arrowTb = new TextBlock
            {
                Text = " → ",
                Foreground = TextSecondary,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center
            };
            _glossZhBox = new TextBox
            {
                Background = BgDark,
                Foreground = TextPrimary,
                CaretBrush = AccentAmber,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(7, 4, 7, 4),
                FontSize = 13,
                ToolTip = "指定譯名（例：狂獵）"
            };
            _glossZhBox.KeyDown += delegate(object s, KeyEventArgs ke)
            {
                if (ke.Key == Key.Enter) { ke.Handled = true; AddGlossaryFromUi(); }
            };
            var btnAddGloss = MakeButton("＋ 加入術語", BrushHex(0xB4, 0x53, 0x09), System.Windows.Media.Brushes.White);
            btnAddGloss.Click += delegate { AddGlossaryFromUi(); };
            var btnRetransGloss = MakeButton("↻ 重翻本句", BgCardAlt, AccentCyan);
            btnRetransGloss.ToolTip = "立刻用最新術語表重新翻譯目前畫面上的台詞";
            btnRetransGloss.Click += delegate { _watcher.RequestForceRescan(); };

            Grid.SetColumn(_glossJpBox, 0);
            Grid.SetColumn(arrowTb, 1);
            Grid.SetColumn(_glossZhBox, 2);
            Grid.SetColumn(btnAddGloss, 3);
            Grid.SetColumn(btnRetransGloss, 4);
            glossRow.Children.Add(_glossJpBox);
            glossRow.Children.Add(arrowTb);
            glossRow.Children.Add(_glossZhBox);
            glossRow.Children.Add(btnAddGloss);
            glossRow.Children.Add(btnRetransGloss);
            glossStack.Children.Add(glossRow);

            _glossPreviewText = new TextBlock
            {
                Text = "",
                FontSize = 11.5,
                Foreground = TextSecondary,
                TextWrapping = TextWrapping.Wrap
            };
            glossStack.Children.Add(_glossPreviewText);
            _glossaryCard.Child = glossStack;
            Grid.SetRow(_glossaryCard, 1);
            root.Children.Add(_glossaryCard);

            // === Row 2: Current Live Dialogue Card ===
            var dlgCard = new Border
            {
                Background = BgCard,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 10, 14, 12),
                Margin = new Thickness(0, 0, 0, 8)
            };
            var dlgStack = new StackPanel();
            var dlgHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            _speakerText = new TextBlock
            {
                Text = "等待遊戲劇情對話…",
                FontSize = Math.Max(13, _prefs.font_size - 3),
                FontWeight = FontWeights.Bold,
                Foreground = AccentCyan
            };
            _eventIdText = new TextBlock
            {
                Text = "",
                FontSize = 11.5,
                Foreground = TextMuted,
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(_eventIdText, Dock.Right);
            dlgHeader.Children.Add(_eventIdText);
            dlgHeader.Children.Add(_speakerText);

            _zhText = new TextBlock
            {
                Text = "進入劇情畫面後會自動辨識並由翻譯 Subagent 即時顯示繁體中文。",
                FontSize = _prefs.font_size,
                FontWeight = FontWeights.Medium,
                Foreground = TextPrimary,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = _prefs.font_size * 1.42,
                Margin = new Thickness(0, 0, 0, 6)
            };

            _jpText = new TextBox
            {
                Text = "",
                FontSize = Math.Max(12, _prefs.font_size - 4),
                Foreground = TextSecondary,
                Background = System.Windows.Media.Brushes.Transparent,
                BorderThickness = new Thickness(0),
                IsReadOnly = true,
                IsReadOnlyCaretVisible = false,
                FocusVisualStyle = null,
                TextWrapping = TextWrapping.Wrap,
                Padding = new Thickness(0),
                SelectionBrush = AccentCyan,
                SelectionOpacity = 0.35,
                Visibility = Visibility.Collapsed
            };
            AttachSafeCopyHandler(_jpText);

            dlgStack.Children.Add(dlgHeader);
            dlgStack.Children.Add(_zhText);
            dlgStack.Children.Add(_jpText);
            dlgCard.Child = dlgStack;
            Grid.SetRow(dlgCard, 2);
            root.Children.Add(dlgCard);

            // === Row 3: Choices Card ===
            _choicesCard = new Border
            {
                Background = BrushHex(0x1E, 0x22, 0x35),
                BorderBrush = BrushHex(0x85, 0x5E, 0x16),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 8, 12, 10),
                Margin = new Thickness(0, 0, 0, 8),
                Visibility = Visibility.Collapsed
            };
            var choiceOuter = new StackPanel();
            choiceOuter.Children.Add(new TextBlock
            {
                Text = "✦ 劇情選項（自動偵測）",
                FontSize = 12.5,
                FontWeight = FontWeights.Bold,
                Foreground = AccentAmber,
                Margin = new Thickness(0, 0, 0, 6)
            });
            _choicesPanel = new StackPanel();
            choiceOuter.Children.Add(_choicesPanel);
            _choicesCard.Child = choiceOuter;
            Grid.SetRow(_choicesCard, 3);
            root.Children.Add(_choicesCard);

            // === Row 4: Snip & Ask Card (with direct question input bar + live answer box) ===
            _snipCard = new Border
            {
                Background = BrushHex(0x11, 0x23, 0x38),
                BorderBrush = AccentCyan,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 8, 12, 10),
                Margin = new Thickness(0, 0, 0, 8),
                Visibility = Visibility.Collapsed
            };
            var snipGrid = new Grid();
            snipGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Header
            snipGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Thumb + OCR
            snipGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Question input bar
            snipGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Quick preset buttons
            snipGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Answer panel

            var snipHdr = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var snipClose = MakeButton("× 清除", System.Windows.Media.Brushes.Transparent, TextSecondary);
            snipClose.Padding = new Thickness(6, 1, 6, 1);
            snipClose.ToolTip = "收起並清除框選提問焦點（避免影響後續終端提問）";
            snipClose.Click += delegate
            {
                _snipCard.Visibility = Visibility.Collapsed;
                _store.ClearPinned();
                _lastSnip = null;
                _lastSnipEventId = 0;
            };
            DockPanel.SetDock(snipClose, Dock.Right);
            snipHdr.Children.Add(snipClose);

            var snipTitleStack = new StackPanel { Orientation = Orientation.Horizontal };
            snipTitleStack.Children.Add(new TextBlock
            {
                Text = "✂ 框選提問焦點",
                FontSize = 12.5,
                FontWeight = FontWeights.Bold,
                Foreground = AccentCyan,
                Margin = new Thickness(0, 0, 8, 0)
            });
            _snipStatusText = new TextBlock
            {
                Text = "輸入問題按 Enter 立即解答，或直接於終端追問",
                FontSize = 11.5,
                Foreground = AccentGreen,
                VerticalAlignment = VerticalAlignment.Center
            };
            snipTitleStack.Children.Add(_snipStatusText);
            snipHdr.Children.Add(snipTitleStack);
            Grid.SetRow(snipHdr, 0);
            snipGrid.Children.Add(snipHdr);

            var snipBody = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            _snipThumb = new System.Windows.Controls.Image
            {
                MaxWidth = 140,
                MaxHeight = 70,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Top
            };
            DockPanel.SetDock(_snipThumb, Dock.Left);
            snipBody.Children.Add(_snipThumb);

            _snipOcrBox = new TextBox
            {
                Background = BgDark,
                Foreground = TextPrimary,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 4, 6, 4),
                FontSize = 13.5,
                TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = true,
                MaxHeight = 64,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            AttachSafeCopyHandler(_snipOcrBox);
            snipBody.Children.Add(_snipOcrBox);
            Grid.SetRow(snipBody, 1);
            snipGrid.Children.Add(snipBody);

            // Dedicated Question Input Bar
            var askRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var btnAskSend = MakeButton("🚀 送出提問", BrushHex(0x02, 0x84, 0xC7), System.Windows.Media.Brushes.White);
            btnAskSend.Padding = new Thickness(10, 4, 10, 4);
            btnAskSend.FontWeight = FontWeights.SemiBold;
            btnAskSend.Click += delegate { SendSnipQuestion(null); };
            DockPanel.SetDock(btnAskSend, Dock.Right);
            askRow.Children.Add(btnAskSend);

            var qHost = new Grid();
            _snipQuestionBox = new TextBox
            {
                Background = BrushHex(0x09, 0x13, 0x24),
                Foreground = TextPrimary,
                CaretBrush = AccentCyan,
                BorderBrush = AccentCyan,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 5, 8, 5),
                FontSize = 13,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            _snipPlaceholder = new TextBlock
            {
                Text = "針對這段文字直接提問（例：文法拆解、單字讀音、語氣差異…）按 Enter 送出",
                Foreground = TextMuted,
                FontSize = 12,
                Margin = new Thickness(10, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            _snipQuestionBox.TextChanged += delegate
            {
                _snipPlaceholder.Visibility = string.IsNullOrEmpty(_snipQuestionBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            };
            _snipQuestionBox.KeyDown += delegate(object s, KeyEventArgs ke)
            {
                if (ke.Key == Key.Enter)
                {
                    ke.Handled = true;
                    SendSnipQuestion(null);
                }
            };
            qHost.Children.Add(_snipQuestionBox);
            qHost.Children.Add(_snipPlaceholder);
            askRow.Children.Add(qHost);
            Grid.SetRow(askRow, 2);
            snipGrid.Children.Add(askRow);

            // Quick 1-click preset chips
            var snipBtns = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 4) };
            var btnPresetTrans = MakeButton("⚡ 翻譯這段", BgCardAlt, TextPrimary);
            btnPresetTrans.Click += delegate { SendSnipQuestion("請自然翻譯這段文字成繁體中文，若有 OCR 誤差請一併修正原文。"); };
            var btnPresetVocab = MakeButton("📖 單字＋讀音", BgCardAlt, AccentCyan);
            btnPresetVocab.Click += delegate { SendSnipQuestion("請拆解這段文字的關鍵單字、平假名讀音與中文意思。"); };
            var btnPresetGrammar = MakeButton("🧩 文法拆解", BgCardAlt, AccentAmber);
            btnPresetGrammar.Click += delegate { SendSnipQuestion("請拆解這段文字的文法結構、助詞用法與在此劇情語境中的語氣。"); };
            var btnSnipCopy = MakeButton("📋 複製原文", BgCardAlt, TextSecondary);
            btnSnipCopy.Click += delegate { CopySafe(_snipOcrBox.Text); _snipStatusText.Text = "已複製到剪貼簿"; };

            snipBtns.Children.Add(btnPresetTrans);
            snipBtns.Children.Add(btnPresetVocab);
            snipBtns.Children.Add(btnPresetGrammar);
            snipBtns.Children.Add(btnSnipCopy);
            Grid.SetRow(snipBtns, 3);
            snipGrid.Children.Add(snipBtns);

            // Scrollable Answer Box (shown once answered)
            _snipAnswerBox = new TextBox
            {
                Background = BrushHex(0x0A, 0x15, 0x26),
                Foreground = AccentAmber,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 6, 8, 6),
                FontSize = 13.5,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 155,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Margin = new Thickness(0, 2, 0, 0),
                Visibility = Visibility.Collapsed
            };
            AttachSafeCopyHandler(_snipAnswerBox);
            Grid.SetRow(_snipAnswerBox, 4);
            snipGrid.Children.Add(_snipAnswerBox);

            _snipCard.Child = snipGrid;
            Grid.SetRow(_snipCard, 4);
            root.Children.Add(_snipCard);

            // === Row 5: Scrollable Story Backlog ===
            var backlogOuter = new Border
            {
                Background = BrushHex(0x0E, 0x16, 0x28),
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 6, 8, 6)
            };
            var backlogDock = new DockPanel();

            var histBar = new StackPanel { Margin = new Thickness(2, 0, 2, 5) };
            var histTopRow = new DockPanel();

            var histRightBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var btnPickArchive = MakeButton("📂 選擇紀錄", BgCardAlt, TextPrimary);
            btnPickArchive.Padding = new Thickness(7, 2, 7, 2);
            btnPickArchive.FontSize = 11.5;
            btnPickArchive.ToolTip = "開啟紀錄選擇總覽（檢視句數與最後一句，選擇接續或新開）";
            btnPickArchive.Click += delegate { ShowArchivePicker(true); };

            var btnRename = MakeButton("✏ 改名", BgCardAlt, AccentCyan);
            btnRename.Padding = new Thickness(7, 2, 7, 2);
            btnRename.FontSize = 11.5;
            btnRename.ToolTip = "重新命名目前選取的劇情紀錄檔";
            btnRename.Click += delegate { ToggleRenameBar(true); };

            var btnNewArchive = MakeButton("＋ 歸檔新開", BgCardAlt, AccentAmber);
            btnNewArchive.Padding = new Thickness(7, 2, 7, 2);
            btnNewArchive.FontSize = 11.5;
            btnNewArchive.ToolTip = "保留目前紀錄並開啟新的一份紀錄（若目前無內容則不產生空檔）";
            btnNewArchive.Click += delegate { ClearAll(); };

            histRightBtns.Children.Add(btnPickArchive);
            histRightBtns.Children.Add(btnRename);
            histRightBtns.Children.Add(btnNewArchive);
            DockPanel.SetDock(histRightBtns, Dock.Right);
            histTopRow.Children.Add(histRightBtns);

            var histLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            histLeft.Children.Add(new TextBlock
            {
                Text = "📜 紀錄：",
                FontSize = 11.5,
                Foreground = TextSecondary,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 4, 0)
            });
            _historyCombo = new ComboBox
            {
                FontSize = 11.5,
                Height = 24,
                MinWidth = 210,
                MaxWidth = 360,
                VerticalContentAlignment = VerticalAlignment.Center,
                Background = BrushHex(0xE2, 0xE8, 0xF0),
                Foreground = BrushHex(0x0F, 0x17, 0x2A),
                ToolTip = "選擇要接續檢視與寫入的歷史紀錄檔（位於 state\\archives\\）"
            };
            _historyCombo.SelectionChanged += OnHistorySelectionChanged;
            histLeft.Children.Add(_historyCombo);
            histTopRow.Children.Add(histLeft);
            histBar.Children.Add(histTopRow);

            // Inline rename bar (hidden until ✏ 改名 clicked)
            _renameBar = new DockPanel { Margin = new Thickness(0, 5, 0, 0), Visibility = Visibility.Collapsed };
            var btnRenameCancel = MakeButton("×", BgCardAlt, TextSecondary);
            btnRenameCancel.Padding = new Thickness(7, 2, 7, 2);
            btnRenameCancel.Click += delegate { ToggleRenameBar(false); };
            var btnRenameSave = MakeButton("✔ 儲存", BrushHex(0x02, 0x84, 0xC7), System.Windows.Media.Brushes.White);
            btnRenameSave.Padding = new Thickness(8, 2, 8, 2);
            btnRenameSave.Click += delegate { CommitRename(); };
            DockPanel.SetDock(btnRenameCancel, Dock.Right);
            DockPanel.SetDock(btnRenameSave, Dock.Right);
            _renameBar.Children.Add(btnRenameCancel);
            _renameBar.Children.Add(btnRenameSave);
            _renameBox = new TextBox
            {
                Background = BgDark,
                Foreground = TextPrimary,
                CaretBrush = AccentCyan,
                BorderBrush = AccentCyan,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 3, 6, 3),
                FontSize = 12.5,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            _renameBox.KeyDown += delegate(object s, KeyEventArgs ke)
            {
                if (ke.Key == Key.Enter) { ke.Handled = true; CommitRename(); }
                else if (ke.Key == Key.Escape) { ke.Handled = true; ToggleRenameBar(false); }
            };
            _renameBar.Children.Add(_renameBox);
            histBar.Children.Add(_renameBar);

            _historyHintText = new TextBlock
            {
                Text = "點 📌 可釘選該句追問文法／單字；暫停期間點 譯 可單獨翻譯該句",
                FontSize = 11,
                Foreground = TextMuted,
                Margin = new Thickness(2, 3, 0, 0)
            };
            histBar.Children.Add(_historyHintText);

            DockPanel.SetDock(histBar, Dock.Top);
            backlogDock.Children.Add(histBar);
            RefreshArchiveDropdown();

            _backlogPanel = new StackPanel();
            _backlogScroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = _backlogPanel
            };
            backlogDock.Children.Add(_backlogScroll);
            backlogOuter.Child = backlogDock;
            Grid.SetRow(backlogOuter, 5);
            root.Children.Add(backlogOuter);

            // === Row 6: Quick Notebook with Inline Ghost Text ===
            var noteCard = BuildNotebookCard();
            Grid.SetRow(noteCard, 6);
            root.Children.Add(noteCard);

            // Host both the normal UI and the startup/switchable archive picker overlay
            var windowHost = new Grid();
            windowHost.Children.Add(root);
            _pickerOverlay = BuildArchivePickerOverlay();
            windowHost.Children.Add(_pickerOverlay);

            Content = windowHost;
        }

        private Border BuildArchivePickerOverlay()
        {
            var overlay = new Border
            {
                Background = BgDark,
                Padding = new Thickness(14),
                Visibility = Visibility.Collapsed
            };

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 0: Header
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 1: Start New Card
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 2: Existing Archives

            // === Header ===
            var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            _pickerCancelBtn = MakeButton("× 返回目前紀錄", BgCardAlt, TextSecondary);
            _pickerCancelBtn.Padding = new Thickness(10, 4, 10, 4);
            _pickerCancelBtn.VerticalAlignment = VerticalAlignment.Top;
            _pickerCancelBtn.Visibility = Visibility.Collapsed;
            _pickerCancelBtn.Click += delegate { CancelArchivePicker(); };
            DockPanel.SetDock(_pickerCancelBtn, Dock.Right);
            hdr.Children.Add(_pickerCancelBtn);

            var titleStack = new StackPanel();
            titleStack.Children.Add(new TextBlock
            {
                Text = "📜 選擇翻譯紀錄（接續舊檔或開啟新紀錄）",
                FontSize = 15.5,
                FontWeight = FontWeights.Bold,
                Foreground = TextPrimary
            });
            _pickerGameText = new TextBlock
            {
                Text = "",
                FontSize = 12,
                Foreground = AccentCyan,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0)
            };
            titleStack.Children.Add(_pickerGameText);
            hdr.Children.Add(titleStack);
            Grid.SetRow(hdr, 0);
            grid.Children.Add(hdr);

            // === Start New Archive Card ===
            var newCard = new Border
            {
                Background = BrushHex(0x10, 0x24, 0x38),
                BorderBrush = AccentCyan,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 10)
            };
            var newStack = new StackPanel();
            var newTitleRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            newTitleRow.Children.Add(new TextBlock
            {
                Text = "✨ 直接開啟新紀錄",
                FontSize = 13.5,
                FontWeight = FontWeights.Bold,
                Foreground = AccentCyan,
                Margin = new Thickness(0, 0, 8, 0)
            });
            newTitleRow.Children.Add(new TextBlock
            {
                Text = "（空白 Session，寫入第一句時才建立檔案，不會影響任何舊紀錄）",
                FontSize = 11.5,
                Foreground = TextSecondary,
                VerticalAlignment = VerticalAlignment.Center
            });
            newStack.Children.Add(newTitleRow);

            var newInputRow = new DockPanel();
            var btnStartNew = MakeButton("＋ 直接開新紀錄", BrushHex(0x02, 0x84, 0xC7), System.Windows.Media.Brushes.White);
            btnStartNew.FontSize = 13;
            btnStartNew.FontWeight = FontWeights.SemiBold;
            btnStartNew.Padding = new Thickness(14, 6, 14, 6);
            btnStartNew.Margin = new Thickness(8, 0, 0, 0);
            btnStartNew.Click += delegate { CommitPickerNewArchive(); };
            DockPanel.SetDock(btnStartNew, Dock.Right);
            newInputRow.Children.Add(btnStartNew);

            var nameHost = new Grid();
            _pickerNewNameBox = new TextBox
            {
                Background = BrushHex(0x09, 0x13, 0x24),
                Foreground = TextPrimary,
                CaretBrush = AccentCyan,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 5, 8, 5),
                FontSize = 13,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            _pickerNewNamePlaceholder = new TextBlock
            {
                Text = "自訂紀錄名稱（選填，例如章節名；留空自動以遊戲＋時間命名，按 Enter 直接開新檔）",
                Foreground = TextMuted,
                FontSize = 12,
                Margin = new Thickness(10, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            _pickerNewNameBox.TextChanged += delegate
            {
                _pickerNewNamePlaceholder.Visibility = string.IsNullOrEmpty(_pickerNewNameBox.Text) ? Visibility.Visible : Visibility.Collapsed;
                if (_pickerErrorText != null && _pickerErrorText.Visibility == Visibility.Visible)
                    _pickerErrorText.Visibility = Visibility.Collapsed;
            };
            _pickerNewNameBox.KeyDown += delegate(object s, KeyEventArgs ke)
            {
                if (ke.Key == Key.Enter) { ke.Handled = true; CommitPickerNewArchive(); }
            };
            nameHost.Children.Add(_pickerNewNameBox);
            nameHost.Children.Add(_pickerNewNamePlaceholder);
            newInputRow.Children.Add(nameHost);
            newStack.Children.Add(newInputRow);

            _pickerErrorText = new TextBlock
            {
                Text = "",
                FontSize = 12,
                Foreground = AccentAmber,
                Margin = new Thickness(2, 6, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed
            };
            newStack.Children.Add(_pickerErrorText);
            newCard.Child = newStack;
            Grid.SetRow(newCard, 1);
            grid.Children.Add(newCard);

            // === Existing Archives List ===
            var listCard = new Border
            {
                Background = BrushHex(0x0E, 0x16, 0x28),
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 8, 10, 8)
            };
            var listDock = new DockPanel();
            var listHdr = new DockPanel { Margin = new Thickness(2, 0, 2, 8) };

            _pickerAllGamesCheck = new CheckBox
            {
                Content = "顯示其他遊戲的紀錄",
                Foreground = TextSecondary,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand
            };
            _pickerAllGamesCheck.Checked += delegate { RenderPickerArchiveList(); };
            _pickerAllGamesCheck.Unchecked += delegate { RenderPickerArchiveList(); };
            DockPanel.SetDock(_pickerAllGamesCheck, Dock.Right);
            listHdr.Children.Add(_pickerAllGamesCheck);

            _pickerListHeader = new TextBlock
            {
                Text = "📂 接續現有紀錄",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = AccentAmber,
                VerticalAlignment = VerticalAlignment.Center
            };
            listHdr.Children.Add(_pickerListHeader);
            DockPanel.SetDock(listHdr, Dock.Top);
            listDock.Children.Add(listHdr);

            _pickerListPanel = new StackPanel();
            var listScroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = _pickerListPanel
            };
            listDock.Children.Add(listScroll);
            listCard.Child = listDock;
            Grid.SetRow(listCard, 2);
            grid.Children.Add(listCard);

            overlay.Child = grid;
            return overlay;
        }

        private void LoadGameDisplayNames()
        {
            _gameDisplayNames.Clear();
            try
            {
                if (string.IsNullOrEmpty(_gamesDir) || !Directory.Exists(_gamesDir)) return;
                foreach (var dir in Directory.GetDirectories(_gamesDir))
                {
                    string profPath = Path.Combine(dir, "profile.json");
                    if (!File.Exists(profPath)) continue;
                    var prof = JsonUtil.LoadFile<GameProfile>(profPath);
                    if (prof != null && !string.IsNullOrEmpty(prof.id))
                        _gameDisplayNames[prof.id] = !string.IsNullOrEmpty(prof.name) ? prof.name : prof.id;
                }
            }
            catch { }
        }

        private string FormatGameDisplayName(string gameId)
        {
            if (string.IsNullOrEmpty(gameId)) return "未標記遊戲";
            string friendly;
            if (_gameDisplayNames.TryGetValue(gameId, out friendly) && !string.IsNullOrEmpty(friendly))
                return friendly;
            return gameId;
        }

        private void OnMainWindowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_pickerOverlay != null && _pickerOverlay.Visibility == Visibility.Visible && e.Key == Key.Escape && _pickerCanCancel)
            {
                CancelArchivePicker();
                e.Handled = true;
            }
        }

        private void ShowArchivePicker(bool canCancel)
        {
            _pickerCanCancel = canCancel;
            _watcher.SetHoldCapture(true);
            UpdateStatusUi("selecting_log");
            if (_overlay != null) { _overlay.ClearDialogue(); _overlay.ClearChoices(); }

            _pickerCancelBtn.Visibility = canCancel ? Visibility.Visible : Visibility.Collapsed;
            _pickerGameText.Text = string.Format("目前遊戲：{0}（{1}）— 選擇前不會自動寫入任何紀錄", _store.GameName, _store.GameId);
            _pickerNewNameBox.Text = "";
            _pickerErrorText.Text = "";
            _pickerErrorText.Visibility = Visibility.Collapsed;

            _pickerAllArchives = _store.ListRecentArchives(0, true);
            int otherCount = 0;
            foreach (var a in _pickerAllArchives)
            {
                if (!string.Equals(a.Game, _store.GameId, StringComparison.OrdinalIgnoreCase))
                    otherCount++;
            }
            _pickerAllGamesCheck.IsChecked = false;
            if (otherCount > 0)
            {
                _pickerAllGamesCheck.Content = string.Format("顯示其他遊戲的紀錄（另有 {0} 份）", otherCount);
                _pickerAllGamesCheck.Visibility = Visibility.Visible;
            }
            else
            {
                _pickerAllGamesCheck.Visibility = Visibility.Collapsed;
            }

            RenderPickerArchiveList();
            _pickerOverlay.Visibility = Visibility.Visible;
        }

        private void RenderPickerArchiveList()
        {
            _pickerListPanel.Children.Clear();
            bool showAll = _pickerAllGamesCheck.IsChecked == true;
            var filtered = new List<ArchiveInfo>();
            int otherHidden = 0;
            foreach (var a in _pickerAllArchives)
            {
                bool sameGame = string.Equals(a.Game, _store.GameId, StringComparison.OrdinalIgnoreCase);
                if (showAll || sameGame) filtered.Add(a);
                else otherHidden++;
            }

            _pickerListHeader.Text = showAll
                ? string.Format("📂 接續現有紀錄（全部遊戲，共 {0} 份）— 點選即可載入接續", filtered.Count)
                : string.Format("📂 接續目前遊戲的紀錄（共 {0} 份）— 點選即可載入接續", filtered.Count);

            if (filtered.Count == 0)
            {
                var emptyBox = new Border
                {
                    Background = BgCard,
                    BorderBrush = BorderSubtle,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(14, 16, 14, 16)
                };
                var sp = new StackPanel();
                sp.Children.Add(new TextBlock
                {
                    Text = otherHidden > 0
                        ? string.Format("目前遊戲（{0}）尚無歷史紀錄檔。", _store.GameName)
                        : "目前尚無任何歷史紀錄檔。",
                    FontSize = 13.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = TextPrimary
                });
                sp.Children.Add(new TextBlock
                {
                    Text = otherHidden > 0
                        ? string.Format("請點擊上方「＋ 直接開新紀錄」開始新章節；若要查看其他遊戲的 {0} 份紀錄，可勾選右上角「顯示其他遊戲的紀錄」。", otherHidden)
                        : "請直接點擊上方「＋ 直接開新紀錄」開始本次翻譯。",
                    FontSize = 12,
                    Foreground = TextSecondary,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 5, 0, 0)
                });
                emptyBox.Child = sp;
                _pickerListPanel.Children.Add(emptyBox);
                return;
            }

            string activePath = _store.HistoryPath ?? "";
            bool markedLatestForGame = false;

            foreach (var item in filtered)
            {
                var captured = item;
                bool sameGame = string.Equals(item.Game, _store.GameId, StringComparison.OrdinalIgnoreCase);
                bool isCurrentActive = _pickerCanCancel && string.Equals(item.FilePath, activePath, StringComparison.OrdinalIgnoreCase);
                bool isNewestForGame = sameGame && !markedLatestForGame;
                if (isNewestForGame) markedLatestForGame = true;

                var card = new Border
                {
                    Background = BgCard,
                    BorderBrush = isCurrentActive ? AccentGreen : BorderSubtle,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(12, 9, 12, 9),
                    Margin = new Thickness(0, 0, 0, 6),
                    Cursor = Cursors.Hand
                };

                var cardBorderBrush = isCurrentActive ? AccentGreen : BorderSubtle;
                card.MouseEnter += delegate { card.Background = BgCardAlt; card.BorderBrush = AccentCyan; };
                card.MouseLeave += delegate { card.Background = BgCard; card.BorderBrush = cardBorderBrush; };
                card.MouseLeftButtonUp += delegate { CommitPickerExistingArchive(captured); };

                var body = new StackPanel();
                var topRow = new DockPanel();

                var badges = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                if (isCurrentActive)
                    badges.Children.Add(MakePickerBadge("目前使用中", BrushHex(0x0F, 0x29, 0x22), BrushHex(0x1E, 0x5C, 0x45), AccentGreen));
                if (isNewestForGame)
                    badges.Children.Add(MakePickerBadge("最新", BrushHex(0x0D, 0x26, 0x3A), BrushHex(0x1D, 0x5E, 0x8A), AccentCyan));

                string gameLabel = string.IsNullOrEmpty(item.Game) ? "未標記遊戲" : item.Game;
                if (sameGame)
                    badges.Children.Add(MakePickerBadge(gameLabel, BgCardAlt, BorderSubtle, TextSecondary));
                else
                    badges.Children.Add(MakePickerBadge("⚠ 其他遊戲：" + gameLabel, BrushHex(0x2B, 0x22, 0x11), BrushHex(0x6B, 0x50, 0x1B), AccentAmber));

                DockPanel.SetDock(badges, Dock.Right);
                topRow.Children.Add(badges);

                topRow.Children.Add(new TextBlock
                {
                    Text = item.Name,
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = TextPrimary,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                });
                body.Children.Add(topRow);

                body.Children.Add(new TextBlock
                {
                    Text = string.Format("共 {0} 句  ·  最後更新 {1:yyyy/MM/dd HH:mm}", item.LineCount, item.LastWriteTime),
                    FontSize = 11.5,
                    Foreground = TextMuted,
                    Margin = new Thickness(0, 3, 0, 0)
                });

                if (!string.IsNullOrWhiteSpace(item.LastLine))
                {
                    body.Children.Add(new TextBlock
                    {
                        Text = item.LastLine,
                        FontSize = 12.5,
                        Foreground = TextSecondary,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        TextWrapping = TextWrapping.NoWrap,
                        Margin = new Thickness(0, 4, 0, 0)
                    });
                }

                card.Child = body;
                _pickerListPanel.Children.Add(card);
            }
        }

        private static Border MakePickerBadge(string text, System.Windows.Media.Brush bg, System.Windows.Media.Brush border, System.Windows.Media.Brush fg)
        {
            return new Border
            {
                Background = bg,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(7, 1, 7, 1),
                Margin = new Thickness(5, 0, 0, 0),
                Child = new TextBlock { Text = text, FontSize = 11, Foreground = fg }
            };
        }

        private void CommitPickerExistingArchive(ArchiveInfo chosen)
        {
            if (chosen == null) return;
            _pickerOverlay.Visibility = Visibility.Collapsed;

            bool alreadyActive = _pickerCanCancel && string.Equals(chosen.FilePath, _store.HistoryPath, StringComparison.OrdinalIgnoreCase);
            if (alreadyActive)
            {
                _watcher.SetHoldCapture(false, false);
                UpdateStatusUi(_watcher.IsPaused ? "paused" : "monitoring");
                return;
            }

            if (_store.SwitchHistory(chosen.FilePath))
            {
                ReloadBacklogFromStore();
                bool otherGame = !string.IsNullOrEmpty(chosen.Game) && !string.Equals(chosen.Game, _store.GameId, StringComparison.OrdinalIgnoreCase);
                _historyHintText.Text = otherGame
                    ? string.Format("⚠ 已載入其他遊戲（{0}）的紀錄：{1}", FormatGameDisplayName(chosen.Game), chosen.Name)
                    : ("✔ 已接續紀錄：" + chosen.Name);
            }
            if (_overlay != null) { _overlay.ClearDialogue(); _overlay.ClearChoices(); }
            RefreshArchiveDropdown();
            _watcher.SetHoldCapture(false, true);
            UpdateStatusUi(_watcher.IsPaused ? "paused" : "monitoring");
        }

        private void CommitPickerNewArchive()
        {
            string customName = _pickerNewNameBox.Text != null ? _pickerNewNameBox.Text.Trim() : "";
            string err;
            if (!_store.StartNewHistory(customName, out err))
            {
                _pickerErrorText.Text = "⚠ " + err;
                _pickerErrorText.Visibility = Visibility.Visible;
                _pickerNewNameBox.Focus();
                return;
            }

            _pickerOverlay.Visibility = Visibility.Collapsed;
            ResetUiForNewArchive(false);
            _historyHintText.Text = "✔ 已開啟新紀錄：" + _store.HistoryName + "（寫入首句後才會建立檔案）";
            _watcher.SetHoldCapture(false, true);
            UpdateStatusUi(_watcher.IsPaused ? "paused" : "monitoring");
        }

        private void CancelArchivePicker()
        {
            if (!_pickerCanCancel) return;
            _pickerOverlay.Visibility = Visibility.Collapsed;
            _watcher.SetHoldCapture(false, false);
            UpdateStatusUi(_watcher.IsPaused ? "paused" : "monitoring");
        }

        private void OnModeSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressModeEvent) return;
            int idx = _modeCombo.SelectedIndex;
            if (idx < 0 || idx >= DisplayModeKeys.Length) return;
            ApplyDisplayMode(DisplayModeKeys[idx]);
        }

        private void CycleDisplayMode()
        {
            int cur = _modeCombo.SelectedIndex;
            int next = (cur + 1) % DisplayModeKeys.Length;
            _suppressModeEvent = true;
            _modeCombo.SelectedIndex = next;
            _suppressModeEvent = false;
            ApplyDisplayMode(DisplayModeKeys[next]);
        }

        private void ApplyDisplayMode(string mode)
        {
            _prefs.display_mode = mode;
            _store.SavePrefs(_prefs);
            if (_overlay != null) _overlay.SetMode(mode);
            int idx = Array.IndexOf(DisplayModeKeys, mode);
            string lbl = idx >= 0 ? DisplayModeLabels[idx] : mode;
            _eventIdText.Text = "顯示模式：" + lbl;
        }

        private void OnBackendSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressBackendEvent || _backendOptions == null) return;
            int idx = _backendCombo.SelectedIndex;
            if (idx < 0 || idx >= _backendOptions.Count) return;
            var opt = _backendOptions[idx];
            _prefs.backend_id = opt.id;
            _store.SavePrefs(_prefs);
            _store.SetBackend(opt, true);
            _eventIdText.Text = "已切換模型：" + opt.label;
            UpdateNoteStatusHint();
        }

        private void ToggleGlossaryCard()
        {
            if (_glossaryCard.Visibility == Visibility.Visible)
            {
                _glossaryCard.Visibility = Visibility.Collapsed;
                return;
            }
            RefreshGlossaryPreview();
            _glossStatusText.Text = "原文 → 譯名，輸入後按 Enter 加入";
            _glossaryCard.Visibility = Visibility.Visible;
            _glossJpBox.Focus();
        }

        private void AddGlossaryFromUi()
        {
            string jp = _glossJpBox.Text.Trim();
            string zh = _glossZhBox.Text.Trim();
            if (string.IsNullOrEmpty(jp) || string.IsNullOrEmpty(zh))
            {
                _glossStatusText.Text = "請輸入日文原文與指定譯名";
                return;
            }
            _store.AddGlossaryTerm(jp, zh);
            _glossJpBox.Text = "";
            _glossZhBox.Text = "";
            _glossStatusText.Text = string.Format("✔ 已加入：{0} → {1}（立即生效）", jp, zh);
            RefreshGlossaryPreview();
            _glossJpBox.Focus();
        }

        private void RefreshGlossaryPreview()
        {
            var terms = _store.GetGlossaryTerms();
            var sample = new List<string>();
            foreach (var kv in terms)
                sample.Add(string.Format("{0}→{1}", kv.Key, kv.Value));
            int total = sample.Count;
            if (sample.Count > 10) sample = sample.GetRange(sample.Count - 10, 10);
            _glossPreviewText.Text = string.Format("目前共 {0} 筆術語（最近：{1}）", total, string.Join("、", sample.ToArray()));
        }

        private Button MakeButton(string text, System.Windows.Media.Brush bg, System.Windows.Media.Brush fg)
        {
            return new Button
            {
                Content = text,
                Background = bg,
                Foreground = fg,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(4, 0, 0, 0),
                FontSize = 12,
                Cursor = Cursors.Hand
            };
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            // Companion window stays capturable (WDA_NONE) so user can screenshot/share it freely.

            // Place window at saved rect (if valid on current monitors) OR default bottom 1/3 of right portrait monitor
            Rectangle targetRect;
            if (_prefs.has_position)
            {
                var saved = new Rectangle(_prefs.left, _prefs.top, _prefs.width, _prefs.height);
                targetRect = Native.IsRectOnAnyDisplay(saved) ? saved : Native.GetDefaultCompanionRect();
            }
            else
            {
                targetRect = Native.GetDefaultCompanionRect();
            }
            ApplyPhysicalRect(hwnd, targetRect);

            // Global hotkeys
            _hwndSource = HwndSource.FromHwnd(hwnd);
            if (_hwndSource != null) _hwndSource.AddHook(WndProc);
            bool hkSnipOk = Native.RegisterHotKey(hwnd, HK_SNIP, Native.MOD_WIN | Native.MOD_SHIFT | Native.MOD_NOREPEAT, 0x51);   // Win+Shift+Q
            bool hkPauseOk = Native.RegisterHotKey(hwnd, HK_PAUSE, Native.MOD_ALT | Native.MOD_NOREPEAT, 0x50);                   // Alt+P
            bool hkRescanOk = Native.RegisterHotKey(hwnd, HK_RESCAN, Native.MOD_ALT | Native.MOD_NOREPEAT, 0x52);                 // Alt+R
            bool hkModeOk = Native.RegisterHotKey(hwnd, HK_MODE, Native.MOD_ALT | Native.MOD_SHIFT | Native.MOD_NOREPEAT, 0x4D);  // Alt+Shift+M
            _store.Log(string.Format("RegisterHotKey Win+Shift+Q={0} Alt+P={1} Alt+R={2} Alt+Shift+M={3}", hkSnipOk, hkPauseOk, hkRescanOk, hkModeOk));

            // Initialize click-through overlay window (always starts in "bilingual" mode)
            _overlay = new SubtitleOverlayWindow(_watcher.Profile, hwnd);
            _overlay.SetMode("bilingual");
            if (_currentDialogueEventId > 0)
            {
                var cur = _store.GetEntryById(_currentDialogueEventId);
                if (cur != null && !string.IsNullOrWhiteSpace(cur.zh))
                    _overlay.UpdateDialogue(!string.IsNullOrWhiteSpace(cur.speaker_zh) ? cur.speaker_zh : cur.speaker, cur.zh);
            }
        }

        private void ApplyPhysicalRect(IntPtr hwnd, Rectangle r)
        {
            IntPtr z = _prefs.topmost ? Native.HWND_TOPMOST : Native.HWND_NOTOPMOST;
            Native.SetWindowPos(hwnd, z, r.Left, r.Top, r.Width, r.Height, Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);
        }

        private void ResetWindowPosition()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var r = Native.GetDefaultCompanionRect();
            ApplyPhysicalRect(hwnd, r);
            SaveCurrentWindowBounds();
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == Native.WM_HOTKEY)
            {
                bool pickerOpen = (_pickerOverlay != null && _pickerOverlay.Visibility == Visibility.Visible);
                int id = wParam.ToInt32();
                if (id == HK_SNIP) { if (!pickerOpen) TriggerSnip(); handled = true; }
                else if (id == HK_PAUSE) { TogglePause(); handled = true; }
                else if (id == HK_RESCAN) { if (!pickerOpen) _watcher.RequestForceRescan(); handled = true; }
                else if (id == HK_MODE) { if (!pickerOpen) CycleDisplayMode(); handled = true; }
            }
            return IntPtr.Zero;
        }

        private void SaveCurrentWindowBounds()
        {
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                Native.RECT rc;
                if (Native.GetWindowRect(hwnd, out rc))
                {
                    int w = rc.Right - rc.Left;
                    int h = rc.Bottom - rc.Top;
                    if (w >= 200 && h >= 180)
                    {
                        _prefs.has_position = true;
                        _prefs.left = rc.Left;
                        _prefs.top = rc.Top;
                        _prefs.width = w;
                        _prefs.height = h;
                    }
                }
                _store.SavePrefs(_prefs);
            }
            catch { }
        }

        private void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_noteDebounceTimer != null) _noteDebounceTimer.Stop();
            SaveCurrentWindowBounds();
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                Native.UnregisterHotKey(hwnd, HK_SNIP);
                Native.UnregisterHotKey(hwnd, HK_PAUSE);
                Native.UnregisterHotKey(hwnd, HK_RESCAN);
                Native.UnregisterHotKey(hwnd, HK_MODE);
            }
            catch { }
            try { if (_overlay != null) _overlay.Close(); } catch { }
            _watcher.Stop();
            _store.Dispose();
        }

        private void UpdateOcrBadgeUi()
        {
            if (_ocrBadge == null || _ocrPill == null || _ocr == null) return;
            if (_ocr.IsFallback)
            {
                _ocrBadge.Text = "⚠ OCR: " + _ocr.ActiveBackendLabel + " (Fallback)";
                _ocrBadge.Foreground = AccentAmber;
                _ocrPill.Background = BrushHex(0x2B, 0x22, 0x11);
                _ocrPill.BorderBrush = BrushHex(0x6B, 0x50, 0x1B);
                _ocrPill.ToolTip = string.IsNullOrEmpty(_ocr.FallbackReason)
                    ? "OneOCR 不可用，目前已自動降級至備援引擎"
                    : _ocr.FallbackReason;
            }
            else
            {
                _ocrBadge.Text = "OCR: " + _ocr.ActiveBackendLabel;
                _ocrBadge.Foreground = AccentGreen;
                _ocrPill.Background = BrushHex(0x0F, 0x29, 0x22);
                _ocrPill.BorderBrush = BrushHex(0x1E, 0x5C, 0x45);
                _ocrPill.ToolTip = "本機 OneOCR 神經網路引擎辨識中";
            }
        }

        private void UpdateStatusUi(string status)
        {
            if (status == "monitoring")
            {
                _statusBadge.Text = "● 監控中";
                _statusBadge.Foreground = AccentGreen;
                _statusPill.Background = BrushHex(0x0F, 0x29, 0x22);
                _statusPill.BorderBrush = BrushHex(0x1E, 0x5C, 0x45);
            }
            else if (status == "translating")
            {
                _statusBadge.Text = "◐ 翻譯中…";
                _statusBadge.Foreground = AccentCyan;
                _statusPill.Background = BrushHex(0x0D, 0x26, 0x3A);
                _statusPill.BorderBrush = BrushHex(0x1D, 0x5E, 0x8A);
            }
            else if (status == "selecting_log")
            {
                _statusBadge.Text = "● 請選擇紀錄檔";
                _statusBadge.Foreground = AccentCyan;
                _statusPill.Background = BrushHex(0x0D, 0x26, 0x3A);
                _statusPill.BorderBrush = BrushHex(0x1D, 0x5E, 0x8A);
            }
            else if (status == "paused")
            {
                _statusBadge.Text = "● 僅記錄原文（翻譯暫停）";
                _statusBadge.Foreground = AccentAmber;
                _statusPill.Background = BrushHex(0x2B, 0x22, 0x11);
                _statusPill.BorderBrush = BrushHex(0x6B, 0x50, 0x1B);
            }
            else
            {
                _statusBadge.Text = "○ 等待遊戲視窗";
                _statusBadge.Foreground = TextSecondary;
                _statusPill.Background = BgCardAlt;
                _statusPill.BorderBrush = BorderSubtle;
            }
        }

        private void OnEventEmitted(OcrEvent ev, bool skipTranslation)
        {
            var entry = _store.GetEntryById(ev.id);
            bool isCacheHit = !skipTranslation && entry != null
                && string.Equals(entry.notes, "cache_hit", StringComparison.Ordinal)
                && ((ev.type == "dialogue" && !string.IsNullOrWhiteSpace(entry.zh))
                    || (ev.type == "choices" && entry.choices_zh != null && entry.choices_zh.Count > 0));

            if (!skipTranslation && !isCacheHit) UpdateStatusUi("translating");
            else if (isCacheHit) UpdateStatusUi(_watcher.IsPaused ? "paused" : "monitoring");

            if (ev.type == "dialogue")
            {
                _currentDialogueEventId = ev.id;
                if (isCacheHit)
                {
                    _speakerText.Text = FormatSpeaker(entry.speaker, entry.speaker_zh);
                    _eventIdText.Text = string.Format("#{0} · 快取", entry.id);
                    _zhText.Text = entry.zh;
                    _zhText.Opacity = 1.0;
                    _jpText.Text = !string.IsNullOrWhiteSpace(entry.jp_fixed) ? entry.jp_fixed : entry.jp;
                    _jpText.Visibility = Visibility.Visible;
                    if (_overlay != null)
                        _overlay.UpdateDialogue(!string.IsNullOrWhiteSpace(entry.speaker_zh) ? entry.speaker_zh : entry.speaker, entry.zh);
                }
                else
                {
                    _speakerText.Text = string.IsNullOrEmpty(ev.speaker) ? "旁白" : ev.speaker;
                    _jpText.Text = ev.jp;
                    _jpText.Visibility = Visibility.Visible;
                    // Hide stale overlay text immediately once a new dialogue line is detected until the new translation arrives
                    if (_overlay != null) _overlay.ClearDialogue();
                    if (skipTranslation)
                    {
                        _eventIdText.Text = string.Format("#{0} 僅記錄原文（點 ↻ 可單句翻譯）", ev.id);
                        _zhText.Text = "（翻譯已暫停，僅記錄原文）";
                        _zhText.Opacity = 0.65;
                    }
                    else
                    {
                        _eventIdText.Text = string.Format("#{0} 翻譯中…", ev.id);
                        _zhText.Opacity = 0.45;
                    }
                }
                AddOrUpdateBacklogRow(entry);
            }
            else if (ev.type == "choices")
            {
                _currentChoicesEventId = ev.id;
                if (isCacheHit)
                {
                    RenderChoices(entry.choices, entry.choices_zh, false);
                    if (_overlay != null) _overlay.UpdateChoices(entry.choices_zh);
                }
                else
                {
                    if (_overlay != null) _overlay.ClearChoices();
                    RenderChoices(ev.choices, null, !skipTranslation);
                }
                AddOrUpdateBacklogRow(entry);
            }
        }

        private void OnTranslationReceived(TranslationReply reply)
        {
            UpdateStatusUi(_watcher.IsPaused ? "paused" : "monitoring");
            var entry = _store.GetEntryById(reply.id);
            if (entry == null) return;

            if (entry.type == "dialogue")
            {
                if (reply.id == _currentDialogueEventId || _currentDialogueEventId == 0)
                {
                    _currentDialogueEventId = reply.id;
                    _speakerText.Text = FormatSpeaker(entry.speaker, entry.speaker_zh);
                    _eventIdText.Text = string.Format("#{0}", entry.id);
                    _zhText.Text = string.IsNullOrEmpty(entry.zh) ? "(無譯文)" : entry.zh;
                    _zhText.Opacity = 1.0;
                    _jpText.Text = !string.IsNullOrWhiteSpace(entry.jp_fixed) ? entry.jp_fixed : entry.jp;
                    _jpText.Visibility = Visibility.Visible;
                    if (_overlay != null)
                        _overlay.UpdateDialogue(!string.IsNullOrWhiteSpace(entry.speaker_zh) ? entry.speaker_zh : entry.speaker, entry.zh);
                }
                AddOrUpdateBacklogRow(entry);
            }
            else if (entry.type == "choices")
            {
                if (_currentChoicesEventId > 0 && reply.id == _currentChoicesEventId)
                {
                    RenderChoices(entry.choices, entry.choices_zh, false);
                    if (_overlay != null) _overlay.UpdateChoices(entry.choices_zh);
                }
                AddOrUpdateBacklogRow(entry);
            }
            else if (entry.type == "snip" || entry.type == "snip_qa")
            {
                if (reply.id == _lastSnipEventId || _lastSnipEventId == 0)
                {
                    string display = !string.IsNullOrWhiteSpace(reply.answer) ? reply.answer.Trim() : entry.zh;
                    if (!string.IsNullOrWhiteSpace(reply.zh) && !string.IsNullOrWhiteSpace(reply.answer) && !reply.answer.Contains(reply.zh))
                        display = reply.zh.Trim() + Environment.NewLine + Environment.NewLine + reply.answer.Trim();
                    _snipAnswerBox.Text = display;
                    _snipAnswerBox.Visibility = Visibility.Visible;
                    _snipStatusText.Text = "✔ 解答完成（仍可繼續追問，或到終端請主 Agent 深入解析）";
                }
            }
        }

        private void RenderChoices(List<string> jpList, List<string> zhList, bool pending)
        {
            _choicesPanel.Children.Clear();
            int count = jpList != null ? jpList.Count : 0;
            if (count == 0) { _choicesCard.Visibility = Visibility.Collapsed; return; }

            for (int i = 0; i < count; i++)
            {
                string jp = jpList[i];
                string zh = (zhList != null && i < zhList.Count) ? zhList[i] : (pending ? "翻譯中…" : "");
                var row = new Border
                {
                    Background = BgDark,
                    BorderBrush = BorderSubtle,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(9, 5, 9, 5),
                    Margin = new Thickness(0, 0, 0, 4)
                };
                var sp = new StackPanel();
                sp.Children.Add(new TextBlock
                {
                    Text = string.Format("{0}. {1}", i + 1, zh),
                    FontSize = Math.Max(14, _prefs.font_size - 2),
                    FontWeight = FontWeights.SemiBold,
                    Foreground = TextPrimary,
                    TextWrapping = TextWrapping.Wrap
                });
                sp.Children.Add(new TextBlock
                {
                    Text = jp,
                    FontSize = Math.Max(11.5, _prefs.font_size - 5),
                    Foreground = TextSecondary,
                    TextWrapping = TextWrapping.Wrap
                });
                row.Child = sp;
                _choicesPanel.Children.Add(row);
            }
            _choicesCard.Visibility = Visibility.Visible;
        }

        private void PopulateExistingHistory()
        {
            var list = _store.GetHistorySnapshot();
            foreach (var e in list)
            {
                if (e.type == "dialogue" || e.type == "choices")
                    AddOrUpdateBacklogRow(e);
            }
            if (list.Count > 0)
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i].type == "dialogue")
                    {
                        var d = list[i];
                        _currentDialogueEventId = d.id;
                        _speakerText.Text = FormatSpeaker(d.speaker, d.speaker_zh);
                        _eventIdText.Text = string.Format("#{0}", d.id);
                        _zhText.Text = string.IsNullOrEmpty(d.zh) ? "(等待翻譯)" : d.zh;
                        _jpText.Text = !string.IsNullOrWhiteSpace(d.jp_fixed) ? d.jp_fixed : d.jp;
                        _jpText.Visibility = Visibility.Visible;
                        break;
                    }
                }
            }
        }

        private static bool NeedsTranslateButton(HistoryEntry e)
        {
            if (e == null) return false;
            if (e.type == "choices")
                return (e.choices_zh == null || e.choices_zh.Count == 0) && e.notes == "log_only";
            return string.IsNullOrWhiteSpace(e.zh) && e.notes == "log_only";
        }

        private void AddOrUpdateBacklogRow(HistoryEntry entry)
        {
            if (entry == null) return;
            BacklogRowRefs refs;
            if (_backlogRows.TryGetValue(entry.id, out refs))
            {
                refs.Entry = entry;
                refs.Speaker.Text = FormatBacklogHeader(entry);
                refs.Zh.Text = FormatBacklogZh(entry);
                refs.Jp.Text = FormatBacklogJp(entry);
                if (refs.TranslateBtn != null)
                {
                    bool show = NeedsTranslateButton(entry);
                    refs.TranslateBtn.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                    if (show) { refs.TranslateBtn.Content = "譯"; refs.TranslateBtn.IsEnabled = true; }
                }
                return;
            }

            var border = new Border
            {
                Background = BgCard,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(0, 0, 0, 1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 6, 9, 6),
                Margin = new Thickness(0, 0, 0, 4)
            };

            var dock = new DockPanel();
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
            int capturedId = entry.id;

            var transBtn = MakeButton("譯", BrushHex(0x03, 0x69, 0xA1), System.Windows.Media.Brushes.White);
            transBtn.Padding = new Thickness(7, 1, 7, 1);
            transBtn.FontWeight = FontWeights.SemiBold;
            transBtn.ToolTip = "單獨翻譯這一句（不影響暫停狀態）";
            transBtn.Visibility = NeedsTranslateButton(entry) ? Visibility.Visible : Visibility.Collapsed;
            transBtn.Click += delegate
            {
                transBtn.Content = "…";
                transBtn.IsEnabled = false;
                BacklogRowRefs rowRef;
                if (_backlogRows.TryGetValue(capturedId, out rowRef))
                    rowRef.Zh.Text = "(翻譯中…)";
                if (capturedId == _currentDialogueEventId)
                {
                    _eventIdText.Text = string.Format("#{0} 翻譯中…", capturedId);
                    _zhText.Opacity = 0.55;
                }
                UpdateStatusUi("translating");
                _store.RequestTranslateEntry(capturedId);
            };

            var pinBtn = MakeButton("📌", BgCardAlt, AccentCyan);
            pinBtn.Padding = new Thickness(5, 1, 5, 1);
            pinBtn.ToolTip = "釘選這句給 Agent 追問文法／單字";
            pinBtn.Click += delegate
            {
                var cur = _store.GetEntryById(capturedId);
                if (cur != null)
                {
                    string jpTxt = !string.IsNullOrWhiteSpace(cur.jp_fixed) ? cur.jp_fixed : cur.jp;
                    _lastSnip = new SnipResult { ImagePath = "", OcrText = jpTxt, PhysicalRect = null };
                    _lastSnipKind = "backlog";
                    _lastSnipSpeaker = FormatSpeaker(cur.speaker, cur.speaker_zh);
                    _lastSnipEventId = cur.id;
                    _snipThumb.Source = null;
                    _snipThumb.Visibility = Visibility.Collapsed;
                    _snipOcrBox.Text = jpTxt;
                    _snipQuestionBox.Text = "";
                    _snipAnswerBox.Text = string.IsNullOrWhiteSpace(cur.zh) ? "" : ("譯文：" + cur.zh);
                    _snipAnswerBox.Visibility = string.IsNullOrWhiteSpace(cur.zh) ? Visibility.Collapsed : Visibility.Visible;
                    _snipStatusText.Text = string.Format("已載入 #{0}，可直接於下方輸入問題或到終端追問", cur.id);
                    _snipCard.Visibility = Visibility.Visible;
                    _store.WritePinned("backlog", cur.id, _lastSnipSpeaker, jpTxt, cur.zh, "", "", "", null, false);
                    Activate();
                    _snipQuestionBox.Focus();
                }
            };
            var copyBtn = MakeButton("📋", BgCardAlt, TextSecondary);
            copyBtn.Padding = new Thickness(5, 1, 5, 1);
            copyBtn.ToolTip = "複製日文原文";
            copyBtn.Click += delegate
            {
                var cur = _store.GetEntryById(capturedId);
                if (cur != null)
                {
                    string txt = !string.IsNullOrEmpty(cur.jp_fixed) ? cur.jp_fixed : (!string.IsNullOrEmpty(cur.jp) ? cur.jp : FormatBacklogJp(cur));
                    CopySafe(txt);
                }
            };
            var delBtn = MakeButton("🗑", BgCardAlt, BrushHex(0xF8, 0x71, 0x71));
            delBtn.Padding = new Thickness(5, 1, 5, 1);
            delBtn.ToolTip = "刪除這一句紀錄";
            delBtn.Click += delegate
            {
                DeleteBacklogRow(capturedId);
            };
            actions.Children.Add(transBtn);
            actions.Children.Add(pinBtn);
            actions.Children.Add(copyBtn);
            actions.Children.Add(delBtn);
            DockPanel.SetDock(actions, Dock.Right);
            dock.Children.Add(actions);

            var txtCol = new StackPanel();
            var spkTb = MakeSelectableBacklogBox(
                FormatBacklogHeader(entry),
                11.5,
                entry.type == "choices" ? AccentAmber : AccentCyan,
                FontWeights.SemiBold,
                new Thickness(0));
            var zhTb = MakeSelectableBacklogBox(
                FormatBacklogZh(entry),
                Math.Max(13, _prefs.font_size - 4),
                TextPrimary,
                FontWeights.Normal,
                new Thickness(0, 1, 0, 1));
            var jpTb = MakeSelectableBacklogBox(
                FormatBacklogJp(entry),
                Math.Max(11, _prefs.font_size - 6),
                TextSecondary,
                FontWeights.Normal,
                new Thickness(0));
            txtCol.Children.Add(spkTb);
            txtCol.Children.Add(zhTb);
            txtCol.Children.Add(jpTb);
            dock.Children.Add(txtCol);

            border.Tag = entry.id;
            border.Child = dock;
            _backlogPanel.Children.Add(border);
            _backlogRows[entry.id] = new BacklogRowRefs { Row = border, Speaker = spkTb, Zh = zhTb, Jp = jpTb, TranslateBtn = transBtn, Entry = entry };

            if (_backlogPanel.Children.Count > 120)
            {
                var oldest = _backlogPanel.Children[0] as FrameworkElement;
                if (oldest != null && oldest.Tag is int)
                    _backlogRows.Remove((int)oldest.Tag);
                _backlogPanel.Children.RemoveAt(0);
            }

            _backlogScroll.ScrollToEnd();
        }

        private void DeleteBacklogRow(int entryId)
        {
            _store.DeleteEntry(entryId);
            BacklogRowRefs refs;
            if (_backlogRows.TryGetValue(entryId, out refs))
            {
                if (refs.Row != null) _backlogPanel.Children.Remove(refs.Row);
                _backlogRows.Remove(entryId);
            }

            if (entryId == _currentChoicesEventId)
            {
                _choicesCard.Visibility = Visibility.Collapsed;
                _currentChoicesEventId = 0;
                if (_overlay != null) _overlay.ClearChoices();
            }

            if (entryId == _currentDialogueEventId)
            {
                _currentDialogueEventId = 0;
                var list = _store.GetHistorySnapshot();
                HistoryEntry latest = null;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i].type == "dialogue") { latest = list[i]; break; }
                }
                if (latest != null)
                {
                    _currentDialogueEventId = latest.id;
                    _speakerText.Text = FormatSpeaker(latest.speaker, latest.speaker_zh);
                    _eventIdText.Text = string.Format("#{0}", latest.id);
                    _zhText.Text = string.IsNullOrEmpty(latest.zh) ? "(等待翻譯)" : latest.zh;
                    _zhText.Opacity = 1.0;
                    _jpText.Text = !string.IsNullOrWhiteSpace(latest.jp_fixed) ? latest.jp_fixed : latest.jp;
                    _jpText.Visibility = Visibility.Visible;
                    if (_overlay != null)
                    {
                        if (string.IsNullOrEmpty(latest.zh)) _overlay.UpdateDialogue("", "");
                        else _overlay.UpdateDialogue(!string.IsNullOrWhiteSpace(latest.speaker_zh) ? latest.speaker_zh : (latest.speaker ?? ""), latest.zh);
                    }
                }
                else
                {
                    _speakerText.Text = "等待遊戲劇情對話…";
                    _eventIdText.Text = "";
                    _zhText.Text = "等待下一句遊戲對話…";
                    _zhText.Opacity = 1.0;
                    _jpText.Text = "";
                    _jpText.Visibility = Visibility.Collapsed;
                    if (_overlay != null) _overlay.UpdateDialogue("", "");
                }
            }
        }

        private void TriggerSnip()
        {
            if (_isSnipping) return;
            _isSnipping = true;
            try
            {
                // Temporarily hide overlay so user always sees pure original game text while dragging snip box
                bool hadOverlay = (_overlay != null && _overlay.IsVisible);
                if (hadOverlay) _overlay.Hide();
                var res = SnipOverlayWindow.CaptureAndRecognize(_ocr, _store.SnipsDir);
                if (hadOverlay && _overlay != null) _overlay.SetMode(_prefs.display_mode ?? "bilingual");
                if (res == null) return;

                _lastSnip = res;
                _lastSnipKind = "snip";
                _lastSnipSpeaker = "";
                _lastSnipEventId = 0;

                try
                {
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.UriSource = new Uri(res.ImagePath);
                    bi.EndInit();
                    bi.Freeze();
                    _snipThumb.Source = bi;
                    _snipThumb.Visibility = Visibility.Visible;
                }
                catch { }

                _snipOcrBox.Text = string.IsNullOrEmpty(res.OcrText) ? EmptyOcrPlaceholder : res.OcrText;
                _snipQuestionBox.Text = "";
                _snipAnswerBox.Text = "";
                _snipAnswerBox.Visibility = Visibility.Collapsed;
                _snipStatusText.Text = "直接輸入問題按 Enter 解答，或點下方快捷按鈕";
                _snipCard.Visibility = Visibility.Visible;

                if (_prefs.auto_copy_snip && !string.IsNullOrWhiteSpace(res.OcrText))
                    CopySafe(res.OcrText);

                SaveCurrentSnipPinned(false);
                Activate();
                _snipQuestionBox.Focus();
            }
            catch (Exception ex)
            {
                _store.Log("TriggerSnip error: " + ex.Message);
            }
            finally
            {
                _isSnipping = false;
            }
        }

        private void SaveCurrentSnipPinned(bool consumed)
        {
            if (_lastSnip == null) return;
            _store.WritePinned(_lastSnipKind, _lastSnipEventId, _lastSnipSpeaker, _snipOcrBox.Text, "", _snipQuestionBox.Text, _snipAnswerBox.Text, _lastSnip.ImagePath, _lastSnip.PhysicalRect, consumed);
        }

        private void SendSnipQuestion(string presetQuestion)
        {
            if (_lastSnip == null && string.IsNullOrWhiteSpace(_snipOcrBox.Text)) return;
            string rawTxt = _snipOcrBox.Text != null ? _snipOcrBox.Text.Trim() : "";
            bool isEmptyOcr = string.IsNullOrWhiteSpace(rawTxt) || rawTxt == EmptyOcrPlaceholder;
            string txt = isEmptyOcr ? "" : rawTxt;
            string q = !string.IsNullOrWhiteSpace(presetQuestion) ? presetQuestion : _snipQuestionBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(q))
                q = "請翻譯這段文字，並簡要說明關鍵單字讀音與文法。";
            else if (!string.IsNullOrWhiteSpace(presetQuestion))
                _snipQuestionBox.Text = presetQuestion;

            string imgPath = _lastSnip != null ? _lastSnip.ImagePath : "";
            string note = isEmptyOcr && !string.IsNullOrEmpty(imgPath)
                ? "REQUIRED: jp is empty. You MUST call read_file on image_path to read the exact snipped image before answering. Do NOT answer about recent_context instead!"
                : "Answer specifically about the snipped target `jp` (and verify image_path if unclear), using recent_context ONLY as background context.";

            var ev = _store.EmitEvent("snip_qa", string.IsNullOrEmpty(_lastSnipSpeaker) ? "框選提問" : _lastSnipSpeaker, txt, null, imgPath, note, q, false);
            _lastSnipEventId = ev.id;
            _snipStatusText.Text = string.Format("◐ 思考回答中 (#{0})…", ev.id);
            _snipAnswerBox.Text = "正在解析中…";
            _snipAnswerBox.Visibility = Visibility.Visible;
            SaveCurrentSnipPinned(false);
        }

        private void OnCommandReceived(ControlCommand cmd)
        {
            string a = cmd.action.ToLowerInvariant();
            if (a == "stop") { Close(); }
            else if (a == "pause") { SetPausedUi(true); }
            else if (a == "resume") { SetPausedUi(false); }
            else if (a == "rescan") { _watcher.RequestForceRescan(); }
            else if (a == "clear") { ClearAll(); }
            else if (a == "snip") { TriggerSnip(); }
            else if (a == "reset_pos") { ResetWindowPosition(); }
            else if (a == "reload_profile" && !string.IsNullOrEmpty(cmd.arg))
            {
                string profPath = Path.Combine(_gamesDir, cmd.arg, "profile.json");
                var prof = JsonUtil.LoadFile<GameProfile>(profPath);
                if (prof != null)
                {
                    bool gameChanged = !string.Equals(_store.GameId, prof.id, StringComparison.OrdinalIgnoreCase);
                    _watcher.UpdateProfile(prof);
                    if (_overlay != null) _overlay.SetProfile(prof);
                    _gameBadge.Text = prof.name;
                    if (gameChanged)
                    {
                        LoadGameDisplayNames();
                        ResetUiForNewArchive(false);
                        ShowArchivePicker(false);
                    }
                }
            }
        }

        private void TogglePause()
        {
            SetPausedUi(!_watcher.IsPaused);
        }

        private void SetPausedUi(bool paused)
        {
            _watcher.SetPaused(paused);
            _pauseBtn.Content = paused ? "▶" : "❚❚";
            if (_overlay != null) _overlay.SetPaused(paused);
        }

        private void ToggleTopmost()
        {
            _prefs.topmost = !_prefs.topmost;
            Topmost = _prefs.topmost;
            _topmostBtn.Content = _prefs.topmost ? "📌" : "置頂";
            _topmostBtn.Background = _prefs.topmost ? BrushHex(0x1E, 0x3A, 0x5F) : BgCardAlt;
            _topmostBtn.Foreground = _prefs.topmost ? AccentCyan : TextSecondary;
            _store.SavePrefs(_prefs);
        }

        private void AdjustFont(double delta)
        {
            _prefs.font_size = Math.Max(12, Math.Min(32, _prefs.font_size + delta));
            _zhText.FontSize = _prefs.font_size;
            _zhText.LineHeight = _prefs.font_size * 1.42;
            _speakerText.FontSize = Math.Max(13, _prefs.font_size - 3);
            _jpText.FontSize = Math.Max(12, _prefs.font_size - 4);
            _store.SavePrefs(_prefs);
        }

        private void RefreshArchiveDropdown()
        {
            if (_historyCombo == null) return;
            _archiveList = _store.ListArchives();
            _suppressHistoryEvent = true;
            try
            {
                _historyCombo.Items.Clear();
                int sel = 0;
                string activePath = _store.HistoryPath ?? "";
                for (int i = 0; i < _archiveList.Count; i++)
                {
                    var a = _archiveList[i];
                    string label = a.IsUnsavedNew ? (a.Name + "（新紀錄・尚未寫入）") : a.Name;
                    if (!a.IsUnsavedNew && !string.IsNullOrEmpty(a.Game) && !string.Equals(a.Game, _store.GameId, StringComparison.OrdinalIgnoreCase))
                        label = label + " [" + a.Game + "]";
                    _historyCombo.Items.Add(label);
                    if (string.Equals(a.FilePath, activePath, StringComparison.OrdinalIgnoreCase))
                        sel = i;
                }
                if (_historyCombo.Items.Count > 0)
                    _historyCombo.SelectedIndex = sel;
            }
            finally
            {
                _suppressHistoryEvent = false;
            }
        }

        private void OnHistorySelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressHistoryEvent || _archiveList == null) return;
            int idx = _historyCombo.SelectedIndex;
            if (idx < 0 || idx >= _archiveList.Count) return;
            var chosen = _archiveList[idx];
            if (chosen.IsUnsavedNew) return;
            if (_store.SwitchHistory(chosen.FilePath))
            {
                ReloadBacklogFromStore();
                _historyHintText.Text = "已切換並接續紀錄：" + chosen.Name;
            }
        }

        private void ToggleRenameBar(bool show)
        {
            if (!show)
            {
                _renameBar.Visibility = Visibility.Collapsed;
                return;
            }
            _renameBox.Text = _store.HistoryName ?? "";
            _renameBar.Visibility = Visibility.Visible;
            _renameBox.Focus();
            _renameBox.SelectAll();
        }

        private void CommitRename()
        {
            string err;
            if (_store.RenameCurrentHistory(_renameBox.Text, out err))
            {
                _renameBar.Visibility = Visibility.Collapsed;
                _historyHintText.Text = "✔ 已改名為：" + _store.HistoryName;
                RefreshArchiveDropdown();
            }
            else
            {
                _historyHintText.Text = "⚠ 改名失敗：" + err;
            }
        }

        private void ReloadBacklogFromStore()
        {
            _backlogPanel.Children.Clear();
            _backlogRows.Clear();
            _choicesCard.Visibility = Visibility.Collapsed;
            _currentChoicesEventId = 0;
            _currentDialogueEventId = 0;
            _speakerText.Text = "等待遊戲劇情對話…";
            _eventIdText.Text = "";
            _zhText.Text = "已載入紀錄，等待下一句遊戲對話…";
            _zhText.Opacity = 1.0;
            _jpText.Text = "";
            _jpText.Visibility = Visibility.Collapsed;
            PopulateExistingHistory();
        }

        private void ClearAll()
        {
            bool archived = _store.ArchiveAndStartNew();
            ResetUiForNewArchive(archived);
            _historyHintText.Text = archived ? "✔ 原紀錄已保留於 state\\archives\\，目前為新紀錄" : "目前無內容，未產生空白紀錄檔";
        }

        private void ResetUiForNewArchive(bool archived)
        {
            _backlogPanel.Children.Clear();
            _backlogRows.Clear();
            _choicesCard.Visibility = Visibility.Collapsed;
            _currentChoicesEventId = 0;
            _currentDialogueEventId = 0;
            _speakerText.Text = archived ? "已歸檔並開啟新紀錄" : "已準備新紀錄";
            _eventIdText.Text = _store.HistoryName;
            _zhText.Text = "等待下一句遊戲對話（寫入首句後才會建立紀錄檔）…";
            _zhText.Opacity = 1.0;
            _jpText.Text = "";
            _jpText.Visibility = Visibility.Collapsed;
            if (_overlay != null) { _overlay.UpdateDialogue("", ""); _overlay.ClearChoices(); }
            RefreshArchiveDropdown();
        }

        private static string FormatSpeaker(string jp, string zh)
        {
            if (string.IsNullOrEmpty(jp) && string.IsNullOrEmpty(zh)) return "旁白";
            if (string.IsNullOrEmpty(zh) || string.Equals(jp, zh, StringComparison.OrdinalIgnoreCase)) return jp;
            if (string.IsNullOrEmpty(jp)) return zh;
            return string.Format("{0}  ｜  {1}", zh, jp);
        }

        private static string FormatBacklogHeader(HistoryEntry e)
        {
            if (e.type == "choices") return string.Format("#{0} ✦ 選項", e.id);
            return string.Format("#{0} {1}", e.id, FormatSpeaker(e.speaker, e.speaker_zh));
        }

        private static string FormatBacklogZh(HistoryEntry e)
        {
            if (e.type == "choices")
            {
                if (e.choices_zh != null && e.choices_zh.Count > 0)
                    return string.Join("  /  ", e.choices_zh.ToArray());
                return e.notes == "log_only" ? "（僅記錄原文）" : "(翻譯中…)";
            }
            if (!string.IsNullOrEmpty(e.zh)) return e.zh;
            return e.notes == "log_only" ? "（僅記錄原文）" : "(翻譯中…)";
        }

        private static string FormatBacklogJp(HistoryEntry e)
        {
            if (e.type == "choices")
                return e.choices != null ? string.Join("  /  ", e.choices.ToArray()) : "";
            return !string.IsNullOrWhiteSpace(e.jp_fixed) ? e.jp_fixed : (e.jp ?? "");
        }

        private Border BuildNotebookCard()
        {
            var card = new Border
            {
                Background = BgCard,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 5, 8, 6),
                Margin = new Thickness(0, 6, 0, 0)
            };

            var stack = new StackPanel();
            var hdr = new DockPanel();

            var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _noteStatusText = new TextBlock
            {
                Text = "Tab 補全 · Ctrl+Enter 送出",
                FontSize = 10.5,
                Foreground = TextMuted,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            _noteSendBtn = MakeButton("送出", BrushHex(0x02, 0x84, 0xC7), System.Windows.Media.Brushes.White);
            _noteSendBtn.Padding = new Thickness(8, 1, 8, 1);
            _noteSendBtn.FontSize = 11.5;
            _noteSendBtn.FontWeight = FontWeights.SemiBold;
            _noteSendBtn.ToolTip = "將筆記附加寫入檔案並存檔（Ctrl+Enter）";
            _noteSendBtn.Click += delegate { SubmitNote(); };
            rightBtns.Children.Add(_noteStatusText);
            rightBtns.Children.Add(_noteSendBtn);
            DockPanel.SetDock(rightBtns, Dock.Right);
            hdr.Children.Add(rightBtns);

            var leftBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _noteToggleBtn = MakeButton(_prefs.note_collapsed ? "▸" : "▾", BgCardAlt, TextSecondary);
            _noteToggleBtn.Padding = new Thickness(5, 0, 5, 1);
            _noteToggleBtn.FontSize = 11;
            _noteToggleBtn.ToolTip = "收合／展開筆記框";
            _noteToggleBtn.Click += delegate { ToggleNotebookCollapsed(); };

            _noteFileBtn = MakeButton(FormatNotebookButtonLabel(), BgCardAlt, AccentCyan);
            _noteFileBtn.Padding = new Thickness(7, 1, 7, 1);
            _noteFileBtn.FontSize = 11.5;
            _noteFileBtn.MaxWidth = 220;
            _noteFileBtn.ToolTip = string.IsNullOrEmpty(_noteService.NotebookPath) ? "選擇或建立筆記本檔案（.txt / .md）" : _noteService.NotebookPath;
            _noteFileBtn.Click += delegate { PickNotebookFile(); };

            leftBtns.Children.Add(_noteToggleBtn);
            leftBtns.Children.Add(_noteFileBtn);
            hdr.Children.Add(leftBtns);
            stack.Children.Add(hdr);

            // Compact 2-line scrollable editor with VS Code-style inline ghost text
            _noteBodyBorder = new Border
            {
                Background = BgDark,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Margin = new Thickness(0, 5, 0, 0),
                Height = 48,
                Visibility = _prefs.note_collapsed ? Visibility.Collapsed : Visibility.Visible
            };

            var editorGrid = new Grid();

            _noteGhostPrefixRun = new Run("") { Foreground = System.Windows.Media.Brushes.Transparent };
            _noteGhostSuffixRun = new Run("") { Foreground = TextMuted };
            _noteGhostTextBlock = new TextBlock
            {
                FontSize = 13,
                FontFamily = FontFamily,
                TextWrapping = TextWrapping.Wrap,
                Padding = new Thickness(7, 4, 22, 4),
                IsHitTestVisible = false
            };
            _noteGhostTextBlock.Inlines.Add(_noteGhostPrefixRun);
            _noteGhostTextBlock.Inlines.Add(_noteGhostSuffixRun);

            _noteGhostScroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                IsHitTestVisible = false,
                Focusable = false,
                Content = _noteGhostTextBlock
            };

            _notePlaceholder = new TextBlock
            {
                Text = "輸入筆記…（停頓自動補全 · Tab 接受 · Alt+\\ 手動觸發 · Ctrl+Enter 送出）",
                FontSize = 12,
                Foreground = TextMuted,
                Margin = new Thickness(8, 5, 8, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsHitTestVisible = false
            };

            _noteInputBox = new TextBox
            {
                Background = System.Windows.Media.Brushes.Transparent,
                Foreground = TextPrimary,
                CaretBrush = AccentCyan,
                BorderThickness = new Thickness(0),
                FontSize = 13,
                FontFamily = FontFamily,
                Padding = new Thickness(5, 4, 5, 4),
                AcceptsReturn = true,
                AcceptsTab = false,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            AttachSafeCopyHandler(_noteInputBox);

            TextCompositionManager.AddPreviewTextInputStartHandler(_noteInputBox, delegate
            {
                _noteImeComposing = true;
                ClearNoteGhost();
            });
            TextCompositionManager.AddPreviewTextInputUpdateHandler(_noteInputBox, delegate(object s, TextCompositionEventArgs te)
            {
                string comp = te.TextComposition != null ? te.TextComposition.CompositionText : "";
                _noteImeComposing = !string.IsNullOrEmpty(comp);
                if (_noteImeComposing) ClearNoteGhost();
            });
            TextCompositionManager.AddPreviewTextInputHandler(_noteInputBox, delegate
            {
                _noteImeComposing = false;
            });
            _noteInputBox.LostKeyboardFocus += delegate { _noteImeComposing = false; };

            _noteInputBox.Loaded += delegate
            {
                if (_noteScrollHooked) return;
                var innerSv = FindVisualChild<ScrollViewer>(_noteInputBox);
                if (innerSv != null)
                {
                    _noteScrollHooked = true;
                    innerSv.ScrollChanged += delegate(object s, ScrollChangedEventArgs se)
                    {
                        if (_noteGhostScroll != null)
                        {
                            _noteGhostScroll.ScrollToVerticalOffset(se.VerticalOffset);
                            if (se.ViewportWidth > 0)
                                _noteGhostTextBlock.Width = se.ViewportWidth;
                        }
                    };
                }
            };
            _noteInputBox.TextChanged += OnNoteInputTextChanged;
            _noteInputBox.SelectionChanged += OnNoteInputSelectionChanged;
            _noteInputBox.PreviewKeyDown += OnNoteInputPreviewKeyDown;

            editorGrid.Children.Add(_noteGhostScroll);
            editorGrid.Children.Add(_notePlaceholder);
            editorGrid.Children.Add(_noteInputBox);
            _noteBodyBorder.Child = editorGrid;
            stack.Children.Add(_noteBodyBorder);

            _noteDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
            _noteDebounceTimer.Tick += delegate
            {
                _noteDebounceTimer.Stop();
                TriggerNoteCompletion(false);
            };

            card.Child = stack;
            UpdateNoteStatusHint();
            return card;
        }

        private static T FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            if (parent == null) return null;
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                var typed = child as T;
                if (typed != null) return typed;
                var found = FindVisualChild<T>(child);
                if (found != null) return found;
            }
            return null;
        }

        private string FormatNotebookButtonLabel()
        {
            string p = _noteService != null ? _noteService.NotebookPath : "";
            if (string.IsNullOrEmpty(p)) return "📓 選擇筆記本…";
            string name = Path.GetFileName(p);
            return "📓 " + (string.IsNullOrEmpty(name) ? p : name);
        }

        private void ToggleNotebookCollapsed()
        {
            _prefs.note_collapsed = !_prefs.note_collapsed;
            _noteBodyBorder.Visibility = _prefs.note_collapsed ? Visibility.Collapsed : Visibility.Visible;
            _noteToggleBtn.Content = _prefs.note_collapsed ? "▸" : "▾";
            _store.SavePrefs(_prefs);
        }

        private bool PickNotebookFile()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "選擇或建立筆記本檔案",
                Filter = "筆記檔案 (*.txt;*.md)|*.txt;*.md|所有檔案 (*.*)|*.*",
                CheckFileExists = false,
                CheckPathExists = true
            };
            string cur = _noteService.NotebookPath;
            if (!string.IsNullOrEmpty(cur))
            {
                try
                {
                    string dir = Path.GetDirectoryName(cur);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) dlg.InitialDirectory = dir;
                    dlg.FileName = Path.GetFileName(cur);
                }
                catch { }
            }
            if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FileName))
            {
                _noteService.SetNotebookPath(dlg.FileName);
                _prefs.note_file_path = dlg.FileName;
                _store.SavePrefs(_prefs);
                _noteFileBtn.Content = FormatNotebookButtonLabel();
                _noteFileBtn.ToolTip = dlg.FileName;
                UpdateNoteStatusHint();
                return true;
            }
            return false;
        }

        private void UpdateNoteStatusHint()
        {
            if (_noteStatusText == null) return;
            if (string.IsNullOrEmpty(_noteService.NotebookPath))
            {
                _noteStatusText.Text = "請先選筆記本";
                _noteStatusText.Foreground = AccentAmber;
                return;
            }
            if (_noteService.IsWorkerActive)
            {
                _noteStatusText.Text = "● AI 補全就緒";
                _noteStatusText.Foreground = AccentGreen;
                return;
            }
            BackendOption b = _store.ActiveBackend;
            if (b != null && b.mode == "openai_http")
            {
                _noteStatusText.Text = "● 本地 AI 補全";
                _noteStatusText.Foreground = AccentCyan;
                return;
            }
            _noteStatusText.Text = "Tab 補全 · Ctrl+Enter 送出";
            _noteStatusText.Foreground = TextMuted;
        }

        private void SetNoteGhost(string prefix, string suffix)
        {
            _noteGhostPrefix = prefix ?? "";
            _noteGhostSuffix = suffix ?? "";
            if (_noteGhostPrefixRun != null) _noteGhostPrefixRun.Text = _noteGhostPrefix;
            if (_noteGhostSuffixRun != null) _noteGhostSuffixRun.Text = _noteGhostSuffix;
        }

        private void ClearNoteGhost()
        {
            if (_noteGhostSuffix.Length == 0 && _noteGhostPrefix.Length == 0) return;
            SetNoteGhost("", "");
        }

        private void OnNoteInputTextChanged(object sender, TextChangedEventArgs e)
        {
            if (_suppressNoteTextChanged) return;
            string text = _noteInputBox.Text ?? "";
            _notePlaceholder.Visibility = text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

            // Keep ghost text smoothly if user kept typing a matching prefix of the ghost suggestion
            if (_noteGhostSuffix.Length > 0 && text.Length > _noteLastText.Length &&
                text.StartsWith(_noteLastText, StringComparison.Ordinal) &&
                _noteInputBox.CaretIndex == text.Length && _noteInputBox.SelectionLength == 0)
            {
                string typedDelta = text.Substring(_noteLastText.Length);
                if (_noteGhostSuffix.StartsWith(typedDelta, StringComparison.Ordinal))
                {
                    string rem = _noteGhostSuffix.Substring(typedDelta.Length);
                    SetNoteGhost(text, rem);
                    _noteLastText = text;
                    return;
                }
            }

            _noteLastText = text;
            ClearNoteGhost();
            _noteDebounceTimer.Stop();
            _noteService.CancelPending();
            UpdateNoteStatusHint();

            if (_noteImeComposing || string.IsNullOrWhiteSpace(text)) return;
            if (_noteInputBox.CaretIndex != text.Length || _noteInputBox.SelectionLength > 0) return;
            if (text.Trim().Length < 2) return;

            _noteDebounceTimer.Start();
        }

        private void OnNoteInputSelectionChanged(object sender, RoutedEventArgs e)
        {
            if (_noteGhostSuffix.Length == 0) return;
            string text = _noteInputBox.Text ?? "";
            if (_noteInputBox.SelectionLength > 0 || _noteInputBox.CaretIndex != text.Length)
                ClearNoteGhost();
        }

        private void OnNoteInputPreviewKeyDown(object sender, KeyEventArgs e)
        {
            Key key = (e.Key == Key.System) ? e.SystemKey : e.Key;
            if (key == Key.Tab && !_noteImeComposing && _noteGhostSuffix.Length > 0)
            {
                e.Handled = true;
                AcceptNoteGhost();
                return;
            }
            if (key == Key.Escape && _noteGhostSuffix.Length > 0)
            {
                e.Handled = true;
                ClearNoteGhost();
                _noteService.CancelPending();
                UpdateNoteStatusHint();
                return;
            }
            if (key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                e.Handled = true;
                SubmitNote();
                return;
            }
            if ((key == Key.Oem5 && (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt) ||
                (key == Key.Space && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control))
            {
                e.Handled = true;
                _noteDebounceTimer.Stop();
                TriggerNoteCompletion(true);
                return;
            }
        }

        private void AcceptNoteGhost()
        {
            if (_noteGhostSuffix.Length == 0) return;
            string add = _noteGhostSuffix;
            ClearNoteGhost();
            _suppressNoteTextChanged = true;
            try
            {
                int caret = _noteInputBox.CaretIndex;
                string cur = _noteInputBox.Text ?? "";
                string next = cur.Insert(caret, add);
                _noteInputBox.Text = next;
                _noteInputBox.CaretIndex = caret + add.Length;
                _noteLastText = next;
                _notePlaceholder.Visibility = next.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            finally
            {
                _suppressNoteTextChanged = false;
            }
            UpdateNoteStatusHint();
        }

        private void TriggerNoteCompletion(bool manual)
        {
            if (_noteImeComposing) return;
            string text = _noteInputBox.Text ?? "";
            if (string.IsNullOrWhiteSpace(text)) return;
            if (!manual && text.Trim().Length < 2) return;
            if (_noteInputBox.SelectionLength > 0) return;

            int caret = _noteInputBox.CaretIndex;
            if (caret != text.Length) return; // inline ghost text renders at end of input
            string prefix = text;
            string suffix = "";

            bool hasBackend = _noteService.IsWorkerActive ||
                (_store.ActiveBackend != null && _store.ActiveBackend.mode == "openai_http");
            if (hasBackend)
            {
                _noteStatusText.Text = "補全中…";
                _noteStatusText.Foreground = AccentCyan;
            }
            _noteService.RequestCompletion(prefix, suffix);
        }

        private void OnNoteCompletionReceived(NoteCompletionEventArgs args)
        {
            if (args == null) return;
            if (_noteImeComposing) return;
            string cur = _noteInputBox.Text ?? "";
            if (_noteInputBox.SelectionLength > 0 || _noteInputBox.CaretIndex != cur.Length) return;
            if (!string.Equals(cur, args.Prefix, StringComparison.Ordinal)) return;

            if (string.IsNullOrEmpty(args.Completion))
            {
                ClearNoteGhost();
                UpdateNoteStatusHint();
                return;
            }

            SetNoteGhost(cur, args.Completion);
            _noteStatusText.Text = "Tab 接受 · Esc 取消";
            _noteStatusText.Foreground = AccentGreen;
        }

        private void SubmitNote()
        {
            string text = (_noteInputBox.Text ?? "").TrimEnd('\r', '\n');
            if (string.IsNullOrWhiteSpace(text)) return;

            if (string.IsNullOrEmpty(_noteService.NotebookPath))
            {
                if (!PickNotebookFile()) return;
            }

            string err;
            if (_noteService.AppendNote(text, out err))
            {
                _noteDebounceTimer.Stop();
                _noteService.CancelPending();
                ClearNoteGhost();
                _suppressNoteTextChanged = true;
                try
                {
                    _noteInputBox.Text = "";
                    _noteLastText = "";
                    _notePlaceholder.Visibility = Visibility.Visible;
                }
                finally
                {
                    _suppressNoteTextChanged = false;
                }
                _noteStatusText.Text = "✔ 已寫入 " + Path.GetFileName(_noteService.NotebookPath);
                _noteStatusText.Foreground = AccentGreen;
            }
            else
            {
                _noteStatusText.Text = "⚠ " + err;
                _noteStatusText.Foreground = AccentAmber;
            }
        }

        private TextBox MakeSelectableBacklogBox(string text, double fontSize, System.Windows.Media.Brush foreground, FontWeight fontWeight, Thickness margin)
        {
            var tb = new TextBox
            {
                Text = text ?? "",
                FontSize = fontSize,
                FontWeight = fontWeight,
                Foreground = foreground,
                Background = System.Windows.Media.Brushes.Transparent,
                BorderThickness = new Thickness(0),
                IsReadOnly = true,
                IsReadOnlyCaretVisible = false,
                FocusVisualStyle = null,
                TextWrapping = TextWrapping.Wrap,
                Padding = new Thickness(0),
                Margin = margin,
                SelectionBrush = AccentCyan,
                SelectionOpacity = 0.35
            };
            AttachSafeCopyHandler(tb);
            tb.PreviewMouseWheel += delegate(object s, MouseWheelEventArgs we)
            {
                if (_backlogScroll != null)
                {
                    _backlogScroll.ScrollToVerticalOffset(_backlogScroll.VerticalOffset - we.Delta * 0.5);
                    we.Handled = true;
                }
            };
            return tb;
        }

        private void AttachSafeCopyHandler(TextBox tb)
        {
            if (tb == null) return;
            CommandManager.AddPreviewExecutedHandler(tb, new ExecutedRoutedEventHandler(delegate(object sender, ExecutedRoutedEventArgs e)
            {
                if (e.Command == ApplicationCommands.Copy)
                {
                    var box = sender as TextBox;
                    if (box != null && !string.IsNullOrEmpty(box.SelectedText))
                    {
                        CopySafe(box.SelectedText);
                        e.Handled = true;
                    }
                }
            }));
        }

        private void CopySafe(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            IntPtr owner = _hwndSource != null ? _hwndSource.Handle : IntPtr.Zero;
            if (Native.SetClipboardUnicodeText(text, owner)) return;

            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    Clipboard.Clear();
                    Clipboard.SetDataObject(text, true);
                    return;
                }
                catch
                {
                    System.Threading.Thread.Sleep(20);
                }
            }
        }

        private static SolidColorBrush BrushHex(byte r, byte g, byte b)
        {
            var br = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
            br.Freeze();
            return br;
        }
    }
}
