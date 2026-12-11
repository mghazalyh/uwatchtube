using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using UWatchTube.Api;

namespace UWatchTube.ApiTests;

/// <summary>Opencode shell: token gate, sessions, prompt lifecycle. No real binary.</summary>
public sealed class OpencodeShellTests
{
    private sealed class FakeBackend : IOpencodeBackend
    {
        public Func<OpencodeRunSpec, Action<string>, Task<OpencodeRun>>? OnStart { get; set; }
        public OpencodeRunSpec? LastSpec { get; private set; }
        public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<string>>(["opencode/m-x", "other/m-y"]);
        public Task<IReadOnlyList<string>> ListAgentsAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<string>>(["build", "plan"]);
        public Task<IReadOnlyList<string>> RawSessionListAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<string>>([
                "[opencode-mobile] v1.4.0",
                "[",
                """  { "id": "ses_abc123", "title": "Take over uwatchtube", "updated": 1790412927255, "projectId": "global" },""",
                """  { "id": "ses_def456", "title": "Other thing", "updated": 1790346691108, "projectId": "global" }""",
                "]",
            ]);
        public Task<OpencodeRun> StartRunAsync(OpencodeRunSpec spec, Action<string> onLine, CancellationToken ct)
        {
            LastSpec = spec;
            return OnStart!(spec, onLine);
        }
    }

    private static (OpencodeController ctl, FakeBackend backend, OpencodeRunner runner) Setup(string? token)
    {
        var statePath = Path.Combine(Path.GetTempPath(), $"uwt-shell-test-{Guid.NewGuid():N}.json");
        var dict = new Dictionary<string, string?> { ["UWatchTube:OpencodeStatePath"] = statePath };
        if (token is not null) dict["UWatchTube:OpencodeToken"] = token;
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
        var backend = new FakeBackend();
        var runner = new OpencodeRunner(backend, cfg, NullLogger<OpencodeRunner>.Instance);
        var ctl = new OpencodeController(runner, NullLogger<OpencodeController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        return (ctl, backend, runner);
    }

    private static void WithToken(OpencodeController ctl, string token) =>
        ctl.HttpContext.Request.Headers["X-Opencode-Token"] = token;

    private static T Unwrap<T>(ActionResult<object> res) => Assert.IsType<T>(res.Result);
    private static T Unwrap<T>(ActionResult res) => Assert.IsType<T>(res);

    [Fact]
    public async Task Disabled_When_No_Token_Configured()
    {
        var (ctl, _, _) = Setup(null);
        var status = Unwrap<OkObjectResult>(ctl.Status());
        Assert.False((bool)status.Value!.GetType().GetProperty("enabled")!.GetValue(status.Value)!);
        Assert.IsType<NotFoundResult>(await ctl.Models(CancellationToken.None));
        Assert.IsType<NotFoundResult>(ctl.Sessions());
    }

    [Fact]
    public async Task Wrong_Token_Is_401_Right_Token_Works()
    {
        var (ctl, _, _) = Setup("secret");
        WithToken(ctl, "wrong");
        Assert.IsType<UnauthorizedObjectResult>(await ctl.Models(CancellationToken.None));
        WithToken(ctl, "secret");
        var ok = Unwrap<OkObjectResult>(await ctl.Models(CancellationToken.None));
        var json = JsonSerializer.Serialize(ok.Value);
        Assert.Contains("opencode/m-x", json);
        var agents = Unwrap<OkObjectResult>(await ctl.Agents(CancellationToken.None));
        Assert.Contains("build", JsonSerializer.Serialize(agents.Value));
    }

    [Fact]
    public void Session_Lifecycle_Prompt_Validation_And_Busy_Conflict()
    {
        var (ctl, backend, _) = Setup("secret");
        WithToken(ctl, "secret");
        var created = Unwrap<OkObjectResult>(ctl.CreateSession(
            new CreateOpencodeSessionRequest("opencode/m-x", "plan", "high", "T1")));
        var id = (Guid)created.Value!.GetType().GetProperty("id")!.GetValue(created.Value)!;

        // Empty prompt rejected.
        Assert.IsType<BadRequestObjectResult>(ctl.Prompt(id, new OpencodePromptRequest("  ")));
        Assert.IsType<NotFoundResult>(ctl.Prompt(Guid.NewGuid(), new OpencodePromptRequest("hi")));

        // First prompt accepted; second while busy conflicts.
        var tcs = new TaskCompletionSource<int>();
        backend.OnStart = (_, onLine) =>
        {
            onLine("{\"type\":\"step_start\",\"sessionID\":\"ses_1\",\"part\":{\"type\":\"step-start\"}}");
            onLine("{\"type\":\"text\",\"sessionID\":\"ses_1\",\"part\":{\"type\":\"text\",\"text\":\"hello\"}}");
            return Task.FromResult(new OpencodeRun { Completion = tcs.Task });
        };
        var acc = Unwrap<AcceptedResult>(ctl.Prompt(id, new OpencodePromptRequest("do things")));
        Assert.NotNull(acc.Value);
        Assert.IsType<ConflictObjectResult>(ctl.Prompt(id, new OpencodePromptRequest("again")));
        // Run start timestamp is exposed while busy.
        var busy = Unwrap<OkObjectResult>(ctl.GetSession(id));
        Assert.Equal("running", (string)busy.Value!.GetType().GetProperty("status")!.GetValue(busy.Value)!);
        Assert.NotNull(busy.Value.GetType().GetProperty("runStartedAtUtc")!.GetValue(busy.Value));

        // Spec carries session options and workdir default.
        Assert.Equal("opencode/m-x", backend.LastSpec!.Model);
        Assert.Equal("plan", backend.LastSpec.Agent);
        Assert.Equal("high", backend.LastSpec.Variant);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "uwatchtube", "uwatchtube"), backend.LastSpec.Workdir);

