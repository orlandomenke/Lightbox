using System.Text;
using Lightbox.App.Services;
using Lightbox.Core.Documents;
using Lightbox.Import.Unity;
using static Lightbox.App.Tests.GameLinkWriteBackTests;
using static Lightbox.Raster.Tests.UnityFixture;

namespace Lightbox.App.Tests;

/// <summary>
/// What a hostile document record or a hostile clip can do to timing write-back
/// (S1, the sensitivity review of Q311 stage 1): each guard on the new read of
/// an untrusted <c>.anim</c> that ends in a rename into the game, and that
/// nothing in the project changes when one refuses.
/// </summary>
public class GameLinkTimingHostileTests : IDisposable
{
    private const string Clip = "Assets/Hero/Run.anim";

    private readonly string _backups = Path.Combine(Path.GetTempPath(), "lightbox-wbh-" + System.Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_backups, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private GameWriteBackOptions Options() => new() { BackupDirectory = _backups };

    /// <summary>Hero_1 held a frame longer: a timing change that would be written.</summary>
    private static void Retime(Doc doc)
    {
        var layer = doc.Scene.Layers.First(l => l.Id == doc.GameSource!.Tracks[0].DrawingLayerId);
        layer.Cels.Insert(1, new Cel());
        doc.Scene.FrameCount = layer.Cels.Count;
        foreach (var l in doc.Scene.Layers)
            while (l.Cels.Count < doc.Scene.FrameCount) l.Cels.Add(new Cel());
    }

    /// <summary>Every file under the project and its bytes, to show nothing changed.</summary>
    private static Dictionary<string, byte[]> Snapshot(string root) =>
        Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);

    private static void Unchanged(Dictionary<string, byte[]> before, string root)
    {
        var after = Snapshot(root);
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        foreach (var (f, b) in before) Assert.True(b.AsSpan().SequenceEqual(after[f]), $"{f} changed");
    }

    public static TheoryData<string> RecordClips() => new()
    {
        "../Run.anim",
        "Assets/../../Run.anim",
        "Assets/Hero.png",
        "Assets/Skip~/Run.anim",      // a real clip, in a folder Unity and the scan skip
        "ABSOLUTE",
    };

    [Theory]
    [MemberData(nameof(RecordClips))]
    public void ARecordNamingAClipTheScanDidNotListIsNeverRead(string named)
    {
        using var p = Hero();
        p.Write("Assets/Skip~/Run.anim", File.ReadAllBytes(Path.Combine(p.Root, Clip)));
        var doc = Open(p);
        Retime(doc);
        doc.GameSource!.Clip = named == "ABSOLUTE" ? Path.Combine(p.Root, Clip) : named;
        var before = Snapshot(p.Root);

        var plan = GameLinkWriteBack.Plan(doc, UnityProjectScanner.Scan(p.Root), Options());

        Assert.Equal(GameTimingStatus.NotWritten, plan.Timing.Status);
        Assert.Null(plan.ClipEdit);
        Assert.False(plan.CanWrite);
        Unchanged(before, p.Root);
    }

    [Fact]
    public void AFolderSwappedForAJunctionAfterThePreviewStopsTheWrite()
    {
        using var p = Hero();
        using var outside = new Project();
        var doc = Open(p);
        Retime(doc);
        var plan = GameLinkWriteBack.Plan(doc, UnityProjectScanner.Scan(p.Root), Options());
        Assert.True(plan.CanWrite, plan.Timing.Reason);
        // Assets/Hero becomes a junction to a copy outside the project.
        var hero = Path.Combine(p.Root, "Assets", "Hero");
        var copy = Path.Combine(outside.Root, "Hero");
        Directory.CreateDirectory(copy);
        foreach (var f in Directory.GetFiles(hero)) File.Copy(f, Path.Combine(copy, Path.GetFileName(f)));
        Directory.Delete(hero, recursive: true);
        MakeDirectoryLink(hero, copy);
        var outsideBefore = Snapshot(outside.Root);

        Assert.Throws<GameWriteBackException>(() => GameLinkWriteBack.Write(doc, plan, Options()));

        Unchanged(outsideBefore, outside.Root);
        Directory.Delete(hero);   // the link only, before the project is deleted
    }

    [Fact]
    public void AClipGrownPastTheCapIsNotRead()
    {
        using var p = Hero();
        var doc = Open(p);
        Retime(doc);
        var index = UnityProjectScanner.Scan(p.Root, new UnityScanOptions { MaxFileBytes = 8192 });
        // Grown after the scan: the read that leads to a write has its own cap.
        File.AppendAllText(Path.Combine(p.Root, Clip), new string(' ', 9000) + "\n");
        var before = Snapshot(p.Root);

        var plan = GameLinkWriteBack.Plan(doc, index, Options());

        Assert.Equal(GameTimingStatus.NotWritten, plan.Timing.Status);
        Assert.Contains("larger than", plan.Timing.Reason);
        Assert.False(plan.CanWrite);
        Unchanged(before, p.Root);
    }

    [Fact]
    public void AClipThatIsNotPlainUtf8IsNotRewritten()
    {
        using var p = Hero();
        var full = Path.Combine(p.Root, Clip);
        // A Latin-1 byte in the clip's name: re-encoding would change that line.
        var bytes = File.ReadAllBytes(full);
        var at = Encoding.ASCII.GetString(bytes).IndexOf("m_Name: Run", StringComparison.Ordinal) + "m_Name: R".Length;
        bytes[at] = 0xE9;
        File.WriteAllBytes(full, bytes);
        var doc = Open(p);
        Retime(doc);
        var before = Snapshot(p.Root);

        var plan = GameLinkWriteBack.Plan(doc, UnityProjectScanner.Scan(p.Root), Options());

        Assert.Equal(GameTimingStatus.NotWritten, plan.Timing.Status);
        Assert.Contains("UTF-8", plan.Timing.Reason);
        Assert.False(plan.CanWrite);
        Unchanged(before, p.Root);
    }

    [Fact]
    public void AKeyOffTheGridThatARewriteWouldMoveIsSaidInThePreview()
    {
        // Hero_2 stored at 0.2 s, 2.4 frames in at 12 fps: opening rounds it to
        // frame 3, and a rewrite would put it there for good.
        using var p = Hero(new Key(0, Atlas, 201), new Key(0.2, Atlas, 202), new Key(3 / 12.0, Atlas, 203));
        var doc = Open(p);
        Retime(doc);

        var plan = GameLinkWriteBack.Plan(doc, UnityProjectScanner.Scan(p.Root), Options());

        Assert.Equal(GameTimingStatus.Ready, plan.Timing.Status);
        Assert.Contains(plan.Timing.Changes, c => c.Contains("0.2s") && c.Contains("between frames"));
    }

    // A junction on Windows needs no privilege, where a symbolic link does.
    private static void MakeDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "/c", "mklink", "/J", link, target }) psi.ArgumentList.Add(a);
        using var proc = System.Diagnostics.Process.Start(psi)!;
        proc.WaitForExit();
        Assert.True(Directory.Exists(link), "could not create a junction for the test");
    }
}
