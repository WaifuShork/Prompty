using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Rendering;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;
using Microsoft.AspNetCore.Builder;
using Microsoft.Win32;
using Prompty.Services;

namespace Prompty;

public partial class MainWindow : Window
{
    readonly MainViewModel _vm = new();
    readonly AppSettings _settings = AppSettings.Load();
    readonly PromptBridge _bridge = new();
    readonly LocalModelClient _model;
    readonly PromptAssistant _assistant;

    readonly DispatcherTimer _analyzeTimer = new();
    readonly DispatcherTimer _contextTimer = new() { Interval = TimeSpan.FromMilliseconds(1200) };
    readonly DispatcherTimer _autosaveTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    FileSystemWatcher? _watcher;
    FileSystemWatcher? _registryWatcher;
    string _renderedOutput = "";
    string? _renderedSessionId;
    FoldingManager _outputFolds = null!;
    readonly DiffHighlighter _diff = new();
    // Fold state survives re-renders, keyed by tool_use_id. In "verbose" mode (Ctrl+O) folds start open.
    readonly HashSet<string> _openFolds = [];
    readonly HashSet<string> _closedFolds = [];
    bool _verbose;
    WebApplication? _mcp;
    CancellationTokenSource? _analyzeCts;

    // One draft per Claude session: its own document (and undo history), generator request and cards.
    readonly Dictionary<string, DraftState> _drafts = [];
    DraftState _draft = null!;
    bool _switchingDraft;
    DateTime _lastUserEdit = DateTime.MinValue;
    string? _legacyDraft;
    bool _suppressSessionChange;
    string? _projectDir;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        _model = new LocalModelClient(_settings);
        _assistant = new PromptAssistant(_model);

        _vm.AutoAnalyze = _settings.AutoAnalyze;
        _vm.ShowTerminal = _settings.ShowTerminal;
        _vm.ModelName = _settings.Model;

        _analyzeTimer.Interval = TimeSpan.FromMilliseconds(_settings.AutoAnalyzeDelayMs);
        _analyzeTimer.Tick += (_, _) => { _analyzeTimer.Stop(); if (_vm.AutoAnalyze) _ = AnalyzeAsync(auto: true); };
        _contextTimer.Tick += async (_, _) => { _contextTimer.Stop(); await RefreshContextAsync(); };
        _autosaveTimer.Tick += (_, _) => { _autosaveTimer.Stop(); SaveDraft(); };
        _tasksTimer.Tick += async (_, _) => await RefreshTasksAsync();

