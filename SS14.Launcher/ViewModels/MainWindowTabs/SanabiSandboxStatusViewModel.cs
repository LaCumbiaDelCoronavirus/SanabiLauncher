using System.Threading.Tasks;
using ReactiveUI;
using Serilog;
using SS14.Launcher.Localization;
using SS14.Launcher.Models.SanabiSandbox;

namespace SS14.Launcher.ViewModels.MainWindowTabs;

/// <summary>
///     Tells the user in the settings when the game couldn't be sandboxed here, and what to do about it, instead of the
///         game just not starting later.
/// </summary>
public sealed class SanabiSandboxStatusViewModel : ViewModelBase
{
    private string? _message;
    private string? _command;
    private int _lastCheck;

    /// <summary>What's wrong, or null.</summary>
    public string? Message
    {
        get => _message;
        private set => this.RaiseAndSetIfChanged(ref _message, value);
    }

    /// <summary>What to run in a terminal to fix it, or null.</summary>
    public string? Command
    {
        get => _command;
        private set => this.RaiseAndSetIfChanged(ref _command, value);
    }

    // Binding; do not rename/remove/change signature
    public Task Check() => CheckAsync(enabled: true);

    /// <param name="enabled">Whether the sandbox is on. Nothing is wrong otherwise.</param>
    public async Task CheckAsync(bool enabled)
    {
        // Only the latest one counts: the user can turn it off and on faster than this finishes.
        var check = ++_lastCheck;

        // Away from the UI, as it waits for the desktop to answer.
        var problem = enabled ? await Task.Run(() => SanabiSandboxCheck.FindProblemAsync()) : null;
        if (check != _lastCheck)
            return;

        if (problem != null)
            Log.Warning(problem, "The game can't be sandboxed here");

        Show(problem, problem != null ? SanabiSandboxCheck.FindFixCommand(problem.Problem) : null);
    }

    internal void Show(SanabiSandboxException? problem, string? command)
    {
        Command = command;
        Message = problem != null ? Describe(problem, command) : null;
    }

    /// <summary>
    ///     What's wrong, for the user.
    /// </summary>
    /// <param name="command">What to run in a terminal to fix it, or null. It goes below the text.</param>
    internal static string Describe(SanabiSandboxException problem, out string? command)
    {
        command = SanabiSandboxCheck.FindFixCommand(problem.Problem);
        return Describe(problem, command);
    }

    private static string Describe(SanabiSandboxException problem, string? command)
    {
        return problem.Problem switch
        {
            SanabiSandboxProblem.BubblewrapMissing => Text(command != null ? "missing-command" : "missing"),
            SanabiSandboxProblem.BubblewrapOutdated => Text("outdated"),
            SanabiSandboxProblem.Blocked => Text("blocked") + "\n" + problem.Message,
            SanabiSandboxProblem.BlockedByAppArmor => Text(command != null ? "apparmor-command" : "apparmor"),
            SanabiSandboxProblem.CageMissing => Text(command != null ? "cage-command" : "cage"),
            _ => Text("other") + "\n" + problem.Message,
        };

        static string Text(string name) => LocalizationManager.Instance.GetString($"tab-sanabi-sandbox-problem-{name}");
    }
}
