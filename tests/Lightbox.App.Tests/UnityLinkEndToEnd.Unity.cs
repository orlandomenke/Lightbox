using System.Diagnostics;
using System.Text.Json;

namespace Lightbox.App.Tests;

/// <summary>
/// The Unity half of <see cref="UnityLinkEndToEndTests"/>: a real Unity Editor,
/// driven only through Unity's own CLI (<c>unity</c>, 1.1 or later) and its
/// live <c>command script eval</c>. Local-only — see docs/DESIGN-unity-link.md,
/// "The end-to-end test".
/// </summary>
internal sealed class UnityEditorSession : IAsyncDisposable
{
    /// <summary>Opt-in switch: without it the test skips at once, which is what CI sees.</summary>
    public const string OptIn = "LIGHTBOX_UNITY_E2E";

    /// <summary>
    /// Written into the fixture project when this test creates it. A folder
    /// without it is somebody's real game: the test refuses to write into it,
    /// and scripts/unity_e2e.py refuses to delete it.
    /// </summary>
    public const string Marker = ".lightbox-e2e-fixture";

    /// <summary>The Pipeline package the live CLI talks to, pinned rather than whatever the registry has today.</summary>
    private const string PipelineVersion = "1.0.1";

    private readonly string _cli;
    private readonly Action<string> _log;
    private Process? _launched;

    private UnityEditorSession(string cli, string project, string version, Action<string> log)
    {
        _cli = cli;
        Project = project;
        Version = version;
        _log = log;
    }

    /// <summary>The fixture project: generated, never in the repository.</summary>
    public string Project { get; }

    public string Version { get; }

    /// <summary>
    /// Everything the run needs, or the reason it cannot run here — which the
    /// test turns into a skip, never a failure.
    /// </summary>
    public static async Task<(UnityEditorSession? Session, string? Skip)> Find(Action<string> log)
    {
        if (Environment.GetEnvironmentVariable(OptIn) != "1")
            return (null, $"Local-only: set {OptIn}=1 (scripts/unity_e2e.py does) to run it against a real Unity Editor.");

        var cli = FindCli();
        if (cli is null) return (null, "No Unity CLI (`unity`) on PATH or in %LOCALAPPDATA%\\Unity\\bin. Install it from https://unity.com/install.ps1.");
        var probe = new UnityEditorSession(cli, "", "", log);

        var cliVersion = (await probe.Run(TimeSpan.FromSeconds(30), "--version")).Out.Trim();
        if (!System.Version.TryParse(cliVersion.Split('-')[0], out var v) || v < new Version(1, 1))
            return (null, $"The Unity CLI is {cliVersion}; this test needs 1.1 or later (`unity self-update`).");

        var licence = await probe.Json(TimeSpan.FromMinutes(1), "license", "status");
        if (!licence.TryGetProperty("data", out var ld) || !ld.TryGetProperty("active", out var active) || !active.GetBoolean())
            return (null, "No active Unity licence (`unity license status`).");

        var (version, exe) = await probe.PickEditor();
        if (version is null) return (null, "No Unity Editor 6000.5 (Unity 6.5) or later is installed; its live CLI needs one.");

        var project = Environment.GetEnvironmentVariable("LIGHTBOX_UNITY_E2E_PROJECT") is { Length: > 0 } p
            ? Path.GetFullPath(p)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lightbox", "unity-e2e", "LightboxLinkE2E");
        var session = new UnityEditorSession(cli, project, version, log) { _exe = exe };
        return (session, null);
    }

    private string? _exe;

