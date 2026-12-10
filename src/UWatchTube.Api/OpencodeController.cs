using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Mvc;

namespace UWatchTube.Api;

/// <summary>In-app opencode shell: token-gated sessions that spawn
/// <c>opencode run --format json</c> in the repo workdir, relayed to the
/// frontend over SSE. The token is the entire security boundary (this is
/// shell-equivalent access), so every endpoint 404s unless a token is
/// configured, and 401s on mismatch.</summary>
[ApiController]
[Route("api/v1/opencode")]
public sealed class OpencodeController : ControllerBase
{
    private readonly OpencodeRunner _runner;
    private readonly ILogger<OpencodeController> _logger;

    public OpencodeController(OpencodeRunner runner, ILogger<OpencodeController> logger)
    {
        _runner = runner;
        _logger = logger;
    }

    /// <summary>Ungated feature flag only — reveals nothing else.</summary>
    [HttpGet("status")]
    public ActionResult<object> Status() => Ok(new { enabled = _runner.TokenConfigured });

    private bool Authorized()
    {
        if (!_runner.TokenConfigured) return false;
        var provided = Request.Headers["X-Opencode-Token"].FirstOrDefault()
            ?? Request.Query["token"].FirstOrDefault()
            ?? string.Empty;
        return _runner.CheckToken(provided);
    }

    private ActionResult Gate() => _runner.TokenConfigured
        ? Unauthorized(new { message = "Bad or missing opencode token." })
        : NotFound();

    [HttpGet("models")]
    public async Task<ActionResult> Models(CancellationToken ct)
    {
        if (!Authorized()) return Gate();
        try { return Ok(await _runner.ListModelsAsync(ct)); }
        catch (Exception ex) { _logger.LogError(ex, "opencode models failed"); throw; }
    }

    [HttpGet("agents")]
    public async Task<ActionResult> Agents(CancellationToken ct)
    {
        if (!Authorized()) return Gate();
        try { return Ok(await _runner.ListAgentsAsync(ct)); }
        catch (Exception ex) { _logger.LogError(ex, "opencode agents failed"); throw; }
    }

    [HttpGet("sessions")]
    public ActionResult Sessions()
    {
        if (!Authorized()) return Gate();
        return Ok(_runner.ListSessions());
    }

    [HttpPost("sessions")]
    public ActionResult CreateSession([FromBody] CreateOpencodeSessionRequest req)
    {
        if (!Authorized()) return Gate();
        return Ok(_runner.CreateSession(req?.Model, req?.Agent, req?.Variant, req?.Title));
    }

    /// <summary>On-disk opencode sessions (opencode persists every session).</summary>
    [HttpGet("sessions/available")]
    public async Task<ActionResult> AvailableSessions(CancellationToken ct)
    {
        if (!Authorized()) return Gate();
        try { return Ok(await _runner.ListAvailableSessionsAsync(ct)); }
        catch (Exception ex) { _logger.LogError(ex, "opencode available sessions failed"); throw; }
    }

    /// <summary>Attach a persisted opencode session. Fork (default) clones it so
    /// the original — possibly live — is never driven from two places.</summary>
    [HttpPost("sessions/attach")]
    public ActionResult AttachSession([FromBody] AttachOpencodeSessionRequest req)
    {
        if (!Authorized()) return Gate();
        if (req is null || string.IsNullOrWhiteSpace(req.OpencodeSessionId))
            return BadRequest(new { message = "opencodeSessionId is required." });
        try { return Ok(_runner.AttachSession(req.OpencodeSessionId.Trim(), req.Fork, req.Title)); }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
    }

    [HttpGet("sessions/{id:guid}")]
    public ActionResult GetSession(Guid id)
    {
        if (!Authorized()) return Gate();
        return _runner.TryGet(id, out var s) ? Ok(s.ToDto()) : NotFound();
    }

