using System.Text.Json;

namespace WUWAScope.Docker;

public sealed record RunJournal(string Id, string[] Workers, int DurationMs)
{
    public List<Observation> Events { get; init; } = [];
    public List<string> Actions { get; init; } = [];
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;
    public string Template { get; init; } = "task-scheduling/teaching-v1";
    public bool Gap { get; set; }
    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WUWAScope", "recordings");

    public void Observe(LiveSnapshot state)
    {
        var last = Events.LastOrDefault()?.Sequence ?? 0;
        if (last > (state.Events.LastOrDefault()?.Sequence ?? 0)) Gap = true;
        foreach (var e in state.Events.Where(e => e.Sequence > last))
        {
            if (e.Sequence != last + 1) Gap = true;
            Events.Add(e);
            last = e.Sequence;
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        var file = Path.Combine(Folder, Id + ".json");
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(this));
        File.Move(file + ".tmp", file, true);
    }

    public string Review(int job)
    {
        var events = Events.Where(e => e.Job == job).ToList();
        var accepts = events.Where(e => e.Kind == "accept").ToArray();
        var refs = string.Join(", ", accepts.Select(e => $"#{e.Sequence}"));
        var label = $"J{job} / T1 · Single acceptance";
        if (accepts.Length > 1) return $"{label} · Failed: multiple acceptances {refs}.";
        var reply = events.FirstOrDefault(e => e.Kind == "reply");
        var submit = events.FirstOrDefault(e => e.Kind is "submit" or "delay");
        if (Gap || Events.Where((e, i) => e.Sequence != i + 1).Any() ||
            submit is null || reply is null || accepts.Length != 1 ||
            submit.Sequence >= accepts[0].Sequence || reply.Sequence <= accepts[0].Sequence ||
            reply.Attempt != accepts[0].Attempt || reply.Worker != accepts[0].Worker)
            return $"{label} · Inconclusive: missing or inconsistent evidence.";
        return $"{label} · Passed: one acceptance {refs} from #{submit.Sequence} through reply #{reply.Sequence}.";
    }

    public string Describe() => string.Join(Environment.NewLine,
        Events.Where(e => e.Kind is "submit" or "delay").Select(e => Review(e.Job))
            .Concat(["", "Coordinator events · UTC"])
            .Concat(Events.Select(e => $"#{e.Sequence}   {e.At.UtcDateTime:HH:mm:ss.fff}   {e.Message}"))
            .Concat(["", "Desktop actions · UTC"]).Concat(Actions));
}
