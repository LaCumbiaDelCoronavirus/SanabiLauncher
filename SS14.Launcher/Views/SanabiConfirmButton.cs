using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using SS14.Launcher.Utility;

namespace SS14.Launcher.Views;

/// <summary>
///     A button that has to be clicked twice, for actions that can link accounts to each other.
///         Looks like any other <see cref="Button"/> until the first click.
/// </summary>
public sealed class SanabiConfirmButton : Button
{
    public static readonly StyledProperty<object?> ConfirmContentProperty =
        AvaloniaProperty.Register<SanabiConfirmButton, object?>(nameof(ConfirmContent));

    private readonly SanabiClickConfirmation _confirmation;
    private ContentPresenter? _presenter;

    // Covers Content while confirming, disposing it shows Content again.
    private IDisposable? _shownConfirmContent;

    public SanabiConfirmButton() : this(new SanabiClickConfirmation())
    {
    }

    public SanabiConfirmButton(SanabiClickConfirmation confirmation)
    {
        _confirmation = confirmation;
        _confirmation.Changed += OnConfirmationChanged;
    }

    public object? ConfirmContent
    {
        get => GetValue(ConfirmContentProperty);
        set => SetValue(ConfirmContentProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(Button);

    // Not done by setting IsEnabled, which would replace a binding on it.
    protected override bool IsEnabledCore
        => base.IsEnabledCore && _confirmation.State != SanabiClickConfirmationState.Waiting;

    protected override void OnClick()
    {
        if (_confirmation.Click())
            base.OnClick();
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);

        _presenter = e.NameScope.Find<ContentPresenter>("PART_ContentPresenter");
        ShowContent();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);

        _confirmation.Reset();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        // What was about to be confirmed is not what the button now stands for.
        _confirmation.Reset();
    }

    private void OnConfirmationChanged()
    {
        PseudoClasses.Set(":confirming", _confirmation.State != SanabiClickConfirmationState.Idle);
        UpdateIsEffectivelyEnabled();
        ShowContent();
    }

    private void ShowContent()
    {
        _shownConfirmContent?.Dispose();
        _shownConfirmContent = _confirmation.State == SanabiClickConfirmationState.Idle
            ? null
            : _presenter?.SetValue(ContentPresenter.ContentProperty, ConfirmContent, BindingPriority.Animation);
    }
}