    [HttpPost("sessions/{id:guid}/prompt")]
    public ActionResult Prompt(Guid id, [FromBody] OpencodePromptRequest req)
    {
        if (!Authorized()) return Gate();
        if (req is null || string.IsNullOrWhiteSpace(req.Text))
            return BadRequest(new { message = "Prompt text is required." });
        if (!_runner.TryGet(id, out var s)) return NotFound();
        try { return Accepted(_runner.StartPrompt(s, req.Text.Trim())); }
        catch (InvalidOperationException ex) { return Conflict(new { message = ex.Message }); }
    }

    [HttpPost("sessions/{id:guid}/stop")]
    public ActionResult Stop(Guid id)
    {
        if (!Authorized()) return Gate();
        if (!_runner.TryGet(id, out var s)) return NotFound();
        _runner.Stop(s);
        return Ok(new { stopped = true });
    }

    [HttpDelete("sessions/{id:guid}")]
    public ActionResult Delete(Guid id)
    {
        if (!Authorized()) return Gate();
        return _runner.Delete(id) ? Ok(new { deleted = true }) : NotFound();
    }

    /// <summary>SSE transcript: replays lines after ?from=, then live-tails.</summary>
    [HttpGet("sessions/{id:guid}/events")]
    public async Task Events(Guid id, [FromQuery] long from = 0, CancellationToken ct = default)
    {
        if (!Authorized()) { Response.StatusCode = _runner.TokenConfigured ? 401 : 404; return; }
        if (!_runner.TryGet(id, out var s)) { Response.StatusCode = 404; return; }
        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        var aborted = HttpContext.RequestAborted;
        try
        {
            foreach (var line in s.SnapshotAfter(from))
                await WriteEventAsync(line, aborted);
            await foreach (var line in s.LiveLines(from, aborted))
                await WriteEventAsync(line, aborted);
        }
        catch (OperationCanceledException) { /* client went away */ }
    }

    private async Task WriteEventAsync(OpencodeLine line, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            seq = line.Seq, kind = line.Kind, text = line.Text,
            at = line.At, done = line.Kind == "done",
        });
        await Response.WriteAsync($"data: {payload}\n\n", ct);
        await Response.Body.FlushAsync(ct);
    }
}

public sealed record CreateOpencodeSessionRequest(string? Model, string? Agent, string? Variant, string? Title);
public sealed record OpencodePromptRequest(string? Text);
public sealed record AttachOpencodeSessionRequest(string? OpencodeSessionId, bool Fork = true, string? Title = null);

public sealed record OpencodeLine(long Seq, string Kind, string Text, DateTimeOffset At);

