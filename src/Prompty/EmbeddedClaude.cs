using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EasyWindowsTerminalControl;
using EasyWindowsTerminalControl.Internals;
using Microsoft.Terminal.Wpf;

namespace Prompty;

/// <summary>
/// A Claude Code process running inside Prompty: Windows Terminal's renderer on a pseudo console (ConPTY), so Claude
/// Code looks and behaves exactly as in a terminal window. Claude Code still registers the session in
/// ~/.claude/sessions, so the session list, Send and the question card find it by its PID like any other session.
/// </summary>
public sealed class EmbeddedClaude
{
    public EmbeddedClaude(string commandLine, string cwd, string label)
    {
        CommandLine = commandLine;
        Cwd = cwd;
        Label = label;

        Terminal = new EasyTerminalControl
        {
            StartupCommandLine = commandLine,
            WorkingDirectory = cwd,
            FontFamilyWhenSettingTheme = new FontFamily("Cascadia Mono"),
            FontSizeWhenSettingTheme = 10,
            IsCursorVisible = true,
        };
        Terminal.Theme = Theme; // after the font, which SetTheme applies with it
        _pty = Terminal.ConPTYTerm;
        _pty.TermReady += (_, _) => OnProcessStarted(_pty);

        var resume = new Button { Content = "Resume", Margin = new Thickness(0, 0, 6, 0), Style = SmallButton };
        resume.Click += (_, _) => ResumeRequested?.Invoke(this);
        var close = new Button { Content = "Close terminal", Style = SmallButton };
        close.Click += (_, _) => CloseRequested?.Invoke(this);
        _exitText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Foreground = Muted };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(resume);
        buttons.Children.Add(close);
        DockPanel.SetDock(buttons, Dock.Right);
        var barContent = new DockPanel();
        barContent.Children.Add(buttons);
        barContent.Children.Add(_exitText);
        _exitBar = new Border
        {
            Child = barContent, Padding = new Thickness(12, 6, 8, 6), Visibility = Visibility.Collapsed,
            Background = (Brush)Application.Current.Resources["CardBrush"],
        };

        var root = new DockPanel { Background = new SolidColorBrush(Background) };
        DockPanel.SetDock(_exitBar, Dock.Top);
        root.Children.Add(_exitBar);
        root.Children.Add(Terminal);
        View = root;
    }

    readonly TermPTY _pty; // kept here: Stop runs off the UI thread, where the control's properties can't be read
    readonly Border _exitBar;
    readonly TextBlock _exitText;

    public string CommandLine { get; }
    public string Cwd { get; }
    /// <summary>Shown until Claude Code registers its session, e.g. "Starting Claude Code in Prompty…".</summary>
    public string Label { get; }
    public EasyTerminalControl Terminal { get; }
    /// <summary>The element to put on screen: the terminal plus a bar shown once Claude Code exits.</summary>
    public FrameworkElement View { get; }

    /// <summary>The process Prompty started (claude.exe, or cmd.exe running an npm install's claude.cmd).</summary>
    public int? Pid { get; private set; }
    public DateTime StartedAt { get; } = DateTime.Now;
    /// <summary>The Claude Code session last seen running in this terminal (changes on /clear or /resume).</summary>
    public string? SessionId { get; set; }
    public bool HasExited { get; private set; }
    public bool IsRunning => Pid != null && !HasExited;

    public event Action<EmbeddedClaude>? Started;
    public event Action<EmbeddedClaude>? Exited;
    public event Action<EmbeddedClaude>? ResumeRequested;
    public event Action<EmbeddedClaude>? CloseRequested;

    /// <summary>Runs on the terminal's background thread once the process exists.</summary>
    void OnProcessStarted(TermPTY pty)
    {
        if (pty.Process is not ProcessFactory.WrappedProcess { Pid: var pid }) return;
        Process? process = null;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { } // already gone
        Terminal.Dispatcher.BeginInvoke(() => { Pid = pid; Started?.Invoke(this); });
        _ = WatchExitAsync(process);
    }

    async Task WatchExitAsync(Process? process)
    {
        int? code = null;
        if (process != null)
        {
            using (process)
            {
                await process.WaitForExitAsync().ConfigureAwait(false);
                try { code = process.ExitCode; } catch (InvalidOperationException) { }
            }
        }
        await Terminal.Dispatcher.BeginInvoke(() =>
        {
            HasExited = true;
            _exitText.Text = code is { } c && c != 0 ? $"Claude Code exited (code {c})." : "Claude Code exited.";
            _exitBar.Visibility = Visibility.Visible;
            Exited?.Invoke(this);
        });
    }

    /// <summary>
    /// Ends Claude Code the way closing its terminal window would: closing the pseudo console sends it CTRL_CLOSE.
    /// Anything still running after <paramref name="grace"/> is killed with its child processes.
    /// </summary>
    public void Stop(TimeSpan grace)
    {
        if (!IsRunning) { Dispose(); return; }
        var pid = Pid!.Value;
        var close = Task.Run(() =>
        {
            try { ((ITerminalConnection)_pty).Close(); } catch { /* already closed */ }
        });
        if (close.Wait(grace) && WaitGone(pid, grace)) return;
        try { using var p = Process.GetProcessById(pid); p.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    static bool WaitGone(int pid, TimeSpan timeout)
    {
        try { using var p = Process.GetProcessById(pid); return p.WaitForExit(timeout); }
        catch (ArgumentException) { return true; }
    }

    /// <summary>Releases an exited terminal's pseudo console.</summary>
    public void Dispose()
    {
        try { Terminal.DisconnectConPTYTerm(); } catch { }
    }

    public void Focus() => Terminal.Dispatcher.BeginInvoke(() => Terminal.Focus(), System.Windows.Threading.DispatcherPriority.Input);

    // ───────────── look ─────────────

    static readonly Color Background = Color.FromRgb(0x16, 0x17, 0x1B); // EditorBrush
    static Brush Muted => (Brush)Application.Current.Resources["MutedText"];
    static Style SmallButton => (Style)Application.Current.Resources["SmallButton"];

    static uint Rgb(uint hex) => ((hex >> 16) & 0xFF) | (hex & 0xFF00) | ((hex & 0xFF) << 16); // 0xRRGGBB → COLORREF

    /// <summary>Prompty's dark palette, with One Half Dark style ANSI colours that suit Claude Code's diffs.</summary>
    static readonly TerminalTheme Theme = new()
    {
        DefaultBackground = Rgb(0x16171B),
        DefaultForeground = Rgb(0xD4D4D8),
        DefaultSelectionBackground = Rgb(0x3A4A66),
        CursorStyle = CursorStyle.BlinkingBar,
        ColorTable =
        [
            Rgb(0x1E1F24), Rgb(0xE06C75), Rgb(0x98C379), Rgb(0xE5C07B), Rgb(0x61AFEF), Rgb(0xC678DD), Rgb(0x56B6C2), Rgb(0xD4D4D8),
            Rgb(0x5C6370), Rgb(0xEF8A92), Rgb(0xB5E08F), Rgb(0xF0D197), Rgb(0x82C2F5), Rgb(0xD69BE8), Rgb(0x7CCAD4), Rgb(0xFFFFFF),
        ],
    };
}
