using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitBridge;

// Only the ExternalEvent handler accesses the Revit API.
public sealed class App : IExternalApplication
{
    private CancellationTokenSource? stop;
    private ExternalEvent? signal;
    private Handler? handler;

    public Result OnStartup(UIControlledApplication application)
    {
        try
        {
            handler = new Handler();
            signal = ExternalEvent.Create(handler);
            stop = new CancellationTokenSource();
            _ = Listen(stop.Token, signal, handler);
            return Result.Succeeded;
        }
        catch { return Result.Failed; }
    }

    public Result OnShutdown(UIControlledApplication application)
    {
        stop?.Cancel();
        signal?.Dispose();
        return Result.Succeeded;
    }

    private static async Task Listen(CancellationToken ct, ExternalEvent signal, Handler handler)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream("RevitMcpBridge.v1", PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(ct);
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 1024, true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true) { AutoFlush = true };
                var input = await reader.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                if (input == null || input.Length > 4096)
                {
                    await writer.WriteLineAsync("{\"error\":\"Invalid request\"}");
                    continue;
                }
                // Keep the original status request for backward compatibility.
                var data = input == "status" ? "{\"op\":\"status\"}" : input;
                JsonElement root;
                try { using var parsed = JsonDocument.Parse(data); root = parsed.RootElement.Clone(); }
                catch (JsonException) { await writer.WriteLineAsync("{\"error\":\"Invalid JSON\"}"); continue; }
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("op", out var op) || op.ValueKind != JsonValueKind.String ||
                    (op.GetString() != "status" && op.GetString() != "create_wall" && op.GetString() != "get_wall" && op.GetString() != "list_types" && op.GetString() != "create_level" && op.GetString() != "create_floor"))
                {
                    await writer.WriteLineAsync("{\"error\":\"Unsupported request\"}"); continue;
                }
                var item = new WorkItem(root);
                handler.Pending.Enqueue(item);
                var raised = signal.Raise();
                if (raised != ExternalEventRequest.Accepted && raised != ExternalEventRequest.Pending)
                    item.CancelBeforeStart(JsonSerializer.Serialize(new { error = "Revit did not accept the API event", reason = raised.ToString() }));
                string response;
                try { response = await item.Completion.Task.WaitAsync(TimeSpan.FromSeconds(15), ct); }
                catch (TimeoutException)
                {
                    bool cancelled = item.CancelBeforeStart(null);
                    response = JsonSerializer.Serialize(new { error = cancelled ? "Request timed out before execution; no change was made" : "Request timed out during execution; outcome is unknown. Inspect the model before retrying.", outcome_unknown = !cancelled });
                }
                await writer.WriteLineAsync(response);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch { if (!ct.IsCancellationRequested) await Task.Delay(250, ct); }
        }
    }
}

public sealed class WorkItem(JsonElement input)
{
    private readonly object gate = new();
    private bool started;
    private bool cancelled;
    public JsonElement Input { get; } = input;
    public TaskCompletionSource<string> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool TryStart() { lock (gate) { if (cancelled) return false; started = true; return true; } }
    public bool CancelBeforeStart(string? response) { lock (gate) { if (started) return false; cancelled = true; if (response != null) Completion.TrySetResult(response); return true; } }
}

public sealed class Handler : IExternalEventHandler
{
    public readonly ConcurrentQueue<WorkItem> Pending = new();
    private const double MmPerFoot = 304.8;
    public void Execute(UIApplication ui)
    {
        while (Pending.TryDequeue(out var item))
        {
            if (!item.TryStart()) continue;
            try { item.Completion.TrySetResult(JsonSerializer.Serialize(Handle(ui, item.Input))); }
            catch (Exception ex) { item.Completion.TrySetResult(JsonSerializer.Serialize(new { error = ex.Message })); }
        }
    }

