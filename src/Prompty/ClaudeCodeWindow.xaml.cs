using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Prompty.Services;

namespace Prompty;

/// <summary>
/// Claude Code's own settings, changed the ways Claude Code documents: ~/.claude/settings.json for general settings
/// and skill overrides, and the claude plugin / claude mcp commands for plugins, marketplaces and MCP servers.
/// </summary>
public partial class ClaudeCodeWindow : Window
{
    readonly AppSettings _settings;
    readonly string? _projectDir;

    public ClaudeCodeWindow(AppSettings settings, string? projectDir)
    {
        InitializeComponent();
        _settings = settings;
        _projectDir = projectDir != null && Directory.Exists(projectDir) ? projectDir : null;
        Title = _projectDir == null ? "Claude Code settings" : $"Claude Code settings · {Path.GetFileName(_projectDir.TrimEnd('\\', '/'))}";

        ModelBox.ItemsSource = new[] { "", "fable", "opus", "sonnet", "haiku" };
        PermissionModeBox.ItemsSource = PermissionModes;
        ThinkingBox.ItemsSource = ThinkingChoices;
        ThemeBox.ItemsSource = new[] { "auto", "dark", "light", "dark-daltonized", "light-daltonized", "dark-ansi", "light-ansi" };
        McpTransport.ItemsSource = new[] { "stdio", "http", "sse" };
        McpTransport.SelectedIndex = 0;
        McpScope.ItemsSource = _projectDir == null
            ? [new Choice("user", "All your projects (user)")]
            : new[]
            {
                new Choice("user", "All your projects (user)"),
                new Choice("local", "This project, just you (local)"),
                new Choice("project", "This project, shared in .mcp.json (project)"),
            };
        McpScope.SelectedIndex = 0;

        Loaded += async (_, _) =>
        {
            LoadGeneral();
            LoadSkills([]);
            LoadMcp();
            await LoadPluginsAsync();
        };
    }

    sealed record Choice(string? Value, string Label);

    static readonly Choice[] PermissionModes =
    [
        new(null, "Claude Code's default"),
        new("default", "Ask before edits and commands"),
        new("acceptEdits", "Accept file edits"),
        new("plan", "Plan mode (read only)"),
        new("auto", "Auto (safe actions approved for you)"),
        new("dontAsk", "Don't ask (deny what isn't allowed)"),
        new("bypassPermissions", "Bypass all permission checks"),
    ];

    static readonly Choice[] ThinkingChoices = [new(null, "Model's default"), new("true", "On"), new("false", "Off")];

    void SetStatus(string text, bool error = false)
    {
        StatusText.Text = text;
        StatusText.Foreground = (System.Windows.Media.Brush)FindResource(error ? "Bad" : "MutedText");
    }

    // ───────────────────────────── General ─────────────────────────────

    /// <summary>What each field showed when loaded: Save writes only the fields you changed.</summary>
    readonly Dictionary<string, string> _loaded = [];
    List<EffortRowVm> _effort = [];

    static readonly string[] CurrentModels = ["claude-fable-5-2", "claude-opus-5-6", "claude-sonnet-5-6", "claude-haiku-5-5"];

