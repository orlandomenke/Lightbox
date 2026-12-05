using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Lightbox.App.Services;

/// <summary>What became of asking the open Unity Editor to pick up a write.</summary>
public enum UnityRefreshOutcome
{
    /// <summary>No CLI, no Editor on the linked project, or none ready: no connection, and nothing to say.</summary>
    NoEditor,

    /// <summary>The Editor on the linked project reimported what changed.</summary>
    Refreshed,

    /// <summary>An Editor was there and did not refresh. Said, never thrown: the write itself stands.</summary>
    Failed,
}

/// <param name="Said">The sentence for the dialog's result line; null when there is nothing to say.</param>
public sealed record UnityRefresh(UnityRefreshOutcome Outcome, string? Said)
{
    public static readonly UnityRefresh None = new(UnityRefreshOutcome.NoEditor, null);

    public static readonly UnityRefresh Done = new(UnityRefreshOutcome.Refreshed, "The open Unity Editor has picked it up.");

    public static UnityRefresh Refused(string why) => new(UnityRefreshOutcome.Failed,
        $"Unity is open on this project but did not refresh ({why}); it picks the change up when its window has focus.");
}

/// <summary>
/// The live half of the Unity link (Q321): after Lightbox writes into a game,
/// the Unity Editor open on that game reimports at once rather than when its
/// window next has focus. Behind an interface so the suite never needs Unity.
/// </summary>
public interface IUnityEditorLink
{
    /// <summary>
    /// Asks the Editor open on <paramref name="gameRoot"/> to refresh. Never
    /// throws: with no Editor the answer is <see cref="UnityRefresh.None"/>.
    /// </summary>
    Task<UnityRefresh> Refresh(string gameRoot, CancellationToken ct = default);
}

/// <summary>How the dialogs that write into a game tell Unity (Q321: the refresh follows the write).</summary>
public static class UnityEditorLinkExtensions
{
    /// <summary>
    /// Refreshes the Editor after a write that changed files, and returns the
    /// sentence to add to the result line — null when there is no Editor, or no
    /// link. Whatever the link does, the write that already happened stands.
    /// </summary>
    public static async Task<UnityRefresh> AfterWrite(this IUnityEditorLink? link, string gameRoot)
    {
        if (link is null) return UnityRefresh.None;
        try
        {
            return await link.Refresh(gameRoot);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return UnityRefresh.None;
        }
    }
}

/// <summary>One CLI call's exit code and standard output (its JSON; stderr is never parsed).</summary>
public sealed record UnityCliResult(int Code, string Out);

/// <summary>Unity's command-line tool, as a seam: the process in the app, a script in the tests.</summary>
public interface IUnityCli
{
    Task<UnityCliResult> Run(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct);
}

/// <summary>
/// <see cref="IUnityEditorLink"/> through Unity's own CLI (<c>unity</c> 1.1+), which
/// reaches a running Editor through Unity's Pipeline package in the game project.
/// </summary>
/// <remarks>
/// <para>
/// <b>Two calls, both fixed.</b> <c>unity status --project-path &lt;game&gt;</c>
/// finds a ready Editor on exactly this project; then
/// <c>unity command menu "Assets/Refresh" --port &lt;its port&gt;</c> runs
/// Unity's own <i>Assets ▸ Refresh</i> in it. No C# is ever sent (no
/// <c>eval</c>, no <c>run_script</c>): the only things that vary are the
/// game's folder and a port number read back from the CLI, and both travel as
/// separate process arguments, never through a shell or into code (Q321).
/// </para>
/// <para>
/// <b>Absent by default.</b> No CLI, no Editor, an Editor on another project, one
/// still compiling, a CLI that hangs or answers nonsense — all of these are
/// <see cref="UnityRefreshOutcome.NoEditor"/>, which the dialogs show as
/// nothing at all.
/// </para>
/// </remarks>
public sealed class UnityCliEditorLink(IUnityCli? cli) : IUnityEditorLink
{
    /// <summary>The menu item run in the Editor: Unity's own, and the only one.</summary>
    public const string RefreshMenu = "Assets/Refresh";

