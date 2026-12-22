using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Prompty.Services;

public sealed record CliResult(int ExitCode, string Output, string Error)
{
    public bool Ok => ExitCode == 0;
    /// <summary>What to show when a command failed: its error text, else its output.</summary>
    public string Message => (Error.Trim().Length > 0 ? Error : Output).Trim();
}

public sealed record InstalledPlugin(string Id, string Version, string Scope, bool Enabled, string InstallPath, string? ProjectPath)
{
    public string Name => Id.Split('@')[0];
    public string Marketplace => Id.Contains('@') ? Id[(Id.IndexOf('@') + 1)..] : "";
}

public sealed record AvailablePlugin(string Id, string Name, string Description, string Marketplace, int Installs);

public sealed record Marketplace(string Name, string Source);

public enum SkillSource { Personal, Project, Plugin }

/// <param name="Name">What Claude Code calls it: the frontmatter name, else the folder name (plugin skills: plugin:name).</param>
public sealed record SkillInfo(string Name, string Description, SkillSource Source, string Origin, string Folder)
{
    public string SkillFile => Path.Combine(Folder, "SKILL.md");
}

/// <param name="Scope">user, local (this project, private) or project (.mcp.json, shared).</param>
public sealed record McpServerInfo(string Name, string Scope, string Transport, string Target);