    private static object Handle(UIApplication ui, JsonElement input)
    {
        var document = ui.ActiveUIDocument?.Document;
        string op = input.GetProperty("op").GetString()!;
        if (op == "status") return new {
            connected = true, revit_version = ui.Application.VersionNumber, revit_build = ui.Application.VersionBuild,
            document = document == null ? null : new { title = document.Title, runtime_id = document.GetHashCode(), path = document.PathName,
                is_modified = document.IsModified, is_family = document.IsFamilyDocument, is_workshared = document.IsWorkshared }
        };
        if (document == null) throw new InvalidOperationException("No active document");
        int expected = input.GetProperty("document_runtime_id").GetInt32();
        if (document.GetHashCode() != expected) throw new InvalidOperationException("Active document changed; call revit_status and retry with the current document ID");
        if (op == "list_types")
        {
            var levels = new FilteredElementCollector(document).OfClass(typeof(Level)).Cast<Level>().Select(x => new { id = x.Id.Value, name = x.Name, elevation_mm = x.Elevation * MmPerFoot }).ToArray();
            var floors = new FilteredElementCollector(document).OfClass(typeof(FloorType)).Cast<FloorType>().Select(x => new { id = x.Id.Value, name = x.Name }).ToArray();
            var roofs = new FilteredElementCollector(document).OfClass(typeof(RoofType)).Cast<RoofType>().Select(x => new { id = x.Id.Value, name = x.Name }).ToArray();
            var symbols = new FilteredElementCollector(document).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().Where(x => x.Category != null && (x.Category.Id.Value == (long)BuiltInCategory.OST_Doors || x.Category.Id.Value == (long)BuiltInCategory.OST_Windows)).Select(x => new { id = x.Id.Value, name = x.Name, family = x.FamilyName, category_id = x.Category.Id.Value }).ToArray();
            return new { document_runtime_id = expected, levels, floor_types = floors, roof_types = roofs, door_window_types = symbols };
        }
        if (op == "create_level" || op == "create_floor")
            return CreateElement(document, input, op, expected);
        if (op == "get_wall")
        {
            long id = input.GetProperty("element_id").GetInt64();
            if (document.GetElement(new ElementId(id)) is not Wall wall) throw new InvalidOperationException("Wall not found in active document");
            if (wall.Location is not LocationCurve location || location.Curve is not Line line) throw new InvalidOperationException("Wall is not straight");
            var a = line.GetEndPoint(0); var b = line.GetEndPoint(1);
            var height = wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)?.AsDouble();
            return new { found = true, element_id = wall.Id.Value, document_runtime_id = expected,
                start_mm = new[] { a.X * MmPerFoot, a.Y * MmPerFoot, a.Z * MmPerFoot },
                end_mm = new[] { b.X * MmPerFoot, b.Y * MmPerFoot, b.Z * MmPerFoot }, height_mm = height * MmPerFoot };
        }
        if (document.IsFamilyDocument || document.IsReadOnly) throw new InvalidOperationException("An editable project document is required");
        double x1 = Number(input, "x1_mm"), y1 = Number(input, "y1_mm"), x2 = Number(input, "x2_mm"), y2 = Number(input, "y2_mm"), heightMm = Number(input, "height_mm");
        if (Math.Abs(x1)>1000000 || Math.Abs(y1)>1000000 || Math.Abs(x2)>1000000 || Math.Abs(y2)>1000000 || heightMm < 100 || heightMm > 30000 || Math.Sqrt(Math.Pow(x2-x1,2)+Math.Pow(y2-y1,2)) < 100)
            throw new ArgumentException("Wall length must be at least 100 mm, height 100-30000 mm, and coordinates within +/-1000000 mm");
        var level = new FilteredElementCollector(document).OfClass(typeof(Level)).Cast<Level>().OrderBy(x => x.Elevation).FirstOrDefault() ?? throw new InvalidOperationException("No level found in active project");
        var wallType = new FilteredElementCollector(document).OfClass(typeof(WallType)).Cast<WallType>().FirstOrDefault(x => x.Kind == WallKind.Basic) ?? throw new InvalidOperationException("No basic wall type found in active project");
        var curve = Line.CreateBound(new XYZ(x1/MmPerFoot, y1/MmPerFoot, level.Elevation), new XYZ(x2/MmPerFoot, y2/MmPerFoot, level.Elevation));
        using var tx = new Transaction(document, "MCP: create wall");
        if (tx.Start() != TransactionStatus.Started) throw new InvalidOperationException("Could not start transaction");
        try
        {
            var wall = Wall.Create(document, curve, wallType.Id, level.Id, heightMm/MmPerFoot, 0, false, false);
            long wallId = wall.Id.Value;
            var status = tx.Commit();
            if (status != TransactionStatus.Committed) throw new InvalidOperationException($"Transaction did not commit: {status}; inspect the model before retrying");
            return new { created = true, element_id = wallId, document_runtime_id = expected, level = level.Name, wall_type = wallType.Name, height_mm = heightMm };
        }
        catch { if (tx.GetStatus() == TransactionStatus.Started) tx.RollBack(); throw; }
    }
    private static object CreateElement(Document doc, JsonElement input, string op, int documentId)
    {
        if (doc.IsFamilyDocument || doc.IsReadOnly) throw new InvalidOperationException("An editable project document is required");
        using var tx = new Transaction(doc, "MCP: " + op);
        if (tx.Start() != TransactionStatus.Started) throw new InvalidOperationException("Could not start transaction");
        try
        {
            Element element;
            if (op == "create_level")
            {
                double elevation = Number(input, "elevation_mm");
                if (Math.Abs(elevation) > 1000000) throw new ArgumentException("Elevation out of range");
                element = Level.Create(doc, elevation / MmPerFoot);
            }
            else
            {
                var level = doc.GetElement(new ElementId(input.GetProperty("level_id").GetInt64())) as Level ?? throw new ArgumentException("Level not found");
                double x1 = Number(input,"x1_mm"), y1 = Number(input,"y1_mm"), x2 = Number(input,"x2_mm"), y2 = Number(input,"y2_mm");
                if (new[]{x1,y1,x2,y2}.Any(x => Math.Abs(x)>1000000) || Math.Abs(x2-x1)<100 || Math.Abs(y2-y1)<100) throw new ArgumentException("Rectangle must be at least 100 mm per side and within coordinate limits");
                var a=new XYZ(x1/MmPerFoot,y1/MmPerFoot,0); var b=new XYZ(x2/MmPerFoot,y1/MmPerFoot,0); var c=new XYZ(x2/MmPerFoot,y2/MmPerFoot,0); var d=new XYZ(x1/MmPerFoot,y2/MmPerFoot,0);
                var curves = new[]{Line.CreateBound(a,b),Line.CreateBound(b,c),Line.CreateBound(c,d),Line.CreateBound(d,a)};
                var floorType = doc.GetElement(new ElementId(input.GetProperty("type_id").GetInt64())) as FloorType ?? throw new ArgumentException("Floor type not found");
                var loop = new CurveLoop(); foreach (var curve in curves) loop.Append(curve);
                element = Floor.Create(doc, new List<CurveLoop>{loop}, floorType.Id, level.Id);
            }
            long id = element.Id.Value;
            var result = tx.Commit();
            if (result != TransactionStatus.Committed) throw new InvalidOperationException($"Transaction status {result}; inspect the model before retrying");
            return new { created = true, operation = op, element_id = id, document_runtime_id = documentId };
        }
        catch { if (tx.GetStatus() == TransactionStatus.Started) tx.RollBack(); throw; }
    }

    private static double Number(JsonElement input, string name)
    {
        var value = input.GetProperty(name).GetDouble();
        if (!double.IsFinite(value)) throw new ArgumentException($"{name} must be finite");
        return value;
    }
    public string GetName() => "Revit MCP bridge";
}
