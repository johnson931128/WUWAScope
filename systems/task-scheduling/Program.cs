using System.Diagnostics;
using System.Net;

var builder = WebApplication.CreateBuilder(args);
var role = builder.Configuration["ROLE"] ?? throw new InvalidOperationException("Specify ROLE.");
var endpoint = builder.Configuration["COORDINATOR"] ?? "http://coordinator:8080/";
using var http = new HttpClient { BaseAddress = new Uri(endpoint), Timeout = TimeSpan.FromSeconds(3) };
var app = builder.Build();
var stop = app.Lifetime.ApplicationStopping;

if (role == "coordinator")
{
    var workers = (builder.Configuration["WORKERS"] ?? "worker-1,worker-2").Split(',');
    var scheduler = new Scheduler(workers);
    app.MapGet("/state", scheduler.Snapshot);
    app.MapPost("/jobs", () => scheduler.Submit() ? Results.Ok() : Results.Conflict());
    app.MapPost("/delay", () => scheduler.Submit(true) ? Results.Ok() : Results.Conflict());
    app.MapPost("/started/{id}/{session}/{job:int}/{attempt:int}",
        (string id, string session, int job, int attempt) => scheduler.Started(id, session, job, attempt));
    app.MapPost("/beat/{id}/{session}", (string id, string session) => scheduler.Beat(id, session));
    app.MapPost("/complete/{id}/{session}/{job:int}/{attempt:int}",
        (string id, string session, int job, int attempt) => scheduler.Complete(id, session, job, attempt));
    app.MapPost("/received/{job:int}", (int job) => scheduler.ClientReceived(job));
    _ = SweepAsync();
    async Task SweepAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (await timer.WaitForNextTickAsync(stop)) scheduler.CheckTimeouts();
    }
}
else if (role == "client")
{
    // The desktop reaches only the client. This process acknowledges the actual result.
    app.MapPost("/submit", async (bool? delay) =>
    {
        using var response = await http.PostAsync(delay == true ? "delay" : "jobs", null, stop);
        return Results.StatusCode((int)response.StatusCode);
    });
    app.MapGet("/state", () => http.GetFromJsonAsync<Snapshot>("state", stop));
    _ = RepeatAsync(async () =>
    {
        var snapshot = await http.GetFromJsonAsync<Snapshot>("state", stop);
        if (snapshot is { Status: "Accepted" })
        {
            using var reply = await http.PostAsync($"received/{snapshot.Job}", null, stop);
            reply.EnsureSuccessStatusCode();
        }
    }, stop);
}
else if (role == "worker")
{
    var id = builder.Configuration["WORKER_ID"] ?? throw new InvalidOperationException("Specify WORKER_ID.");
    var session = Guid.NewGuid().ToString("N");
    var duration = builder.Configuration.GetValue("WORK_MS", 650);
    var busy = Task.CompletedTask;
    await RepeatAsync(async () =>
    {
        using var beat = await http.PostAsync($"beat/{id}/{session}", null, stop);
        beat.EnsureSuccessStatusCode();
        if (beat.StatusCode == HttpStatusCode.NoContent || !busy.IsCompleted) return;
        var assignment = await beat.Content.ReadFromJsonAsync<Assignment>(stop);
        if (assignment is not null) busy = WorkAsync(assignment);
    }, stop);
    async Task WorkAsync(Assignment assignment)
    {
        try
        {
            using var start = await http.PostAsync($"started/{id}/{session}/{assignment.Job}/{assignment.Attempt}", null, stop);
            if (!start.IsSuccessStatusCode) return;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Console.WriteLine(ex.Message);
            return;
        }
        await Task.Delay(duration, stop);
        var route = $"complete/{id}/{session}/{assignment.Job}/{assignment.Attempt}";
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (assignment.Delay)
                {
                    var state = await http.GetFromJsonAsync<Snapshot>("state", stop);
                    if (state is not { Status: "AwaitingLateReply" })
                    {
                        await Task.Delay(300, stop);
                        continue;
                    }
                }
                using var result = await http.PostAsync(route, null, stop);
                if (result.IsSuccessStatusCode || result.StatusCode == HttpStatusCode.Conflict) return;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !stop.IsCancellationRequested)
            {
                Console.WriteLine(ex.Message);
            }
            await Task.Delay(500, stop);
        }
    }
    return;
}
else throw new InvalidOperationException("Unknown role.");

await app.RunAsync();

static async Task RepeatAsync(Func<Task> action, CancellationToken stop)
{
    while (!stop.IsCancellationRequested)
    {
        try { await action(); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !stop.IsCancellationRequested)
        {
            Console.WriteLine(ex.Message);
        }
        await Task.Delay(350, stop);
    }
}

record Assignment(int Job, int Attempt, bool Delay);
record Observation(int Sequence, DateTimeOffset At, string Message, int Job, int Attempt, string Kind, string? Worker);
record Snapshot(int Job, int Attempt, string Status, string? Owner, string[] Online, Observation[] Events);

