using Avalonia.Headless.XUnit;
using Lightbox.App.ViewModels;

namespace Lightbox.App.Tests;

/// <summary>
/// A Krita file reads under the same opening cover as a Lightbox document
/// (Q229): while it reads the window is opening and takes no edits, and the
/// cover comes off whether the read succeeds or is refused (ui-critic, on the
/// Krita importer's review).
/// </summary>
public class KraOpeningCoverTests
{
    [AvaloniaFact]
    public async Task TheWindowIsOpeningForAsLongAsTheReadRuns()
    {
        var vm = new MainViewModel(null);
        using var gate = new ManualResetEventSlim();
        var seen = false;

        var reading = vm.ReadWhileOpeningAsync("Penitent", "Penitent.kra", () =>
        {
            gate.Wait(TimeSpan.FromSeconds(10));
            return 7;
        });
        seen = vm.IsOpeningDocument && vm.OpeningTitle == "Penitent";
        gate.Set();
        var result = await reading;

        Assert.True(seen);
        Assert.Equal(7, result);
        Assert.False(vm.IsOpeningDocument);
    }

    [AvaloniaFact]
    public async Task ARefusedReadTakesTheCoverOffAndReachesTheCaller()
    {
        var vm = new MainViewModel(null);

        await Assert.ThrowsAsync<FormatException>(() =>
            vm.ReadWhileOpeningAsync<int>("Bad", "Bad.kra", () => throw new FormatException("Krita: no")));

        Assert.False(vm.IsOpeningDocument);
        Assert.Empty(vm.OpeningDocuments);
    }
}