        SetupEditor();
        Loaded += OnLoaded;
        Closing += OnClosing;
        PreviewKeyDown += OnPreviewKeyDown;
    }

    // ───────────────────────────── setup ─────────────────────────────

    void SetupEditor()
    {
        Editor.SyntaxHighlighting = LoadHighlighting("Markdown");
        Output.SyntaxHighlighting = LoadHighlighting("Output");
        Output.Options.EnableHyperlinks = true;
        Output.TextArea.SelectionBrush = new SolidColorBrush(Color.FromArgb(0x60, 0xD9, 0xA2, 0x7A));
        Output.TextArea.SelectionForeground = null;
        Output.TextArea.TextView.LinkTextForegroundBrush = Brushes.LightSkyBlue;

        // Collapsible tool output and diffs (click a summary line, the margin, or Ctrl+O).
        _outputFolds = FoldingManager.Install(Output.TextArea);
        Output.SetValue(FoldingMargin.FoldingMarkerBrushProperty, new SolidColorBrush(Color.FromRgb(0x6B, 0x70, 0x80)));
        Output.SetValue(FoldingMargin.FoldingMarkerBackgroundBrushProperty, new SolidColorBrush(Color.FromRgb(0x16, 0x17, 0x1B)));
        Output.SetValue(FoldingMargin.SelectedFoldingMarkerBrushProperty, new SolidColorBrush(Color.FromRgb(0xD9, 0xA2, 0x7A)));
        Output.SetValue(FoldingMargin.SelectedFoldingMarkerBackgroundBrushProperty, new SolidColorBrush(Color.FromRgb(0x25, 0x27, 0x2E)));
        Output.TextArea.TextView.BackgroundRenderers.Add(_diff);
        Output.TextArea.TextView.LineTransformers.Add(_diff);
        // AvalonEdit's selection handler marks mouse-up as handled, so listen to handled events too.
        // Only presses that start on the text count: the fold margin toggles on its own mouse-down,
        // and treating its mouse-up as a line click would immediately toggle the block back.
        Output.TextArea.AddHandler(PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler((_, e) => _pressStartedOnText = IsWithinTextView(e.OriginalSource)), handledEventsToo: true);
        Output.TextArea.AddHandler(MouseLeftButtonUpEvent, new MouseButtonEventHandler(Output_MouseLeftButtonUp), handledEventsToo: true);

        Editor.Options.ConvertTabsToSpaces = true;
        Editor.Options.EnableHyperlinks = false;
        Editor.Options.EnableEmailHyperlinks = false;
        Editor.TextArea.SelectionBrush = new SolidColorBrush(Color.FromArgb(0x60, 0xD9, 0xA2, 0x7A));
        Editor.TextArea.SelectionForeground = null;
        Editor.TextArea.SelectionCornerRadius = 2;
        Editor.TextArea.Caret.CaretBrush = Brushes.White;
        Editor.TextArea.TextView.LinkTextForegroundBrush = Brushes.LightSkyBlue;

        // Images: "[Image #N]" tokens render as thumbnails; paste or drop images to insert them at that spot.
        Editor.TextArea.TextView.ElementGenerators.Add(new ImageTokenGenerator(n => _draft.ImagePath(n)));
        Editor.TextArea.PreviewKeyDown += EditorImagePaste_PreviewKeyDown;
        Editor.TextArea.AllowDrop = true;
        Editor.TextArea.PreviewDragOver += EditorImage_PreviewDragOver;
        Editor.TextArea.PreviewDrop += EditorImage_PreviewDrop;

        // Drafts load per session once the session list is read. Before per-session drafts existed there
        // was a single draft.md; it moves to the first session opened.
        if (!Directory.Exists(DraftState.Dir) && File.Exists(AppSettings.DraftPath))
            _legacyDraft = File.ReadAllText(AppSettings.DraftPath);
        _draft = new DraftState { Key = DraftState.NoKey, Doc = Editor.Document };
        Editor.TextChanged += OnEditorTextChanged;
        GeneratorInput.TextChanged += (_, _) =>
        {
            if (_switchingDraft) return;
            _draft.GeneratorText = GeneratorInput.Text;
            _draft.Dirty = true;
            _lastUserEdit = DateTime.Now;
            _autosaveTimer.Stop(); _autosaveTimer.Start();
        };
        OnEditorTextChanged(null, EventArgs.Empty);
        _analyzeTimer.Stop();
    }

    static IHighlightingDefinition LoadHighlighting(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Prompty.Resources.{name}.xshd")!;
        using var reader = XmlReader.Create(s);
        return HighlightingLoader.Load(reader, HighlightingManager.Instance);
    }

    async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Editor.Focus();

        _bridge.ContextShared += text => Dispatcher.Invoke(() =>
        {
            _vm.SharedContext = text;
            _vm.Activity = "Claude shared conversation context";
            if (_vm.AutoAnalyze) _analyzeTimer.Start();
        });
        _bridge.DraftSeeded += text => Dispatcher.Invoke(() => OnDraftSeeded(text));
        _bridge.WaitersChanged += () => Dispatcher.Invoke(UpdateWaitingBanner);

        try
        {
            _mcp = await McpHost.StartAsync(_bridge, _settings.McpPort);
            _vm.McpOk = true;
            _vm.McpStatus = $"MCP ● {_settings.McpUrl}";
        }
        catch (Exception ex)
        {
            _vm.McpStatus = $"MCP offline ({ex.GetBaseException().Message})";
        }

        StartWatchingTranscripts();
        _ = CheckForUpdatesOnLaunchAsync();
        await RefreshContextAsync();
        await CheckModelAsync();

        // Keep retrying until the model server is up (e.g. Ollama installed or started later).
        var recheck = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        recheck.Tick += async (_, _) => { if (!_vm.ModelOk && _vm.BusyCount == 0) await CheckModelAsync(); };
        recheck.Start();
    }

    void StartWatchingTranscripts()
    {
        if (_watcher != null && _registryWatcher != null) return;
        FileSystemEventHandler restart = (_, _) => Dispatcher.BeginInvoke(() => { _contextTimer.Stop(); _contextTimer.Start(); });
        FileSystemWatcher? Watch(string dir, string filter, bool recursive)
        {
            if (!Directory.Exists(dir)) return null;
            var w = new FileSystemWatcher(dir, filter)
            {
                IncludeSubdirectories = recursive,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };
            w.Changed += restart;
            w.Created += restart;
            w.Deleted += restart;
            w.EnableRaisingEvents = true;
            return w;
        }
        _watcher ??= Watch(ClaudeSessions.ProjectsDir, "*.jsonl", true);
        // Running sessions (and their busy/idle status) live in a separate registry.
        _registryWatcher ??= Watch(ClaudeSessions.RegistryDir, "*.json", false);
    }

    // ───────────────────────────── conversation context ─────────────────────────────

    async Task RefreshContextAsync()
    {
        var running = _terminals.Where(t => t.IsRunning).ToList();
        var (sessions, owners) = await Task.Run(() =>
        {
            var list = ClaudeSessions.ListRecent();
            return (list, MatchTerminals(list, running));
        });
        foreach (var (id, t) in owners) t.SessionId = id;
        sessions = sessions.Select(s => owners.ContainsKey(s.SessionId) ? s with { InPrompty = true } : s).ToList();
        var keepId = _vm.SelectedSession?.SessionId;
        // A terminal just started from Prompty: select its session as soon as Claude Code registers it.
        if (_pendingTerminal != null && owners.FirstOrDefault(o => o.Value == _pendingTerminal).Key is { } startedId)
        {
            keepId = startedId;
            _pendingTerminal = null;
            _vm.FollowLatest = false;
        }

        _suppressSessionChange = true;
        _vm.Sessions.Clear();
        foreach (var s in sessions) _vm.Sessions.Add(s);
        // "Follow latest" holds still while you're typing in (or generating) the current session's draft,
        // so the editor isn't swapped out from under you.
        var holdDraft = _draft.GenerateCts != null || DateTime.Now - _lastUserEdit < TimeSpan.FromSeconds(30);
        _vm.SelectedSession = _vm.FollowLatest && !(holdDraft && sessions.Any(x => x.SessionId == keepId))
            ? sessions.FirstOrDefault()
            : sessions.FirstOrDefault(s => s.SessionId == keepId) ?? sessions.FirstOrDefault();
        _suppressSessionChange = false;

        await LoadSelectedSessionAsync();
    }

    async Task LoadSelectedSessionAsync()
    {
        var session = _vm.SelectedSession;
        SwitchDraft(session?.SessionId ?? "");
        if (session == null)
        {
            _vm.Digest = $"No Claude Code sessions found in {ClaudeSessions.ProjectsDir}.\n\n" +
                         "Prompty reads Claude Code transcripts automatically. Claude can also push context with the share_context MCP tool.";
            _vm.TurnInfo = "";
            _vm.OutputHeader = "No session selected";
            ShowOutput(null, RenderedOutput.FromText(""));
            UpdateActivity(null, null);
            _ = RefreshTasksAsync();
            UpdateTerminalView();
            return;
        }
        var (snapshot, rendered, activity) = await Task.Run(() => (ClaudeSessions.Load(session),
            ClaudeSessions.RenderOutput(session.FilePath), ClaudeSessions.GetTurnActivity(session.FilePath)));
        if (_vm.SelectedSession?.SessionId != session.SessionId) return; // selection moved on meanwhile
        UpdateActivity(session, activity);
        _ = RefreshTasksAsync();

        _projectDir = snapshot.Cwd;
        _vm.Digest = snapshot.ToDigest(_settings.ContextMaxChars);
        _vm.TurnInfo = $"{snapshot.Turns.Count} turns";
        _vm.OutputHeader = $"{session.Title}  ·  {session.Detail}";
        UpdateTerminalView();
        ShowOutput(session.SessionId, rendered.Text.Length > 0 ? rendered : RenderedOutput.FromText("(No messages in this session yet.)\n"));
    }

    // ───────────────────────────── Claude Code in Prompty (Terminal tab) ─────────────────────────────

    readonly List<EmbeddedClaude> _terminals = [];
    /// <summary>Started from Prompty and shown, but Claude Code hasn't registered its session yet.</summary>
    EmbeddedClaude? _pendingTerminal;
    EmbeddedClaude? _shownTerminal;
    Action? _terminalPrimary;

    /// <summary>Session id → the terminal it runs in. Off the UI thread: may snapshot the process list.</summary>
    static Dictionary<string, EmbeddedClaude> MatchTerminals(List<SessionInfo> sessions, List<EmbeddedClaude> running)
    {
        var owners = new Dictionary<string, EmbeddedClaude>();
        if (running.Count == 0) return owners;
        var byPid = running.ToDictionary(t => t.Pid!.Value);
        var parents = new Lazy<Dictionary<int, int>>(ClaudeLauncher.ParentMap);
        foreach (var s in sessions)
            if (s.Pid is int pid && ClaudeLauncher.OwnerOf(pid, byPid.Keys, parents) is int root)
                owners[s.SessionId] = byPid[root];
        return owners;
    }

    /// <summary>The terminal running <paramref name="session"/>, or the one it last ran in.</summary>
    EmbeddedClaude? TerminalFor(SessionInfo? session) => session == null ? null :
        _terminals.Where(t => t.SessionId == session.SessionId).OrderByDescending(t => t.IsRunning).ThenByDescending(t => t.StartedAt).FirstOrDefault();

    /// <summary>Shows the selected session's terminal, or explains what can be started instead.</summary>
    void UpdateTerminalView()
    {
        var session = _vm.SelectedSession;
        var resumeDir = session?.Cwd ?? _projectDir;
        _vm.CanResume = session is { IsLive: false } && resumeDir != null && Directory.Exists(resumeDir) && _pendingTerminal == null;
        var show = _pendingTerminal ?? TerminalFor(session);
        _shownTerminal = show;
        foreach (var t in _terminals) t.View.Visibility = t == show ? Visibility.Visible : Visibility.Hidden;
        TerminalEmpty.Visibility = show == null ? Visibility.Visible : Visibility.Collapsed;
        SyncTerminalLayer();
        if (show != null) return;

        var cwd = session?.Cwd ?? _projectDir;
        var hasCwd = cwd != null && Directory.Exists(cwd);
        switch (session)
        {
            case { IsLive: true }:
                TerminalEmptyTitle.Text = $"“{session.Title}” is running in another terminal";
                TerminalEmptyText.Text = "Prompty shows the terminal only for Claude Code sessions it starts. You can still send prompts " +
                                         "to this session and answer its questions from here, or start a new session inside Prompty.";
                SetTerminalPrimary(hasCwd ? $"Start Claude Code in {FolderName(cwd!)}" : null, () => LaunchClaude(cwd!));
                break;
            case { } ended:
                TerminalEmptyTitle.Text = $"“{ended.Title}” has ended";
                TerminalEmptyText.Text = hasCwd
                    ? $"Resume this conversation here. Prompty runs claude --resume in {cwd}."
                    : "Its project folder wasn't found, so it can't be resumed here. Start Claude Code in another folder instead.";
                SetTerminalPrimary(hasCwd ? "Resume here" : null, () => LaunchClaude(cwd!, ended.SessionId));
                break;
            default:
                var recent = _settings.RecentProjects.FirstOrDefault(Directory.Exists);
                TerminalEmptyTitle.Text = "Run Claude Code inside Prompty";
                TerminalEmptyText.Text = "Start Claude Code here instead of in a separate terminal window. Prompty follows its conversation, " +
                                         "types your prompts into it and answers its questions, as with any session.";
                SetTerminalPrimary(recent != null ? $"Start Claude Code in {FolderName(recent)}" : null, () => LaunchClaude(recent!));
                break;
        }
    }

    void SetTerminalPrimary(string? label, Action action)
    {
        TerminalPrimaryButton.Visibility = label == null ? Visibility.Collapsed : Visibility.Visible;
        TerminalPrimaryButton.Content = label;
        _terminalPrimary = label == null ? null : action;
    }

    static string FolderName(string dir) => Path.GetFileName(dir.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : dir;

    void TerminalPrimary_Click(object sender, RoutedEventArgs e) => _terminalPrimary?.Invoke();

    /// <summary>"▶ Resume in Prompty" over the output of an ended conversation.</summary>
    void ResumeSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedSession is not { IsLive: false } session || (session.Cwd ?? _projectDir) is not { } cwd) return;
        foreach (var old in _terminals.Where(t => t.SessionId == session.SessionId && !t.IsRunning).ToList()) CloseTerminal(old);
        LaunchClaude(cwd, session.SessionId);
    }

    void ShowTerminal_Click(object sender, RoutedEventArgs e) => SetShowTerminal(_vm.ShowTerminal);

    /// <summary>Shows or hides the Terminal tab. Claude Code keeps running either way.</summary>
    void SetShowTerminal(bool show)
    {
        _vm.ShowTerminal = show;
        _settings.ShowTerminal = show;
        _settings.Save();
        if (show)
        {
            CenterTabs.SelectedItem = TerminalTab;
            return;
        }
        if (CenterTabs.SelectedItem == TerminalTab) CenterTabs.SelectedItem = OutputTab;
        if (TerminalLayer.IsKeyboardFocusWithin) Editor.Focus(); // keys must not go on to a terminal nobody can see
    }

    void ChooseFolder_Click(object sender, RoutedEventArgs e) => ChooseFolderAndLaunch();

    void ChooseFolderAndLaunch()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Start Claude Code in…",
            InitialDirectory = (_vm.SelectedSession?.Cwd ?? _projectDir ?? _settings.RecentProjects.FirstOrDefault()) is { } d && Directory.Exists(d) ? d : "",
        };
        if (dialog.ShowDialog(this) == true) LaunchClaude(dialog.FolderName);
    }

    /// <summary>"＋ New": the selected session's project, recent folders, or any folder.</summary>
    void NewClaude_Click(object sender, RoutedEventArgs e)
    {
        var dirs = new[] { _vm.SelectedSession?.Cwd ?? _projectDir }.Concat(_settings.RecentProjects)
            .Where(d => d != null && Directory.Exists(d)).Select(d => d!)
            .DistinctBy(d => d.TrimEnd('\\', '/').ToLowerInvariant()).Take(6).ToList();
        if (dirs.Count == 0) { ChooseFolderAndLaunch(); return; }
        var menu = new ContextMenu { PlacementTarget = NewClaudeButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var dir in dirs)
        {
            var item = new MenuItem { Header = FolderName(dir), ToolTip = dir, InputGestureText = dir.Length > 40 ? "…" + dir[^39..] : dir };
            item.Click += (_, _) => LaunchClaude(dir);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var other = new MenuItem { Header = "Choose folder…" };
        other.Click += (_, _) => ChooseFolderAndLaunch();
        menu.Items.Add(other);
        menu.IsOpen = true;
    }

    /// <summary>Starts Claude Code (or resumes <paramref name="resumeId"/>) in <paramref name="cwd"/>, in the Terminal tab.</summary>
    async void LaunchClaude(string cwd, string? resumeId = null)
    {
        string commandLine;
        try
        {
            if (!Directory.Exists(cwd)) throw new DirectoryNotFoundException($"The folder {cwd} doesn't exist.");
            commandLine = ClaudeLauncher.BuildCommandLine(_settings.ClaudeCommand, resumeId == null ? [] : ["--resume", resumeId]);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            _vm.Activity = ex.Message;
            MessageBox.Show(this, ex.Message, "Couldn't start Claude Code", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Show the pane first: the terminal sizes its pseudo console from the space it's given when it loads.
        CenterTabs.SelectedItem = _vm.ShowTerminal ? TerminalTab : OutputTab;
        await Dispatcher.InvokeAsync(SyncTerminalLayer, DispatcherPriority.Loaded);

        var term = new EmbeddedClaude(commandLine, cwd, resumeId != null ? "Resuming" : "Starting");
        term.Started += _ => { StartWatchingTranscripts(); _contextTimer.Stop(); _contextTimer.Start(); };
        term.Exited += t =>
        {
            if (t == _pendingTerminal && t.SessionId == null)
                _vm.Activity = "Claude Code exited before its session started" + (_vm.ShowTerminal ? "" : ". Turn on Show terminal to see why");
            _ = RefreshContextAsync();
        };
        term.ResumeRequested += t =>
        {
            CloseTerminal(t);
            LaunchClaude(t.Cwd, t.SessionId);
        };
        term.CloseRequested += CloseTerminal;
        _terminals.Add(term);
        TerminalLayer.Children.Add(term.View);
        _pendingTerminal = term;
        UpdateTerminalView();
        if (_vm.ShowTerminal) term.Focus();

        _settings.RememberProject(cwd);
        _settings.Save();
        _vm.Activity = $"{(resumeId != null ? "Resuming" : "Started")} Claude Code in {FolderName(cwd)}";
    }

    void CloseTerminal(EmbeddedClaude term)
    {
        if (term.IsRunning) return; // the button only shows once it has exited
        term.Dispose();
        TerminalLayer.Children.Remove(term.View);
        _terminals.Remove(term);
        if (_pendingTerminal == term) _pendingTerminal = null;
        UpdateTerminalView();
    }

    /// <summary>Lays the terminals over the Terminal tab's content area; hidden while another tab shows.</summary>
    void SyncTerminalLayer()
    {
        var visible = _shownTerminal != null && TerminalSlot.IsVisible;
        // Every tab's content fills the same area. Track whichever is showing, so a terminal that's hidden (or
        // started while another tab shows) still gets the real size and Claude Code lays out for it.
        if (CenterTabs.SelectedContent is FrameworkElement area && area.IsVisible && area.ActualWidth > 0)
        {
            var at = area.TranslatePoint(new Point(0, 0), CenterGrid);
            var margin = new Thickness(Math.Round(at.X), Math.Round(at.Y - CenterGrid.RowDefinitions[1].Offset), 0, 0);
            if (TerminalLayer.Margin != margin) TerminalLayer.Margin = margin;
            var (w, h) = (Math.Round(area.ActualWidth), Math.Round(area.ActualHeight));
            if (TerminalLayer.Width != w) TerminalLayer.Width = w;
            if (TerminalLayer.Height != h) TerminalLayer.Height = h;
        }
        var v = visible ? Visibility.Visible : Visibility.Hidden;
        if (TerminalLayer.Visibility != v) TerminalLayer.Visibility = v;
    }

    void TerminalSlot_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        SyncTerminalLayer();
        if (TerminalSlot.IsVisible) _shownTerminal?.Focus();
    }

    void TerminalSlot_LayoutUpdated(object? sender, EventArgs e) => SyncTerminalLayer();

    void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        var running = _terminals.Where(t => t.IsRunning).ToList();
        if (running.Count > 0)
        {
            var what = running.Count == 1 ? "A Claude Code session is" : $"{running.Count} Claude Code sessions are";
            var busy = running.Any(t => _vm.Sessions.Any(s => s.SessionId == t.SessionId && s.IsBusy)) ? " Claude is still working." : "";
            if (MessageBox.Show(this, $"{what} running in Prompty. Closing Prompty ends {(running.Count == 1 ? "it" : "them")}.{busy}\n\n" +
                                      "You can resume a conversation later: select it and choose Resume here.",
                    "Close Prompty?", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            {
                e.Cancel = true;
                return;
            }
        }
        SaveDraft();
        _settings.Save();
        _ = _mcp?.DisposeAsync();
        // Like closing their terminal windows: each gets CTRL_CLOSE, and anything left after 2 s is killed.
        Task.WaitAll(running.Select(t => Task.Run(() => t.Stop(TimeSpan.FromSeconds(2)))).ToArray(), TimeSpan.FromSeconds(5));
    }

    // ───────────────────────────── task list (shells, monitors, agents) ─────────────────────────────

    readonly DispatcherTimer _tasksTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly Dictionary<string, TaskItemVm> _taskVms = [];
    string? _tasksSessionId;
    bool _tasksRefreshing;

    /// <summary>
    /// Re-reads the selected session's tasks off the UI thread and updates the list in place, so expanded rows
    /// stay expanded. Shown: everything still running (foreground shells only while Claude is working), plus
    /// the last few that finished during the current turn (kept for 30 s once Claude goes idle).
    /// </summary>
    async Task RefreshTasksAsync()
    {
        if (_tasksRefreshing) return;
        var session = _vm.SelectedSession;
        if (session?.SessionId != _tasksSessionId)
        {
            _tasksSessionId = session?.SessionId;
            _taskVms.Clear();
            _vm.Tasks.Clear();
        }
        // A terminal just started from Prompty can ask something ("Trust this folder?") before its session exists,
        // whichever session is selected meanwhile: its prompts take the card until it registers.
        var starting = _pendingTerminal is { IsRunning: true, SessionId: null } t ? t : null;
        if (starting is { Pid: int startingPid })
        {
            _tasksRefreshing = true;
            string? text;
            try { text = await Task.Run(() => ReadScreenText(startingPid, null)); }
            finally { _tasksRefreshing = false; }
            if (_pendingTerminal == starting)
                ShowPrompt(startingPid, $"Starting Claude Code · {FolderName(starting.Cwd)}", text == null ? null : PromptScreen.Parse(text), inPrompty: true);
            if (!_tasksTimer.IsEnabled) _tasksTimer.Start();
        }

        if (session is not { IsLive: true })
        {
            _vm.QuestionCard = null;
            _vm.Tasks.Clear();
            _vm.HasTasks = false;
            if (starting != null) return;
            _vm.PromptCard = null;
            _tasksTimer.Stop();
            return;
        }

        _tasksRefreshing = true;
        List<ClaudeTaskView> all;
        string? screenText;
        // Claude Code doesn't write a pending question or permission prompt to the transcript, so read its screen
        // while it waits for input. A session in Prompty's (maybe hidden) terminal is always watched.
        var watchScreen = session.Status == "waiting" || session.InPrompty || _vm.QuestionCard != null || _vm.PromptCard != null;
        try
        {
            (all, screenText) = await Task.Run(() => (ClaudeSessions.GetTasks(session.FilePath, session.SessionId),
                                                      watchScreen ? ReadScreenText(session.Pid!.Value, session.ProcStart) : null));
        }
        catch (Exception ex) { Debug.WriteLine($"Task refresh failed: {ex}"); return; }
        finally { _tasksRefreshing = false; }
        if (_vm.SelectedSession?.SessionId != session.SessionId) return;
        var question = screenText == null ? null : QuestionScreen.Parse(screenText);
        ShowQuestions(session, question);
        if (starting == null)
            ShowPrompt(session.Pid!.Value, $"{session.Title} · {session.Project}",
                       screenText == null || question != null ? null : PromptScreen.Parse(screenText), session.InPrompty);

        var busy = _vm.SelectedSession?.IsBusy == true || _activityBusy;
        var turnStart = _activity?.Start ?? DateTime.MinValue;
        var now = DateTime.Now;
        var running = all.Where(t => t.Status == ClaudeTaskStatus.Running
                                     && (t.Kind != ClaudeTaskKind.Shell || busy)); // an idle session's pending shell was interrupted
        var finished = all.Where(t => t.Status != ClaudeTaskStatus.Running && t.EndedAt is { } end
                                      && end >= turnStart && (busy || now - end < TimeSpan.FromSeconds(30)))
                          .TakeLast(6);
        var visible = running.Concat(finished).DistinctBy(t => t.Id).OrderBy(t => t.StartedAt).ToList();

        var keep = visible.Select(t => t.Id).ToHashSet();
        for (var i = _vm.Tasks.Count - 1; i >= 0; i--)
            if (!keep.Contains(_vm.Tasks[i].Id)) { _taskVms.Remove(_vm.Tasks[i].Id); _vm.Tasks.RemoveAt(i); }
        for (var i = 0; i < visible.Count; i++)
        {
            if (!_taskVms.TryGetValue(visible[i].Id, out var vm)) _taskVms[visible[i].Id] = vm = new TaskItemVm(visible[i].Id);
            vm.Update(visible[i]);
            var at = _vm.Tasks.IndexOf(vm);
            if (at < 0) _vm.Tasks.Insert(i, vm);
            else if (at != i) _vm.Tasks.Move(at, i);
        }
        _vm.HasTasks = _vm.Tasks.Count > 0;

        // Poll once a second while anything runs or Claude is working; transcript changes also trigger a refresh.
        if (busy || watchScreen || starting != null || _vm.QuestionCard != null || _vm.PromptCard != null || _vm.Tasks.Any(t => t.IsRunning)) { if (!_tasksTimer.IsEnabled) _tasksTimer.Start(); }
        else _tasksTimer.Stop();
    }

    // ───────────────────────────── Claude's questions (AskUserQuestion) ─────────────────────────────

    readonly HashSet<string> _dismissedQuestions = [];

    /// <summary>
    /// The text on a Claude Code session's console. Runs off the UI thread. <paramref name="procStart"/> guards
    /// against a reused PID; null for a process Prompty started and is watching itself.
    /// </summary>
    static string? ReadScreenText(int pid, string? procStart)
    {
        if (procStart != null && !ClaudeSessions.IsSameProcess(pid, procStart)) return null;
        try { return ConsoleInjector.ReadScreen(pid); }
        catch (Exception ex) { Debug.WriteLine($"Reading Claude Code's screen failed: {ex.Message}"); return null; }
    }

    // ───────────────────────────── Claude Code's prompts (permissions, folder trust…) ─────────────────────────────

    readonly HashSet<string> _dismissedPrompts = [];

    void ShowPrompt(int pid, string title, PromptScreen? screen, bool inPrompty)
    {
        if (screen == null) { _dismissedPrompts.Clear(); _vm.PromptCard = null; return; }
        if (_dismissedPrompts.Contains(screen.Key)) { _vm.PromptCard = null; return; }
        if (_vm.PromptCard is { } shown && shown.Key == screen.Key && shown.Pid == pid) return;
        var first = _vm.PromptCard == null;
        _vm.PromptCard = new PromptCardVm(screen, pid, title, inPrompty);
        if (first)
        {
            _vm.Activity = $"Claude Code is asking: {screen.Title}";
            if (!IsActive) FlashTaskbar();
        }
    }

    async void PromptOption_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.PromptCard is not { } card || sender is not FrameworkElement { DataContext: PromptOptionVm option }) return;
        await AnswerPromptAsync(card, () => ConsoleInjector.AnswerPrompt(card.Pid, card.Screen, option.Index), $"Answered “{option.Label}”");
    }

    async void PromptCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.PromptCard is not { } card) return;
        await AnswerPromptAsync(card, () => ConsoleInjector.CancelPrompt(card.Pid, card.Screen), "Cancelled Claude Code's prompt");
    }

    async Task AnswerPromptAsync(PromptCardVm card, Action send, string done)
    {
        card.IsSending = true;
        card.StatusIsError = false;
        card.Status = "Answering in Claude Code…";
        try
        {
            await Task.Run(send);
            // Let Claude Code move on, then show whatever it shows next (often nothing).
            await Task.Delay(700);
            await RefreshTasksAsync();
            if (_vm.PromptCard == card)
            {
                card.IsSending = false;
                card.Status = "Sent, but Claude Code still shows this prompt.";
            }
            else _vm.Activity = done;
        }
        catch (Exception ex)
        {
            card.StatusIsError = true;
            card.Status = ex.Message;
            card.IsSending = false;
        }
    }

    /// <summary>Answer in the terminal instead: show Prompty's terminal, or for another window's session just hide the card.</summary>
    void PromptShowTerminal_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.PromptCard is not { } card) return;
        _dismissedPrompts.Add(card.Key);
        _vm.PromptCard = null;
        if (card.InPrompty) SetShowTerminal(true);
    }

    async void Interrupt_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedSession is not { IsLive: true, Pid: int pid } session || !ClaudeSessions.IsSameProcess(pid, session.ProcStart)) return;
        try
        {
            await Task.Run(() => ConsoleInjector.Interrupt(pid));
            _vm.Activity = "Interrupted Claude";
        }
        catch (Exception ex) { _vm.Activity = $"Couldn't interrupt Claude ({ex.Message})"; }
    }

    /// <summary>Shows the step Claude Code's question widget is on; keeps in-progress picks while the step is unchanged.</summary>
    void ShowQuestions(SessionInfo session, QuestionScreen? screen)
    {
        if (screen == null) { _dismissedQuestions.Clear(); _vm.QuestionCard = null; return; }
        if (_dismissedQuestions.Contains(screen.Key)) { _vm.QuestionCard = null; return; }
        if (_vm.QuestionCard?.Key == screen.Key) return;
        var first = _vm.QuestionCard == null;
        _vm.QuestionCard = new QuestionCardVm(screen, $"{session.Title} · {session.Project}");
        if (first)
        {
            _vm.Activity = "Claude is asking you something: answer in the card above the output";
            if (!IsActive) FlashTaskbar();
        }
    }

    async void SendAnswers_Click(object sender, RoutedEventArgs e)
    {
        var card = _vm.QuestionCard;
        var session = _vm.SelectedSession;
        if (card == null || !card.CanSend) return;
        if (session is not { IsLive: true, Pid: int pid } || !ClaudeSessions.IsSameProcess(pid, session.ProcStart))
        {
            card.StatusIsError = true;
            card.Status = "That Claude Code session isn't running any more.";
            return;
        }
        card.IsSending = true;
        card.StatusIsError = false;
        card.Status = card.IsReview ? "Submitting…" : "Answering in Claude Code…";
        try
        {
            if (card.IsReview) await Task.Run(() => ConsoleInjector.ReviewAction(pid, submit: true));
            else
            {
                var answer = card.Question!.ToAnswer();
                await Task.Run(() => ConsoleInjector.AnswerQuestion(pid, card.Screen, answer));
            }
            // Let Claude Code move on, then show its next step (next question, review, or nothing once done).
            await Task.Delay(700);
            await RefreshTasksAsync();
            if (_vm.QuestionCard == card)
            {
                card.IsSending = false;
                card.Status = "Sent, but Claude Code still shows this step. Check the terminal.";
            }
            else if (_vm.QuestionCard == null) _vm.Activity = "Answered Claude's questions ✓";
        }
        catch (Exception ex)
        {
            card.StatusIsError = true;
            card.Status = ex.Message;
            card.IsSending = false;
        }
    }

    void DismissQuestions_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.QuestionCard is { } card) _dismissedQuestions.Add(card.Key);
        _vm.QuestionCard = null;
    }

    void FlashTaskbar()
    {
        var info = new FLASHWINFO
        {
            cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<FLASHWINFO>(),
            hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle,
            dwFlags = 3 | 12, // FLASHW_ALL | FLASHW_TIMERNOFG: flash until the window comes to the front
            uCount = 5,
        };
        FlashWindowEx(ref info);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct FLASHWINFO { public uint cbSize; public IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool FlashWindowEx(ref FLASHWINFO info);

    /// <summary>Keep a live task's expanded output scrolled to the newest line, like a terminal.</summary>
    void TaskOutput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox { DataContext: TaskItemVm { OutputIsLive: true } } box) box.ScrollToEnd();
    }

    // ───────────────────────────── activity status line ─────────────────────────────

    static readonly string[] SpinFrames = ["·", "✢", "✳", "✶", "✻", "✽", "✻", "✶", "✳", "✢"];
    static readonly string[] Verbs =
    [
        "Sketching", "Pondering", "Thinking", "Musing", "Brewing", "Crafting", "Noodling", "Percolating",
        "Cogitating", "Conjuring", "Mulling", "Tinkering", "Wrangling", "Forging", "Simmering", "Deliberating",
        "Synthesizing", "Puzzling", "Whirring", "Scheming",
    ];
    static readonly Brush AccentBrush = new SolidColorBrush(Color.FromRgb(0xD9, 0xA2, 0x7A));

    readonly DispatcherTimer _spinTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    TurnActivity? _activity;
    bool _activityBusy;
    int _spinFrame;

    /// <summary>
    /// While the selected session is working: a spinner, a verb picked per turn, elapsed time and output
    /// tokens. Once it's idle: how long the last turn took.
    /// </summary>
    void UpdateActivity(SessionInfo? session, TurnActivity? activity)
    {
        _activity = activity;
        _activityBusy = activity != null && session is { IsLive: true, IsBusy: true };
        _vm.CanInterrupt = _activityBusy;
        if (_spinTimer.IsEnabled != _activityBusy)
        {
            if (_activityBusy)
            {
                _spinTimer.Tick -= SpinTick;
                _spinTimer.Tick += SpinTick;
                _spinTimer.Start();
            }
            else _spinTimer.Stop();
        }
        RenderActivity();
    }

    void SpinTick(object? sender, EventArgs e) { _spinFrame++; RenderActivity(); }

    void RenderActivity()
    {
        var a = _activity;
        if (a == null || (!_activityBusy && a.LastActivity <= a.Start))
        {
            ActivityBar.Visibility = Visibility.Collapsed;
            return;
        }
        ActivityBar.Visibility = Visibility.Visible;
        var tokens = a.OutputTokens > 0 ? $" · ↓ {FormatTokens(a.OutputTokens)} tokens" : "";
        if (_activityBusy)
        {
            ActivityGlyph.Text = SpinFrames[_spinFrame % SpinFrames.Length] + " ";
            ActivityGlyph.Foreground = ActivityVerb.Foreground = AccentBrush;
            ActivityVerb.Text = Verbs[(int)(a.Start.Ticks / TimeSpan.TicksPerSecond % Verbs.Length)] + "…";
            ActivityStats.Text = $"  ({FormatDuration(DateTime.Now - a.Start)}{tokens})";
        }
        else
        {
            ActivityGlyph.Text = "✻ ";
            ActivityGlyph.Foreground = ActivityVerb.Foreground = (Brush)FindResource("MutedText");
            ActivityVerb.Text = $"Worked for {FormatDuration(a.LastActivity - a.Start)}";
            ActivityStats.Text = tokens;
        }
    }

    static string FormatDuration(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h {t.Minutes}m";
        if (t.TotalMinutes >= 1) return $"{(int)t.TotalMinutes}m {t.Seconds}s";
        return $"{(int)t.TotalSeconds}s";
    }

    static string FormatTokens(int n) => n < 1000 ? n.ToString() : $"{n / 1000.0:0.#}k";

    /// <summary>
    /// Updates the output pane. Only the changed tail of the document is replaced, so the scroll position
    /// holds; folds are rebuilt with each tool block's open/closed state carried over.
    /// </summary>
    void ShowOutput(string? sessionId, RenderedOutput rendered)
    {
        var view = Output.TextArea.TextView;
        var atBottom = view.VerticalOffset + view.ActualHeight >= view.DocumentHeight - 40;
        var sameSession = sessionId == _renderedSessionId;
        var text = rendered.Text;

        if (sameSession) CaptureFoldState();
        else { _openFolds.Clear(); _closedFolds.Clear(); }
        if (sameSession && text == _renderedOutput) return;

        var scroll = view.VerticalOffset;
        if (sameSession)
        {
            var p = CommonPrefixLength(_renderedOutput, text);
            // A caret inside the rewritten tail would be pushed to the end of the document, and the
            // editor then keeps scrolling to it. Park it before the change instead.
            if (Output.CaretOffset >= p) Output.CaretOffset = 0;
            Output.Document.Replace(p, Output.Document.TextLength - p, text[p..]);
        }
        else
        {
            Output.Document.Text = text;
            Output.CaretOffset = 0;
        }

        _diff.Lines = rendered.DiffLines;
        _outputFolds.Clear();
        foreach (var f in rendered.Folds)
        {
            if (f.End > Output.Document.TextLength) continue;
            var section = _outputFolds.CreateFolding(f.Start, f.End);
            section.Title = $" … +{f.LineCount} lines ";
            section.Tag = f.Id;
            section.IsFolded = _verbose ? _closedFolds.Contains(f.Id) : !_openFolds.Contains(f.Id);
        }

        _renderedOutput = text;
        _renderedSessionId = sessionId;
        if (!sameSession || (_vm.AutoScroll && atBottom)) Output.ScrollToEnd();
        else Output.ScrollToVerticalOffset(scroll);
        view.InvalidateLayer(KnownLayer.Background);
    }

    void CaptureFoldState()
    {
        foreach (var f in _outputFolds.AllFoldings)
        {
            if (f.Tag is not string id) continue;
            if (f.IsFolded) { _openFolds.Remove(id); _closedFolds.Add(id); }
            else { _openFolds.Add(id); _closedFolds.Remove(id); }
        }
    }

    static int CommonPrefixLength(string a, string b)
    {
        var n = Math.Min(a.Length, b.Length);
        var i = 0;
        while (i < n && a[i] == b[i]) i++;
        return i;
    }

    /// <summary>Clicking a tool's header or summary line toggles its collapsed output, like Ctrl+O per block.</summary>
    void Output_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pressStartedOnText) return;
        _pressStartedOnText = false;
        // Mouse-down already moved the caret to the clicked line; a drag-selection isn't a toggle.
        if (Output.SelectionLength == 0) ToggleFoldAtCaret();
    }

    bool _pressStartedOnText;

    bool IsWithinTextView(object source)
    {
        for (var d = source as DependencyObject; d != null; d = VisualTreeHelper.GetParent(d))
        {
            if (d == Output.TextArea.TextView) return true;
            if (d is AbstractMargin || d == Output.TextArea) return false;
        }
        return false;
    }

    bool ToggleFoldAtCaret()
    {
        var line = Output.Document.GetLineByOffset(Math.Min(Output.CaretOffset, Output.Document.TextLength));
        var fold = FoldEndingLine(line) ?? (line.NextLine is { } next ? FoldEndingLine(next) : null);
        if (fold == null) return false;
        fold.IsFolded = !fold.IsFolded;
        return true;
    }

    FoldingSection? FoldEndingLine(DocumentLine line) =>
        _outputFolds.GetFoldingsAt(line.EndOffset).FirstOrDefault();

    void SetAllFolds(bool expanded)
    {
        _verbose = expanded;
        _openFolds.Clear();
        _closedFolds.Clear();
        foreach (var f in _outputFolds.AllFoldings) f.IsFolded = !expanded;
        _vm.Activity = expanded ? "Showing all tool output (Ctrl+O to collapse)" : "Tool output collapsed (Ctrl+O to expand)";
    }

    void ExpandAll_Click(object sender, RoutedEventArgs e) => SetAllFolds(true);
    void CollapseAll_Click(object sender, RoutedEventArgs e) => SetAllFolds(false);

    string BuildContext()
    {
        var sb = new StringBuilder();
        if (_vm.HasSharedContext)
            sb.Append("## Summary shared by Claude\n").Append(_vm.SharedContext).Append("\n\n## Recent transcript\n");
        sb.Append(_vm.Digest);
        var s = sb.ToString();
        return s.Length > _settings.ContextMaxChars + 4000 ? s[^(_settings.ContextMaxChars + 4000)..] : s;
    }

    async void SessionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSessionChange || e.AddedItems.Count == 0) return;
        _pendingTerminal = null;
        if (_vm.SelectedSession != _vm.Sessions.FirstOrDefault()) _vm.FollowLatest = false;
        await LoadSelectedSessionAsync();
    }

    async void RefreshContext_Click(object sender, RoutedEventArgs e) => await RefreshContextAsync();
    async void FollowLatest_Click(object sender, RoutedEventArgs e) { if (_vm.FollowLatest) await RefreshContextAsync(); }
    void ClearShared_Click(object sender, RoutedEventArgs e) => _vm.SharedContext = null;

    // ───────────────────────────── model ─────────────────────────────

    async Task CheckModelAsync()
    {
        var provider = _settings.ProviderInfo;
        _vm.UsingChatGptPlan = provider.UsesAccountSignIn;
        if (provider.IsCloud)
        {
            await CheckCloudAsync(provider);
            return;
        }
        try
        {
            var models = await _model.ListModelsAsync();
            var current = _vm.ModelName;
            _vm.Models.Clear();
            foreach (var m in models) _vm.Models.Add(m);
            _vm.ModelName = current;

            bool Installed(string name) => models.Any(m => m == name || m == name + ":latest" || m.Split(':')[0] == name);
            if (models.Count == 0)
            {
                _vm.ModelOk = false;
                _vm.ModelStatus = $"{_settings.ProviderInfo.Name}: no models installed";
                ShowSetupCard($"{_settings.ProviderInfo.Name} is running but has no models. Pull a small, fast instruct model:",
                    $"ollama pull {_settings.Model}");
            }
            else if (!Installed(_settings.Model))
            {
                _vm.ModelOk = false;
                _vm.ModelStatus = $"Model '{_settings.Model}' not installed";
                ShowSetupCard($"'{_settings.Model}' isn't installed. Pull it, or pick one of your installed models in the toolbar:",
                    $"ollama pull {_settings.Model}");
            }
            else
            {
                _vm.ModelOk = true;
                _vm.ModelStatus = $"{_settings.ProviderInfo.Name} ● {_settings.Model}";
                _setupShownFor = null;
                RemoveSetupCards();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or PlanLimitException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _vm.ModelOk = false;
            _vm.ModelStatus = $"{_settings.ProviderInfo.Name} not reachable at {_settings.BaseUrl}";
            ShowSetupCard(
                $"Prompty uses a local model for analysis. Couldn't reach {_settings.ProviderInfo.Name} at {_settings.BaseUrl}. " +
                "Install Ollama and pull a small instruct model (qwen2.5:3b is fast and handles JSON well). Prompty reconnects automatically:",
                $"winget install Ollama.Ollama\nollama pull {_settings.Model}");
        }
    }

    /// <summary>Cloud providers: a key must be present and the API must accept it.</summary>
    async Task CheckCloudAsync(ProviderInfo provider)
    {
        var name = provider.Name;
        if (provider.UsesAccountSignIn)
        {
            var account = ChatGptAuth.Account;
            if (account == null)
            {
                _vm.ModelOk = false;
                _vm.ModelStatus = "☁ ChatGPT plan: not signed in";
                ShowSetupCard("Prompty is set to use your ChatGPT plan but isn't signed in. Open ⚙ Settings and click Continue with ChatGPT.",
                    "", "Sign in needed");
                return;
            }
            if (!account.HasPlanUsage)
            {
                _vm.ModelOk = false;
                _vm.ModelStatus = "☁ ChatGPT plan: plan usage not available";
                ShowSetupCard($"You're signed in as {account.Email}, but this sign-in doesn't allow using your ChatGPT plan in other apps. " +
                              "Pick an API key provider in ⚙ Settings instead.", "", "Plan usage unavailable");
                return;
            }
            if (LocalModelClient.PlanLimitPaused)
            {
                _vm.ModelOk = false;
                _vm.ModelStatus = "☁ ChatGPT plan: usage limit reached";
                ShowSetupCard("You've reached your ChatGPT plan's usage limit, so Prompty paused its model requests. " +
                              "Check your usage below; when it has reset, open ⚙ Settings and click Test & load models to resume.",
                    ChatGptAuth.ManageUsageUrl, "Usage limit reached");
                return;
            }
        }
        else if (CredentialStore.Get(provider) == null)
        {
            _vm.ModelOk = false;
            _vm.ModelStatus = $"☁ {name}: not signed in";
            ShowSetupCard($"Prompty is set to use {name}, but has no API key for it. Open ⚙ Settings to " +
                          (provider.SupportsSignIn ? "sign in, or paste a key." : "paste an API key.") +
                          (provider.KeyUrl != null ? " You can create one here:" : ""),
                provider.KeyUrl ?? "", "Sign in needed");
            return;
        }
        try
        {
            var models = await _model.ListModelsAsync();
            var current = _vm.ModelName;
            _vm.Models.Clear();
            foreach (var m in models) _vm.Models.Add(m);
            _vm.ModelName = current;
            if (string.IsNullOrWhiteSpace(_settings.Model))
            {
                _vm.ModelOk = false;
                _vm.ModelStatus = $"☁ {name}: pick a model";
                ShowSetupCard($"Connected to {name}. Pick a model in the toolbar or in ⚙ Settings.", "", "Pick a model");
                return;
            }
            _vm.ModelOk = true;
            // Some APIs (Azure deployments, OpenRouter variants) accept names their list doesn't show.
            var listed = models.Count == 0 || models.Contains(_settings.Model);
            _vm.ModelStatus = provider.UsesAccountSignIn
                ? $"☁ ChatGPT ({ChatGptAuth.Account?.Email}) ● {_settings.Model}{(listed ? "" : " (not in your plan's list)")}"
                : $"☁ {name} ● {_settings.Model}{(listed ? "" : " (not in the provider's list)")}";
            _setupShownFor = null;
            RemoveSetupCards();
        }
        catch (Exception ex)
        {
            _vm.ModelOk = false;
            _vm.ModelStatus = $"☁ {name}: {(ex is TaskCanceledException ? "no response" : "connection failed")}";
            ShowSetupCard($"Couldn't use {name}: {(ex is TaskCanceledException ? $"no response from {_settings.BaseUrl}." : ex.Message)} " +
                          "Check the key and URL in ⚙ Settings. Prompty retries automatically.", "", "Connection problem");
        }
    }

    void ManageUsage_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(ChatGptAuth.ManageUsageUrl) { UseShellExecute = true });

    string? _setupShownFor;

    void ShowSetupCard(string reason, string commands, string title = "Local model needed")
    {
        if (_setupShownFor == reason) return; // don't resurrect a card the user dismissed
        _setupShownFor = reason;
        RemoveSetupCards();
        _vm.Suggestions.Insert(0, new SuggestionVm
        {
            Kind = SuggestionKind.Info, Badge = "SETUP", Title = title, Reason = reason, Text = commands,
        });
    }

    void RemoveSetupCards()
    {
        foreach (var s in _vm.Suggestions.Where(s => s.Kind == SuggestionKind.Info).ToList()) _vm.Suggestions.Remove(s);
    }

    async void ModelBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ModelBox.SelectedItem is string m && m != _settings.Model) await SetModelAsync(m);
    }

    async void ModelBox_LostFocus(object sender, RoutedEventArgs e)
    {
        var m = ModelBox.Text.Trim();
        if (m.Length > 0 && m != _settings.Model) await SetModelAsync(m);
    }

    async Task SetModelAsync(string model)
    {
        _settings.Model = model;
        _vm.ModelName = model;
        _settings.Save();
        await CheckModelAsync();
    }

    // ───────────────────────────── editor ─────────────────────────────

    void OnEditorTextChanged(object? sender, EventArgs e)
    {
        if (_switchingDraft) return;
        if (sender != null && _draft.GenerateCts == null) _lastUserEdit = DateTime.Now;
        var text = Editor.Text;
        _bridge.CurrentDraft = text;

        _vm.Sections.Clear();
        foreach (var s in PromptDocument.Parse(text)) _vm.Sections.Add(new SectionVm(s));

        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        _vm.Counts = $"{words} words · ~{(text.Length + 3) / 4} tokens";
        _vm.FileTitle = (_draft.FilePath != null ? Path.GetFileName(_draft.FilePath) : "Untitled") + (sender != null ? " •" : "");

        _autosaveTimer.Stop(); _autosaveTimer.Start();
        if (_vm.AutoAnalyze) { _analyzeTimer.Stop(); _analyzeTimer.Start(); }
    }

    void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (TerminalLayer.IsKeyboardFocusWithin) return; // every key goes to Claude Code
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        switch (e.Key)
        {
            case Key.F5: _ = AnalyzeAsync(auto: false); break;
            case Key.Enter when ctrl: _ = SendAsync(); break;
            case Key.Space when ctrl: _ = ContinueAsync(); break;
            case Key.R when ctrl: _ = RewriteAsync(_vm.AskText); break;
            case Key.S when ctrl && shift: SaveAs(); break;
            case Key.S when ctrl: Save(); break;
            case Key.O when ctrl && Output.IsKeyboardFocusWithin: SetAllFolds(!_verbose); break; // Claude Code's Ctrl+O
            case Key.Enter when !ctrl && Output.IsKeyboardFocusWithin:
                if (!ToggleFoldAtCaret()) return;
                break;
            case Key.O when ctrl: Open(); break;
            case Key.N when ctrl: ShowTemplateMenu(); break;
            default: return;
        }
        e.Handled = true;
    }

    void SectionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SectionList.SelectedItem is not SectionVm s) return;
        var offset = Math.Min(s.Section.BodyStart, Editor.Document.TextLength);
        Editor.CaretOffset = offset;
        Editor.ScrollToLine(Editor.Document.GetLineByOffset(offset).LineNumber);
        Editor.Focus();
        SectionList.SelectedItem = null;
    }

    // ───────────────────────────── analysis & generation ─────────────────────────────

    async Task AnalyzeAsync(bool auto)
    {
        var draft = Editor.Text;
        if (auto && (draft == _draft.LastAnalyzed || draft.Trim().Length < 15)) return;
        if (auto && !_vm.ModelOk) return;
        _draft.LastAnalyzed = draft;

        _analyzeCts?.Cancel();
        var cts = _analyzeCts = new CancellationTokenSource();
        _vm.BusyCount++;
        _vm.Activity = "Analyzing draft…";
        var sw = Stopwatch.StartNew();
        try
        {
            var state = _draft;
            var results = await _assistant.AnalyzeAsync(BuildContext(), draft, cts.Token);
            if (cts.IsCancellationRequested) return;
            if (state != _draft) { state.LastAnalyzed = ""; return; } // switched sessions meanwhile

            // Replace stale analysis cards the user hasn't touched.
            foreach (var old in _vm.Suggestions.Where(s => s.FromAutoAnalysis && !s.IsStreaming).ToList())
                _vm.Suggestions.Remove(old);

            foreach (var r in results)
            {
                _vm.Suggestions.Add(new SuggestionVm
                {
                    Kind = SuggestionKind.Section,
                    Badge = $"{r.Action.ToUpperInvariant()} · {r.Section}",
                    Title = r.Title,
                    Reason = r.Reason,
                    Text = r.Text,
                    SectionTitle = r.Section,
                    IsAddition = r.Action == "add",
                    FromAutoAnalysis = true,
                });
            }
            _vm.Activity = results.Count == 0
                ? $"No suggestions — draft looks good ({sw.Elapsed.TotalSeconds:0.0}s)"
                : $"{results.Count} suggestion(s) in {sw.Elapsed.TotalSeconds:0.0}s";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _vm.Activity = "Analysis failed: " + ex.Message;
            if (!auto || ex is HttpRequestException or PlanLimitException) await CheckModelAsync();
        }
        finally
        {
            _vm.BusyCount--;
        }
    }

    /// <summary>Creates a card and streams model output into it.</summary>
    async Task StreamIntoCardAsync(SuggestionVm card, Func<CancellationToken, IAsyncEnumerable<string>> run)
    {
        card.Cts = new CancellationTokenSource();
        card.IsStreaming = true;
        _vm.Suggestions.Insert(FirstNonInfoIndex(), card);
        _vm.BusyCount++;
        try
        {
            var sb = new StringBuilder();
            await foreach (var chunk in run(card.Cts.Token))
            {
                sb.Append(chunk);
                card.Text = sb.ToString().TrimStart();
            }
            card.Text = CleanGenerated(sb.ToString());
            if (card.Text.Length == 0) card.Error = "The model returned nothing.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            card.Error = ex.Message;
            if (ex is HttpRequestException or PlanLimitException) _ = CheckModelAsync();
        }
        finally
        {
            card.IsStreaming = false;
            _vm.BusyCount--;
        }
    }

    int FirstNonInfoIndex() => _vm.Suggestions.TakeWhile(s => s.Kind == SuggestionKind.Info).Count();

    /// <summary>Small models often wrap output in code fences or quotes; strip that.</summary>
    static string CleanGenerated(string s)
    {
        s = LocalModelClient.StripThinking(s).Trim();
        if (s.StartsWith("```"))
        {
            var firstNl = s.IndexOf('\n');
            s = firstNl > 0 ? s[(firstNl + 1)..] : "";
            if (s.TrimEnd().EndsWith("```")) s = s.TrimEnd()[..^3];
        }
        if (s.Length > 1 && s[0] == '"' && s[^1] == '"') s = s[1..^1];
        return s.Trim();
    }

    Task SectionAsync(PromptSection section, string? instruction)
    {
        var card = new SuggestionVm
        {
            Kind = SuggestionKind.Section,
            Badge = $"{(section.IsEmpty ? "FILL" : "REWRITE")} · {section.Title}",
            Title = section.IsEmpty ? $"Autofill “{section.Title}”" : $"Rewrite “{section.Title}”",
            Reason = instruction ?? "",
            SectionTitle = section.Title,
        };
        var ctx = BuildContext();
        var draft = Editor.Text;
        return StreamIntoCardAsync(card, ct => _assistant.StreamSectionAsync(ctx, draft, section, instruction, ct));
    }

    async void SectionAction_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SectionVm s) await SectionAsync(s.Section, NullIfBlank(_vm.AskText));
    }

    async void FillEmpty_Click(object sender, RoutedEventArgs e)
    {
        var empty = PromptDocument.Parse(Editor.Text).Where(s => s.IsEmpty).ToList();
        if (empty.Count == 0) { _vm.Activity = "No empty sections to fill"; return; }
        foreach (var s in empty) await SectionAsync(s, null); // sequential: local models serve one request at a time
    }

    // ───────────────────────────── prompt generator ─────────────────────────────

    void GeneratorInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            _ = GenerateAsync();
        }
    }

    void Generate_Click(object sender, RoutedEventArgs e) => _ = GenerateAsync();

    /// <summary>
    /// Expands the generator box's request into a complete prompt, streamed into the editor with the larger
    /// generator model. The whole replacement is one undo step; pressing the button again stops it.
    /// </summary>
    async Task GenerateAsync()
    {
        var state = _draft;
        if (state.GenerateCts != null) { state.GenerateCts.Cancel(); return; }
        var request = GeneratorInput.Text.Trim();
        if (request.Length == 0)
        {
            _vm.Activity = "Type what you want in the GENERATE box first";
            GeneratorInput.Focus();
            return;
        }

        var ctx = BuildContext();
        var dir = _projectDir;
        // Pass the current draft along unless it's just an untouched template.
        var draft = Editor.Text;
        var sections = PromptDocument.Parse(draft);
        var draftHasContent = sections.Count > 0 ? sections.Any(sec => !sec.IsEmpty) : !PromptDocument.LooksEmpty(draft);
        var existing = draftHasContent && !Templates.All.Any(t => t.Body.Trim() == draft.Trim()) ? draft : "";

        using var cts = state.GenerateCts = new CancellationTokenSource();
        UpdateGenerateUi();
        _vm.BusyCount++;
        _vm.Activity = $"Generating prompt with {_settings.GeneratorModel}…";

        var doc = state.Doc; // keeps writing into this session's draft even if you switch away
        var sb = new StringBuilder();
        var wrote = false;
        doc.UndoStack.StartUndoGroup();
        try
        {
            var project = await Task.Run(() => ProjectContext.Build(dir));
            await foreach (var chunk in _assistant.StreamGenerateAsync(ctx, project, request, existing,
                               _settings.GeneratorModel, _settings.GeneratorContextTokens, cts.Token))
            {
                sb.Append(chunk);
                if (!wrote)
                {
                    var start = sb.ToString().TrimStart();
                    if (start.Length == 0) continue;
                    doc.Replace(0, doc.TextLength, start); // first real text replaces the draft
                    wrote = true;
                }
                else doc.Insert(doc.TextLength, chunk);
                if (state == _draft) Editor.ScrollToEnd();
            }

            var final = CleanGenerated(sb.ToString());
            if (final.Length == 0) { _vm.Activity = "The generator returned nothing"; return; }
            if (doc.Text != final) doc.Replace(0, doc.TextLength, final);
            if (state == _draft)
            {
                Editor.ScrollToHome();
                Editor.CaretOffset = 0;
            }
            _vm.Activity = "Prompt generated (Ctrl+Z restores your previous draft)";
        }
        catch (OperationCanceledException)
        {
            _vm.Activity = wrote ? "Generation stopped (Ctrl+Z restores your previous draft)" : "Generation stopped";
        }
        catch (Exception ex)
        {
            _vm.Activity = "Generation failed: " + ex.Message;
            if (ex is HttpRequestException or PlanLimitException) _ = CheckModelAsync();
        }
        finally
        {
            doc.UndoStack.EndUndoGroup();
            _vm.BusyCount--;
            state.GenerateCts = null;
            UpdateGenerateUi();
        }
    }

    void UpdateGenerateUi()
    {
        var busy = _draft.GenerateCts != null;
        Editor.IsReadOnly = busy;
        GenerateButton.Content = busy ? "■" : "➜";
        GenerateButton.ToolTip = busy ? "Stop generating"
            : "Generate a complete prompt from this request into the editor below (Enter)";
    }

    // ───────────────────────────── per-session drafts ─────────────────────────────

    /// <summary>Shows the draft that belongs to a session, creating or loading it on first use.</summary>
    void SwitchDraft(string key)
    {
        if (_draft.Key == key) return;
        _analyzeCts?.Cancel();
        _analyzeTimer.Stop();
        _draft.LastAnalyzed = "";
        _draft.Suggestions = _vm.Suggestions.Where(x => x.Kind != SuggestionKind.Info).ToList();

        _draft = GetDraft(key);
        _switchingDraft = true;
        try
        {
            Editor.Document = _draft.Doc;
            GeneratorInput.Text = _draft.GeneratorText;
            foreach (var x in _vm.Suggestions.Where(x => x.Kind != SuggestionKind.Info).ToList()) _vm.Suggestions.Remove(x);
            foreach (var x in _draft.Suggestions) _vm.Suggestions.Add(x);
        }
        finally { _switchingDraft = false; }

        UpdateGenerateUi();
        OnEditorTextChanged(null, EventArgs.Empty);
        _autosaveTimer.Stop();
    }

    DraftState GetDraft(string key)
    {
        if (_drafts.TryGetValue(key, out var existing)) return existing;
        string text, request = "";
        var migrated = false;
        try
        {
            if (File.Exists(DraftState.PathFor(key))) text = File.ReadAllText(DraftState.PathFor(key));
            else if (_legacyDraft != null) { text = _legacyDraft; _legacyDraft = null; migrated = true; }
            else text = Templates.All[0].Body;
            if (File.Exists(DraftState.RequestPathFor(key))) request = File.ReadAllText(DraftState.RequestPathFor(key));
        }
        catch (IOException) { text = Templates.All[0].Body; }

        var doc = new TextDocument(text);
        doc.UndoStack.ClearAll();
        var state = new DraftState { Key = key, Doc = doc, GeneratorText = request, Dirty = migrated };
        state.LoadImages();
        // Edits can land while the draft isn't shown (a generation still streaming into it).
        doc.TextChanged += (_, _) =>
        {
            if (_switchingDraft) return;
            state.Dirty = true;
            _autosaveTimer.Stop(); _autosaveTimer.Start();
        };
        _drafts[key] = state;
        return state;
    }

    async Task RewriteAsync(string? instruction)
    {
        instruction = NullIfBlank(instruction);
        var doc = Editor.Document;
        int start, length;
        if (Editor.SelectionLength > 0)
        {
            start = Editor.SelectionStart; length = Editor.SelectionLength;
        }
        else if (PromptDocument.At(Editor.Text, Editor.CaretOffset) is { } section)
        {
            await SectionAsync(section, instruction);
            return;
        }
        else
        {
            start = 0; length = doc.TextLength;
        }
        if (length == 0) { _vm.Activity = "Nothing to rewrite"; return; }

        var selection = doc.GetText(start, length);
        var card = new SuggestionVm
        {
            Kind = SuggestionKind.Selection,
            Badge = length == doc.TextLength ? "REWRITE · whole prompt" : "REWRITE · selection",
            Title = instruction ?? "Clearer, more specific wording",
            Start = doc.CreateAnchor(start),
            End = doc.CreateAnchor(start + length),
        };
        var ctx = BuildContext();
        var draft = Editor.Text;
        await StreamIntoCardAsync(card, ct => _assistant.StreamRewriteAsync(ctx, draft, selection, instruction, ct));
    }

    async Task ContinueAsync()
    {
        var doc = Editor.Document;
        var caret = Editor.CaretOffset;
        var before = doc.GetText(Math.Max(0, caret - 6000), Math.Min(caret, 6000));
        var after = doc.GetText(caret, Math.Min(1500, doc.TextLength - caret));
        var card = new SuggestionVm
        {
            Kind = SuggestionKind.Insert,
            Badge = $"CONTINUE · line {doc.GetLineByOffset(caret).LineNumber}",
            Title = "Continue at cursor",
            Start = doc.CreateAnchor(caret),
        };
        var ctx = BuildContext();
        await StreamIntoCardAsync(card, ct => _assistant.StreamContinueAsync(ctx, before, after, ct));
    }

    async void Placeholders_Click(object sender, RoutedEventArgs e)
    {
        var names = PromptDocument.Placeholders(Editor.Text);
        if (names.Count == 0) { _vm.Activity = "No {{placeholders}} in the draft"; return; }
        _vm.BusyCount++;
        _vm.Activity = "Filling placeholders…";
        var state = _draft;
        try
        {
            var values = await _assistant.FillPlaceholdersAsync(BuildContext(), Editor.Text, names, CancellationToken.None);
            if (state != _draft) return; // switched sessions meanwhile
            var lines = names.Select(n => $"{n} = {(values.TryGetValue(n, out var v) ? v.ReplaceLineEndings(" ") : "")}");
            _vm.Suggestions.Insert(FirstNonInfoIndex(), new SuggestionVm
            {
                Kind = SuggestionKind.Placeholders,
                Badge = $"PLACEHOLDERS · {names.Count}",
                Title = "Fill {{placeholders}}",
                Reason = "Edit values as needed; blank values are left untouched.",
                Text = string.Join("\n", lines),
            });
            _vm.Activity = "";
        }
        catch (Exception ex) { _vm.Activity = "Placeholder fill failed: " + ex.Message; }
        finally { _vm.BusyCount--; }
    }

    // ───────────────────────────── applying suggestions ─────────────────────────────

    void Apply(SuggestionVm s)
    {
        var doc = Editor.Document;
        var text = s.Text.Trim();
        int changeStart, changeLength;

        doc.BeginUpdate();
        try
        {
            switch (s.Kind)
            {
                case SuggestionKind.Section:
                    (changeStart, changeLength) = ApplySection(s.SectionTitle, text);
                    break;

                case SuggestionKind.Selection when s.Start is { IsDeleted: false } a && s.End is { IsDeleted: false } b:
                    changeStart = a.Offset;
                    doc.Replace(changeStart, b.Offset - changeStart, text);
                    changeLength = text.Length;
                    break;

                case SuggestionKind.Insert when s.Start is { IsDeleted: false } a:
                    changeStart = a.Offset;
                    var prev = changeStart > 0 ? doc.GetCharAt(changeStart - 1) : '\n';
                    var insert = char.IsWhiteSpace(prev) ? text : " " + text;
                    doc.Insert(changeStart, insert);
                    changeLength = insert.Length;
                    break;

                case SuggestionKind.Placeholders:
                    var values = s.Text.Split('\n')
                        .Select(l => l.Split(" = ", 2))
                        .Where(p => p.Length == 2)
                        .ToDictionary(p => p[0].Trim(), p => p[1].Trim());
                    var filled = PromptDocument.FillPlaceholders(doc.Text, values);
                    doc.Replace(0, doc.TextLength, filled);
                    (changeStart, changeLength) = (0, 0);
                    break;

                case SuggestionKind.ReplaceAll:
                    doc.Replace(0, doc.TextLength, text + "\n");
                    (changeStart, changeLength) = (0, 0);
                    break;

                default:
                    _vm.Activity = "The text this suggestion targeted was deleted";
                    return;
            }
        }
        finally
        {
            doc.EndUpdate();
        }

        _vm.Suggestions.Remove(s);
        _draft.LastAnalyzed = ""; // allow re-analysis of the improved draft
        if (changeLength > 0 && changeStart >= 0 && changeStart + changeLength <= doc.TextLength)
        {
            Editor.Select(changeStart, changeLength);
            Editor.ScrollToLine(doc.GetLineByOffset(changeStart).LineNumber);
        }
        Editor.Focus();
    }

    (int Start, int Length) ApplySection(string title, string body)
    {
        var doc = Editor.Document;
        var sections = PromptDocument.Parse(doc.Text);

        if (sections.Count == 0 && title.Equals("Prompt", StringComparison.OrdinalIgnoreCase))
        {
            doc.Replace(0, doc.TextLength, body + "\n");
            return (0, body.Length);
        }

        var target = PromptDocument.Find(doc.Text, title);
        if (target != null)
        {
            var formatted = PromptDocument.FormatBody(target, body, target.BodyEnd >= doc.TextLength);
            doc.Replace(target.BodyStart, target.BodyEnd - target.BodyStart, formatted);
            return (target.BodyStart, formatted.Length);
        }

        // New section: match the document's style (XML tags vs markdown headings).
        var useXml = sections.Count > 0 && sections.Count(x => x.IsXml) * 2 > sections.Count;
        var tag = string.Join("_", title.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var block = useXml ? $"<{tag}>\n{body}\n</{tag}>\n" : $"## {title}\n\n{body}\n";
        var prefix = doc.Text.EndsWith("\n\n") || doc.TextLength == 0 ? "" : doc.Text.EndsWith('\n') ? "\n" : "\n\n";
        var at = doc.TextLength;
        doc.Insert(at, prefix + block);
        return (at + prefix.Length, block.Length);
    }

    void Apply_Click(object sender, RoutedEventArgs e) { if (Card(sender) is { } s) Apply(s); }
    void Stop_Click(object sender, RoutedEventArgs e) => Card(sender)?.Cts?.Cancel();
    void Copy_Click(object sender, RoutedEventArgs e) { if (Card(sender) is { } s) Clipboard.SetText(s.Text); }

    void Dismiss_Click(object sender, RoutedEventArgs e)
    {
        if (Card(sender) is not { } s) return;
        s.Cts?.Cancel();
        _vm.Suggestions.Remove(s);
    }

    /// <summary>Hovering a card highlights the text it would change.</summary>
    void Card_MouseEnter(object sender, MouseEventArgs e)
    {
        if (Card(sender) is not { } s || Editor.IsKeyboardFocusWithin) return;
        var doc = Editor.Document;
        if (s.Kind == SuggestionKind.Section && PromptDocument.Find(doc.Text, s.SectionTitle) is { } sec)
            Editor.ScrollToLine(doc.GetLineByOffset(Math.Min(sec.HeadingStart, doc.TextLength)).LineNumber);
        else if (s.Start is { IsDeleted: false } a)
            Editor.ScrollToLine(doc.GetLineByOffset(a.Offset).LineNumber);
    }

    void ClearSuggestions_Click(object sender, RoutedEventArgs e)
    {
        foreach (var s in _vm.Suggestions.Where(s => s.Kind != SuggestionKind.Info).ToList())
        {
            s.Cts?.Cancel();
            _vm.Suggestions.Remove(s);
        }
    }

    static SuggestionVm? Card(object sender) => (sender as FrameworkElement)?.DataContext as SuggestionVm;

    // ───────────────────────────── Claude bridge ─────────────────────────────

    bool _sending;

    async Task SendAsync()
    {
        var text = Editor.Text.Trim();
        if (text.Length == 0) { _vm.Activity = "Nothing to send"; return; }
        if (_sending) return;
        _sending = true;
        SendButton.IsEnabled = false;
        try
        {
            SaveHistory(ExpandImageTokens(text));

            // 1. Claude is blocked in wait_for_prompt: hand it over via MCP (typing too would deliver it twice).
            if (_bridge.WaitingCount > 0)
            {
                _bridge.Submit(ExpandImageTokens(text)); // MCP carries text only: images become file paths Claude can Read
                _vm.Activity = "Delivered to Claude via wait_for_prompt ✓";
                ClearAfterSend();
                return;
            }

            // 2. Type it into the selected running Claude Code session.
            var target = _vm.SelectedSession;
            if (target is { IsLive: true, Pid: int pid })
            {
                // Re-check right before typing: the PID must still be that exact Claude Code process.
                if (!ClaudeSessions.IsSameProcess(pid, target.ProcStart))
                {
                    _vm.Activity = $"“{target.Title}” is no longer running — pick another session";
                    await RefreshContextAsync();
                    return;
                }
                var parts = PromptParts(text);
                if (parts.Any(p => p.ImagePath != null))
                {
                    _vm.Activity = "Sending prompt and images…";
                    var saved = SnapshotClipboard();
                    try
                    {
                        // Each image goes on the clipboard and is pasted with Alt+V, so Claude Code attaches it
                        // as an [Image #N] chip at exactly that point in the text.
                        await Task.Run(() => ConsoleInjector.SendPrompt(pid, parts, path => Dispatcher.Invoke(() => PutImageOnClipboard(path))));
                    }
                    finally { RestoreClipboard(saved); }
                }
                else await Task.Run(() => ConsoleInjector.SendPrompt(pid, text));
                _bridge.Submit(ExpandImageTokens(text)); // keeps /mcp__prompty__send and get_draft consistent
                _vm.Activity = target.InPrompty ? $"Sent to “{target.Title}” ✓" : $"Sent to “{target.Title}” (pid {pid}) ✓";
                if (!(target.InPrompty && CenterTabs.SelectedItem == TerminalTab)) CenterTabs.SelectedItem = OutputTab;
                ClearAfterSend();
                return;
            }

            // 3. No live target: stage for /mcp__prompty__send and copy.
            _bridge.Submit(ExpandImageTokens(text));
            try { Clipboard.SetText(ExpandImageTokens(text)); } catch { /* clipboard busy */ }
            _vm.Activity = "No running session selected — staged for /mcp__prompty__send and copied to clipboard";
        }
        catch (Exception ex)
        {
            try { Clipboard.SetText(text); } catch { }
            _vm.Activity = $"Send failed ({ex.Message}) — prompt copied to clipboard";
        }
        finally
        {
            _sending = false;
            SendButton.IsEnabled = true;
            UpdateWaitingBanner();
        }
    }

    /// <summary>Like a chat box: clear after sending (Ctrl+Z restores; every send is kept in history).</summary>
    void ClearAfterSend()
    {
        Editor.Document.Replace(0, Editor.Document.TextLength, "");
        _draft.LastAnalyzed = "";
        foreach (var s in _vm.Suggestions.Where(s => s.Kind != SuggestionKind.Info).ToList())
        {
            s.Cts?.Cancel();
            _vm.Suggestions.Remove(s);
        }
        Editor.Focus();
    }

    async void Send_Click(object sender, RoutedEventArgs e) => await SendAsync();

    void UpdateWaitingBanner()
    {
        var waiting = _bridge.WaitingCount > 0;
        if (waiting && !_vm.ClaudeWaiting)
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }
        _vm.ClaudeWaiting = waiting;
        _vm.WaitingText = _bridge.PendingRequest ?? "Write your next instruction, then press Send (Ctrl+Enter).";
    }

    void OnDraftSeeded(string text)
    {
        var secs = PromptDocument.Parse(Editor.Text);
        var blank = Editor.Text.Trim().Length == 0 || (secs.Count > 0 && secs.All(s => s.IsEmpty));
        if (blank)
        {
            Editor.Document.Replace(0, Editor.Document.TextLength, text.Trim() + "\n");
            _vm.Activity = "Claude proposed a draft";
            return;
        }
        _vm.Suggestions.Insert(FirstNonInfoIndex(), new SuggestionVm
        {
            Kind = SuggestionKind.ReplaceAll,
            Badge = "FROM CLAUDE",
            Title = "Claude proposed a draft",
            Reason = "Apply replaces the editor contents (Ctrl+Z to undo).",
            Text = text.Trim(),
        });
    }

    // ───────────────────────────── toolbar ─────────────────────────────

    async void Analyze_Click(object sender, RoutedEventArgs e) => await AnalyzeAsync(auto: false);
    async void RewriteSelection_Click(object sender, RoutedEventArgs e) => await RewriteAsync(_vm.AskText);
    async void Continue_Click(object sender, RoutedEventArgs e) => await ContinueAsync();
    async void Ask_Click(object sender, RoutedEventArgs e) => await RewriteAsync(_vm.AskText);

    async void AskBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await RewriteAsync(_vm.AskText);
    }

    void AutoAnalyze_Click(object sender, RoutedEventArgs e)
    {
        _settings.AutoAnalyze = _vm.AutoAnalyze;
        _settings.Save();
        if (_vm.AutoAnalyze) _analyzeTimer.Start();
    }

    void New_Click(object sender, RoutedEventArgs e) => ShowTemplateMenu();

    void ShowTemplateMenu()
    {
        var menu = new ContextMenu { PlacementTarget = NewButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (name, body) in Templates.All)
        {
            var item = new MenuItem { Header = name };
            item.Click += (_, _) =>
            {
                Editor.Document.Replace(0, Editor.Document.TextLength, body);
                _draft.FilePath = null;
                _draft.LastAnalyzed = "";
                OnEditorTextChanged(null, EventArgs.Empty);
                Editor.CaretOffset = PromptDocument.Parse(body).FirstOrDefault()?.BodyStart ?? 0;
                Editor.Focus();
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    void Open_Click(object sender, RoutedEventArgs e) => Open();
    void Save_Click(object sender, RoutedEventArgs e) => Save();

    void Open()
    {
        var dlg = new OpenFileDialog { Filter = "Prompts (*.md;*.txt;*.prompt)|*.md;*.txt;*.prompt|All files|*.*" };
        if (dlg.ShowDialog(this) != true) return;
        Editor.Document.Replace(0, Editor.Document.TextLength, File.ReadAllText(dlg.FileName));
        _draft.FilePath = dlg.FileName;
        OnEditorTextChanged(null, EventArgs.Empty);
    }

    void Save()
    {
        if (_draft.FilePath == null) { SaveAs(); return; }
        File.WriteAllText(_draft.FilePath, Editor.Text);
        OnEditorTextChanged(null, EventArgs.Empty);
        _analyzeTimer.Stop();
    }

    void SaveAs()
    {
        var dlg = new SaveFileDialog { Filter = "Markdown (*.md)|*.md|Text (*.txt)|*.txt", FileName = "prompt.md" };
        if (dlg.ShowDialog(this) != true) return;
        _draft.FilePath = dlg.FileName;
        Save();
    }

    void SaveDraft()
    {
        foreach (var d in _drafts.Values.Where(d => d.Dirty)) d.Save();
    }

    // ───────────────────────────── images in the prompt ─────────────────────────────

    void EditorImagePaste_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        var paste = (e.Key == Key.V && mods == ModifierKeys.Control)
                    || (e.Key == Key.Insert && mods == ModifierKeys.Shift)
                    || (e.SystemKey == Key.V && mods == ModifierKeys.Alt); // Claude Code's image-paste key on Windows
        if (!paste || Editor.IsReadOnly) return;
        IDataObject? data;
        try { data = Clipboard.GetDataObject(); } catch { return; }
        if (data == null || !PromptImages.HasImage(data)) return; // plain text: let the editor paste it
        e.Handled = true;
        InsertImages(PromptImages.SaveFrom(data), Editor.CaretOffset);
    }

    void EditorImage_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (!PromptImages.HasImage(e.Data)) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    void EditorImage_PreviewDrop(object sender, DragEventArgs e)
    {
        if (!PromptImages.HasImage(e.Data) || Editor.IsReadOnly) return;
        e.Handled = true;
        var pos = Editor.GetPositionFromPoint(e.GetPosition(Editor));
        var offset = pos is { } p ? Editor.Document.GetOffset(p.Location) : Editor.CaretOffset;
        InsertImages(PromptImages.SaveFrom(e.Data), offset);
        Editor.Focus();
    }

    void InsertImage_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Insert image",
            Filter = "Images (*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp",
            Multiselect = true,
        };
        if (dlg.ShowDialog(this) != true) return;
        var data = new DataObject(DataFormats.FileDrop, dlg.FileNames);
        InsertImages(PromptImages.SaveFrom(data), Editor.CaretOffset);
        Editor.Focus();
    }

    /// <summary>Inserts "[Image #N]" tokens at <paramref name="offset"/> (replacing a selection there), one per image.</summary>
    void InsertImages(List<string> files, int offset)
    {
        if (files.Count == 0) { _vm.Activity = "Nothing to insert: the clipboard or drop has no image"; return; }
        var doc = Editor.Document;
        if (Editor.SelectionLength > 0 && Editor.SelectionStart <= offset && offset <= Editor.SelectionStart + Editor.SelectionLength)
        {
            offset = Editor.SelectionStart;
            doc.Remove(Editor.SelectionStart, Editor.SelectionLength);
        }
        var tokens = string.Join(" ", files.Select(f => PromptImages.Token(_draft.AddImage(f))));
        // Keep tokens separated from neighbouring words.
        if (offset > 0 && !char.IsWhiteSpace(doc.GetCharAt(offset - 1))) tokens = " " + tokens;
        if (offset < doc.TextLength && !char.IsWhiteSpace(doc.GetCharAt(offset))) tokens += " ";
        doc.Insert(offset, tokens);
        Editor.CaretOffset = offset + tokens.Length;
        _vm.Activity = files.Count == 1 ? "Image added; it's sent to Claude as an attachment at this spot"
                                        : $"{files.Count} images added; they're sent to Claude as attachments at this spot";
    }

    /// <summary>Splits the prompt at its image tokens into text and image parts, in order.</summary>
    List<PromptPart> PromptParts(string text)
    {
        var parts = new List<PromptPart>();
        var at = 0;
        foreach (System.Text.RegularExpressions.Match m in PromptImages.TokenRegex().Matches(text))
        {
            var path = _draft.ImagePath(int.Parse(m.Groups[1].Value));
            if (path == null || !File.Exists(path)) continue; // unknown/missing image: leave the token as text
            parts.Add(PromptPart.FromText(text[at..m.Index]));
            parts.Add(PromptPart.FromImage(path));
            at = m.Index + m.Length;
        }
        parts.Add(PromptPart.FromText(text[at..]));
        return parts;
    }

    /// <summary>For text-only routes (MCP, clipboard, history): name each image's file so Claude can open it with Read.</summary>
    string ExpandImageTokens(string text) =>
        PromptImages.TokenRegex().Replace(text, m =>
            _draft.ImagePath(int.Parse(m.Groups[1].Value)) is { } path ? $"[Image #{m.Groups[1].Value}: {path}]" : m.Value);

    static void PutImageOnClipboard(string path)
    {
        if (PromptImages.Load(path, 0) is { } img) Clipboard.SetImage(img);
    }

    static DataObject? SnapshotClipboard()
    {
        try
        {
            if (Clipboard.GetDataObject() is not { } current) return null;
            var copy = new DataObject();
            foreach (var f in current.GetFormats(false))
                try { if (current.GetData(f) is { } d) copy.SetData(f, d); } catch { /* some formats can't be copied */ }
            return copy.GetFormats().Length > 0 ? copy : null;
        }
        catch { return null; }
    }

    static void RestoreClipboard(DataObject? saved)
    {
        try { if (saved != null) Clipboard.SetDataObject(saved, true); else Clipboard.Clear(); } catch { /* clipboard busy */ }
    }

    static void SaveHistory(string text)
    {
        try
        {
            var dir = Path.Combine(AppSettings.Dir, "history");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}.md"), text);
        }
        catch (IOException) { }
    }

    // ───────────────────────────── updates ─────────────────────────────

    async Task CheckForUpdatesOnLaunchAsync()
    {
        if (UpdateService.JustUpdated) _vm.Activity = $"Updated to Prompty {UpdateService.CurrentVersionText}";
        if (!_settings.CheckForUpdatesOnLaunch) return;
        await Task.Delay(TimeSpan.FromSeconds(3)); // let the window settle first
        try
        {
            var update = await UpdateService.CheckAsync();
            if (update == null || !UpdateWindow.ShouldPrompt(update, _settings)) return;
            if (OwnedWindows.Count > 0) return; // don't stack on top of an open dialog
            new UpdateWindow(update, _settings) { Owner = this }.ShowDialog();
        }
        catch (Exception ex)
        {
            // Offline, rate-limited or anything else: never let the update check disturb startup. Retried next launch.
            Debug.WriteLine($"Update check failed: {ex}");
        }
    }

    void ClaudeCodeSettings_Click(object sender, RoutedEventArgs e) =>
        new ClaudeCodeWindow(_settings, _vm.SelectedSession?.Cwd ?? _projectDir) { Owner = this }.Show();

    async void Settings_Click(object sender, RoutedEventArgs e)
    {
        var oldPort = _settings.McpPort;
        var win = new SettingsWindow(_settings) { Owner = this };
        if (win.ShowDialog() != true) return;

        _settings.Save();
        _vm.ModelName = _settings.Model;
        _analyzeTimer.Interval = TimeSpan.FromMilliseconds(_settings.AutoAnalyzeDelayMs);
        if (_settings.McpPort != oldPort)
            _vm.McpStatus = "MCP port changed — restart Prompty to apply";
        await CheckModelAsync();
        await LoadSelectedSessionAsync();
    }

    static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