    void LoadGeneral()
    {
        JsonObject s;
        try { s = ClaudeCodeConfig.LoadUserSettings(); }
        catch (Exception ex)
        {
            SetStatus($"Couldn't read {ClaudeCodeConfig.UserSettingsPath}: {ex.Message}", true);
            return;
        }
        var perms = s["permissions"] as JsonObject;
        ModelBox.Text = Str(s["model"]) ?? "";
        PermissionModeBox.SelectedItem = PermissionModes.FirstOrDefault(m => m.Value == Str(perms?["defaultMode"]))
                                         ?? PermissionModes[0];
        ThinkingBox.SelectedItem = ThinkingChoices.First(c => c.Value == (s["alwaysThinkingEnabled"] is JsonValue v && v.TryGetValue<bool>(out var b) ? (b ? "true" : "false") : null));
        ThemeBox.Text = Str(s["theme"]) ?? "";
        AutoCompactBox.IsChecked = !(s["autoCompactEnabled"] is JsonValue ac && ac.TryGetValue<bool>(out var on) && !on);
        AllowBox.Text = Lines(perms?["allow"]);
        AskBox.Text = Lines(perms?["ask"]);
        DenyBox.Text = Lines(perms?["deny"]);
        DirsBox.Text = Lines(perms?["additionalDirectories"]);
        EnvBox.Text = s["env"] is JsonObject env ? string.Join("\n", env.Select(kv => $"{kv.Key}={Str(kv.Value) ?? kv.Value?.ToJsonString()}")) : "";

        var modelSettings = s["modelSettings"] as JsonObject;
        var models = CurrentModels.Concat(modelSettings?.Where(kv => kv.Value?["effortLevel"] != null).Select(kv => kv.Key) ?? []).Distinct();
        _effort = models.Select(m => new EffortRowVm(m, Str(modelSettings?[m]?["effortLevel"]) ?? EffortRowVm.Default)).ToList();
        EffortList.ItemsSource = _effort;

        _loaded.Clear();
        foreach (var (key, value) in Snapshot()) _loaded[key] = value;
        SetStatus($"Loaded {ClaudeCodeConfig.UserSettingsPath}");
    }

    IEnumerable<(string Key, string Value)> Snapshot()
    {
        yield return ("model", ModelBox.Text.Trim());
        yield return ("defaultMode", (PermissionModeBox.SelectedItem as Choice)?.Value ?? "");
        yield return ("thinking", (ThinkingBox.SelectedItem as Choice)?.Value ?? "");
        yield return ("theme", ThemeBox.Text.Trim());
        yield return ("autoCompact", AutoCompactBox.IsChecked == true ? "true" : "false");
        yield return ("allow", Normalize(AllowBox.Text));
        yield return ("ask", Normalize(AskBox.Text));
        yield return ("deny", Normalize(DenyBox.Text));
        yield return ("dirs", Normalize(DirsBox.Text));
        yield return ("env", Normalize(EnvBox.Text));
        foreach (var row in _effort) yield return ("effort:" + row.Model, row.Value);
    }

