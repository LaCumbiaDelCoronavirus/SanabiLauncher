using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using SS14.Launcher.ViewModels;

namespace SS14.Launcher.Views;

public sealed partial class SanabiPrivacyNoticeView : UserControl
{
    public SanabiPrivacyNoticeView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        OkButton.Focus();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (e.Key == Key.Enter && DataContext is SanabiPrivacyNoticeViewModel vm)
            vm.Ok();
    }
}
