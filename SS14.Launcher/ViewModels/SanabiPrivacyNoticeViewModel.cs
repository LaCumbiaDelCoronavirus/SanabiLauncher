using Sanabi.Framework.Data;
using SS14.Launcher.Models.Data;
using SS14.Launcher.ViewModels.Login;

namespace SS14.Launcher.ViewModels;

/// <summary>
///     The one-time, first-launch privacy notice. Shown as a <see cref="MainWindowViewModel.OverlayViewModel"/>
///         overlay until the user acknowledges it, after which <see cref="SanabiCVars.PrivacyNoticeAcknowledged"/>
///         keeps it from reappearing. The actual text lives in <c>sanabi.ftl</c> (en-US + ru); this just owns the
///         dismiss action.
/// </summary>
public sealed class SanabiPrivacyNoticeViewModel : ViewModelBase
{
    private readonly IErrorOverlayOwner _parent;
    private readonly DataManager _cfg;

    public SanabiPrivacyNoticeViewModel(IErrorOverlayOwner parent, DataManager cfg)
    {
        _parent = parent;
        _cfg = cfg;
    }

    public void Ok()
    {
        _cfg.SetCVar(SanabiCVars.PrivacyNoticeAcknowledged, true);
        _cfg.CommitConfig();
        _parent.OverlayOk();
    }
}
