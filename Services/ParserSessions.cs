using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FFLogsPlugin.Models;

namespace FFLogsPlugin.Services;

public sealed record UploadProgress(string Stage, long Position = 0, long Total = 0, bool BytesPending = false);
internal sealed record Segment(string Folder, int Id, long Start, long End, int ProvisionalCount);

public sealed partial class ParserService
{
    public sealed record ScannedRaid(int Index, string Label, uint TerritoryId, long StartMs, long EndMs, string RawJson)
    {
        public List<long> PullStarts { get; init; } = new();
    }

    private readonly HashSet<ParserWorker> workers = new();
    private bool disposed;
    public volatile UploadProgress? BulkProgress;

    internal void Progress(bool live, string stage, long position = 0, long total = 0, bool bytesPending = false)
    {
        var state = new UploadProgress(stage, position, total, bytesPending);
        if (live) plugin.FFLogsService.SetLiveProgress(state);
        else BulkProgress = state;
    }

    public void Dispose()
    {
        lock (workers)
        {
            disposed = true;
            foreach (var worker in workers) worker.Abort();
        }
    }

    internal async Task RunAsync(string path, int region, string? reportCode, bool live, bool history,
        Func<Segment, Task<string>> upload, string? selectedRaidJson = null,
        Func<Task>? onSplit = null, CancellationToken stop = default)
    {
        Progress(live, Loc.Text("Preparing parser"));
        if (live || parserBundlePath == null)
        {
            try { await EnsureParserVersionAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        }
        if (live && stop.IsCancellationRequested) return;

        ParserWorker worker;
        lock (workers)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            worker = new ParserWorker(Plugin.PluginInterface.AssemblyLocation.DirectoryName!);
            workers.Add(worker);
        }
        long position = 0;
        string stage = Loc.Text("Opening log");
        async Task ReadPass(string label, bool finalLine)
        {
            stage = label;
            long nextUpdate = 0;
            while (true)
            {
                var batch = await worker.Call("batch", finalLine);
                position = batch.GetProperty("position").GetInt64();
                var total = batch.GetProperty("total").GetInt64();
                var done = batch.GetProperty("done").GetBoolean();
                if (done || Environment.TickCount64 >= nextUpdate)
                {
                    Progress(live, label, position, total);
                    nextUpdate = Environment.TickCount64 + 200;
                }
                if (done || stop.IsCancellationRequested) return;
            }
        }

        int bulkSegments = 0;
        async Task Collect()
        {
            stage = Loc.Text("Collecting fights");
            int count = (await worker.Call("collect", new { final = false })).GetInt32();
            for (int i = 0; i < count; i++)
            {
                var fight = await worker.Call("prepare", i);
                if (fight.ValueKind == JsonValueKind.Null) continue;
                stage = Loc.Format("Uploading segment {0}", ++bulkSegments);
                await upload(new Segment(worker.DirectoryPath, bulkSegments,
                    fight.GetProperty("start").GetInt64(), fight.GetProperty("end").GetInt64(), 0));
                await worker.Call("ack");
            }
            await worker.Call("release");
        }

        try
        {
            if (live)
            {
                stage = Loc.Text("Monitoring live log");
                var directory = Directory.Exists(path) ? path : Path.GetDirectoryName(Path.GetFullPath(path))!;
                worker.Send("watch", new { directory = Path.GetFullPath(directory), bundle = parserBundlePath,
                    region = ((FFLogsRegion)region).ToCode(), history, realTime = plugin.FFLogsService.RealTimeLiveLoggingEnabled });
                using var registration = stop.Register(worker.RequestStop);
                while (true)
                {
                    var message = await worker.ReadResponse("watch");
                    switch (message.GetProperty("event").GetString())
                    {
                        case "finished":
                            return;
                        case "progress":
                            var workerStage = message.GetProperty("stage").GetString()!;
                            stage = Loc.Text(workerStage);
                            position = message.GetProperty("position").GetInt64();
                            Progress(true, stage, position, message.GetProperty("total").GetInt64(),
                                workerStage == "Reading appended data");
                            break;
                        case "segment":
                            int id = message.GetProperty("id").GetInt32();
                            stage = Loc.Format("Uploading segment {0}", id);
                            var code = await upload(new Segment(worker.DirectoryPath, id,
                                message.GetProperty("start").GetInt64(), message.GetProperty("end").GetInt64(),
                                message.GetProperty("events").GetInt32()));
                            worker.Send("ack", code);
                            break;
                        case "split":
                            if (onSplit != null) await onSplit();
                            worker.Send("ack", "");
                            break;
                        default:
                            throw new InvalidDataException(Loc.Text("Unexpected live worker event"));
                    }
                }
            }

            JsonElement? selected = selectedRaidJson == null
                ? null
                : JsonDocument.Parse(selectedRaidJson).RootElement.Clone();
            await worker.Call("open", new { path = Path.GetFullPath(path), bundle = parserBundlePath,
                region = ((FFLogsRegion)region).ToCode(), live, history, code = reportCode, selected });
            await ReadPass(selected == null ? Loc.Text("Scanning log") : Loc.Text("Parsing selected raid"), true);
            await worker.Call("verify");
            if (selected != null)
            {
                await Collect();
                await worker.Call("stop");
                return;
            }
            int raids = (await worker.Call("raids")).GetInt32();
            for (int i = 0; i < raids; i++)
            {
                await worker.Call("replay", i);
                await ReadPass(Loc.Format("Parsing raid {0}/{1}", i + 1, raids), true);
                await worker.Call("verify");
                await Collect();
            }
            await worker.Call("stop");
        }
        catch (Exception ex)
        {
            throw new IOException(Loc.Format("{0} at byte {1}: {2}", stage, position, ex.Message), ex);
        }
        finally
        {
            lock (workers) workers.Remove(worker);
            worker.Dispose();
        }
    }

