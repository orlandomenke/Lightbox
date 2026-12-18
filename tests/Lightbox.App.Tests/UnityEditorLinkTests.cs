using Lightbox.App.Services;

namespace Lightbox.App.Tests;

/// <summary>
/// Refreshing the open Unity Editor after a write (Q321): through Unity's own
/// CLI, one named menu item, and absent — nothing run, nothing said — whenever
/// there is no CLI or no ready Editor on the linked project. The CLI here is a
/// fake that answers from a script, so the suite never needs Unity; the real
/// path is proved by <see cref="UnityLinkEndToEndTests"/>.
/// </summary>
public class UnityEditorLinkTests
{
    private static readonly string Game = OperatingSystem.IsWindows() ? @"C:\Games\Hero" : "/games/hero";
    private static readonly string Other = OperatingSystem.IsWindows() ? @"C:\Games\SideScroller" : "/games/sidescroller";

    /// <summary>A CLI that records what it was asked and answers from a list.</summary>
    internal sealed class FakeCli(params Func<IReadOnlyList<string>, UnityCliResult>[] answers) : IUnityCli
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<UnityCliResult> Run(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
        {
            Calls.Add(args);
            var i = Calls.Count - 1;
            if (i >= answers.Length) throw new InvalidOperationException("unexpected call: " + string.Join(' ', args));
            return Task.FromResult(answers[i](args));
        }
    }

    private static string Status(params (string Path, string State, int Port)[] editors) =>
        "{\"success\":true,\"command\":\"status\",\"data\":{\"count\":" + editors.Length + ",\"instances\":[" +
        string.Join(",", editors.Select(e =>
            $"{{\"port\":{e.Port},\"projectPath\":{System.Text.Json.JsonSerializer.Serialize(e.Path)},\"pid\":1{e.Port},\"state\":\"{e.State}\"}}")) +
        "]}}";

    private const string MenuOk = "{\"success\":true,\"command\":\"command\",\"data\":{\"result\":\"ok\"}}";

    [Fact]
    public async Task With_no_CLI_nothing_runs_and_nothing_is_said()
    {
        var r = await new UnityCliEditorLink(null).Refresh(Game, TestContext.Current.CancellationToken);

        Assert.Equal(UnityRefreshOutcome.NoEditor, r.Outcome);
        Assert.Null(r.Said);
    }

    [Fact]
    public async Task With_no_Editor_open_only_the_status_is_asked()
    {
        var cli = new FakeCli(_ => new(0, Status()));

        var r = await new UnityCliEditorLink(cli).Refresh(Game, TestContext.Current.CancellationToken);

        Assert.Equal(UnityRefreshOutcome.NoEditor, r.Outcome);
        Assert.Null(r.Said);
        var call = Assert.Single(cli.Calls);
        Assert.Equal("status", call[0]);
    }

    [Fact]
    public async Task An_Editor_on_another_project_is_never_touched()
    {
        var cli = new FakeCli(_ => new(0, Status((Other, "ready", 7800))));

        var r = await new UnityCliEditorLink(cli).Refresh(Game, TestContext.Current.CancellationToken);

        Assert.Equal(UnityRefreshOutcome.NoEditor, r.Outcome);
        Assert.Single(cli.Calls);
    }

    [Fact]
    public async Task A_ready_Editor_on_the_linked_project_is_refreshed_by_the_named_menu_item_and_nothing_else()
    {
        // Another Editor first, so the port is chosen by project, not by order;
        // the linked one written with a trailing separator, as status may.
        var cli = new FakeCli(
            _ => new(0, Status((Other, "ready", 7800), (Game + Path.DirectorySeparatorChar, "ready", 7801))),
            _ => new(0, MenuOk));

        var r = await new UnityCliEditorLink(cli).Refresh(Game, TestContext.Current.CancellationToken);

        Assert.Equal(UnityRefreshOutcome.Refreshed, r.Outcome);
        Assert.Contains("Unity", r.Said);
        Assert.Equal(2, cli.Calls.Count);
        var menu = cli.Calls[1];
        Assert.Equal(["command", "editor", "invoke_menu", "Assets/Refresh"], menu.Take(4));
        Assert.Equal("7801", menu[menu.ToList().IndexOf("--port") + 1]);
        // The one trust rule: no code is ever sent to the Editor.
        Assert.DoesNotContain(cli.Calls.SelectMany(c => c), a => a is "eval" or "eval_file" or "run_script" or "script");
    }

