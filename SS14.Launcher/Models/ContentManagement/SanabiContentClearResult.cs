namespace SS14.Launcher.Models.ContentManagement;

/// <summary>
///     What came of a request to clear all installed server content.
/// </summary>
public enum SanabiContentClearResult
{
    Cleared,

    /// <summary>
    ///     Nothing was removed, the content is (or is about to be) in use by a game.
    /// </summary>
    ClientRunning,

    Failed
}
