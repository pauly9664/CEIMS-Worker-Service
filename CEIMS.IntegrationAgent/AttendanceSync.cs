using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace CEIMS.IntegrationAgent;

internal sealed class AttendanceOptions
{
    public bool Enabled { get; set; }
    public int InitialBackfillDays { get; set; } = 30;
    public int IntervalSeconds { get; set; } = 60;
    public int OverlapMinutes { get; set; } = 10;
}

internal sealed class AttendanceWorker(AttendanceSync sync, IOptions<AttendanceOptions> options, ILogger<AttendanceWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!options.Value.Enabled) return;
        while (!ct.IsCancellationRequested)
        {
            try { await sync.RunAsync(ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Attendance synchronization failed: {Message}", ex.Message);
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(options.Value.IntervalSeconds, 30, 3600)), ct);
        }
    }
}

internal sealed class AttendanceSync(BioTimeClient bio, CloudClient cloud, IOptions<AttendanceOptions> options, IOptions<AgentOptions> agent, ILogger<AttendanceSync> logger)
{
    private const int PageSize = 100;

    public async Task RunAsync(CancellationToken ct)
    {
        var o = options.Value;
        if (!o.Enabled || !cloud.Enabled) return;
        Directory.CreateDirectory(agent.Value.DataRoot);
        var path = Path.Combine(agent.Value.DataRoot, "attendance-checkpoint.txt");
        var now = DateTime.UtcNow.AddHours(3).AddMinutes(-2);
        now = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond);
        var cursor = File.Exists(path)
            ? DateTime.ParseExact(await File.ReadAllTextAsync(path, ct), "O", CultureInfo.InvariantCulture)
            : now.Date.AddDays(-Math.Clamp(o.InitialBackfillDays, 1, 365));
        var start = cursor.AddMinutes(-Math.Clamp(o.OverlapMinutes, 1, 60));
        start = new DateTime(start.Ticks - start.Ticks % TimeSpan.TicksPerSecond);
        logger.LogInformation("Attendance v1.2.2: single-page adaptive windows enabled.");
        while (start < now)
        {
            var end = start.AddHours(6);
            if (end > now) end = now;
            await FetchWindowAsync(start, end, ct);
            if (end > cursor)
            {
                await File.WriteAllTextAsync(path + ".tmp", end.ToString("O", CultureInfo.InvariantCulture), ct);
                File.Move(path + ".tmp", path, true);
                cursor = end;
            }
            start = end;
        }
    }

    private async Task FetchWindowAsync(DateTime start, DateTime end, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string Stamp(DateTime d) => Uri.EscapeDataString(d.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        var root = await bio.GetAsync(
            $"iclock/api/transactions/?start_time={Stamp(start)}&end_time={Stamp(end)}&page_size={PageSize}", ct);
        var rows = root;
        if (root.ValueKind == JsonValueKind.Object &&
            !root.TryGetProperty("data", out rows) && !root.TryGetProperty("results", out rows))
            throw new InvalidOperationException("Unknown attendance envelope.");
        if (rows.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Invalid attendance array.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var batch = new List<JsonElement>();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var id) ||
                id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) ||
                string.IsNullOrWhiteSpace(id.ToString()) || !seen.Add(id.ToString()))
                throw new InvalidOperationException("Missing or repeated transaction ID within a single response.");
            if (!row.TryGetProperty("punch_time", out var punch) ||
                !DateTime.TryParseExact(punch.ToString(),
                    new[] { "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF" },
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ||
                time < start || time > end.AddSeconds(1).AddTicks(-1))
                throw new InvalidOperationException("Date filter not honored or invalid local timestamp.");
            batch.Add(row.Clone());
        }

        int? total = null;
        bool? hasNext = null;
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("count", out var count))
            {
                if (!int.TryParse(count.ToString(), out var n) || n < batch.Count)
                    throw new InvalidOperationException("Invalid attendance count.");
                total = n;
            }
            if (root.TryGetProperty("next", out var next))
            {
                hasNext = next.ValueKind switch
                {
                    JsonValueKind.Null or JsonValueKind.False => false,
                    JsonValueKind.String => !string.IsNullOrWhiteSpace(next.GetString()),
                    _ => throw new InvalidOperationException("Invalid attendance next marker.")
                };
            }
        }
        // Never follow next. Only accept a window with explicit completeness evidence.
        var complete = hasNext != true &&
            (total.HasValue ? total.Value == batch.Count : hasNext == false && batch.Count < PageSize);
        if (!complete)
        {
            var seconds = (long)(end - start).TotalSeconds;
            if (seconds <= 1)
                throw new InvalidOperationException($"Cannot verify complete attendance window {start:O} to {end:O}; checkpoint retained.");
            var middle = start.AddSeconds(seconds / 2);
            logger.LogInformation("Attendance window {Start} to {End} returned {Count}; splitting without pagination.", start, end, batch.Count);
            await FetchWindowAsync(start, middle, ct);
            await FetchWindowAsync(middle, end, ct);
            return;
        }
        foreach (var chunk in batch.Chunk(100))
        {
            using var content = JsonContent.Create(chunk);
            await cloud.SendAsync("api/integration-agents/biotime/attendance", content, ct);
        }
        logger.LogInformation("Attendance window accepted: {Count} transactions from {Start} through {End}", batch.Count, start, end);
    }
}