    // ---- the real process -------------------------------------------------------

    [Fact]
    public void The_CLI_is_looked_up_only_in_full_PATH_entries_never_the_current_folder()
    {
        // Relative entries (".", "bin", "relative/dir") resolve against the
        // current folder, so they are skipped whatever that folder holds.
        var name = OperatingSystem.IsWindows() ? "unity.exe" : "unity";
        var bin = Path.Combine(Path.GetTempPath(), "lightbox-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(bin);
        try
        {
            File.WriteAllText(Path.Combine(bin, name), "");
            var sep = Path.PathSeparator;

            Assert.Null(UnityCliProcess.Find($".{sep}{sep}bin{sep}relative{Path.DirectorySeparatorChar}dir", null));
            Assert.Equal(Path.Combine(bin, name), UnityCliProcess.Find($".{sep}{bin}", null)!.Exe);
            Assert.Null(UnityCliProcess.Find("", "relative"));
            Assert.Equal(Path.Combine(bin, "Unity", "bin", name) is var local && File.Exists(local) ? local : null,
                UnityCliProcess.Find("", bin)?.Exe);
        }
        finally
        {
            Directory.Delete(bin, recursive: true);
        }
    }
    [Fact]
    public async Task A_CLI_that_exits_but_leaves_a_child_holding_its_output_still_times_out()
    {
        // The deadline covers the reads too: `start /b` leaves ping running with
        // cmd's stdout, so the pipe stays open after the CLI itself has exited.
        if (!OperatingSystem.IsWindows()) return;
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var clock = System.Diagnostics.Stopwatch.StartNew();

        await Assert.ThrowsAsync<TimeoutException>(() =>
            new UnityCliProcess(cmd).Run(["/c", "start /b ping -n 30 127.0.0.1 & echo {}"], TimeSpan.FromSeconds(2),
                TestContext.Current.CancellationToken));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task A_CLI_that_answers_is_read_back_with_its_exit_code()
    {
        if (!OperatingSystem.IsWindows()) return;
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");

        var r = await new UnityCliProcess(cmd).Run(["/c", "echo {\"success\":true}& exit 3"], TimeSpan.FromSeconds(20),
            TestContext.Current.CancellationToken);

        Assert.Equal(3, r.Code);
        Assert.Contains("success", r.Out);
    }

    [Fact]
    public async Task An_older_Pipeline_package_is_reached_by_the_menu_commands_old_name()
    {
        // Pipeline 0.6 (a game set up before 1.0) calls it `menu`. Only "no such
        // command" moves on to it, and it runs the same fixed menu item.
        var cli = new FakeCli(
            _ => new(0, Status((Game, "ready", 7801))),
            _ => new(UnityCliEditorLink.NoSuchCommand, "No command named 'editor invoke_menu' is available."),
            _ => new(0, MenuOk));

        var r = await new UnityCliEditorLink(cli).Refresh(Game, TestContext.Current.CancellationToken);

        Assert.Equal(UnityRefreshOutcome.Refreshed, r.Outcome);
        Assert.Equal(3, cli.Calls.Count);
        Assert.Equal(["command", "menu", "Assets/Refresh"], cli.Calls[2].Take(3));
    }

    [Fact]
    public async Task An_Editor_with_neither_name_is_said_as_not_refreshed()
    {
        var cli = new FakeCli(
            _ => new(0, Status((Game, "ready", 7801))),
            _ => new(UnityCliEditorLink.NoSuchCommand, ""),
            _ => new(UnityCliEditorLink.NoSuchCommand, ""));

        var r = await new UnityCliEditorLink(cli).Refresh(Game, TestContext.Current.CancellationToken);

        Assert.Equal(UnityRefreshOutcome.Failed, r.Outcome);
        Assert.Equal(3, cli.Calls.Count);
    }

    [Fact]
    public async Task A_refusal_is_not_retried_under_the_old_name()
    {
        var cli = new FakeCli(
            _ => new(0, Status((Game, "ready", 7801))),
            _ => new(5, "{\"success\":false,\"errors\":[{\"message\":\"not found or disabled\"}]}"));

        var r = await new UnityCliEditorLink(cli).Refresh(Game, TestContext.Current.CancellationToken);

        Assert.Equal(UnityRefreshOutcome.Failed, r.Outcome);
        Assert.Equal(2, cli.Calls.Count);
    }

    [Fact]
    public async Task The_project_path_matches_whatever_case_Windows_spells_it_in()
    {
        if (!OperatingSystem.IsWindows()) return;
        var cli = new FakeCli(_ => new(0, Status((Game.ToLowerInvariant(), "ready", 7801))), _ => new(0, MenuOk));

        var r = await new UnityCliEditorLink(cli).Refresh(Game, TestContext.Current.CancellationToken);

        Assert.Equal(UnityRefreshOutcome.Refreshed, r.Outcome);
    }

    [Fact]
    public async Task An_Editor_that_is_not_ready_is_left_alone()
    {
        var cli = new FakeCli(_ => new(0, Status((Game, "compiling", 7801))));

        var r = await new UnityCliEditorLink(cli).Refresh(Game, TestContext.Current.CancellationToken);

        Assert.Equal(UnityRefreshOutcome.NoEditor, r.Outcome);
        Assert.Single(cli.Calls);
    }

    [Theory]
    [InlineData(0, "not json at all")]
    [InlineData(0, "{\"success\":false}")]
    [InlineData(0, "{\"success\":true,\"data\":[]}")]
    [InlineData(3, "")]
    public async Task A_status_that_cannot_be_read_is_no_Editor(int code, string output)
    {
        var cli = new FakeCli(_ => new(code, output));

        var r = await new UnityCliEditorLink(cli).Refresh(Game, TestContext.Current.CancellationToken);

        Assert.Equal(UnityRefreshOutcome.NoEditor, r.Outcome);
        Assert.Null(r.Said);
    }

    [Fact]
    public async Task A_CLI_that_hangs_or_breaks_is_no_Editor_and_never_throws()
    {
        var hangs = new FakeCli(_ => throw new TimeoutException("took too long"));
        Assert.Equal(UnityRefreshOutcome.NoEditor, (await new UnityCliEditorLink(hangs).Refresh(Game, TestContext.Current.CancellationToken)).Outcome);

        var missing = new FakeCli(_ => throw new System.ComponentModel.Win32Exception("gone"));
        Assert.Equal(UnityRefreshOutcome.NoEditor, (await new UnityCliEditorLink(missing).Refresh(Game, TestContext.Current.CancellationToken)).Outcome);
    }

    [Fact]
    public async Task An_Editor_that_refuses_the_refresh_is_said_but_not_thrown()
    {
        var cli = new FakeCli(
            _ => new(0, Status((Game, "ready", 7801))),
            _ => new(1, "{\"success\":false,\"errors\":[{\"message\":\"menu item not found\"}]}"));

        var r = await new UnityCliEditorLink(cli).Refresh(Game, TestContext.Current.CancellationToken);

        Assert.Equal(UnityRefreshOutcome.Failed, r.Outcome);
        Assert.Contains("menu item not found", r.Said);
        Assert.Contains("focus", r.Said);   // and what still happens without it
    }

    [Fact]
    public async Task A_menu_that_times_out_is_said_as_not_refreshed()
    {
        var cli = new FakeCli(
            _ => new(0, Status((Game, "ready", 7801))),
            _ => throw new TimeoutException("took too long"));

        var r = await new UnityCliEditorLink(cli).Refresh(Game, TestContext.Current.CancellationToken);

        Assert.Equal(UnityRefreshOutcome.Failed, r.Outcome);
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative/game")]
    [InlineData("-quit")]
    public async Task A_folder_that_is_not_a_full_path_runs_nothing(string root)
    {
        // The root goes to the CLI as an argument after --project-path; a value
        // the CLI could read as an option of its own never reaches it.
        var cli = new FakeCli();

        var r = await new UnityCliEditorLink(cli).Refresh(root, TestContext.Current.CancellationToken);

        Assert.Equal(UnityRefreshOutcome.NoEditor, r.Outcome);
        Assert.Empty(cli.Calls);
    }

    [Fact]
    public async Task The_status_is_asked_for_this_project_only_in_JSON()
    {
        var cli = new FakeCli(_ => new(0, Status()));

        await new UnityCliEditorLink(cli).Refresh(Game, TestContext.Current.CancellationToken);

        var call = cli.Calls[0];
        Assert.Equal(Game, call[call.ToList().IndexOf("--project-path") + 1]);
        Assert.Equal("json", call[call.ToList().IndexOf("--format") + 1]);
    }
}