    /// <summary>
    /// The Pipeline command that runs a menu item: <c>editor invoke_menu</c> from
    /// 1.0, <c>menu</c> before it (0.6, as in a game made earlier). Fixed names.
    /// </summary>
    internal static readonly string[][] MenuCommand = [["editor", "invoke_menu"], ["menu"]];

    /// <summary>The CLI's exit code for "this Editor has no command by that name".</summary>
    internal const int NoSuchCommand = 13;

    /// <summary>`unity status` was measured at 13 s on a busy machine (it probes every Editor it knows); 15 s timed out in the E2E.</summary>
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RefreshTimeout = TimeSpan.FromSeconds(90);

    private readonly IUnityCli? _cli = cli;

    /// <summary>The link the application uses: the CLI on this machine, if it has one.</summary>
    public static UnityCliEditorLink Shared { get; } = new(UnityCliProcess.Find());

    public async Task<UnityRefresh> Refresh(string gameRoot, CancellationToken ct = default)
    {
        // A full path only: anything else could read as an option of the CLI's own.
        if (_cli is null || string.IsNullOrWhiteSpace(gameRoot) || !Path.IsPathFullyQualified(gameRoot)) return UnityRefresh.None;
        int port;
        try
        {
            var status = await _cli.Run(["status", "--project-path", gameRoot, "--format", "json"], StatusTimeout, ct);
            if (status.Code != 0 || ReadyPort(status.Out, gameRoot) is not { } found) return UnityRefresh.None;
            port = found;
        }
        catch (Exception e) when (e is TimeoutException or Win32Exception or IOException or InvalidOperationException)
        {
            return UnityRefresh.None;
        }

        try
        {
            UnityCliResult menu = new(NoSuchCommand, "");
            // The same command under each name the Pipeline package has had;
            // the next is tried only when this Editor has no command by that name.
            foreach (var name in MenuCommand)
            {
                menu = await _cli.Run(
                    ["command", .. name, RefreshMenu, "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                     "--timeout", "60", "--format", "json"],
                    RefreshTimeout, ct);
                if (menu.Code != NoSuchCommand) break;
            }
            return Succeeded(menu) ? UnityRefresh.Done : UnityRefresh.Refused(Why(menu));
        }
        catch (Exception e) when (e is TimeoutException or Win32Exception or IOException or InvalidOperationException)
        {
            return UnityRefresh.Refused(e is TimeoutException ? "it did not answer in time" : "the Unity CLI stopped");
        }
    }

    /// <summary>The port of a ready Editor whose project is exactly <paramref name="gameRoot"/>.</summary>
    internal static int? ReadyPort(string statusJson, string gameRoot)
    {
        try
        {
            using var doc = JsonDocument.Parse(statusJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("success", out var ok) || ok.ValueKind != JsonValueKind.True
                || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("instances", out var instances) || instances.ValueKind != JsonValueKind.Array)
                return null;
            var want = Normal(gameRoot);
            foreach (var i in instances.EnumerateArray())
            {
                if (i.ValueKind != JsonValueKind.Object) continue;
                var path = i.TryGetProperty("projectPath", out var pp) && pp.ValueKind == JsonValueKind.String ? pp.GetString()
                    : i.TryGetProperty("project", out var pr) && pr.ValueKind == JsonValueKind.String ? pr.GetString() : null;
                if (path is null || !Path.IsPathFullyQualified(path) || !SamePath(Normal(path), want)) continue;
                if (!i.TryGetProperty("state", out var state) || state.GetString() != "ready") continue;
                if (i.TryGetProperty("port", out var port) && port.ValueKind == JsonValueKind.Number
                    && port.TryGetInt32(out var p) && p is > 0 and < 65536)
                    return p;
            }
            return null;
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private static string Normal(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool SamePath(string a, string b) =>
        string.Equals(a, b, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool Succeeded(UnityCliResult r)
    {
        if (r.Code != 0) return false;
        try
        {
            using var doc = JsonDocument.Parse(r.Out);
            // A streamed command may print its bare result; an envelope says success itself.
            return doc.RootElement.ValueKind != JsonValueKind.Object
                   || !doc.RootElement.TryGetProperty("success", out var ok)
                   || ok.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return true; }   // exit 0 is the CLI's own word
    }

    /// <summary>The Editor's own reason, short, or the exit code when it gave none.</summary>
    private static string Why(UnityCliResult r)
    {
        try
        {
            using var doc = JsonDocument.Parse(r.Out);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
                foreach (var e in errors.EnumerateArray())
                    if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("message", out var m) && m.GetString() is { Length: > 0 } said)
                        return said.Length > 160 ? said[..160] + "…" : said;
        }
        catch (JsonException) { }
        return $"the Unity CLI exited with {r.Code}";
    }
}


/// <summary>The real <c>unity</c> executable, run without a shell.</summary>
public sealed class UnityCliProcess(string exe) : IUnityCli
{
    /// <summary>
    /// Lightbox's own provider keys. The CLI has no use for them, so they are
    /// taken out of its environment, as the Claude CLI's key is.
    /// </summary>
    internal static readonly string[] Scrubbed = ["ANTHROPIC_API_KEY", "OPENAI_API_KEY", "OPENROUTER_API_KEY"];

    public string Exe { get; } = exe;

    /// <summary>
    /// The CLI on PATH, or where Unity's installer puts it
    /// (<c>%LOCALAPPDATA%\Unity\bin</c>); null when there is none.
    /// </summary>
    public static UnityCliProcess? Find() =>
        Find(Environment.GetEnvironmentVariable("PATH"), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    /// <summary>
    /// The lookup itself. A PATH entry that is not a full path (empty, <c>.</c>,
    /// or relative) is skipped, so the current folder is never searched.
    /// </summary>
    internal static UnityCliProcess? Find(string? path, string? localAppData)
    {
        var name = OperatingSystem.IsWindows() ? "unity.exe" : "unity";
        foreach (var dir in (path ?? "").Split(Path.PathSeparator))
        {
            try
            {
                if (dir.Trim() is not { Length: > 0 } d || !Path.IsPathFullyQualified(d)) continue;
                var candidate = Path.Combine(d, name);
                if (File.Exists(candidate)) return new UnityCliProcess(candidate);
            }
            catch (ArgumentException) { }
        }
        if (localAppData is not { Length: > 0 } || !Path.IsPathFullyQualified(localAppData)) return null;
        var local = Path.Combine(localAppData, "Unity", "bin", name);
        return File.Exists(local) ? new UnityCliProcess(local) : null;
    }

    public async Task<UnityCliResult> Run(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var start = new ProcessStartInfo(Exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,   // so a prompt reads end-of-file instead of waiting
            CreateNoWindow = true,
        };
        foreach (var a in args) start.ArgumentList.Add(a);
        foreach (var key in Scrubbed) start.Environment.Remove(key);
        start.Environment["UNITY_NON_INTERACTIVE"] = "1";
        start.Environment["UNITY_NO_BANNER"] = "1";
        start.Environment["UNITY_NO_PAGER"] = "1";
        start.Environment["UNITY_NO_AGENT_HINTS"] = "1";
        start.Environment["UNITY_NO_UPDATE_CHECK"] = "1";
        using var p = Process.Start(start) ?? throw new InvalidOperationException("The Unity CLI did not start.");
        p.StandardInput.Close();
        // One deadline covers the whole run, the reads included. A helper the
        // CLI leaves behind that still holds its pipes would otherwise keep the
        // reads (and the dialog waiting on them) open after the CLI has exited.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var stdout = p.StandardOutput.ReadToEndAsync(cts.Token);
        var stderr = p.StandardError.ReadToEndAsync(cts.Token);   // drained so a full pipe never blocks it; never parsed
        try
        {
            await p.WaitForExitAsync(cts.Token);
            await Task.WhenAll(stdout, stderr).WaitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Only the CLI itself is stopped. A helper it started that outlives
            // it is the CLI's to stop; the dialog no longer waits on it either way.
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException($"unity {args[0]} took longer than {timeout.TotalSeconds:0} s.");
        }
        return new UnityCliResult(p.ExitCode, await stdout);
    }
}