        // Finishing the run releases the session; transcript kept the text.
        tcs.SetResult(0);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            var got = Unwrap<OkObjectResult>(ctl.GetSession(id));
            return (string)got.Value!.GetType().GetProperty("status")!.GetValue(got.Value)! == "idle";
        }, TimeSpan.FromSeconds(5)));
        var full = Unwrap<OkObjectResult>(ctl.GetSession(id));
        Assert.Contains("hello", JsonSerializer.Serialize(full.Value));
        Assert.Contains("working", JsonSerializer.Serialize(full.Value));

        // Second prompt continues the same opencode session.
        backend.OnStart = (_, _) => Task.FromResult(new OpencodeRun { Completion = Task.FromResult(0) });
        ctl.Prompt(id, new OpencodePromptRequest("follow-up"));
        Assert.Equal("ses_1", backend.LastSpec!.ContinueSessionId);

        Assert.IsType<OkObjectResult>(ctl.Stop(id));
        Assert.IsType<OkObjectResult>(ctl.Delete(id));
        Assert.IsType<NotFoundResult>(ctl.GetSession(id));
    }

    [Fact]
    public async Task Attach_Parses_Available_Forks_And_Survives_Restart()
    {
        var (ctl, backend, runner) = Setup("secret");
        WithToken(ctl, "secret");

        var avail = Unwrap<OkObjectResult>(await ctl.AvailableSessions(CancellationToken.None));
        var availJson = JsonSerializer.Serialize(avail.Value);
        Assert.Contains("ses_abc123", availJson);
        Assert.Contains("Take over uwatchtube", availJson);
        Assert.Contains("1790412927255", availJson);

        // Table fallback still parses when JSON is absent.
        var table = OpencodeRunner.ParseSessionList([
            "Session ID   Title   Updated",
            "ses_x1  Some title here  4:42 PM",
            "not-a-session line",
        ]);
        Assert.Single(table);
        Assert.Equal("ses_x1", table[0].Id);
        Assert.Equal("Some title here", table[0].Title);

        // Bad id rejected.
        Assert.IsType<BadRequestObjectResult>(ctl.AttachSession(new AttachOpencodeSessionRequest("nope", true, null)));

        // Attach with fork: first prompt forks, run adopts the new ses id.
        var attached = Unwrap<OkObjectResult>(ctl.AttachSession(new AttachOpencodeSessionRequest("ses_abc123", true, "My attach")));
        var id = (Guid)attached.Value!.GetType().GetProperty("id")!.GetValue(attached.Value)!;
        backend.OnStart = (_, onLine) =>
        {
            onLine("{\"type\":\"text\",\"sessionID\":\"ses_forked999\",\"part\":{\"type\":\"text\",\"text\":\"hi from fork\"}}");
            return Task.FromResult(new OpencodeRun { Completion = Task.FromResult(0) });
        };
        Unwrap<AcceptedResult>(ctl.Prompt(id, new OpencodePromptRequest("continue it")));
        Assert.True(backend.LastSpec!.Fork);
        Assert.Equal("ses_abc123", backend.LastSpec.ContinueSessionId);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            var got = Unwrap<OkObjectResult>(ctl.GetSession(id));
            return (string)got.Value!.GetType().GetProperty("status")!.GetValue(got.Value)! == "idle";
        }, TimeSpan.FromSeconds(5)));
        var full = JsonSerializer.Serialize(Unwrap<OkObjectResult>(ctl.GetSession(id)).Value);
        Assert.Contains("ses_forked999", full);
        Assert.Contains("hi from fork", full);

        // Attach without fork: direct continue, no --fork flag.
        var direct = Unwrap<OkObjectResult>(ctl.AttachSession(new AttachOpencodeSessionRequest("ses_def456", false, null)));
        var did = (Guid)direct.Value!.GetType().GetProperty("id")!.GetValue(direct.Value)!;
        backend.OnStart = (_, _) => Task.FromResult(new OpencodeRun { Completion = Task.FromResult(0) });
        Unwrap<AcceptedResult>(ctl.Prompt(did, new OpencodePromptRequest("go")));
        Assert.False(backend.LastSpec!.Fork);

        // New runner on the same state file restores both sessions idle with transcripts.
        // State persistence is asynchronous; wait for both sessions to be
        // durably written before constructing the second runner.
        Assert.True(SpinWait.SpinUntil(() =>
            File.Exists(StatePathOf(runner)) && runner.ListSessions().Count == 2,
            TimeSpan.FromSeconds(5)), "session state was not persisted");
        var cfg2 = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["UWatchTube:OpencodeToken"] = "secret",
            ["UWatchTube:OpencodeStatePath"] = StatePathOf(runner),
        }).Build();
        // The state file is written asynchronously; a partially flushed file makes
        // the fresh runner load nothing. Retry construction (as a restart would)
        // instead of asserting on a single read.
        OpencodeRunner? runner2 = null;
        Assert.True(SpinWait.SpinUntil(() =>
        {
            runner2 = new OpencodeRunner(backend, cfg2, NullLogger<OpencodeRunner>.Instance);
            return runner2.ListSessions().Count == 2;
        }, TimeSpan.FromSeconds(10)), "second runner never loaded both sessions");
        Assert.Equal(2, runner2!.ListSessions().Count);
        var restored = runner2.ListSessions().Select(s => JsonSerializer.Serialize(s)).ToList();
        Assert.All(restored, j => Assert.DoesNotContain("\"status\":\"running\"", j));
    }

    private static string StatePathOf(OpencodeRunner runner)
    {
        var f = typeof(OpencodeRunner).GetField("_statePath", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return (string)f.GetValue(runner)!;
    }
}