    void SaveGeneral_Click(object sender, RoutedEventArgs e)
    {
        var now = Snapshot().ToDictionary(x => x.Key, x => x.Value);
        var changed = now.Where(kv => !_loaded.TryGetValue(kv.Key, out var was) || was != kv.Value).Select(kv => kv.Key).ToHashSet();
        if (changed.Count == 0) { SetStatus("Nothing changed."); return; }

        JsonObject? env = null;
        if (changed.Contains("env"))
        {
            env = [];
            foreach (var line in SplitLines(EnvBox.Text))
            {
                var eq = line.IndexOf('=');
                if (eq <= 0) { SetStatus($"Environment variables need NAME=value; check “{line}”.", true); return; }
                env[line[..eq].Trim()] = line[(eq + 1)..];
            }
        }
        if (changed.Contains("defaultMode") && now["defaultMode"] == "bypassPermissions" &&
            MessageBox.Show(this, "Bypass permissions lets Claude run any command and change any file without asking. " +
                                  "Claude Code recommends it only for sandboxes with no internet access.\n\nUse it anyway?",
                "Bypass all permission checks?", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        try
        {
            ClaudeCodeConfig.UpdateUserSettings(s =>
            {
                JsonNode? Text(string v) => v.Length > 0 ? JsonValue.Create(v) : null;
                if (changed.Contains("model")) ClaudeCodeConfig.Set(s, "model", Text(now["model"]));
                if (changed.Contains("theme")) ClaudeCodeConfig.Set(s, "theme", Text(now["theme"]));
                if (changed.Contains("thinking"))
                    ClaudeCodeConfig.Set(s, "alwaysThinkingEnabled", now["thinking"] switch { "true" => true, "false" => false, _ => null });
                if (changed.Contains("autoCompact"))
                    ClaudeCodeConfig.Set(s, "autoCompactEnabled", now["autoCompact"] == "true");
                if (changed.Contains("env")) ClaudeCodeConfig.Set(s, "env", env!.Count > 0 ? env : null);

                if (new[] { "defaultMode", "allow", "ask", "deny", "dirs" }.Any(changed.Contains))
                {
                    var perms = ClaudeCodeConfig.Child(s, "permissions");
                    if (changed.Contains("defaultMode")) ClaudeCodeConfig.Set(perms, "defaultMode", Text(now["defaultMode"]));
                    foreach (var (field, key) in new[] { ("allow", "allow"), ("ask", "ask"), ("deny", "deny"), ("dirs", "additionalDirectories") })
                        if (changed.Contains(field))
                        {
                            var items = SplitLines(now[field]).ToList();
                            ClaudeCodeConfig.Set(perms, key, items.Count > 0 ? new JsonArray(items.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray()) : null);
                        }
                    if (perms.Count == 0) s.Remove("permissions");
                }

                foreach (var row in _effort.Where(r => changed.Contains("effort:" + r.Model)))
                {
                    var all = ClaudeCodeConfig.Child(s, "modelSettings");
                    var model = ClaudeCodeConfig.Child(all, row.Model);
                    ClaudeCodeConfig.Set(model, "effortLevel", row.Value == EffortRowVm.Default ? null : JsonValue.Create(row.Value));
                    if (model.Count == 0) all.Remove(row.Model);
                    if (all.Count == 0) s.Remove("modelSettings");
                }
            });
        }
        catch (Exception ex)
        {
            SetStatus($"Couldn't save: {ex.Message}", true);
            return;
        }
        LoadGeneral();
        SetStatus($"Saved {changed.Count} change{(changed.Count == 1 ? "" : "s")} to {ClaudeCodeConfig.UserSettingsPath}. The previous file is in %APPDATA%\\Prompty\\backups.");
    }

    void RevertGeneral_Click(object sender, RoutedEventArgs e) => LoadGeneral();

    void PermissionModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        PermissionModeNote.Text = (PermissionModeBox.SelectedItem as Choice)?.Value switch
        {
            "bypassPermissions" => "Skips every permission check. Only for sandboxes with no internet access.",
            "auto" => "A classifier approves safe actions and asks about risky ones.",
            "dontAsk" => "Anything not on the allow list is refused without asking.",
            "plan" => "Claude explores and plans, but doesn't change files or run commands.",
            _ => "",
        };

    void OpenSettingsFile_Click(object sender, RoutedEventArgs e) => OpenFile(ClaudeCodeConfig.UserSettingsPath);

    // ───────────────────────────── Plugins ─────────────────────────────

    List<InstalledPlugin> _installed = [];
    List<AvailableRowVm> _available = [];

    async Task LoadPluginsAsync()
    {
        SetStatus("Loading plugins…");
        try
        {
            var plugins = ClaudeCodeConfig.ListPluginsAsync(_settings.ClaudeCommand, available: true);
            var markets = ClaudeCodeConfig.ListMarketplacesAsync(_settings.ClaudeCommand);
            var (installed, available) = await plugins;
            _installed = installed;
            InstalledList.ItemsSource = installed.OrderByDescending(p => p.Enabled).ThenBy(p => p.Name).Select(p => new PluginRowVm(p)).ToList();
            InstalledHeader.Text = $"INSTALLED ({installed.Count}, {installed.Count(p => p.Enabled)} on)";
            var have = installed.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _available = available.Where(p => !have.Contains(p.Id)).OrderByDescending(p => p.Installs).Select(p => new AvailableRowVm(p)).ToList();
            FilterAvailable();
            MarketplaceList.ItemsSource = await markets;
            LoadSkills(installed);
            SetStatus($"{installed.Count} plugins installed, {_available.Count} more available from your marketplaces.");
        }
        catch (Exception ex) { SetStatus($"Couldn't list plugins: {ex.Message}", true); }
    }

    void FilterAvailable()
    {
        var q = PluginSearch.Text.Trim();
        AvailableList.ItemsSource = (q.Length == 0
            ? _available.Take(200)
            : _available.Where(a => a.Plugin.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                                    || a.Plugin.Description.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    void PluginSearch_TextChanged(object sender, TextChangedEventArgs e) => FilterAvailable();

    async void RefreshPlugins_Click(object sender, RoutedEventArgs e) => await LoadPluginsAsync();

    async void TogglePlugin_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PluginRowVm row }) return;
        var verb = row.Enabled ? "disable" : "enable";
        row.IsIdle = false;
        SetStatus($"{(row.Enabled ? "Turning off" : "Turning on")} {row.Name}…");
        try
        {
            var r = await ClaudeCodeConfig.PluginCommandAsync(_settings.ClaudeCommand, verb, row.Plugin);
            if (r.Ok)
            {
                row.Enabled = !row.Enabled;
                SetStatus($"{row.Name} is {(row.Enabled ? "on" : "off")}. Running sessions pick this up after /reload-plugins.");
            }
            else SetStatus(r.Message, true);
        }
        catch (Exception ex) { SetStatus(ex.Message, true); }
        finally
        {
            row.IsIdle = true;
            row.Refresh(); // the check box shows the real state, whether or not it worked
        }
    }

    async void UninstallPlugin_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PluginRowVm row }) return;
        if (MessageBox.Show(this, $"Uninstall {row.Name} ({row.Plugin.Scope} scope)?", "Uninstall plugin",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        row.IsIdle = false;
        await RunAndReloadPluginsAsync(() => ClaudeCodeConfig.PluginCommandAsync(_settings.ClaudeCommand, "uninstall", row.Plugin),
            $"Uninstalling {row.Name}…", $"Uninstalled {row.Name}.");
    }

    async void InstallPlugin_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AvailableRowVm row }) return;
        row.IsIdle = false;
        await RunAndReloadPluginsAsync(() => ClaudeCodeConfig.RunAsync(_settings.ClaudeCommand, ["plugin", "install", row.Plugin.Id, "--scope", "user"]),
            $"Installing {row.Plugin.Name}…", $"Installed {row.Plugin.Name} for all your projects.");
        row.IsIdle = true;
    }

    async void AddMarketplace_Click(object sender, RoutedEventArgs e)
    {
        var source = MarketplaceSource.Text.Trim();
        if (source.Length == 0) { SetStatus("Enter a marketplace: owner/repo, a git URL or a folder.", true); return; }
        await RunAndReloadPluginsAsync(() => ClaudeCodeConfig.RunAsync(_settings.ClaudeCommand, ["plugin", "marketplace", "add", source]),
            $"Adding {source}…", $"Added marketplace {source}.");
        MarketplaceSource.Text = "";
    }

    async void RemoveMarketplace_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: Marketplace m }) return;
        if (MessageBox.Show(this, $"Remove the marketplace {m.Name}? Plugins installed from it may stop updating.", "Remove marketplace",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        await RunAndReloadPluginsAsync(() => ClaudeCodeConfig.RunAsync(_settings.ClaudeCommand, ["plugin", "marketplace", "remove", m.Name]),
            $"Removing {m.Name}…", $"Removed marketplace {m.Name}.");
    }

    async void UpdateMarketplaces_Click(object sender, RoutedEventArgs e) =>
        await RunAndReloadPluginsAsync(() => ClaudeCodeConfig.RunAsync(_settings.ClaudeCommand, ["plugin", "marketplace", "update"]),
            "Updating marketplaces…", "Marketplaces updated.");

    async Task RunAndReloadPluginsAsync(Func<Task<CliResult>> run, string busy, string done)
    {
        SetStatus(busy);
        try
        {
            var r = await run();
            if (!r.Ok) { SetStatus(r.Message, true); return; }
            await LoadPluginsAsync();
            SetStatus(done);
        }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }

    // ───────────────────────────── Skills ─────────────────────────────

    List<SkillRowVm> _skills = [];

    void LoadSkills(IEnumerable<InstalledPlugin> plugins)
    {
        try
        {
            var overrides = ClaudeCodeConfig.LoadUserSettings()["skillOverrides"] as JsonObject;
            _skills = ClaudeCodeConfig.ListSkills(_projectDir, plugins)
                .Select(s => new SkillRowVm(s, Str(overrides?[s.Name]) ?? "on", SaveSkillState)).ToList();
            FilterSkills();
        }
        catch (Exception ex) { SetStatus($"Couldn't list skills: {ex.Message}", true); }
    }

    void FilterSkills()
    {
        var q = SkillSearch.Text.Trim();
        SkillList.ItemsSource = q.Length == 0 ? _skills : _skills.Where(s => s.Skill.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                                                                            || s.Skill.Description.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    void SkillSearch_TextChanged(object sender, TextChangedEventArgs e) => FilterSkills();

    void RefreshSkills_Click(object sender, RoutedEventArgs e) => LoadSkills(_installed);

    /// <summary>skillOverrides in ~/.claude/settings.json; "on" is the default, so it's stored by removing the entry.</summary>
    void SaveSkillState(SkillRowVm row)
    {
        try
        {
            ClaudeCodeConfig.UpdateUserSettings(s =>
            {
                var overrides = ClaudeCodeConfig.Child(s, "skillOverrides");
                ClaudeCodeConfig.Set(overrides, row.Skill.Name, row.State.Value == "on" ? null : JsonValue.Create(row.State.Value));
                if (overrides.Count == 0) s.Remove("skillOverrides");
            });
            SetStatus($"{row.Skill.Name}: {row.State.Label}.");
        }
        catch (Exception ex) { SetStatus($"Couldn't save: {ex.Message}", true); }
    }

    void NewSkill_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var file = ClaudeCodeConfig.CreatePersonalSkill(NewSkillName.Text.Trim(), NewSkillDescription.Text);
            NewSkillName.Text = NewSkillDescription.Text = "";
            LoadSkills(_installed);
            OpenFile(file);
            SetStatus($"Created {file}. Write its instructions there; Claude Code picks it up in new sessions.");
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { SetStatus(ex.Message, true); }
    }

    void OpenSkill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SkillRowVm row }) OpenFile(row.Skill.SkillFile);
    }

    void DeleteSkill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SkillRowVm { CanDelete: true } row }) return;
        if (MessageBox.Show(this, $"Move the skill {row.Skill.Name} ({row.Skill.Folder}) to the Recycle Bin?", "Delete skill",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        try
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(row.Skill.Folder,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            if (row.State.Value != "on") { row.SetStateSilently("on"); SaveSkillState(row); }
            LoadSkills(_installed);
            SetStatus($"Moved {row.Skill.Name} to the Recycle Bin.");
        }
        catch (Exception ex) { SetStatus($"Couldn't delete: {ex.Message}", true); }
    }

    void OpenSkillsFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(ClaudeCodeConfig.PersonalSkillsDir);
        Process.Start(new ProcessStartInfo("explorer.exe", ClaudeCodeConfig.PersonalSkillsDir) { UseShellExecute = true });
    }

    // ───────────────────────────── MCP servers ─────────────────────────────

    void LoadMcp()
    {
        var servers = ClaudeCodeConfig.ListMcpServers(_projectDir);
        McpList.ItemsSource = servers;
        McpHeader.Text = (_projectDir == null
            ? "Servers for all your projects. Select a session in Prompty to also see that project's servers."
            : $"Servers for all your projects, and for {Path.GetFileName(_projectDir.TrimEnd('\\', '/'))}.")
            + " Servers that plugins provide are managed with their plugin.";
    }

    void RefreshMcp_Click(object sender, RoutedEventArgs e) => LoadMcp();

    void McpTransport_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (McpTargetLabel == null) return; // during InitializeComponent
        var stdio = (McpTransport.SelectedItem as string) == "stdio";
        McpTargetLabel.Text = stdio ? "Command" : "URL";
        McpExtraLabel.Visibility = McpArgs.Visibility = stdio ? Visibility.Visible : Visibility.Collapsed;
        McpPairsLabel.Text = stdio ? "Environment" : "Headers";
        ui_SetPlaceholder(McpPairs, stdio ? "NAME=value, one per line" : "Header: value, one per line");
        ui_SetPlaceholder(McpTarget, stdio ? "npx" : "https://example.com/mcp");
    }

    static void ui_SetPlaceholder(TextBox box, string text) => iNKORE.UI.WPF.Modern.Controls.Helpers.ControlHelper.SetPlaceholderText(box, text);

    async void AddMcp_Click(object sender, RoutedEventArgs e)
    {
        var name = McpName.Text.Trim();
        var target = McpTarget.Text.Trim();
        var transport = McpTransport.SelectedItem as string ?? "stdio";
        var scope = (McpScope.SelectedItem as Choice)?.Value ?? "user";
        if (name.Length == 0 || target.Length == 0) { SetStatus($"Give the server a name and a {(transport == "stdio" ? "command" : "URL")}.", true); return; }

        var config = new JsonObject { ["type"] = transport };
        var pairs = new JsonObject();
        var separator = transport == "stdio" ? '=' : ':';
        foreach (var line in SplitLines(McpPairs.Text))
        {
            var at = line.IndexOf(separator);
            if (at <= 0) { SetStatus(transport == "stdio" ? $"Environment needs NAME=value; check “{line}”." : $"Headers need Name: value; check “{line}”.", true); return; }
            pairs[line[..at].Trim()] = line[(at + 1)..].Trim();
        }
        if (transport == "stdio")
        {
            config["command"] = target;
            config["args"] = new JsonArray(SplitArgs(McpArgs.Text).Select(a => (JsonNode?)JsonValue.Create(a)).ToArray());
            if (pairs.Count > 0) config["env"] = pairs;
        }
        else
        {
            config["url"] = target;
            if (pairs.Count > 0) config["headers"] = pairs;
        }

        SetStatus($"Adding {name}…");
        try
        {
            var r = await ClaudeCodeConfig.AddMcpServerAsync(_settings.ClaudeCommand, name, scope, config, _projectDir);
            if (!r.Ok) { SetStatus(r.Message, true); return; }
            McpName.Text = McpTarget.Text = McpArgs.Text = McpPairs.Text = "";
            LoadMcp();
            SetStatus($"Added {name}. New sessions load it.");
        }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }

    async void RemoveMcp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: McpServerInfo server }) return;
        if (MessageBox.Show(this, $"Remove the MCP server {server.Name} ({server.Scope} scope)?", "Remove MCP server",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        SetStatus($"Removing {server.Name}…");
        try
        {
            var r = await ClaudeCodeConfig.RemoveMcpServerAsync(_settings.ClaudeCommand, server, _projectDir);
            if (!r.Ok) { SetStatus(r.Message, true); return; }
            LoadMcp();
            SetStatus($"Removed {server.Name}.");
        }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }

    // ───────────────────────────── helpers ─────────────────────────────

    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    static string Lines(JsonNode? array) => array is JsonArray a ? string.Join("\n", a.Select(x => Str(x) ?? x?.ToJsonString() ?? "")) : "";

    static IEnumerable<string> SplitLines(string text) =>
        text.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);

    static string Normalize(string text) => string.Join("\n", SplitLines(text));

    /// <summary>Splits a command line's arguments: spaces separate, double quotes group.</summary>
    static List<string> SplitArgs(string text)
    {
        var args = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        var any = false;
        foreach (var c in text)
        {
            if (c == '"') { quoted = !quoted; any = true; continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (any) { args.Add(current.ToString()); current.Clear(); any = false; }
                continue;
            }
            current.Append(c);
            any = true;
        }
        if (any) args.Add(current.ToString());
        return args;
    }

    void OpenFile(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // No app is set to open this file type: Notepad always can.
            try { Process.Start(new ProcessStartInfo("notepad.exe", ClaudeLauncher.Quote(path)) { UseShellExecute = true }); }
            catch (Exception ex) { SetStatus($"Couldn't open {path}: {ex.Message}", true); }
        }
    }
}