    private static string? FindCli()
    {
        if (Environment.GetEnvironmentVariable("LIGHTBOX_UNITY_CLI") is { Length: > 0 } set && File.Exists(set)) return set;
        var name = OperatingSystem.IsWindows() ? "unity.exe" : "unity";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), name);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Unity", "bin", name);
        return File.Exists(local) ? local : null;
    }

    /// <summary>
    /// The newest installed Unity 6.5+ — a release over a beta — or the one
    /// <c>LIGHTBOX_UNITY_EDITOR_VERSION</c> names.
    /// </summary>
    private async Task<(string? Version, string? Exe)> PickEditor()
    {
        var listing = await Json(TimeSpan.FromMinutes(1), "editors", "--installed");
        var data = listing.GetProperty("data");
        var rows = data.ValueKind == JsonValueKind.Array ? data : data.GetProperty("items");
        var wanted = Environment.GetEnvironmentVariable("LIGHTBOX_UNITY_EDITOR_VERSION");
        var editors = rows.EnumerateArray()
            .Select(e => (Version: e.GetProperty("version").GetString() ?? "", Exe: e.GetProperty("location").GetString() ?? ""))
            .Select(e => (e.Version, e.Exe, Parsed: ParseUnity(e.Version)))
            .Where(e => e.Parsed is not null && (wanted is { Length: > 0 } ? e.Version == wanted : e.Parsed.Value.Number >= new Version(6000, 5)))
            .OrderBy(e => e.Parsed!.Value.Release ? 0 : 1).ThenByDescending(e => e.Parsed!.Value.Number)
            .ToList();
        return editors.Count == 0 ? (null, null) : (editors[0].Version, editors[0].Exe);
    }

    private static (Version Number, bool Release)? ParseUnity(string v)
    {
        // 6000.5.9f1 → 6000.5.9, release; 6000.6.0b9 → 6000.6.0, beta.
        var cut = v.IndexOfAny(['a', 'b', 'f', 'p', 'x']);
        if (cut < 0 || !System.Version.TryParse(v[..cut], out var n)) return null;
        return (n, v[cut] == 'f' || v[cut] == 'p');
    }

    // ---- the editor --------------------------------------------------------------

    /// <summary>
    /// A ready Editor on the fixture project: the one already open on it if
    /// there is one (left open afterwards), otherwise a headless one this run
    /// starts and closes. The project is made the first time, with only the
    /// packages the run needs.
    /// </summary>
    public async Task Start()
    {
        if (Directory.Exists(Project) && Directory.EnumerateFileSystemEntries(Project).Any()
            && !File.Exists(Path.Combine(Project, Marker)))
            throw new InvalidOperationException(
                $"{Project} is not a fixture this test made (it has no {Marker}). The test deletes and rewrites " +
                "Assets/LightboxE2E there, so it never runs on a real game project. Point it at an empty or new folder.");
        if (!File.Exists(Path.Combine(Project, "ProjectSettings", "ProjectVersion.txt")))
        {
            _log($"Creating the fixture project at {Project} (first run only; the first import takes a few minutes).");
            Directory.CreateDirectory(Path.Combine(Project, "Assets"));
            Directory.CreateDirectory(Path.Combine(Project, "Packages"));
            Directory.CreateDirectory(Path.Combine(Project, "ProjectSettings"));
            await File.WriteAllTextAsync(Path.Combine(Project, Marker),
                "Made by Lightbox's UnityLinkEndToEndTests; safe to delete. scripts/unity_e2e.py --fresh rebuilds it.\n");
            // The 2D Sprite package carries the Sprite Editor's data provider,
            // which is how MakeFixture.cs slices the sheet.
            await File.WriteAllTextAsync(Path.Combine(Project, "Packages", "manifest.json"),
                "{\n  \"dependencies\": {\n    \"com.unity.2d.sprite\": \"1.0.0\"\n  }\n}\n");
            await File.WriteAllTextAsync(Path.Combine(Project, "ProjectSettings", "ProjectVersion.txt"), $"m_EditorVersion: {Version}\n");
        }
        if (!File.ReadAllText(Path.Combine(Project, "Packages", "manifest.json")).Contains("com.unity.pipeline"))
            await Json(TimeSpan.FromMinutes(2), "pipeline", "install", "--version", PipelineVersion, "--project-path", Project);

        if (await Ready() is { } pid)
        {
            _log($"Using the Unity Editor already open on the fixture (pid {pid}); it is left open.");
            return;
        }
        Directory.CreateDirectory(Path.Combine(Project, "Logs"));
        var log = Path.Combine(Project, "Logs", "lightbox-e2e-editor.log");
        _log($"Starting a headless Unity {Version} on the fixture (log: {log}).");
        var start = new ProcessStartInfo(_exe!) { UseShellExecute = false, CreateNoWindow = true };
        // No -quit: it stays resident and serves the live CLI until closed.
        foreach (var a in new[] { "-batchmode", "-projectPath", Project, "-logFile", log }) start.ArgumentList.Add(a);
        _launched = Process.Start(start) ?? throw new InvalidOperationException("Unity did not start.");
        var status = await Json(TimeSpan.FromMinutes(16), "status", "--until-ready", "--project-path", Project, "--timeout", "900");
        if (!status.GetProperty("success").GetBoolean())
            throw new InvalidOperationException($"The Unity Editor never became ready; see {log}.\n{status}");
    }

    private async Task<int?> Ready()
    {
        var status = await Json(TimeSpan.FromSeconds(30), "status", "--project-path", Project);
        if (!status.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("instances", out var instances)) return null;
        foreach (var i in instances.EnumerateArray())
            if (i.GetProperty("state").GetString() == "ready") return i.GetProperty("pid").GetInt32();
        return null;
    }

    /// <summary>
    /// Runs a C# file inside the Editor (Roslyn script mode) and returns what
    /// it returned, unwrapped to a string.
    /// </summary>
    public async Task<string> Eval(string file, IReadOnlyDictionary<string, string>? args = null)
    {
        // `script eval --file` takes no arguments, so they go in a file the
        // script reads: Temp/ is the project's own scratch folder.
        if (args is not null)
        {
            Directory.CreateDirectory(Path.Combine(Project, "Temp"));
            await File.WriteAllLinesAsync(Path.Combine(Project, "Temp", "lightbox-e2e-params.txt"),
                args.Select(kv => $"{kv.Key}={kv.Value}"));
        }
        var (code, stdout, stderr) = await Run(TimeSpan.FromMinutes(5),
            "command", "script", "eval", "--file", file, "--timeout", "240",
            "--project-path", Project, "--caller", "plugin", "--skill", "lightbox-unity-e2e", "--format", "json");
        if (code != 0) throw new InvalidOperationException($"script eval {Path.GetFileName(file)} failed (exit {code}):\n{stdout}\n{stderr}");
        // A streamed command prints its own result: here one JSON string.
        using var doc = JsonDocument.Parse(stdout);
        return doc.RootElement.ValueKind == JsonValueKind.String ? doc.RootElement.GetString()! : doc.RootElement.GetRawText();
    }

    /// <summary>Asks Unity to pick up changed files the way the Editor does when it regains focus.</summary>
    public async Task Refresh()
    {
        var said = await EvalCode("UnityEditor.AssetDatabase.Refresh(UnityEditor.ImportAssetOptions.ForceSynchronousImport); return \"refreshed\";");
        if (!said.Contains("refreshed")) throw new InvalidOperationException("Unity did not confirm the refresh: " + said);
    }

    /// <summary>
    /// Waits out a script compile and domain reload — after a refresh that
    /// brought in a new script, the next eval would otherwise land mid-reload.
    /// </summary>
    public async Task UntilReady()
    {
        var status = await Json(TimeSpan.FromMinutes(6), "status", "--until-ready", "--project-path", Project, "--timeout", "300");
        if (!status.GetProperty("success").GetBoolean())
            throw new InvalidOperationException($"The Unity Editor did not come back ready: {status}");
    }

    public async Task<string> EvalCode(string code)
    {
        var (exit, stdout, stderr) = await Run(TimeSpan.FromMinutes(5),
            "command", "script", "eval", code, "--timeout", "240",
            "--project-path", Project, "--caller", "plugin", "--skill", "lightbox-unity-e2e", "--format", "json");
        if (exit != 0) throw new InvalidOperationException($"script eval failed (exit {exit}):\n{stdout}\n{stderr}");
        return stdout;
    }

    public async ValueTask DisposeAsync()
    {
        if (_launched is null) return;
        _log("Closing the headless Unity Editor this run started.");
        try
        {
            await Run(TimeSpan.FromMinutes(2), "close", Project, "--timeout", "60", "--force");
        }
        finally
        {
            if (!_launched.HasExited)
            {
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try { await _launched.WaitForExitAsync(wait.Token); }
                catch (OperationCanceledException) { _launched.Kill(entireProcessTree: true); }
            }
            _launched.Dispose();
        }
    }

    // ---- the CLI ---------------------------------------------------------------

    private async Task<JsonElement> Json(TimeSpan timeout, params string[] args)
    {
        var (_, stdout, stderr) = await Run(timeout, [.. args, "--format", "json"]);
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"unity {string.Join(' ', args)} did not answer in JSON:\n{stdout}\n{stderr}");
        }
    }

    /// <summary>
    /// One CLI call. Stdout and stderr are read apart: the CLI's JSON is on
    /// stdout alone, and stderr carries hints a parser must never see.
    /// </summary>
    private async Task<(int Code, string Out, string Err)> Run(TimeSpan timeout, params string[] args)
    {
        var start = new ProcessStartInfo(_cli)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) start.ArgumentList.Add(a);
        start.Environment["UNITY_NON_INTERACTIVE"] = "1";
        start.Environment["UNITY_NO_BANNER"] = "1";
        start.Environment["UNITY_NO_PAGER"] = "1";
        start.Environment["UNITY_NO_AGENT_HINTS"] = "1";
        start.Environment["UNITY_NO_UPDATE_CHECK"] = "1";
        using var p = Process.Start(start) ?? throw new InvalidOperationException("The Unity CLI did not start.");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            p.Kill(entireProcessTree: true);
            throw new TimeoutException($"unity {string.Join(' ', args)} took longer than {timeout}.");
        }
        return (p.ExitCode, await stdout, await stderr);
    }
}