// One job at a time. Every update is serialized, including result acceptance and timeout.
sealed class Scheduler(string[] workers)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (string Session, long Last)> _online = [];
    private readonly List<Observation> _events = [];
    private string _status = "Ready";
    private string? _owner;
    private int _job, _attempt, _sequence;
    private bool _delay;
    private string? _heldWorker;
    private long _started;

    private void Record(string message, string kind = "service", string? worker = null, int? job = null, int? attempt = null)
    {
        _events.Add(new(++_sequence, DateTimeOffset.UtcNow, message, job ?? _job, attempt ?? _attempt, kind, worker));
        if (_events.Count > 300) _events.RemoveAt(0);
    }

    public Snapshot Snapshot()
    {
        lock (_gate) return new(_job, _attempt, _status, _owner, _online.Keys.ToArray(), _events.ToArray());
    }

    public bool Submit(bool delay = false)
    {
        lock (_gate)
        {
            if (_status is not ("Ready" or "Replied") || _online.Count == 0) return false;
            if (delay && _online.Count < 2) return false;
            _delay = delay;
            _heldWorker = null;
            _job++;
            _attempt = 0;
            _owner = null;
            _status = "Queued";
            Record($"Client submitted J{_job} / T1. Queued.", delay ? "delay" : "submit");
            return true;
        }
    }

    public IResult Beat(string id, string session)
    {
        lock (_gate)
        {
            if (!workers.Contains(id)) return Results.NotFound();
            if (!_online.TryGetValue(id, out var previous))
                Record($"{id} registered.");
            else if (previous.Session != session)
            {
                // A restarted process must not inherit the previous process's assignment.
                if (Stopwatch.GetElapsedTime(previous.Last).TotalSeconds < 3) return Results.NoContent();
                Expire(id);
                Record($"{id} registered.");
            }
            _online[id] = (session, Stopwatch.GetTimestamp());
            if (_status == "Queued" && id != _heldWorker)
            {
                _owner = id;
                _attempt++;
                _status = "Assigned";
                Record($"Assigned J{_job} / A{_attempt} to {id}.", "assign", id);
            }
            return _owner == id && _status is "Assigned" or "Running"
                ? Results.Ok(new Assignment(_job, _attempt, _delay && _attempt == 1)) : Results.NoContent();
        }
    }

    public IResult Started(string id, string session, int job, int attempt)
    {
        lock (_gate)
        {
            if (_job != job || _attempt != attempt || _owner != id || !_online.TryGetValue(id, out var entry)
                || entry.Session != session || _status is not ("Assigned" or "Running")) return Results.Conflict();
            if (_status == "Running") return Results.Ok();
            _status = "Running";
            _started = Stopwatch.GetTimestamp();
            Record($"{id} reported starting J{job} / A{attempt}.", "start", id);
            return Results.Ok();
        }
    }

    public void CheckTimeouts()
    {
        lock (_gate)
        {
            foreach (var (id, entry) in _online.ToArray())
                if (Stopwatch.GetElapsedTime(entry.Last).TotalSeconds >= 3) Expire(id);
            if (_delay && _attempt == 1 && _status == "Running" && Stopwatch.GetElapsedTime(_started).TotalSeconds >= 3)
            {
                _heldWorker = _owner;
                Record($"J{_job} / A1 result overdue. Requeued.", "overdue", _owner);
                _owner = null;
                _status = "Queued";
            }
        }
    }

    private void Expire(string id)
    {
        _online.Remove(id);
        Record($"{id} timed out after missing heartbeats.");
        if (_owner != id || _status is not ("Assigned" or "Running")) return;
        Record($"Lost A{_attempt}. Requeued J{_job}.", "lost", id);
        _owner = null;
        _status = "Queued";
    }

    public IResult Complete(string id, string session, int job, int attempt)
    {
        lock (_gate)
        {
            if (_job != job || _owner != id || _attempt != attempt || _status != "Running" ||
                !_online.TryGetValue(id, out var worker) || worker.Session != session)
            {
                Record($"Ignored obsolete or repeated J{job} / A{attempt} from {id}.", "reject", id, job, attempt);
                if (_status == "AwaitingLateReply" && job == _job && attempt == 1 && id == _heldWorker)
                    _status = "Accepted";
                return Results.Conflict();
            }
            _status = _heldWorker is null ? "Accepted" : "AwaitingLateReply";
            Record($"Accepted J{job} / A{attempt} from {id}.", "accept", id);
            return Results.Ok();
        }
    }

    public IResult ClientReceived(int job)
    {
        lock (_gate)
        {
            if (_job != job || _status != "Accepted") return Results.Conflict();
            _status = "Replied";
            Record($"Client received the result for J{job}.", "reply", _owner);
            return Results.Ok();
        }
    }
}