// ───────────────────────────── rows ─────────────────────────────

public abstract class RowVm : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class PluginRowVm(InstalledPlugin plugin) : RowVm
{
    public InstalledPlugin Plugin { get; } = plugin;
    public string Name => Plugin.Name;
    /// <summary>Plugins built into Claude Code can be turned off, not uninstalled.</summary>
    public bool CanUninstall => Plugin.Marketplace != "builtin";
    public string Detail => $"{(Plugin.Marketplace == "builtin" ? "built in" : Plugin.Marketplace)}" +
                            $"{(Plugin.Version is { Length: > 0 } v && v != "unknown" ? $" · v{v}" : "")} · {Plugin.Scope}" +
                            (Plugin.Scope != "user" && Plugin.ProjectPath != null ? $" ({Path.GetFileName(Plugin.ProjectPath.TrimEnd('\\', '/'))})" : "");
    bool _enabled = plugin.Enabled;
    public bool Enabled { get => _enabled; set { _enabled = value; Raise(); } }
    bool _idle = true;
    public bool IsIdle { get => _idle; set { _idle = value; Raise(); } }
    public void Refresh() => Raise(nameof(Enabled));
}

public sealed class AvailableRowVm(AvailablePlugin plugin) : RowVm
{
    public AvailablePlugin Plugin { get; } = plugin;
    public string Meta => $"   {Plugin.Marketplace}{(Plugin.Installs > 0 ? $" · {Plugin.Installs:N0} installs" : "")}";
    bool _idle = true;
    public bool IsIdle { get => _idle; set { _idle = value; Raise(); } }
}

