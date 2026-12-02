using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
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
                var input = await ReadBoundedLine(reader, ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
                if (input == null)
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
                    (op.GetString() != "status" && op.GetString() != "list_ui_commands" && op.GetString() != "post_ui_command" && op.GetString() != "create_wall" && op.GetString() != "get_wall" && op.GetString() != "list_types" && op.GetString() != "list_mep_types" && op.GetString() != "create_pipe" && op.GetString() != "create_duct" && op.GetString() != "create_level" && op.GetString() != "create_floor" && op.GetString() != "list_elements" && op.GetString() != "list_category_elements" && op.GetString() != "get_element" && op.GetString() != "move_element" && op.GetString() != "copy_element" && op.GetString() != "rotate_element" && op.GetString() != "create_hosted" && op.GetString() != "get_warnings" && op.GetString() != "list_views" && op.GetString() != "list_view_types" && op.GetString() != "list_sheets" && op.GetString() != "list_families" && op.GetString() != "list_categories" && op.GetString() != "list_spatial_elements" && op.GetString() != "list_links" && op.GetString() != "list_schedules" && op.GetString() != "list_worksets" && op.GetString() != "create_plan_view" && op.GetString() != "create_sheet" && op.GetString() != "place_view_on_sheet" && op.GetString() != "create_schedule" && op.GetString() != "save_as" && op.GetString() != "open_project" && op.GetString() != "preview_delete" && op.GetString() != "delete_element" && op.GetString() != "set_text_parameter"))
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
            catch (Exception ex) { System.Diagnostics.Trace.TraceError("Revit MCP pipe failure: {0}", ex); if (!ct.IsCancellationRequested) await Task.Delay(250, ct); }
        }
    }

    private static async Task<string?> ReadBoundedLine(StreamReader reader, CancellationToken ct)
    {
        var result = new StringBuilder(); var buffer = new char[1];
        while (await reader.ReadAsync(buffer.AsMemory(), ct) != 0) {
            if (buffer[0] == '\n') return result.ToString().TrimEnd('\r');
            if (result.Length >= 4096) return null;
            result.Append(buffer[0]);
        }
        return null;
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
    private sealed record UiCommandDefinition(
        [property: JsonPropertyName("command_name")] string CommandName,
        [property: JsonPropertyName("command_id")] string CommandId,
        [property: JsonPropertyName("paths")] string Paths);
    private static readonly Lazy<UiCommandDefinition[]> UiCommandCatalog = new(() =>
    {
        using var stream = typeof(Handler).Assembly.GetManifestResourceStream("RevitBridge.revit_2027_ui_commands.json")
            ?? throw new InvalidOperationException("The Revit 2027 UI command catalog is missing");
        return JsonSerializer.Deserialize<UiCommandDefinition[]>(stream)
            ?? throw new InvalidOperationException("The Revit 2027 UI command catalog is invalid");
    });
    private static readonly ConcurrentDictionary<string, int> DocumentIds = new(StringComparer.Ordinal);
    private static int nextDocumentId;
    private static int DocumentId(Document document)
    {
        string elementUniqueId = document.IsFamilyDocument
            ? document.OwnerFamily?.UniqueId ?? throw new InvalidOperationException("Family document identity is unavailable")
            : document.ProjectInformation?.UniqueId ?? throw new InvalidOperationException("Project document identity is unavailable");
        string key = $"{document.IsFamilyDocument}|{document.PathName}|{elementUniqueId}";
        return DocumentIds.GetOrAdd(key, _ => Interlocked.Increment(ref nextDocumentId));
    }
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
        if (op == "open_project") {
            string path = input.GetProperty("path").GetString() ?? throw new ArgumentException("Path is required");
            if (!System.IO.Path.IsPathFullyQualified(path) || !File.Exists(path)) throw new ArgumentException("An existing absolute path is required");
            var opened = ui.OpenAndActivateDocument(path);
            return new { opened = true, title = opened.Document.Title, document_runtime_id = DocumentId(opened.Document) };
        }
        if (op == "status") return new {
            connected = true, revit_version = ui.Application.VersionNumber, revit_build = ui.Application.VersionBuild,
            document = document == null ? null : new { title = document.Title, runtime_id = DocumentId(document), path = document.PathName,
                is_modified = document.IsModified, is_family = document.IsFamilyDocument, is_workshared = document.IsWorkshared }
        };
        if (op == "list_ui_commands")
        {
            var (offset, limit) = GetPage(input);
            var catalog = UiCommandCatalog.Value;
            var page = catalog.Skip(offset).Take(limit + 1).ToArray();
            var commands = page.Take(limit).Select(command =>
            {
                var commandId = RevitCommandId.LookupCommandId(command.CommandId);
                return new { name = command.CommandName, command_id = command.CommandId, paths = command.Paths,
                    found = commandId != null, can_post = commandId != null && ui.CanPostCommand(commandId) };
            }).ToArray();
            return new { revit_version = ui.Application.VersionNumber, count = catalog.Length, offset, limit,
                has_more = page.Length > limit, commands };
        }
        if (document == null) throw new InvalidOperationException("No active document");
        int expected = input.GetProperty("document_runtime_id").GetInt32();
        if (DocumentId(document) != expected) throw new InvalidOperationException("Active document changed; call revit_status and retry with the current document ID");
        if (op == "post_ui_command")
        {
            string requestedCommandId = input.GetProperty("command_id").GetString() ?? throw new ArgumentException("Command ID is required");
            var command = UiCommandCatalog.Value.FirstOrDefault(item => item.CommandId == requestedCommandId)
                ?? throw new ArgumentException("Unknown Revit UI command; call revit_list_ui_commands for supported IDs");
            var commandId = RevitCommandId.LookupCommandId(command.CommandId)
                ?? throw new ArgumentException("Revit does not recognize this command ID");
            if (!ui.CanPostCommand(commandId)) throw new InvalidOperationException("Revit cannot post this command in the current UI context");
            ui.PostCommand(commandId);
            return new { posted = true, command = command.CommandName, command_id = command.CommandId, document_runtime_id = expected,
                note = "Command queued; inspect Revit for completion, prompts, or dialogs." };
        }
        if (op == "create_plan_view")
        {
            if (document.IsFamilyDocument || document.IsReadOnly) throw new InvalidOperationException("An editable project document is required");
            var viewType = document.GetElement(new ElementId(input.GetProperty("view_type_id").GetInt64())) as ViewFamilyType
                ?? throw new ArgumentException("View family type not found");
            if (viewType.ViewFamily != ViewFamily.FloorPlan && viewType.ViewFamily != ViewFamily.CeilingPlan)
                throw new ArgumentException("Only floor and ceiling plan views are supported");
            var planLevel = document.GetElement(new ElementId(input.GetProperty("level_id").GetInt64())) as Level
                ?? throw new ArgumentException("Level not found");
            using var planTx = new Transaction(document, "MCP: create plan view");
            if (planTx.Start() != TransactionStatus.Started) throw new InvalidOperationException("Could not start transaction");
            try
            {
                var view = ViewPlan.Create(document, viewType.Id, planLevel.Id);
                var result = planTx.Commit();
                if (result != TransactionStatus.Committed) throw new InvalidOperationException($"Transaction status {result}; inspect the model");
                return new { created = true, operation = op, element_id = view.Id.Value, document_runtime_id = expected, view_type = viewType.Name, level = planLevel.Name };
            }
            catch { if (planTx.GetStatus() == TransactionStatus.Started) planTx.RollBack(); throw; }
        }
        if (op == "create_sheet")
        {
            if (document.IsFamilyDocument || document.IsReadOnly) throw new InvalidOperationException("An editable project document is required");
            long titleBlockTypeId = input.GetProperty("title_block_type_id").GetInt64();
            ElementId titleBlockId = ElementId.InvalidElementId;
            if (titleBlockTypeId != 0)
            {
                var titleBlock = document.GetElement(new ElementId(titleBlockTypeId)) as FamilySymbol
                    ?? throw new ArgumentException("Title block type not found");
                if (titleBlock.Category?.Id.Value != (long)BuiltInCategory.OST_TitleBlocks)
                    throw new ArgumentException("Type must be a title block family type");
                titleBlockId = titleBlock.Id;
            }
            using var sheetTx = new Transaction(document, "MCP: create sheet");
            if (sheetTx.Start() != TransactionStatus.Started) throw new InvalidOperationException("Could not start transaction");
            try
            {
                var sheet = ViewSheet.Create(document, titleBlockId);
                var result = sheetTx.Commit();
                if (result != TransactionStatus.Committed) throw new InvalidOperationException($"Transaction status {result}; inspect the model");
                return new { created = true, operation = op, element_id = sheet.Id.Value, sheet_number = sheet.SheetNumber, name = sheet.Name, document_runtime_id = expected };
            }
            catch { if (sheetTx.GetStatus() == TransactionStatus.Started) sheetTx.RollBack(); throw; }
        }
        if (op == "place_view_on_sheet")
        {
            if (document.IsFamilyDocument || document.IsReadOnly) throw new InvalidOperationException("An editable project document is required");
            var sheet = document.GetElement(new ElementId(input.GetProperty("sheet_id").GetInt64())) as ViewSheet
                ?? throw new ArgumentException("Sheet not found");
            var view = document.GetElement(new ElementId(input.GetProperty("view_id").GetInt64())) as View
                ?? throw new ArgumentException("View not found");
            if (view.IsTemplate || view is ViewSheet || view is ViewSchedule)
                throw new ArgumentException("Only non-template, non-schedule views can be placed with this operation");
            double x = Number(input, "x_mm"), y = Number(input, "y_mm");
            if (Math.Abs(x) > 1000000 || Math.Abs(y) > 1000000) throw new ArgumentException("Placement coordinates exceed limits");
            if (!Viewport.CanAddViewToSheet(document, sheet.Id, view.Id))
                throw new InvalidOperationException("View cannot be placed on this sheet");
            using var placementTx = new Transaction(document, "MCP: place view on sheet");
            if (placementTx.Start() != TransactionStatus.Started) throw new InvalidOperationException("Could not start transaction");
            try
            {
                var viewport = Viewport.Create(document, sheet.Id, view.Id, new XYZ(x / MmPerFoot, y / MmPerFoot, 0));
                var result = placementTx.Commit();
                if (result != TransactionStatus.Committed) throw new InvalidOperationException($"Transaction status {result}; inspect the model");
                return new { placed = true, viewport_id = viewport.Id.Value, sheet_id = sheet.Id.Value, view_id = view.Id.Value, document_runtime_id = expected };
            }
            catch { if (placementTx.GetStatus() == TransactionStatus.Started) placementTx.RollBack(); throw; }
        }
        if (op == "create_schedule")
        {
            if (document.IsFamilyDocument || document.IsReadOnly) throw new InvalidOperationException("An editable project document is required");
            long categoryId = input.GetProperty("category_id").GetInt64();
            if (categoryId == 0) throw new ArgumentException("A valid category ID is required");
            using var scheduleTx = new Transaction(document, "MCP: create schedule");
            if (scheduleTx.Start() != TransactionStatus.Started) throw new InvalidOperationException("Could not start transaction");
            try
            {
                var schedule = ViewSchedule.CreateSchedule(document, new ElementId(categoryId));
                var result = scheduleTx.Commit();
                if (result != TransactionStatus.Committed) throw new InvalidOperationException($"Transaction status {result}; inspect the model");
                return new { created = true, operation = op, element_id = schedule.Id.Value, name = schedule.Name, document_runtime_id = expected };
            }
            catch { if (scheduleTx.GetStatus() == TransactionStatus.Started) scheduleTx.RollBack(); throw; }
        }
        if (op == "preview_delete" || op == "delete_element") {
            if (document.IsReadOnly) throw new InvalidOperationException("An editable document is required");
            var id = new ElementId(input.GetProperty("element_id").GetInt64());
            var target = document.GetElement(id) ?? throw new ArgumentException("Element not found");
            if (target.Pinned) throw new InvalidOperationException("Pinned elements cannot be deleted by this tool");
            using var deletion = new Transaction(document, "MCP: " + op);
            if (deletion.Start() != TransactionStatus.Started) throw new InvalidOperationException("Could not start transaction");
            try {
                var removed = document.Delete(id).Select(x => x.Value).OrderBy(x => x).ToArray();
                if (op == "preview_delete") {
                    if (deletion.RollBack() != TransactionStatus.RolledBack) throw new InvalidOperationException("Rollback was not confirmed; inspect the model");
                    return new { preview = true, element_id = id.Value, affected_ids = removed, document_runtime_id = expected };
                }
                var confirmed = input.GetProperty("expected_ids").EnumerateArray().Select(x => x.GetInt64()).Distinct().OrderBy(x => x).ToArray();
                if (!removed.SequenceEqual(confirmed)) throw new InvalidOperationException("Delete impact changed; repeat the preview");
                if (deletion.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("Commit was not confirmed; inspect the model");
                return new { deleted = true, affected_ids = removed, document_runtime_id = expected };
            } catch { if (deletion.GetStatus() == TransactionStatus.Started) deletion.RollBack(); throw; }
        }
        if (op == "set_text_parameter") {
            var element = document.GetElement(new ElementId(input.GetProperty("element_id").GetInt64())) ?? throw new ArgumentException("Element not found");
            long parameterId = input.GetProperty("parameter_id").GetInt64();
            var matches = element.Parameters.Cast<Parameter>().Where(p => p.Id.Value == parameterId).ToArray();
            if (matches.Length != 1) throw new ArgumentException("Parameter ID is missing or ambiguous on this element");
            var parameter = matches[0];
            if (parameter.IsReadOnly || parameter.StorageType != StorageType.String) throw new ArgumentException("Parameter must be writable and store text");
            string value = input.GetProperty("value").GetString() ?? throw new ArgumentException("Value must be text");
            if (value.Length > 2000) throw new ArgumentException("Text exceeds limit");
            using var change = new Transaction(document, "MCP: set text parameter");
            if (change.Start() != TransactionStatus.Started) throw new InvalidOperationException("Could not start transaction");
            try {
                if (!parameter.Set(value)) throw new InvalidOperationException("Revit rejected parameter value");
                if (change.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("Commit was not confirmed; inspect the model");
                return new { updated = true, element_id = element.Id.Value, parameter_id = parameterId, document_runtime_id = expected };
            } catch { if (change.GetStatus() == TransactionStatus.Started) change.RollBack(); throw; }
        }
        if (op == "get_warnings") return new { document_runtime_id = expected, warnings = document.GetWarnings().Take(200).Select(w => new { description = w.GetDescriptionText(), failing_element_ids = w.GetFailingElements().Select(id => id.Value).ToArray(), additional_element_ids = w.GetAdditionalElements().Select(id => id.Value).ToArray() }).ToArray() };
        if (op == "create_pipe" || op == "create_duct")
        {
            if (document.IsFamilyDocument || document.IsReadOnly) throw new InvalidOperationException("An editable project document is required");
            long systemTypeId = input.GetProperty("system_type_id").GetInt64();
            long curveTypeId = input.GetProperty("curve_type_id").GetInt64();
            var mepLevel = document.GetElement(new ElementId(input.GetProperty("level_id").GetInt64())) as Level
                ?? throw new ArgumentException("Level not found");
            XYZ start = new(Number(input, "start_x_mm") / MmPerFoot, Number(input, "start_y_mm") / MmPerFoot, Number(input, "start_z_mm") / MmPerFoot);
            XYZ end = new(Number(input, "end_x_mm") / MmPerFoot, Number(input, "end_y_mm") / MmPerFoot, Number(input, "end_z_mm") / MmPerFoot);
            if (start.DistanceTo(end) * MmPerFoot < 50) throw new ArgumentException("MEP run length must be at least 50 mm");
            using var mepTx = new Transaction(document, "MCP: " + op);
            if (mepTx.Start() != TransactionStatus.Started) throw new InvalidOperationException("Could not start transaction");
            try
            {
                Element mepCurve;
                if (op == "create_pipe")
                {
                    var systemType = document.GetElement(new ElementId(systemTypeId)) as PipingSystemType
                        ?? throw new ArgumentException("Piping system type not found");
                    var pipeType = document.GetElement(new ElementId(curveTypeId)) as PipeType
                        ?? throw new ArgumentException("Pipe type not found");
                    mepCurve = Pipe.Create(document, systemType.Id, pipeType.Id, mepLevel.Id, start, end);
                }
                else
                {
                    var systemType = document.GetElement(new ElementId(systemTypeId)) as MechanicalSystemType
                        ?? throw new ArgumentException("Duct system type not found");
                    var ductType = document.GetElement(new ElementId(curveTypeId)) as DuctType
                        ?? throw new ArgumentException("Duct type not found");
                    mepCurve = Duct.Create(document, systemType.Id, ductType.Id, mepLevel.Id, start, end);
                }
                var result = mepTx.Commit();
                if (result != TransactionStatus.Committed) throw new InvalidOperationException($"Transaction status {result}; inspect the model");
                return new { created = true, operation = op, element_id = mepCurve.Id.Value, document_runtime_id = expected };
            }
            catch { if (mepTx.GetStatus() == TransactionStatus.Started) mepTx.RollBack(); throw; }
        }
        if (op == "list_views")
        {
            var (offset, limit) = GetPage(input);
            var page = GetPageItems(new FilteredElementCollector(document).OfClass(typeof(View)).Cast<View>()
                .Where(view => !view.IsTemplate && view.ViewType != ViewType.Internal).OrderBy(view => view.Id.Value), offset, limit);
            return new { document_runtime_id = expected, offset, limit, has_more = page.HasMore,
                items = page.Items.Select(view => new { id = view.Id.Value, name = view.Name, view_type = view.ViewType.ToString(), scale = view.Scale }).ToArray() };
        }
        if (op == "list_view_types")
        {
            var (offset, limit) = GetPage(input);
            var page = GetPageItems(new FilteredElementCollector(document).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
                .OrderBy(type => type.Id.Value), offset, limit);
            return new { document_runtime_id = expected, offset, limit, has_more = page.HasMore,
                items = page.Items.Select(type => new { id = type.Id.Value, name = type.Name, view_family = type.ViewFamily.ToString() }).ToArray() };
        }
        if (op == "list_sheets")
        {
            var (offset, limit) = GetPage(input);
            var page = GetPageItems(new FilteredElementCollector(document).OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
                .OrderBy(sheet => sheet.Id.Value), offset, limit);
            return new { document_runtime_id = expected, offset, limit, has_more = page.HasMore,
                items = page.Items.Select(sheet => new { id = sheet.Id.Value, number = sheet.SheetNumber, name = sheet.Name,
                    placed_view_ids = sheet.GetAllPlacedViews().Select(id => id.Value).OrderBy(id => id).ToArray() }).ToArray() };
        }
        if (op == "list_families")
        {
            var (offset, limit) = GetPage(input);
            long categoryId = input.GetProperty("category_id").GetInt64();
            var collector = new FilteredElementCollector(document).OfClass(typeof(FamilySymbol));
            if (categoryId != 0) collector.OfCategoryId(new ElementId(categoryId));
            var page = GetPageItems(collector.Cast<FamilySymbol>().OrderBy(symbol => symbol.Id.Value), offset, limit);
            return new { document_runtime_id = expected, offset, limit, has_more = page.HasMore,
                items = page.Items.Select(symbol => new { id = symbol.Id.Value, name = symbol.Name, family = symbol.FamilyName,
                    category = symbol.Category?.Name, category_id = symbol.Category?.Id.Value }).ToArray() };
        }
        if (op == "list_categories")
        {
            var (offset, limit) = GetPage(input);
            var page = GetPageItems(document.Settings.Categories.Cast<Category>().OrderBy(category => category.Id.Value), offset, limit);
            return new { document_runtime_id = expected, offset, limit, has_more = page.HasMore,
                items = page.Items.Select(category => new { id = category.Id.Value, name = category.Name,
                    category_type = category.CategoryType.ToString(), has_material_quantities = category.HasMaterialQuantities }).ToArray() };
        }
        if (op == "list_category_elements")
        {
            var (offset, limit) = GetPage(input);
            string categoryKey = input.GetProperty("category_key").GetString() ?? throw new ArgumentException("Category key is required");
            BuiltInCategory category = categoryKey switch
            {
                "walls" => BuiltInCategory.OST_Walls,
                "doors" => BuiltInCategory.OST_Doors,
                "windows" => BuiltInCategory.OST_Windows,
                "floors" => BuiltInCategory.OST_Floors,
                "roofs" => BuiltInCategory.OST_Roofs,
                "ceilings" => BuiltInCategory.OST_Ceilings,
                "columns" => BuiltInCategory.OST_Columns,
                "structural_columns" => BuiltInCategory.OST_StructuralColumns,
                "structural_framing" => BuiltInCategory.OST_StructuralFraming,
                "furniture" => BuiltInCategory.OST_Furniture,
                "lighting_fixtures" => BuiltInCategory.OST_LightingFixtures,
                "mechanical_equipment" => BuiltInCategory.OST_MechanicalEquipment,
                "plumbing_fixtures" => BuiltInCategory.OST_PlumbingFixtures,
                "ducts" => BuiltInCategory.OST_DuctCurves,
                "pipes" => BuiltInCategory.OST_PipeCurves,
                "duct_fittings" => BuiltInCategory.OST_DuctFitting,
                "pipe_fittings" => BuiltInCategory.OST_PipeFitting,
                "electrical_fixtures" => BuiltInCategory.OST_ElectricalFixtures,
                "cable_trays" => BuiltInCategory.OST_CableTray,
                "conduits" => BuiltInCategory.OST_Conduit,
                "generic_models" => BuiltInCategory.OST_GenericModel,
                "levels" => BuiltInCategory.OST_Levels,
                "grids" => BuiltInCategory.OST_Grids,
                "duct_terminals" => BuiltInCategory.OST_DuctTerminal,
                "sprinklers" => BuiltInCategory.OST_Sprinklers,
                "fire_alarm_devices" => BuiltInCategory.OST_FireAlarmDevices,
                "data_devices" => BuiltInCategory.OST_DataDevices,
                "lighting_devices" => BuiltInCategory.OST_LightingDevices,
                "security_devices" => BuiltInCategory.OST_SecurityDevices,
                "cable_tray_fittings" => BuiltInCategory.OST_CableTrayFitting,
                "conduit_fittings" => BuiltInCategory.OST_ConduitFitting,
                "plumbing_equipment" => BuiltInCategory.OST_PlumbingEquipment,
                "communication_devices" => BuiltInCategory.OST_CommunicationDevices,
                "structural_foundations" => BuiltInCategory.OST_StructuralFoundation,
                "parking" => BuiltInCategory.OST_Parking,
                _ => throw new ArgumentException("Unsupported element category")
            };
            var page = GetPageItems(new FilteredElementCollector(document).OfCategory(category)
                .WhereElementIsNotElementType().OrderBy(element => element.Id.Value), offset, limit);
            return new { document_runtime_id = expected, category_key = categoryKey, offset, limit, has_more = page.HasMore,
                items = page.Items.Select(element => {
                    var typeId = element.GetTypeId();
                    var levelId = element.LevelId;
                    return new { id = element.Id.Value, name = element.Name, category = element.Category?.Name,
                        class_name = element.GetType().Name, type_id = typeId.Value,
                        type_name = document.GetElement(typeId)?.Name, level_id = levelId.Value };
                }).ToArray() };
        }
        if (op == "list_spatial_elements")
        {
            var (offset, limit) = GetPage(input);
            string kind = input.GetProperty("kind").GetString() ?? throw new ArgumentException("Spatial element kind is required");
            BuiltInCategory category = kind switch
            {
                "room" => BuiltInCategory.OST_Rooms,
                "space" => BuiltInCategory.OST_MEPSpaces,
                _ => throw new ArgumentException("Kind must be room or space")
            };
            var page = GetPageItems(new FilteredElementCollector(document).OfCategory(category)
                .WhereElementIsNotElementType().Cast<SpatialElement>().OrderBy(element => element.Id.Value), offset, limit);
            return new { document_runtime_id = expected, kind, offset, limit, has_more = page.HasMore,
                items = page.Items.Select(element => {
                    var point = (element.Location as LocationPoint)?.Point;
                    return new { id = element.Id.Value, name = element.Name, level_id = element.LevelId.Value,
                        level_name = (document.GetElement(element.LevelId) as Level)?.Name,
                        area_m2 = element.Area * 0.09290304,
                        location_mm = point == null ? null : new[] { point.X * MmPerFoot, point.Y * MmPerFoot, point.Z * MmPerFoot } };
                }).ToArray() };
        }
        if (op == "list_links")
        {
            var (offset, limit) = GetPage(input);
            var page = GetPageItems(new FilteredElementCollector(document).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>()
                .OrderBy(link => link.Id.Value), offset, limit);
            return new { document_runtime_id = expected, offset, limit, has_more = page.HasMore,
                items = page.Items.Select(link => new { id = link.Id.Value, name = link.Name, type_id = link.GetTypeId().Value,
                    is_loaded = link.GetLinkDocument() != null, is_pinned = link.Pinned }).ToArray() };
        }
        if (op == "list_schedules")
        {
            var (offset, limit) = GetPage(input);
            var page = GetPageItems(new FilteredElementCollector(document).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>()
                .Where(schedule => !schedule.IsTemplate).OrderBy(schedule => schedule.Id.Value), offset, limit);
            return new { document_runtime_id = expected, offset, limit, has_more = page.HasMore,
                items = page.Items.Select(schedule => new { id = schedule.Id.Value, name = schedule.Name,
                    field_names = Enumerable.Range(0, schedule.Definition.GetFieldCount())
                        .Select(index => schedule.Definition.GetField(index).GetName()).ToArray(),
                    is_itemized = schedule.Definition.IsItemized }).ToArray() };
        }
        if (op == "list_worksets")
        {
            var (offset, limit) = GetPage(input);
            IEnumerable<Workset> worksets = document.IsWorkshared
                ? new FilteredWorksetCollector(document).OfKind(WorksetKind.UserWorkset).ToWorksets()
                : Enumerable.Empty<Workset>();
            var page = GetPageItems(worksets.OrderBy(workset => workset.Id.IntegerValue), offset, limit);
            return new { document_runtime_id = expected, offset, limit, has_more = page.HasMore,
                items = page.Items.Select(workset => new { id = workset.Id.IntegerValue, name = workset.Name,
                    is_open = workset.IsOpen, is_editable = workset.IsEditable }).ToArray() };
        }
        if (op == "save_as") {
            string path = input.GetProperty("path").GetString() ?? throw new ArgumentException("Path is required");
            if (!System.IO.Path.IsPathFullyQualified(path) || !path.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("An absolute .rvt path is required");
            if (File.Exists(path)) throw new InvalidOperationException("Destination already exists; choose a new file name");
            using var options = new SaveAsOptions { OverwriteExistingFile = false };
            document.SaveAs(path, options); return new { saved = true, path, document_runtime_id = expected };
        }
        if (op == "move_element" || op == "copy_element" || op == "rotate_element")
        {
            if (document.IsReadOnly) throw new InvalidOperationException("An editable document is required");
            var elementId = new ElementId(input.GetProperty("element_id").GetInt64());
            if (document.GetElement(elementId) == null) throw new ArgumentException("Element not found");
            double x = Number(input, "x_mm"), y = Number(input, "y_mm"), z = Number(input, "z_mm");
            if (new[] { x, y, z }.Any(v => Math.Abs(v) > 1000000)) throw new ArgumentException("Coordinates exceed limits");
            double degrees = op == "rotate_element" ? Number(input, "degrees") : 0;
            if (Math.Abs(degrees) > 36000) throw new ArgumentException("Angle exceeds limits");
            using var transformTx = new Transaction(document, "MCP: " + op);
            if (transformTx.Start() != TransactionStatus.Started) throw new InvalidOperationException("Could not start transaction");
            try
            {
                var point = new XYZ(x / MmPerFoot, y / MmPerFoot, z / MmPerFoot);
                long[] ids;
                if (op == "move_element") { ElementTransformUtils.MoveElement(document, elementId, point); ids = new[] { elementId.Value }; }
                else if (op == "copy_element") { ids = ElementTransformUtils.CopyElement(document, elementId, point).Select(id => id.Value).ToArray(); }
                else { ElementTransformUtils.RotateElement(document, elementId, Line.CreateUnbound(point, XYZ.BasisZ), degrees * Math.PI / 180); ids = new[] { elementId.Value }; }
                var result = transformTx.Commit();
                if (result != TransactionStatus.Committed) throw new InvalidOperationException($"Transaction status {result}; inspect the model before retrying");
                return new { operation = op, element_ids = ids, document_runtime_id = expected };
            }
            catch { if (transformTx.GetStatus() == TransactionStatus.Started) transformTx.RollBack(); throw; }
        }
        if (op == "list_elements")
        {
            int offset = input.GetProperty("offset").GetInt32(), limit = input.GetProperty("limit").GetInt32();
            long categoryId = input.GetProperty("category_id").GetInt64();
            if (offset < 0 || offset > 1000000 || limit < 1 || limit > 50) throw new ArgumentException("Invalid offset or limit");
            var collector = new FilteredElementCollector(document).WhereElementIsNotElementType();
            if (categoryId != 0) collector.OfCategoryId(new ElementId(categoryId));
            var page = collector.OrderBy(e => e.Id.Value).Skip(offset).Take(limit + 1).ToArray();
            return new { document_runtime_id = expected, offset, has_more = page.Length > limit, elements = page.Take(limit).Select(e => new { id = e.Id.Value, name = e.Name, category = e.Category?.Name, category_id = e.Category?.Id.Value, class_name = e.GetType().Name }).ToArray() };
        }
        if (op == "get_element")
        {
            var element = document.GetElement(new ElementId(input.GetProperty("element_id").GetInt64())) ?? throw new ArgumentException("Element not found");
            var parameters = element.Parameters.Cast<Parameter>().Take(100).Select(p => new { id = p.Id.Value, name = p.Definition.Name, storage_type = p.StorageType.ToString(), is_read_only = p.IsReadOnly, value = p.AsValueString(), string_value = p.StorageType == StorageType.String ? p.AsString() : null }).ToArray();
            return new { document_runtime_id = expected, element_id = element.Id.Value, name = element.Name, category = element.Category?.Name, class_name = element.GetType().Name, parameters };
        }
        if (op == "list_types")
        {
            var levels = new FilteredElementCollector(document).OfClass(typeof(Level)).Cast<Level>().Select(x => new { id = x.Id.Value, name = x.Name, elevation_mm = x.Elevation * MmPerFoot }).ToArray();
            var floors = new FilteredElementCollector(document).OfClass(typeof(FloorType)).Cast<FloorType>().Select(x => new { id = x.Id.Value, name = x.Name }).ToArray();
            var roofs = new FilteredElementCollector(document).OfClass(typeof(RoofType)).Cast<RoofType>().Select(x => new { id = x.Id.Value, name = x.Name }).ToArray();
            var symbols = new FilteredElementCollector(document).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().Where(x => x.Category != null && (x.Category.Id.Value == (long)BuiltInCategory.OST_Doors || x.Category.Id.Value == (long)BuiltInCategory.OST_Windows)).Select(x => new { id = x.Id.Value, name = x.Name, family = x.FamilyName, category_id = x.Category.Id.Value }).ToArray();
            var walls = new FilteredElementCollector(document).OfClass(typeof(WallType)).Cast<WallType>().Where(x => x.Kind == WallKind.Basic).Select(x => new { id = x.Id.Value, name = x.Name }).ToArray();
            return new { document_runtime_id = expected, levels, wall_types = walls, floor_types = floors, roof_types = roofs, door_window_types = symbols };
        }
        if (op == "list_mep_types")
        {
            var pipeTypes = new FilteredElementCollector(document).OfClass(typeof(PipeType)).Cast<PipeType>()
                .Select(x => new { id = x.Id.Value, name = x.Name }).OrderBy(x => x.id).ToArray();
            var pipingSystems = new FilteredElementCollector(document).OfClass(typeof(PipingSystemType)).Cast<PipingSystemType>()
                .Select(x => new { id = x.Id.Value, name = x.Name }).OrderBy(x => x.id).ToArray();
            var ductTypes = new FilteredElementCollector(document).OfClass(typeof(DuctType)).Cast<DuctType>()
                .Select(x => new { id = x.Id.Value, name = x.Name }).OrderBy(x => x.id).ToArray();
            var ductSystems = new FilteredElementCollector(document).OfClass(typeof(MechanicalSystemType)).Cast<MechanicalSystemType>()
                .Select(x => new { id = x.Id.Value, name = x.Name }).OrderBy(x => x.id).ToArray();
            return new { document_runtime_id = expected, pipe_types = pipeTypes, piping_system_types = pipingSystems,
                duct_types = ductTypes, duct_system_types = ductSystems };
        }
        if (op == "create_level" || op == "create_floor" || op == "create_roof" || op == "create_hosted")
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
        var level = input.TryGetProperty("level_id", out var levelInput) && levelInput.ValueKind != JsonValueKind.Null ? document.GetElement(new ElementId(levelInput.GetInt64())) as Level ?? throw new ArgumentException("Level not found") : new FilteredElementCollector(document).OfClass(typeof(Level)).Cast<Level>().OrderBy(x => x.Elevation).FirstOrDefault() ?? throw new InvalidOperationException("No level found in active project");
        var wallType = input.TryGetProperty("type_id", out var typeInput) && typeInput.ValueKind != JsonValueKind.Null ? document.GetElement(new ElementId(typeInput.GetInt64())) as WallType ?? throw new ArgumentException("Wall type not found") : new FilteredElementCollector(document).OfClass(typeof(WallType)).Cast<WallType>().FirstOrDefault(x => x.Kind == WallKind.Basic) ?? throw new InvalidOperationException("No basic wall type found in active project");
        if (wallType.Kind != WallKind.Basic) throw new ArgumentException("Wall type must be a basic wall type");
        var curve = Line.CreateBound(new XYZ(x1/MmPerFoot, y1/MmPerFoot, level.Elevation), new XYZ(x2/MmPerFoot, y2/MmPerFoot, level.Elevation));
        // Reject overlapping collinear wall segments at the same level. Wall crossings are not checked here.
        foreach (Wall existing in new FilteredElementCollector(document).OfClass(typeof(Wall)).Cast<Wall>()) {
            if (existing.LevelId != level.Id || existing.Location is not LocationCurve lc || lc.Curve is not Line line) continue;
            XYZ start = curve.GetEndPoint(0), end = curve.GetEndPoint(1), a = line.GetEndPoint(0), b = line.GetEndPoint(1);
            XYZ direction = (end - start).Normalize(); double length = (end - start).GetLength();
            if (Math.Abs((a-start).CrossProduct(direction).Z) > 0.01 || Math.Abs((b-start).CrossProduct(direction).Z) > 0.01) continue;
            double p = (a-start).DotProduct(direction), q = (b-start).DotProduct(direction);
            if (Math.Min(length, Math.Max(p,q)) - Math.Max(0, Math.Min(p,q)) > 0.01) throw new InvalidOperationException($"Overlapping wall {existing.Id.Value}; inspect existing geometry");
        }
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

    private static (int offset, int limit) GetPage(JsonElement input)
    {
        int offset = input.GetProperty("offset").GetInt32(), limit = input.GetProperty("limit").GetInt32();
        if (offset < 0 || offset > 1000000 || limit < 1 || limit > 50)
            throw new ArgumentException("Invalid offset or limit");
        return (offset, limit);
    }

    private static (T[] Items, bool HasMore) GetPageItems<T>(IEnumerable<T> source, int offset, int limit)
    {
        var page = source.Skip(offset).Take(limit + 1).ToArray();
        return (page.Take(limit).ToArray(), page.Length > limit);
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
            else if (op == "create_hosted")
            {
                var wall = doc.GetElement(new ElementId(input.GetProperty("wall_id").GetInt64())) as Wall ?? throw new ArgumentException("Host wall not found");
                var symbol = doc.GetElement(new ElementId(input.GetProperty("type_id").GetInt64())) as FamilySymbol ?? throw new ArgumentException("Family type not found");
                if (symbol.Category == null || (symbol.Category.Id.Value != (long)BuiltInCategory.OST_Doors && symbol.Category.Id.Value != (long)BuiltInCategory.OST_Windows)) throw new ArgumentException("Type must be a door or window");
                if (wall.Location is not LocationCurve location || location.Curve is not Line line) throw new ArgumentException("Host wall must be straight");
                double offset = Number(input, "offset_mm"), sill = Number(input, "sill_mm");
                if (offset <= 0 || offset >= line.Length * MmPerFoot || sill < 0 || sill > 30000) throw new ArgumentException("Offset or sill is out of range");
                var hostLevel = doc.GetElement(wall.LevelId) as Level ?? throw new ArgumentException("Wall level not found");
                XYZ point = line.Evaluate(offset / (line.Length * MmPerFoot), true) + XYZ.BasisZ * (sill / MmPerFoot);
                if (!symbol.IsActive) { symbol.Activate(); doc.Regenerate(); }
                element = doc.Create.NewFamilyInstance(point, symbol, wall, hostLevel, Autodesk.Revit.DB.Structure.StructuralType.NonStructural);
            }
            else
            {
                var level = doc.GetElement(new ElementId(input.GetProperty("level_id").GetInt64())) as Level ?? throw new ArgumentException("Level not found");
                double x1 = Number(input,"x1_mm"), y1 = Number(input,"y1_mm"), x2 = Number(input,"x2_mm"), y2 = Number(input,"y2_mm");
                if (new[]{x1,y1,x2,y2}.Any(x => Math.Abs(x)>1000000) || Math.Abs(x2-x1)<100 || Math.Abs(y2-y1)<100) throw new ArgumentException("Rectangle must be at least 100 mm per side and within coordinate limits");
                var a=new XYZ(x1/MmPerFoot,y1/MmPerFoot,0); var b=new XYZ(x2/MmPerFoot,y1/MmPerFoot,0); var c=new XYZ(x2/MmPerFoot,y2/MmPerFoot,0); var d=new XYZ(x1/MmPerFoot,y2/MmPerFoot,0);
                var curves = new[]{Line.CreateBound(a,b),Line.CreateBound(b,c),Line.CreateBound(c,d),Line.CreateBound(d,a)};
                if (op == "create_floor") {
                    var floorType = doc.GetElement(new ElementId(input.GetProperty("type_id").GetInt64())) as FloorType ?? throw new ArgumentException("Floor type not found");
                    var loop = new CurveLoop(); foreach (var curve in curves) loop.Append(curve);
                    element = Floor.Create(doc, new List<CurveLoop>{loop}, floorType.Id, level.Id);
                } else {
                    var roofType = doc.GetElement(new ElementId(input.GetProperty("type_id").GetInt64())) as RoofType ?? throw new ArgumentException("Roof type not found");
                    double slope = Number(input, "slope"); if (slope <= 0 || slope > 3) throw new ArgumentException("Slope must be greater than 0 and at most 3");
                    var footprint = doc.Application.Create.NewCurveArray(); foreach (var curve in curves) footprint.Append(curve);
                    var roof = doc.Create.NewFootPrintRoof(footprint, level, roofType, out ModelCurveArray mapping);
                    int i = 0; foreach (ModelCurve curve in mapping) { bool sloped = i == 1 || i == 3; roof.set_DefinesSlope(curve, sloped); if (sloped) roof.set_SlopeAngle(curve, slope); i++; }
                    element = roof;
                }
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