    public async Task<List<ScannedRaid>> ScanLogAsync(string path, int region, CancellationToken stop = default)
    {
        await EnsureParserVersionAsync(stop);
        ParserWorker worker;
        lock (workers)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            worker = new ParserWorker(Plugin.PluginInterface.AssemblyLocation.DirectoryName!);
            workers.Add(worker);
        }

        try
        {
            await worker.Call("open", new { path = Path.GetFullPath(path), bundle = parserBundlePath,
                region = ((FFLogsRegion)region).ToCode(), live = false, history = true, code = "SCANONLY" });
            while (true)
            {
                var batch = await worker.Call("batch", true);
                Progress(false, Loc.Text("Scanning log"), batch.GetProperty("position").GetInt64(),
                    batch.GetProperty("total").GetInt64());
                if (batch.GetProperty("done").GetBoolean()) break;
                stop.ThrowIfCancellationRequested();
            }
            await worker.Call("verify");
            var details = await worker.Call("raid-details");
            var zones = details.GetProperty("zones").EnumerateArray()
                .Select(z => (Ms: z.GetProperty("time").GetInt64(), Zone: z.GetProperty("zone").GetString() ?? "",
                    Party: z.TryGetProperty("party", out var party) && party.ValueKind == JsonValueKind.String ? party.GetString() : null))
                .ToList();
            var pulls = details.GetProperty("pulls").EnumerateArray().Select(p => p.GetInt64()).ToList();
            var result = new List<ScannedRaid>();
            int index = 0;
            foreach (var raid in details.GetProperty("raids").EnumerateArray())
            {
                var raw = raid.GetRawText();
                var label = raid.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "";
                var zoneName = label;
                uint territoryId = raid.TryGetProperty("boss", out var boss) && boss.TryGetUInt32(out var id) ? id : 0;
                long start = raid.TryGetProperty("start", out var s) ? s.GetInt64() : 0;
                long end = raid.TryGetProperty("end", out var e) ? e.GetInt64() : start;
                var detailsText = new List<string>();
                if (raid.TryGetProperty("pulls", out var pullCount) && pullCount.ValueKind == JsonValueKind.Number)
                {
                    int count = pullCount.GetInt32();
                    detailsText.Add($"{count} pull{(count == 1 ? "" : "s")}");
                }
                if (raid.TryGetProperty("success", out var success) &&
                    success.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    detailsText.Add(success.GetBoolean() ? "kill" : "wipe");
                if (detailsText.Count > 0) label += $" [{string.Join(", ", detailsText)}]";
                // ACT can repeat the current 01 zone line without the player leaving (often a few seconds
                // after entering, and sometimes after a wipe). Build visits from actual zone transitions so
                // duplicate announcements do not create tiny segments and time outside the duty is excluded.
                var visits = new List<(long From, long To)>();
                var currentZone = zoneName;
                long visitStart = start;
                foreach (var zone in zones.Where(z => z.Ms > start && z.Ms < end).OrderBy(z => z.Ms))
                {
                    if (string.Equals(zone.Zone, currentZone, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (string.Equals(currentZone, zoneName, StringComparison.OrdinalIgnoreCase))
                        visits.Add((visitStart, zone.Ms - 1));
                    if (string.Equals(zone.Zone, zoneName, StringComparison.OrdinalIgnoreCase))
                        visitStart = zone.Ms;
                    currentZone = zone.Zone;
                }
                if (string.Equals(currentZone, zoneName, StringComparison.OrdinalIgnoreCase))
                    visits.Add((visitStart, end));

                // Back-to-back runs by the identical group (same members, same jobs) are one entry;
                // a different member or job starts a new one.
                string? SignatureAt(long from) => zones
                    .Where(z => z.Party != null && Math.Abs(z.Ms - from) <= 1000 &&
                                string.Equals(z.Zone, zoneName, StringComparison.OrdinalIgnoreCase))
                    .Select(z => z.Party).FirstOrDefault();
                var merged = new List<(long From, long To, string? Sig)>();
                foreach (var (vFrom, vTo) in visits)
                {
                    var sig = SignatureAt(vFrom);
                    if (merged.Count > 0 && sig != null && merged[^1].Sig == sig)
                        merged[^1] = (merged[^1].From, vTo, sig);
                    else
                        merged.Add((vFrom, vTo, sig));
                }
                visits = merged.Select(m => (m.From, m.To)).ToList();

                for (int visit = 0; visit < visits.Count; visit++)
                {
                    var (from, to) = visits[visit];
                    string selectedRaw = raw;
                    string selectedLabel = label;
                    if (visits.Count > 1)
                    {
                        var node = JsonNode.Parse(raw)!.AsObject();
                        node["start"] = from;
                        node["end"] = to;
                        selectedRaw = node.ToJsonString();
                        selectedLabel = $"{zoneName} - group {visit + 1}/{visits.Count}";
                    }
                    result.Add(new ScannedRaid(index++, selectedLabel, territoryId, from, to, selectedRaw)
                    {
                        PullStarts = pulls.Where(t => t >= from - 5000 && t <= to).ToList()
                    });
                }
            }
            await worker.Call("stop");
            return result;
        }
        finally
        {
            lock (workers) workers.Remove(worker);
            worker.Dispose();
        }
    }
}