public sealed record SkillState(string Value, string Label);

public sealed class SkillRowVm : RowVm
{
    public static readonly SkillState[] AllStates =
    [
        new("on", "On"),
        new("name-only", "Name only until it's used"),
        new("user-invocable-only", "Only when you type /name"),
        new("off", "Off"),
    ];

    readonly Action<SkillRowVm> _save;

    public SkillRowVm(SkillInfo skill, string state, Action<SkillRowVm> save)
    {
        Skill = skill;
        _save = save;
        _state = AllStates.FirstOrDefault(s => s.Value == state) ?? AllStates[0];
    }

    public SkillInfo Skill { get; }
    public IReadOnlyList<SkillState> States => AllStates;
    /// <summary>skillOverrides doesn't apply to plugin skills: those follow their plugin.</summary>
    public bool CanChangeState => Skill.Source != SkillSource.Plugin;
    public bool CanDelete => Skill.Source == SkillSource.Personal;

    SkillState _state;
    public SkillState State
    {
        get => _state;
        set
        {
            if (value == null || value == _state) return;
            _state = value;
            Raise();
            _save(this);
        }
    }

    public void SetStateSilently(string value) => _state = AllStates.First(s => s.Value == value);
}

public sealed class EffortRowVm(string model, string value) : RowVm
{
    public const string Default = "(default)";
    public string Model { get; } = model;
    // A level set elsewhere that isn't offered here (e.g. "max") stays selectable, so it isn't silently dropped.
    public IReadOnlyList<string> Choices { get; } = new[] { Default, "low", "medium", "high", "xhigh" }.Union([value]).ToList();
    string _value = value;
    public string Value { get => _value; set { _value = value; Raise(); } }
}