/// <summary>One shell session: transcript + at most one live run.</summary>
public sealed class OpencodeSession
{
    private readonly object _lock = new();
    private readonly List<OpencodeLine> _transcript = new();
    private readonly Channel<OpencodeLine> _live = Channel.CreateUnbounded<OpencodeLine>();
    private long _seq;

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "Untitled";
    public string? Model { get; set; }
    public string? Agent { get; set; }
    public string? Variant { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string Status { get; private set; } = "idle";
    public string? OpencodeSessionId { get; set; }
    public bool Busy { get; private set; }
    public DateTimeOffset? RunStartedAtUtc { get; private set; }
    /// <summary>Fork on the next prompt (attach-with-fork), then cleared.</summary>
    public bool ForkOnce { get; set; }
    public bool StopRequested { get; set; }

    public object ToSummary() => new
    {
        id = Id, title = Title, model = Model, agent = Agent, variant = Variant,
        createdAtUtc = CreatedAtUtc, status = Status, runStartedAtUtc = RunStartedAtUtc,
        opencodeSessionId = OpencodeSessionId, lineCount = NextSeq() - 1,
    };

    public object ToDto() => new
    {
        id = Id, title = Title, model = Model, agent = Agent, variant = Variant,
        createdAtUtc = CreatedAtUtc, status = Status, runStartedAtUtc = RunStartedAtUtc,
        opencodeSessionId = OpencodeSessionId, lines = SnapshotAfter(0),
    };

    private long NextSeq() { lock (_lock) return _seq + 1; }

    public OpencodeLine Append(string kind, string text)
    {
        OpencodeLine line;
        lock (_lock)
        {
            line = new OpencodeLine(++_seq, kind, text, DateTimeOffset.UtcNow);
            _transcript.Add(line);
            if (_transcript.Count > 3000) _transcript.RemoveRange(0, _transcript.Count - 3000);
        }
        _live.Writer.TryWrite(line);
        return line;
    }

    public IReadOnlyList<OpencodeLine> SnapshotAfter(long from)
    {
        lock (_lock) return _transcript.Where(l => l.Seq > from).ToList();
    }

    public async IAsyncEnumerable<OpencodeLine> LiveLines(long from,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        long cursor = Math.Max(from, SnapshotAfter(0).LastOrDefault()?.Seq ?? 0);
        while (!ct.IsCancellationRequested)
        {
            while (_live.Reader.TryRead(out var line))
            {
                if (line.Seq <= cursor) continue;
                cursor = line.Seq;
                yield return line;
                if (line.Kind == "done") yield break;
            }
            bool idle;
            lock (_lock) idle = !Busy;
            if (idle) yield break;
            try { await Task.Delay(250, ct); }
            catch (OperationCanceledException) { yield break; }
        }
    }

    public bool TryClaimRun()
    {
        lock (_lock)
        {
            if (Busy) return false;
            Busy = true;
            Status = "running";
            RunStartedAtUtc = DateTimeOffset.UtcNow;
            return true;
        }
    }

    public void ReleaseRun(bool failed)
    {
        lock (_lock) { Busy = false; Status = failed ? "error" : "idle"; RunStartedAtUtc = null; }
    }
}

/// <summary>Abstraction over the opencode binary (faked in tests).</summary>
public interface IOpencodeBackend
{
    Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct);
    Task<IReadOnlyList<string>> ListAgentsAsync(CancellationToken ct);
    Task<IReadOnlyList<string>> RawSessionListAsync(CancellationToken ct);
    Task<OpencodeRun> StartRunAsync(OpencodeRunSpec spec, Action<string> onStdoutLine, CancellationToken ct);
}

public sealed record OpencodeRunSpec(string Prompt, string Workdir, string? ContinueSessionId,
    string? Model, string? Agent, string? Variant, string? Title, bool Fork = false);

public sealed class OpencodeRun
{
    public Task<int> Completion { get; init; } = Task.FromResult(0);
    public Action Kill { get; init; } = () => { };
}

public sealed class ProcessOpencodeBackend : IOpencodeBackend
{
    private readonly string _bin;
    private readonly ILogger<ProcessOpencodeBackend> _logger;
    private IReadOnlyList<string>? _modelsCache;
    private DateTimeOffset _modelsAt;
    private IReadOnlyList<string>? _agentsCache;
    private DateTimeOffset _agentsAt;

    public ProcessOpencodeBackend(IConfiguration cfg, ILogger<ProcessOpencodeBackend> logger)
    {
        _bin = cfg["UWatchTube:OpencodeBin"] ?? "/opt/homebrew/bin/opencode";
        _logger = logger;
    }