/// <summary>
/// Claude Code's own configuration, as Claude Code documents it: ~/.claude/settings.json (edited in place, keeping
/// every key Prompty doesn't touch), the <c>claude plugin</c> and <c>claude mcp</c> commands, skill folders, and
/// the MCP server lists in ~/.claude.json and .mcp.json (read only; changes go through <c>claude mcp</c>).
/// </summary>
public static partial class ClaudeCodeConfig
{
    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static string ClaudeDir => Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } d ? d : Path.Combine(Home, ".claude");
    public static string UserSettingsPath => Path.Combine(ClaudeDir, "settings.json");
    public static string PersonalSkillsDir => Path.Combine(ClaudeDir, "skills");
    static string ClaudeJsonPath => Path.Combine(Home, ".claude.json");

    // ───────────── the claude CLI ─────────────

    /// <summary>Runs <c>claude &lt;args&gt;</c> (the executable from the Claude Code command setting, without its arguments).</summary>
    public static async Task<CliResult> RunAsync(string claudeCommand, IEnumerable<string> args, string? cwd = null, CancellationToken ct = default)
    {
        var (exe, prefix) = ClaudeLauncher.ResolveExecutable(claudeCommand);
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            // Not the home folder for user-scope commands: there ~/.claude also counts as that folder's project settings.
            WorkingDirectory = cwd != null && Directory.Exists(cwd) ? cwd : NeutralDir(),
        };
        foreach (var a in prefix.Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Couldn't start claude");
        p.StandardInput.Close(); // never wait on a prompt: commands that would ask fail instead
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
        return new CliResult(p.ExitCode, await stdout, await stderr);
    }

    static string NeutralDir()
    {
        Directory.CreateDirectory(AppSettings.Dir);
        return AppSettings.Dir;
    }

    // ───────────── plugins ─────────────

    public static async Task<(List<InstalledPlugin> Installed, List<AvailablePlugin> Available)> ListPluginsAsync(string claudeCommand, bool available)
    {
        var args = available ? new[] { "plugin", "list", "--json", "--available" } : ["plugin", "list", "--json"];
        var r = await RunAsync(claudeCommand, args);
        if (!r.Ok) throw new InvalidOperationException(r.Message);
        using var doc = JsonDocument.Parse(r.Output);
        var root = doc.RootElement;
        var installedEl = root.ValueKind == JsonValueKind.Array ? root : root.TryGetProperty("installed", out var i) ? i : default;
        var installed = new List<InstalledPlugin>();
        if (installedEl.ValueKind == JsonValueKind.Array)
            foreach (var p in installedEl.EnumerateArray())
                installed.Add(new InstalledPlugin(Str(p, "id") ?? "", Str(p, "version") ?? "", Str(p, "scope") ?? "user",
                    p.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True, Str(p, "installPath") ?? "", Str(p, "projectPath")));
        var list = new List<AvailablePlugin>();
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("available", out var av) && av.ValueKind == JsonValueKind.Array)
            foreach (var p in av.EnumerateArray())
                list.Add(new AvailablePlugin(Str(p, "pluginId") ?? "", Str(p, "name") ?? "", Str(p, "description") ?? "", Str(p, "marketplaceName") ?? "",
                    p.TryGetProperty("installCount", out var n) && n.TryGetInt32(out var c) ? c : 0));
        return (installed, list);
    }

    public static async Task<List<Marketplace>> ListMarketplacesAsync(string claudeCommand)
    {
        var r = await RunAsync(claudeCommand, ["plugin", "marketplace", "list", "--json"]);
        if (!r.Ok) throw new InvalidOperationException(r.Message);
        using var doc = JsonDocument.Parse(r.Output);
        var result = new List<Marketplace>();
        foreach (var m in doc.RootElement.EnumerateArray())
            result.Add(new Marketplace(Str(m, "name") ?? "", Str(m, "repo") ?? Str(m, "url") ?? Str(m, "path") ?? Str(m, "source") ?? ""));
        return result;
    }

    /// <summary>A plugin's command runs in its project for project/local scope, which is where that setting lives.</summary>
    public static Task<CliResult> PluginCommandAsync(string claudeCommand, string verb, InstalledPlugin plugin) =>
        RunAsync(claudeCommand, ["plugin", verb, plugin.Id, "--scope", plugin.Scope], plugin.Scope == "user" ? null : plugin.ProjectPath);

    // ───────────── settings.json ─────────────

    public static JsonObject LoadUserSettings()
    {
        if (!File.Exists(UserSettingsPath)) return [];
        return JsonNode.Parse(File.ReadAllText(UserSettingsPath), documentOptions: new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
        }) as JsonObject ?? [];
    }

    /// <summary>
    /// Applies <paramref name="change"/> to a fresh read of ~/.claude/settings.json and writes it back, so anything
    /// Claude Code wrote meanwhile is kept. The previous file is copied to %APPDATA%\Prompty\backups first.
    /// </summary>
    public static void UpdateUserSettings(Action<JsonObject> change)
    {
        var settings = LoadUserSettings();
        change(settings);
        Directory.CreateDirectory(ClaudeDir);
        if (File.Exists(UserSettingsPath))
        {
            var backups = Path.Combine(AppSettings.Dir, "backups");
            Directory.CreateDirectory(backups);
            File.Copy(UserSettingsPath, Path.Combine(backups, $"claude-settings-{DateTime.Now:yyyyMMdd-HHmmss}.json"), true);
        }
        var temp = UserSettingsPath + ".prompty.tmp";
        // Relaxed escaping writes "—", "<" or "'" as they are, so text Prompty didn't touch reads the same afterwards.
        File.WriteAllText(temp, settings.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }).Replace("\r\n", "\n") + "\n"); // LF, as Claude Code writes it
        File.Move(temp, UserSettingsPath, overwrite: true);
    }

    /// <summary>Sets <paramref name="key"/> under <paramref name="parent"/>, or removes it when <paramref name="value"/> is null.</summary>
    public static void Set(JsonObject parent, string key, JsonNode? value)
    {
        if (value == null) parent.Remove(key);
        else parent[key] = value;
    }

    /// <summary>The object at <paramref name="key"/>, created when missing.</summary>
    public static JsonObject Child(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject o) return o;
        var created = new JsonObject();
        parent[key] = created;
        return created;
    }

    // ───────────── skills ─────────────

    public static List<SkillInfo> ListSkills(string? projectDir, IEnumerable<InstalledPlugin> plugins)
    {
        var skills = new List<SkillInfo>();
        skills.AddRange(ScanSkills(PersonalSkillsDir, SkillSource.Personal, "Personal", null));
        if (projectDir != null)
            skills.AddRange(ScanSkills(Path.Combine(projectDir, ".claude", "skills"), SkillSource.Project, $"Project · {Path.GetFileName(projectDir.TrimEnd('\\', '/'))}", null));
        foreach (var p in plugins.Where(p => p.Enabled && p.InstallPath.Length > 0).DistinctBy(p => p.Id))
            skills.AddRange(ScanSkills(Path.Combine(p.InstallPath, "skills"), SkillSource.Plugin, $"Plugin · {p.Name}", p.Name));
        return skills;
    }

    static IEnumerable<SkillInfo> ScanSkills(string dir, SkillSource source, string origin, string? plugin)
    {
        if (!Directory.Exists(dir)) yield break;
        foreach (var folder in Directory.EnumerateDirectories(dir).Order(StringComparer.OrdinalIgnoreCase))
        {
            var file = Path.Combine(folder, "SKILL.md");
            if (!File.Exists(file)) continue;
            var (name, description) = ReadFrontmatter(file);
            name ??= Path.GetFileName(folder);
            yield return new SkillInfo(plugin != null ? $"{plugin}:{name}" : name, description ?? "", source, origin, folder);
        }
    }

    static (string? Name, string? Description) ReadFrontmatter(string file)
    {
        try
        {
            using var reader = new StreamReader(file);
            if (reader.ReadLine()?.Trim() != "---") return (null, null);
            string? name = null, description = null;
            for (var (line, n) = (reader.ReadLine(), 0); line != null && line.Trim() != "---" && n < 60; line = reader.ReadLine(), n++)
            {
                var m = FrontmatterLine().Match(line);
                if (!m.Success) continue;
                var value = m.Groups[2].Value.Trim().Trim('"', '\'');
                if (m.Groups[1].Value == "name") name = value;
                else if (m.Groups[1].Value == "description") description = value;
            }
            return (name, description);
        }
        catch (IOException) { return (null, null); }
    }

    [GeneratedRegex(@"^(name|description):\s*(.*)$")]
    private static partial Regex FrontmatterLine();

    /// <summary>Creates ~/.claude/skills/&lt;name&gt;/SKILL.md from a starter template and returns its path.</summary>
    public static string CreatePersonalSkill(string name, string description)
    {
        if (!SkillNameRegex().IsMatch(name)) throw new ArgumentException("Use lowercase letters, digits and hyphens for the skill name, e.g. review-pr.");
        var folder = Path.Combine(PersonalSkillsDir, name);
        if (Directory.Exists(folder)) throw new IOException($"A skill named {name} already exists.");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "SKILL.md");
        var desc = description.Trim().Length > 0 ? description.Trim().ReplaceLineEndings(" ") : "What this skill does, and when Claude should use it.";
        File.WriteAllText(file, $"---\nname: {name}\ndescription: {desc}\n---\n\n# {name}\n\nInstructions for Claude go here.\n");
        return file;
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,63}$")]
    private static partial Regex SkillNameRegex();

    // ───────────── MCP servers ─────────────

    /// <summary>User-scope and (for <paramref name="projectDir"/>) local- and project-scope MCP servers.</summary>
    public static List<McpServerInfo> ListMcpServers(string? projectDir)
    {
        var result = new List<McpServerInfo>();
        try
        {
            if (File.Exists(ClaudeJsonPath) && JsonNode.Parse(File.ReadAllText(ClaudeJsonPath)) is JsonObject cfg)
            {
                AddServers(result, cfg["mcpServers"] as JsonObject, "user");
                if (projectDir != null && cfg["projects"] is JsonObject projects)
                {
                    var want = Path.GetFullPath(projectDir).TrimEnd('\\', '/');
                    foreach (var (path, project) in projects)
                        if (string.Equals(path.Replace('/', '\\').TrimEnd('\\'), want, StringComparison.OrdinalIgnoreCase))
                            AddServers(result, project?["mcpServers"] as JsonObject, "local");
                }
            }
            var mcpJson = projectDir == null ? null : Path.Combine(projectDir, ".mcp.json");
            if (mcpJson != null && File.Exists(mcpJson) && JsonNode.Parse(File.ReadAllText(mcpJson)) is JsonObject shared)
                AddServers(result, shared["mcpServers"] as JsonObject, "project");
        }
        catch (Exception e) when (e is IOException or JsonException) { }
        return result;
    }

    static void AddServers(List<McpServerInfo> into, JsonObject? servers, string scope)
    {
        if (servers == null) return;
        foreach (var (name, node) in servers)
        {
            if (node is not JsonObject s) continue;
            var type = s["type"]?.GetValue<string>() ?? (s["url"] != null ? "http" : "stdio");
            var target = s["url"]?.GetValue<string>()
                         ?? string.Join(" ", new[] { s["command"]?.GetValue<string>() ?? "" }
                             .Concat((s["args"] as JsonArray)?.Select(a => a?.ToString() ?? "") ?? []));
            into.Add(new McpServerInfo(name, scope, type, target.Trim()));
        }
    }

    /// <summary><c>claude mcp add-json</c>: local and project scope apply to <paramref name="projectDir"/>.</summary>
    public static Task<CliResult> AddMcpServerAsync(string claudeCommand, string name, string scope, JsonObject config, string? projectDir) =>
        RunAsync(claudeCommand, ["mcp", "add-json", name, config.ToJsonString(), "--scope", scope], scope == "user" ? null : projectDir);

    public static Task<CliResult> RemoveMcpServerAsync(string claudeCommand, McpServerInfo server, string? projectDir) =>
        RunAsync(claudeCommand, ["mcp", "remove", server.Name, "--scope", server.Scope], server.Scope == "user" ? null : projectDir);

    static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
