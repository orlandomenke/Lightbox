using Lightbox.App.Services;

namespace Lightbox.App.Tests;

/// <summary>
/// B509: the suite reads a recovery folder of its own, never the artist's.
/// </summary>
/// <remarks>
/// <para>
/// Every test that reaches <c>MainWindow.OfferStartScreenAsync</c> — the start
/// screen's tests, and anything else that opens the window the way the app
/// does — first asks <see cref="RecoverySession.FindLeftBehind"/> what a crashed
/// run left. That defaulted to <c>%LOCALAPPDATA%\Lightbox\recovery</c>: the
/// artist's real folder. When the app on that machine had closed uncleanly, the
/// test found the real left-behind document, opened the recovery dialog, and
/// waited on it forever — a headless test has no one to answer a modal. It hung
/// a whole leg of the suite on the owner's machine (2026-12-01), and only some
/// of the time, because other test runs probing the same folder briefly held
/// its lock and made the dead run look alive.
/// </para>
/// <para>
/// Reading is the lesser half. A test that answered that dialog with Discard
/// would delete the artist's unsaved work.
/// </para>
/// </remarks>
public class RecoveryIsolationTests
{
    [Fact]
    public void TheSuiteNeverLooksInTheArtistsRecoveryFolder()
    {
        var artists = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lightbox", "recovery"));
        var root = Path.GetFullPath(RecoverySession.DefaultRoot);

        Assert.False(
            root.StartsWith(artists, StringComparison.OrdinalIgnoreCase),
            $"the tests read the artist's recovery folder: {root}");
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), root, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ALeftBehindRunInTheArtistsFolderIsNotOfferedToATest()
    {
        // What the start screen asks first. With the suite's own empty root,
        // there is nothing to offer whatever the artist's machine holds.
        Assert.Empty(RecoverySession.FindLeftBehind(exceptDir: RecoverySession.Current?.Dir));
    }
}
