using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using JetBrains.Annotations;
using SS14.Launcher.Localization;
using SS14.Launcher.Models.SanabiSandbox;

namespace SS14.Launcher.Views;

/// <summary>
///     Asks whether the sandboxed game may open a link or its folder. Closing it means no.
/// </summary>
public partial class SanabiSandboxOpenDialog : Window
{
    private readonly SanabiSandboxOpenRequest _request;

    // Required by the Avalonia XAML loader/previewer; never used at runtime otherwise.
    [UsedImplicitly]
    public SanabiSandboxOpenDialog() : this(new SanabiSandboxOpenRequest("", isFolder: false))
    {
    }

    internal SanabiSandboxOpenDialog(SanabiSandboxOpenRequest request)
    {
        _request = request;
        InitializeComponent();

        Question.Text = LocalizationManager.Instance.GetString(request.IsFolder ? "sandbox-open-question-folder" : "sandbox-open-question-link");
        Target.Text = request.Target;
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _request.Answer(allow: false);
    }

    private void Open_OnClick(object? sender, RoutedEventArgs e)
    {
        _request.Answer(allow: true);
        Close();
    }

    private void Ignore_OnClick(object? sender, RoutedEventArgs e) => Close();
}
