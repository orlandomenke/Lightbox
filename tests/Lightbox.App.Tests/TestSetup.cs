using System.Runtime.CompilerServices;
using Lightbox.App.Services;
using Lightbox.App.ViewModels;

namespace Lightbox.App.Tests;

internal static class TestSetup
{
    /// <summary>Keep the suite away from the artist's real files.</summary>
    [ModuleInitializer]
    internal static void Init()
    {
        MainViewModel.BrushStorePath = Path.Combine(
            Path.GetTempPath(), $"lightbox-test-brushes-{Guid.NewGuid():N}.json");

        // B509: a recovery folder of the suite's own, per process. The default
        // is the artist's, where a run the app left behind made every test that
        // opens the window the app's way wait forever on the recovery dialog —
        // and a test answering Discard would have deleted real unsaved work.
        // Tests that need a crashed run make one under a root of their own
        // (CrashRecoveryTests), and put this back when they are done.
        RecoverySession.DefaultRoot = Path.Combine(
            Path.GetTempPath(), $"lightbox-test-recovery-{Guid.NewGuid():N}");
    }
}