    private async Task<IReadOnlyList<string>> RunCaptureAsync(IEnumerable<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(_bin)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        UWatchTube.Infrastructure.ProcessRunner.ApplyStandardEnv(psi);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start opencode.");
        var lines = new List<string>();
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) lines.Add(e.Data); };
        p.BeginOutputReadLine();
        _ = await p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0) throw new InvalidOperationException($"opencode exited {p.ExitCode}.");
        return lines;
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct)
    {
        if (_modelsCache is not null && DateTimeOffset.UtcNow - _modelsAt < TimeSpan.FromHours(1))
            return _modelsCache;
        var lines = await RunCaptureAsync(["models"], ct);
        _modelsCache = lines.Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('[') && l.Contains('/') && !l.Contains(' '))
            .Distinct().OrderBy(l => l).ToList();
        _modelsAt = DateTimeOffset.UtcNow;
        return _modelsCache;
    }

    public async Task<IReadOnlyList<string>> ListAgentsAsync(CancellationToken ct)
    {
        if (_agentsCache is not null && DateTimeOffset.UtcNow - _agentsAt < TimeSpan.FromHours(1))
            return _agentsCache;
        var lines = await RunCaptureAsync(["agent", "list"], ct);
        _agentsCache = lines.Select(l => l.Trim().Split(' ')[0])
            .Where(l => l.Length > 0 && !l.StartsWith('[') && char.IsLower(l[0]) && !l.Contains('/') && !l.Contains(':') && !l.Contains('"'))
            .Distinct().OrderBy(l => l).ToList();
        _agentsAt = DateTimeOffset.UtcNow;
        return _agentsCache;
    }

    public Task<IReadOnlyList<string>> RawSessionListAsync(CancellationToken ct) =>
        RunCaptureAsync(["session", "list", "--format", "json", "-n", "100"], ct);

    public Task<OpencodeRun> StartRunAsync(OpencodeRunSpec spec, Action<string> onStdoutLine, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(_bin)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = spec.Workdir,
        };
        psi.ArgumentList.Add("run");
        psi.ArgumentList.Add("--format");
        psi.ArgumentList.Add("json");
        psi.ArgumentList.Add("--dir");
        psi.ArgumentList.Add(spec.Workdir);
        if (!string.IsNullOrWhiteSpace(spec.ContinueSessionId)) { psi.ArgumentList.Add("-s"); psi.ArgumentList.Add(spec.ContinueSessionId); }
        if (spec.Fork && !string.IsNullOrWhiteSpace(spec.ContinueSessionId)) psi.ArgumentList.Add("--fork");
        if (!string.IsNullOrWhiteSpace(spec.Model)) { psi.ArgumentList.Add("-m"); psi.ArgumentList.Add(spec.Model); }
        if (!string.IsNullOrWhiteSpace(spec.Agent)) { psi.ArgumentList.Add("--agent"); psi.ArgumentList.Add(spec.Agent); }
        if (!string.IsNullOrWhiteSpace(spec.Variant)) { psi.ArgumentList.Add("--variant"); psi.ArgumentList.Add(spec.Variant); }
        if (!string.IsNullOrWhiteSpace(spec.Title)) { psi.ArgumentList.Add("--title"); psi.ArgumentList.Add(spec.Title); }
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(spec.Prompt);
        var p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start opencode run.");
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) { try { onStdoutLine(e.Data); } catch (Exception ex) { _logger.LogWarning(ex, "opencode line handler failed"); } } };
        p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) _logger.LogDebug("opencode stderr: {Line}", e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        p.EnableRaisingEvents = true;
        p.Exited += (_, _) => tcs.TrySetResult(p.ExitCode);
        ct.Register(() => { try { p.Kill(entireProcessTree: true); } catch { /* already gone */ } });
        return Task.FromResult(new OpencodeRun
        {
            Completion = tcs.Task,
            Kill = () => { try { p.Kill(entireProcessTree: true); } catch { /* already gone */ } },
        });
    }
}

public sealed class OpencodeRunner
{
    private readonly IOpencodeBackend _backend;
    private readonly ILogger<OpencodeRunner> _logger;
    private readonly ConcurrentDictionary<Guid, OpencodeSession> _sessions = new();
    private readonly ConcurrentDictionary<Guid, OpencodeRun> _runs = new();
    private readonly string _workdir;

    public string? Token { get; }
    public bool TokenConfigured => !string.IsNullOrEmpty(Token);
    private readonly string _statePath;

