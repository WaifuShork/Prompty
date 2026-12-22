using System.Runtime.InteropServices;
using System.Text;

namespace Prompty.Services;

/// <summary>
/// Builds the command line that starts Claude Code inside Prompty's terminal, and tells which running Claude Code
/// process belongs to a terminal Prompty started.
/// </summary>
public static class ClaudeLauncher
{
    /// <summary>
    /// The full command line for <paramref name="command"/> (the "Claude Code command" setting, e.g. <c>claude</c> or
    /// <c>claude --model opus</c>) plus <paramref name="extraArgs"/>. A bare name is looked up on PATH and in
    /// <c>~/.local/bin</c> (where the native installer puts claude.exe). An npm install's <c>claude.cmd</c> runs through
    /// cmd.exe, because a ConPTY starts executables only.
    /// </summary>
    public static string BuildCommandLine(string command, params string[] extraArgs)
    {
        var (exe, args) = SplitCommand(string.IsNullOrWhiteSpace(command) ? "claude" : command.Trim());
        var resolved = Resolve(exe) ?? throw new FileNotFoundException(
            $"Couldn't find “{exe}”. Install Claude Code, or set the full path to claude.exe in ⚙ Settings → Claude Code command.");
        var tail = string.Join(" ", new[] { args }.Concat(extraArgs.Select(Quote)).Where(a => a.Length > 0));
        var line = Quote(resolved) + (tail.Length > 0 ? " " + tail : "");
        return resolved.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || resolved.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
            ? $"cmd.exe /d /s /c \"{line}\""
            : line;
    }

    /// <summary>
    /// The program to start for the setting's executable (its arguments are left out: they're for sessions, not for
    /// commands like <c>claude plugin list</c>), plus any arguments that must come first: an npm install's claude.cmd
    /// runs through cmd.exe.
    /// </summary>
    public static (string FileName, string[] PrefixArgs) ResolveExecutable(string command)
    {
        var (exe, _) = SplitCommand(string.IsNullOrWhiteSpace(command) ? "claude" : command.Trim());
        var resolved = Resolve(exe) ?? throw new FileNotFoundException(
            $"Couldn't find “{exe}”. Install Claude Code, or set the full path to claude.exe in ⚙ Settings → Claude Code command.");
        return resolved.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || resolved.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
            ? ("cmd.exe", ["/d", "/c", resolved])
            : (resolved, []);
    }

    /// <summary>First token (quoted or not) and the rest of the command, unchanged.</summary>
    static (string Exe, string Args) SplitCommand(string command)
    {
        if (command.StartsWith('"'))
        {
            var end = command.IndexOf('"', 1);
            return end < 0 ? (command.Trim('"'), "") : (command[1..end], command[(end + 1)..].Trim());
        }
        var space = command.IndexOf(' ');
        return space < 0 ? (command, "") : (command[..space], command[(space + 1)..].Trim());
    }

    static string? Resolve(string exe)
    {
        if (exe.Contains('\\') || exe.Contains('/')) return File.Exists(exe) ? Path.GetFullPath(exe) : null;
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
        dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"));
        var names = Path.HasExtension(exe) ? [exe] : new[] { exe + ".exe", exe + ".cmd", exe + ".bat" };
        foreach (var name in names) // prefer the native claude.exe over an npm shim anywhere on PATH
            foreach (var dir in dirs)
            {
                try
                {
                    var path = Path.Combine(dir.Trim().Trim('"'), name);
                    if (File.Exists(path)) return path;
                }
                catch (ArgumentException) { } // malformed PATH entry
            }
        return null;
    }

    /// <summary>Quotes one argument for CreateProcess's command-line parsing.</summary>
    public static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"']) < 0) return arg;
        var sb = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { slashes++; continue; }
            sb.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
            slashes = 0;
        }
        return sb.Append('\\', slashes * 2).Append('"').ToString();
    }

    /// <summary>
    /// Prompty may itself have been started from a Claude Code shell. Its terminals must not inherit the variables
    /// that make Claude Code think it's nested inside another session.
    /// </summary>
    public static void PrepareEnvironment()
    {
        foreach (var name in new[] { "CLAUDECODE", "CLAUDE_CODE_ENTRYPOINT", "CLAUDE_CODE_SSE_PORT" })
            Environment.SetEnvironmentVariable(name, null);
        // The terminal renders 24-bit colour.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("COLORTERM")))
            Environment.SetEnvironmentVariable("COLORTERM", "truecolor");
    }

    /// <summary>
    /// Which of <paramref name="roots"/> (processes Prompty started) <paramref name="pid"/> is, or descends from: an npm
    /// install runs node under the cmd.exe Prompty started. <paramref name="parents"/> is built only when needed.
    /// </summary>
    public static int? OwnerOf(int pid, IReadOnlyCollection<int> roots, Lazy<Dictionary<int, int>> parents)
    {
        if (roots.Contains(pid)) return pid;
        for (var (p, hops) = (pid, 0); hops < 16 && parents.Value.TryGetValue(p, out var parent) && parent != 0; p = parent, hops++)
            if (roots.Contains(parent)) return parent;
        return null;
    }

    /// <summary>Every running process's parent PID.</summary>
    public static Dictionary<int, int> ParentMap()
    {
        var map = new Dictionary<int, int>();
        var snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return map;
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (var ok = Process32FirstW(snap, ref entry); ok; ok = Process32NextW(snap, ref entry))
                map[(int)entry.th32ProcessID] = (int)entry.th32ParentProcessID;
        }
        finally { CloseHandle(snap); }
        return map;
    }

    const uint TH32CS_SNAPPROCESS = 0x2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
}