    public OpencodeRunner(IOpencodeBackend backend, IConfiguration cfg, ILogger<OpencodeRunner> logger)
    {
        _backend = backend;
        _logger = logger;
        _workdir = cfg["UWatchTube:OpencodeWorkdir"] ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "uwatchtube", "uwatchtube");
        Token = cfg["UWatchTube:OpencodeToken"];
        _statePath = cfg["UWatchTube:OpencodeStatePath"] ?? "data/opencode-shell.json";
        LoadState();
    }

    public bool CheckToken(string provided)
    {
        if (!TokenConfigured) return false;
        var a = Encoding.UTF8.GetBytes(Token!);
        var b = Encoding.UTF8.GetBytes(provided ?? string.Empty);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public Task<IReadOnlyList<object>> ListModelsAsync(CancellationToken ct) =>
        _backend.ListModelsAsync(ct).ContinueWith(t => (IReadOnlyList<object>)t.Result
            .Select(m => new
            {
                id = m,
                provider = m.Contains('/') ? m[..m.IndexOf('/')] : "",
                name = m.Contains('/') ? m[(m.IndexOf('/') + 1)..] : m,
            } as object).ToList(), ct);

    public async Task<IReadOnlyList<string>> ListAgentsAsync(CancellationToken ct) =>
        await _backend.ListAgentsAsync(ct);

    public async Task<IReadOnlyList<object>> ListAvailableSessionsAsync(CancellationToken ct)
    {
        var lines = await _backend.RawSessionListAsync(ct);
        return ParseSessionList(lines).Select(p => (object)new { opencodeSessionId = p.Id, title = p.Title, updatedMs = p.UpdatedMs }).ToList();
    }

    /// <summary>Parses <c>opencode session list --format json</c> (plugin log
    /// lines on stdout are skipped); falls back to the table format.</summary>
    public static IReadOnlyList<(string Id, string Title, long UpdatedMs)> ParseSessionList(IEnumerable<string> lines)
    {
        var list = lines.ToList();
        var start = list.FindIndex(l => l.Trim() == "[");
        if (start >= 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(string.Join('\n', list.Skip(start)));
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var rows = new List<(string, string, long)>();
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        var id = el.TryGetProperty("id", out var i) ? i.GetString() : null;
                        if (string.IsNullOrEmpty(id)) continue;
                        var title = el.TryGetProperty("title", out var t) ? t.GetString() ?? id : id;
                        var updated = el.TryGetProperty("updated", out var u) && u.TryGetInt64(out var ms) ? ms : 0;
                        rows.Add((id, title, updated));
                    }
                    return rows;
                }
            }
            catch (JsonException) { /* fall through to table */ }
        }
        return ParseSessionListTable(list);
    }

    /// <summary>Parses the <c>opencode session list</c> table: id, title, updated.</summary>
    public static IReadOnlyList<(string Id, string Title, long UpdatedMs)> ParseSessionListTable(IEnumerable<string> lines)
    {
        var rows = new List<(string, string, long)>();
        foreach (var raw in lines)
        {
            var l = raw.TrimEnd();
            if (!l.StartsWith("ses_", StringComparison.Ordinal)) continue;
            var m = System.Text.RegularExpressions.Regex.Match(l, @"^(ses_\S+)\s+(.+?)\s{2,}(.+)$");
            if (!m.Success) continue;
            rows.Add((m.Groups[1].Value, m.Groups[2].Value.Trim(), 0));
        }
        return rows;
    }

    public IReadOnlyList<object> ListSessions() =>
        _sessions.Values.OrderByDescending(s => s.CreatedAtUtc).Select(s => s.ToSummary()).ToList();

    public bool TryGet(Guid id, out OpencodeSession s) => _sessions.TryGetValue(id, out s!);

    public object CreateSession(string? model, string? agent, string? variant, string? title)
    {
        var s = new OpencodeSession
        {
            Model = string.IsNullOrWhiteSpace(model) ? null : model.Trim(),
            Agent = string.IsNullOrWhiteSpace(agent) ? null : agent.Trim(),
            Variant = string.IsNullOrWhiteSpace(variant) ? null : variant.Trim(),
            Title = string.IsNullOrWhiteSpace(title) ? "Untitled" : title.Trim(),
        };
        s.Append("info", $"Session created. Workdir: {_workdir}. Model: {s.Model ?? "(server default)"}. Agent: {s.Agent ?? "build"}.");
        _sessions[s.Id] = s;
        SaveState();
        return s.ToSummary();
    }

    public object AttachSession(string opencodeSessionId, bool fork, string? title)
    {
        if (!opencodeSessionId.StartsWith("ses_", StringComparison.Ordinal))
            throw new ArgumentException("Not an opencode session id (expected ses_...).");
        var s = new OpencodeSession
        {
            OpencodeSessionId = opencodeSessionId,
            ForkOnce = fork,
            Title = string.IsNullOrWhiteSpace(title) ? $"Attached {opencodeSessionId}" : title.Trim(),
        };
        s.Append("info", fork
            ? $"Attached {opencodeSessionId} (will fork on first prompt — the original is never touched)."
            : $"Attached {opencodeSessionId} (direct continue — only use on idle sessions).");
        _sessions[s.Id] = s;
        SaveState();
        return s.ToSummary();
    }

    public object StartPrompt(OpencodeSession s, string text)
    {
        if (!s.TryClaimRun()) throw new InvalidOperationException("A run is already in progress in this session.");
        s.Append("prompt", text);
        var fork = s.ForkOnce;
        s.ForkOnce = false;
        var spec = new OpencodeRunSpec(text, _workdir, s.OpencodeSessionId, s.Model, s.Agent ?? "build", s.Variant, s.Title, fork);
        var run = _backend.StartRunAsync(spec, line => HandleLine(s, line), CancellationToken.None).GetAwaiter().GetResult();
        _runs[s.Id] = run;
        _ = run.Completion.ContinueWith(t =>
        {
            _runs.TryRemove(s.Id, out _);
            if (s.StopRequested)
            {
                s.StopRequested = false;
                s.Append("info", "Stopped by user.");
                s.ReleaseRun(failed: false);
            }
            else if (t.IsFaulted || t.Result != 0)
            {
                s.Append("error", t.IsFaulted ? $"Run failed: {t.Exception?.GetBaseException().Message}" : $"Run exited with code {t.Result}.");
                s.ReleaseRun(failed: true);
            }
            else s.ReleaseRun(failed: false);
            s.Append("done", "Run finished.");
            SaveState();
        }, TaskScheduler.Default);
        _logger.LogInformation("opencode run started in session {Session}", s.Id);
        return new { accepted = true, sessionId = s.Id, status = s.Status };
    }

    public void Stop(OpencodeSession s)
    {
        s.StopRequested = true;
        if (_runs.TryGetValue(s.Id, out var run)) run.Kill();
        s.Append("info", "Stop requested.");
    }

    public bool Delete(Guid id)
    {
        if (!_sessions.TryRemove(id, out var s)) return false;
        if (_runs.TryRemove(id, out var run)) run.Kill();
        SaveState();
        return true;
    }

    private void HandleLine(OpencodeSession s, string line)
    {
        if (string.IsNullOrWhiteSpace(line) || line.StartsWith('[')) return;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(line); }
        catch { s.Append("info", Truncate(line, 300)); return; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.TryGetProperty("sessionID", out var sid))
            {
                var sidStr = sid.GetString();
                if (s.OpencodeSessionId is null) s.OpencodeSessionId = sidStr;
                else if (sidStr is not null && sidStr != s.OpencodeSessionId)
                {
                    s.OpencodeSessionId = sidStr;
                    s.Append("info", $"Forked into new opencode session {sidStr}.");
                }
            }
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (!root.TryGetProperty("part", out var part)) return;
            switch (type)
            {
                case "text":
                    if (part.TryGetProperty("text", out var tx))
                        s.Append("text", tx.GetString() ?? string.Empty);
                    break;
                case "tool_use":
                    s.Append("tool", DescribeTool(part));
                    break;
                case "step_finish":
                    s.Append("step", DescribeStep(part));
                    break;
                case "step_start":
                    s.Append("step", "… working");
                    break;
                default:
                    s.Append("info", Truncate($"{type}: {line}", 300));
                    break;
            }
        }
    }

    private static string DescribeTool(JsonElement part)
    {
        var name = part.TryGetProperty("tool", out var n) ? n.GetString() : "tool";
        var state = part.TryGetProperty("state", out var st) ? st : (JsonElement?)null;
        var status = state?.TryGetProperty("status", out var ss) == true ? ss.GetString() : null;
        string? input = null;
        if (state?.TryGetProperty("input", out var inp) == true)
        {
            if (inp.TryGetProperty("command", out var cmd)) input = cmd.GetString();
            else if (inp.TryGetProperty("pattern", out var pat)) input = pat.GetString();
            else if (inp.TryGetProperty("filePath", out var fp)) input = fp.GetString();
            else input = Truncate(inp.GetRawText(), 160);
        }
        var title = part.TryGetProperty("title", out var ti) ? ti.GetString() : null;
        return $"🔧 {name}: {title ?? input ?? ""} [{status ?? "?"}]";
    }

    private static string DescribeStep(JsonElement part)
    {
        if (part.TryGetProperty("tokens", out var tok))
        {
            var total = tok.TryGetProperty("total", out var t) ? t.GetInt64() : 0;
            var cost = part.TryGetProperty("cost", out var c) ? c.GetDouble() : 0;
            return $"— step done: {total} tokens, ${cost:F4}";
        }
        return "— step done";
    }

    private sealed record ShellStateLine(long Seq, string Kind, string Text, DateTimeOffset At);
    private sealed record ShellStateSession(Guid Id, string Title, string? Model, string? Agent,
        string? Variant, DateTimeOffset CreatedAtUtc, string? OpencodeSessionId,
        List<ShellStateLine> Lines);

    private void SaveState()
    {
        try
        {
            var dir = Path.GetDirectoryName(_statePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var sessions = _sessions.Values.OrderBy(s => s.CreatedAtUtc).Select(s => new ShellStateSession(
                s.Id, s.Title, s.Model, s.Agent, s.Variant, s.CreatedAtUtc, s.OpencodeSessionId,
                s.SnapshotAfter(0).TakeLast(500).Select(l => new ShellStateLine(l.Seq, l.Kind, l.Text, l.At)).ToList())).ToList();
            File.WriteAllText(_statePath, JsonSerializer.Serialize(sessions));
        }
        catch (Exception ex) { _logger.LogWarning(ex, "opencode shell state save failed"); }
    }

    private void LoadState()
    {
        try
        {
            if (!File.Exists(_statePath)) return;
            var sessions = JsonSerializer.Deserialize<List<ShellStateSession>>(File.ReadAllText(_statePath));
            if (sessions is null) return;
            foreach (var dump in sessions)
            {
                var s = new OpencodeSession
                {
                    Id = dump.Id,
                    Model = dump.Model, Agent = dump.Agent, Variant = dump.Variant,
                    OpencodeSessionId = dump.OpencodeSessionId, CreatedAtUtc = dump.CreatedAtUtc,
                };
                s.Title = dump.Title;
                foreach (var l in dump.Lines) s.Append(l.Kind, l.Text);
                s.Append("info", "Restored after server restart (idle).");
                _sessions[s.Id] = s;
            }
            _logger.LogInformation("opencode shell restored {Count} sessions", _sessions.Count);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "opencode shell state load failed"); }
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";
}
