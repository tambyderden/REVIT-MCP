"""MCP client for the locally running Revit add-in."""
from __future__ import annotations
import json
import math
import sys
import time
from functools import lru_cache
from importlib.resources import files
from typing import Literal
from mcp.server.fastmcp import FastMCP
from mcp.types import CallToolResult, TextContent


class RevitFastMCP(FastMCP):
    async def call_tool(self, name, arguments):
        result = await super().call_tool(name, arguments)
        payload = result[1] if isinstance(result, tuple) and len(result) == 2 else None
        if payload is None and isinstance(result, list) and len(result) == 1 and isinstance(result[0], TextContent):
            try:
                payload = json.loads(result[0].text)
            except (ValueError, TypeError):
                pass
        if isinstance(payload, dict) and "error" in payload:
            error = dict(payload)
            error.setdefault("operation", name)
            error.setdefault("code", "OUTCOME_UNKNOWN" if error.get("outcome_unknown") else "OPERATION_FAILED")
            error.setdefault("outcome_unknown", False)
            return CallToolResult(content=[TextContent(type="text", text=json.dumps(error, ensure_ascii=False))], structuredContent=error, isError=True)
        return result


mcp = RevitFastMCP("revit-local-bridge")
PIPE = r"\\.\pipe\RevitMcpBridge.v1"


def _request(payload: str) -> dict:
    if sys.platform != "win32":
        return {"error": "This Revit add-in currently requires Windows."}
    sent = False
    try:
        import win32file
        import win32pipe
        deadline = time.monotonic() + 2.0
        while True:
            try:
                win32pipe.WaitNamedPipe(PIPE, 500)
                handle = win32file.CreateFile(PIPE, win32file.GENERIC_READ | win32file.GENERIC_WRITE, 0, None, win32file.OPEN_EXISTING, 0, None)
                break
            except Exception as exc:
                if getattr(exc, "winerror", None) not in (2, 121, 231) or time.monotonic() >= deadline:
                    raise
                time.sleep(0.05)
        try:
            sent = True
            win32file.WriteFile(handle, (payload + "\n").encode("utf-8"))
            data = bytearray()
            while len(data) < 1048576:
                _, chunk = win32file.ReadFile(handle, 4096)
                if not chunk:
                    break
                data.extend(chunk)
                if b"\n" in chunk:
                    break
            if not data.endswith(b"\n"):
                raise ValueError("Incomplete or oversized response")
            result = json.loads(data.decode("utf-8"))
            if not isinstance(result, dict):
                raise ValueError("Unexpected response")
            return result
        finally:
            win32file.CloseHandle(handle)
    except Exception as exc:
        result = {"error": "Cannot read the Revit bridge. Start Revit with the add-in installed and close blocking dialogs.", "detail": str(exc)}
        if sent and any(f'"{op}' in payload for op in ('create_', 'move_', 'copy_', 'rotate_', 'save_as', 'open_project', 'preview_delete', 'delete_element', 'set_text_parameter', 'post_ui_command')):
            result["outcome_unknown"] = True
            result["error"] += " The operation may have completed; inspect the model before retrying."
        return result


def read_status() -> dict:
    return _request("status")


@mcp.tool()
def revit_status() -> dict:
    """Read Revit version and metadata about its active document; never modifies it."""
    return read_status()


@mcp.tool()
def revit_list_ui_commands(offset: int = 0, limit: int = 50) -> dict:
    """List paginated Revit 2027 UI commands from the supplied command catalog and whether each can currently be posted."""
    if offset < 0 or offset > 1000000 or not 1 <= limit <= 50:
        return {"error": "Invalid offset or limit"}
    return _request(json.dumps(dict(op="list_ui_commands", offset=offset, limit=limit)))


@mcp.tool()
def revit_post_ui_command(document_runtime_id: int, command_id: str) -> dict:
    """Queue a UI command by CommandId from revit_list_ui_commands. Dialogs and completion remain in Revit."""
    if not command_id or len(command_id) > 200 or command_id not in _ui_command_ids():
        return {"error": "Provide a command_id from revit_list_ui_commands"}
    return _request(json.dumps(dict(op="post_ui_command", document_runtime_id=document_runtime_id, command_id=command_id)))


@lru_cache(maxsize=1)
def _load_ui_command_catalog() -> tuple[dict, ...]:
    path = files("revit_mcp").joinpath("data").joinpath("revit_2027_ui_commands.json")
    commands = json.loads(path.read_text(encoding="utf-8"))
    if not isinstance(commands, list) or not all(
        isinstance(item, dict) and isinstance(item.get("command_id"), str) and isinstance(item.get("command_name"), str)
        for item in commands
    ):
        raise RuntimeError("The bundled Revit UI command catalog is invalid")
    return tuple(commands)


@lru_cache(maxsize=1)
def _ui_command_ids() -> frozenset[str]:
    return frozenset(item["command_id"] for item in _load_ui_command_catalog())


@mcp.tool()
def revit_get_warnings(document_runtime_id: int) -> dict:
    """List Revit's recorded model warnings and involved element IDs. Does not detect every clash."""
    return _request(json.dumps(dict(op="get_warnings", document_runtime_id=document_runtime_id)))


def _validate_page(offset: int, limit: int) -> str | None:
    if offset < 0 or offset > 1000000 or not 1 <= limit <= 50:
        return "Invalid offset or limit"
    return None


@mcp.tool()
def revit_list_views(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List non-template project views with their type and scale."""
    error = _validate_page(offset, limit)
    if error:
        return {"error": error}
    return _request(json.dumps(dict(op="list_views", document_runtime_id=document_runtime_id, offset=offset, limit=limit)))


@mcp.tool()
def revit_list_view_types(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List view family types usable when creating project views."""
    error = _validate_page(offset, limit)
    if error:
        return {"error": error}
    return _request(json.dumps(dict(op="list_view_types", document_runtime_id=document_runtime_id, offset=offset, limit=limit)))


@mcp.tool()
def revit_list_sheets(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List drawing sheets and the views placed on each sheet."""
    error = _validate_page(offset, limit)
    if error:
        return {"error": error}
    return _request(json.dumps(dict(op="list_sheets", document_runtime_id=document_runtime_id, offset=offset, limit=limit)))


@mcp.tool()
def revit_list_families(document_runtime_id: int, category_id: int = 0, offset: int = 0, limit: int = 25) -> dict:
    """List loaded family types, optionally filtered by Revit category ID."""
    error = _validate_page(offset, limit)
    if error:
        return {"error": error}
    return _request(json.dumps(dict(op="list_families", document_runtime_id=document_runtime_id, category_id=category_id, offset=offset, limit=limit)))


@mcp.tool()
def revit_list_categories(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List project categories and IDs for querying architectural, structural, and MEP elements."""
    error = _validate_page(offset, limit)
    if error:
        return {"error": error}
    return _request(json.dumps(dict(op="list_categories", document_runtime_id=document_runtime_id, offset=offset, limit=limit)))


@mcp.tool()
def revit_list_spatial_elements(document_runtime_id: int, kind: Literal["room", "space"] = "room", offset: int = 0, limit: int = 25) -> dict:
    """List rooms or MEP spaces with area, level, and location in millimetres."""
    error = _validate_page(offset, limit)
    if error:
        return {"error": error}
    if kind not in ("room", "space"):
        return {"error": "Kind must be room or space"}
    return _request(json.dumps(dict(op="list_spatial_elements", document_runtime_id=document_runtime_id, kind=kind, offset=offset, limit=limit)))


@mcp.tool()
def revit_list_links(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List Revit model-link instances and whether each linked document is loaded."""
    error = _validate_page(offset, limit)
    if error:
        return {"error": error}
    return _request(json.dumps(dict(op="list_links", document_runtime_id=document_runtime_id, offset=offset, limit=limit)))


@mcp.tool()
def revit_list_schedules(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List schedules and their field names."""
    error = _validate_page(offset, limit)
    if error:
        return {"error": error}
    return _request(json.dumps(dict(op="list_schedules", document_runtime_id=document_runtime_id, offset=offset, limit=limit)))


@mcp.tool()
def revit_list_worksets(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List user worksets in a workshared document."""
    error = _validate_page(offset, limit)
    if error:
        return {"error": error}
    return _request(json.dumps(dict(op="list_worksets", document_runtime_id=document_runtime_id, offset=offset, limit=limit)))


@mcp.tool()
def revit_create_plan_view(document_runtime_id: int, view_type_id: int, level_id: int) -> dict:
    """Create a floor or ceiling plan view using listed view type and level IDs."""
    if view_type_id <= 0 or level_id <= 0:
        return {"error": "Valid view_type_id and level_id are required"}
    return _request(json.dumps(dict(op="create_plan_view", document_runtime_id=document_runtime_id, view_type_id=view_type_id, level_id=level_id)))


@mcp.tool()
def revit_create_sheet(document_runtime_id: int, title_block_type_id: int = 0) -> dict:
    """Create a sheet; use 0 for no title block or a loaded title-block type ID."""
    if title_block_type_id < 0:
        return {"error": "title_block_type_id must be 0 or a positive type ID"}
    return _request(json.dumps(dict(op="create_sheet", document_runtime_id=document_runtime_id, title_block_type_id=title_block_type_id)))


@mcp.tool()
def revit_place_view_on_sheet(document_runtime_id: int, sheet_id: int, view_id: int, x_mm: float, y_mm: float) -> dict:
    """Place an existing non-schedule view on a sheet at an XY point in millimetres."""
    if sheet_id <= 0 or view_id <= 0 or any(not math.isfinite(value) or abs(value) > 1000000 for value in (x_mm, y_mm)):
        return {"error": "Invalid sheet, view, or placement coordinates"}
    return _request(json.dumps(dict(op="place_view_on_sheet", document_runtime_id=document_runtime_id, sheet_id=sheet_id, view_id=view_id, x_mm=x_mm, y_mm=y_mm), allow_nan=False))


@mcp.tool()
def revit_create_schedule(document_runtime_id: int, category_id: int) -> dict:
    """Create a schedule for a Revit category ID; configure fields after creation."""
    if category_id == 0:
        return {"error": "A category_id from revit_list_categories is required"}
    return _request(json.dumps(dict(op="create_schedule", document_runtime_id=document_runtime_id, category_id=category_id)))


@mcp.tool()
def revit_save_as(document_runtime_id: int, path: str) -> dict:
    """Save the active document to a new absolute .rvt file; existing files are never overwritten."""
    return _request(json.dumps(dict(op="save_as", document_runtime_id=document_runtime_id, path=path)))


@mcp.tool()
def revit_open_project(path: str) -> dict:
    """Open and activate an existing Revit project or template by absolute path."""
    return _request(json.dumps(dict(op="open_project", path=path)))


@mcp.tool()
def revit_create_wall(document_runtime_id: int, x1_mm: float, y1_mm: float, x2_mm: float, y2_mm: float, height_mm: float = 3000, level_id: int | None = None, type_id: int | None = None) -> dict:
    """Create one straight wall in the active editable Revit project.

    Call revit_status first and pass its document.runtime_id. Coordinates and height
    are millimetres. Provide a level_id obtained from revit_list_types. This changes
    the current document and does not save it. If the outcome is unknown, inspect
    the model before retrying to avoid duplicate walls.
    """
    values = (x1_mm, y1_mm, x2_mm, y2_mm, height_mm)
    if level_id is None:
        return {"error": "Select level_id from revit_list_types before creating a wall"}
    if any(not math.isfinite(v) for v in values):
        return {"error": "All dimensions must be finite"}
    if any(abs(v) > 1000000 for v in values[:4]) or not 100 <= height_mm <= 30000 or math.hypot(x2_mm-x1_mm, y2_mm-y1_mm) < 100:
        return {"error": "Wall length must be at least 100 mm, height 100-30000 mm, and coordinates within +/-1000000 mm"}
    payload = dict(op="create_wall", document_runtime_id=document_runtime_id, x1_mm=x1_mm, y1_mm=y1_mm, x2_mm=x2_mm, y2_mm=y2_mm, height_mm=height_mm)
    payload.update(level_id=level_id, type_id=type_id)
    return _request(json.dumps(payload, allow_nan=False))


@mcp.tool()
def revit_get_wall(document_runtime_id: int, element_id: int) -> dict:
    """Read the endpoints and height of a straight wall in the active document."""
    return _request(json.dumps(dict(op="get_wall", document_runtime_id=document_runtime_id, element_id=element_id)))


@mcp.tool()
def revit_list_types(document_runtime_id: int) -> dict:
    """List levels, floor and roof types, and loaded door/window family types."""
    return _request(json.dumps(dict(op="list_types", document_runtime_id=document_runtime_id)))


@mcp.tool()
def revit_list_mep_types(document_runtime_id: int) -> dict:
    """List loaded pipe/duct types and piping/duct system types for straight-run creation."""
    return _request(json.dumps(dict(op="list_mep_types", document_runtime_id=document_runtime_id)))


def _create_mep_run(op: str, document_runtime_id: int, system_type_id: int, curve_type_id: int, level_id: int,
                    start_x_mm: float, start_y_mm: float, start_z_mm: float,
                    end_x_mm: float, end_y_mm: float, end_z_mm: float) -> dict:
    points = (start_x_mm, start_y_mm, start_z_mm, end_x_mm, end_y_mm, end_z_mm)
    if system_type_id <= 0 or curve_type_id <= 0 or level_id <= 0:
        return {"error": "Valid system, curve type, and level IDs are required"}
    if any(not math.isfinite(value) or abs(value) > 1000000 for value in points):
        return {"error": "Coordinates must be finite and within +/-1000000 mm"}
    length = math.sqrt((end_x_mm-start_x_mm)**2 + (end_y_mm-start_y_mm)**2 + (end_z_mm-start_z_mm)**2)
    if length < 50:
        return {"error": "MEP run length must be at least 50 mm"}
    return _request(json.dumps(dict(
        op=op, document_runtime_id=document_runtime_id, system_type_id=system_type_id,
        curve_type_id=curve_type_id, level_id=level_id, start_x_mm=start_x_mm,
        start_y_mm=start_y_mm, start_z_mm=start_z_mm, end_x_mm=end_x_mm,
        end_y_mm=end_y_mm, end_z_mm=end_z_mm,
    ), allow_nan=False))


@mcp.tool()
def revit_create_pipe(document_runtime_id: int, piping_system_type_id: int, pipe_type_id: int, level_id: int,
                      start_x_mm: float, start_y_mm: float, start_z_mm: float,
                      end_x_mm: float, end_y_mm: float, end_z_mm: float) -> dict:
    """Create one straight pipe segment from explicit type, system, level, and 3D endpoint IDs/coordinates."""
    return _create_mep_run("create_pipe", document_runtime_id, piping_system_type_id, pipe_type_id, level_id,
                           start_x_mm, start_y_mm, start_z_mm, end_x_mm, end_y_mm, end_z_mm)


@mcp.tool()
def revit_create_duct(document_runtime_id: int, duct_system_type_id: int, duct_type_id: int, level_id: int,
                      start_x_mm: float, start_y_mm: float, start_z_mm: float,
                      end_x_mm: float, end_y_mm: float, end_z_mm: float) -> dict:
    """Create one straight duct segment from explicit type, system, level, and 3D endpoint IDs/coordinates."""
    return _create_mep_run("create_duct", document_runtime_id, duct_system_type_id, duct_type_id, level_id,
                           start_x_mm, start_y_mm, start_z_mm, end_x_mm, end_y_mm, end_z_mm)


@mcp.tool()
def revit_list_elements(document_runtime_id: int, category_id: int = 0, offset: int = 0, limit: int = 25) -> dict:
    """List project instances, optionally filtered by Revit category ID. Use offset to page through results."""
    if offset < 0 or offset > 1000000 or not 1 <= limit <= 50:
        return {"error": "Invalid offset or limit"}
    return _request(json.dumps(dict(op="list_elements", document_runtime_id=document_runtime_id, category_id=category_id, offset=offset, limit=limit)))


def _list_category_elements(document_runtime_id: int, category_key: str, offset: int, limit: int) -> dict:
    if offset < 0 or offset > 1000000 or not 1 <= limit <= 50:
        return {"error": "Invalid offset or limit"}
    return _request(json.dumps(dict(op="list_category_elements", document_runtime_id=document_runtime_id,
                                    category_key=category_key, offset=offset, limit=limit)))


@mcp.tool()
def revit_list_walls(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List wall instances with IDs, types, and levels."""
    return _list_category_elements(document_runtime_id, "walls", offset, limit)


@mcp.tool()
def revit_list_doors(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List door instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "doors", offset, limit)


@mcp.tool()
def revit_list_windows(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List window instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "windows", offset, limit)


@mcp.tool()
def revit_list_floors(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List floor instances with IDs and floor type IDs."""
    return _list_category_elements(document_runtime_id, "floors", offset, limit)


@mcp.tool()
def revit_list_roofs(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List roof instances with IDs and roof type IDs."""
    return _list_category_elements(document_runtime_id, "roofs", offset, limit)


@mcp.tool()
def revit_list_ceilings(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List ceiling instances with IDs and type IDs."""
    return _list_category_elements(document_runtime_id, "ceilings", offset, limit)


@mcp.tool()
def revit_list_columns(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List architectural column instances with IDs and type IDs."""
    return _list_category_elements(document_runtime_id, "columns", offset, limit)


@mcp.tool()
def revit_list_structural_columns(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List structural column instances with IDs and type IDs."""
    return _list_category_elements(document_runtime_id, "structural_columns", offset, limit)


@mcp.tool()
def revit_list_structural_framing(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List structural framing instances with IDs and type IDs."""
    return _list_category_elements(document_runtime_id, "structural_framing", offset, limit)


@mcp.tool()
def revit_list_furniture(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List furniture instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "furniture", offset, limit)


@mcp.tool()
def revit_list_lighting_fixtures(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List lighting fixture instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "lighting_fixtures", offset, limit)


@mcp.tool()
def revit_list_mechanical_equipment(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List mechanical equipment instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "mechanical_equipment", offset, limit)


@mcp.tool()
def revit_list_plumbing_fixtures(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List plumbing fixture instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "plumbing_fixtures", offset, limit)


@mcp.tool()
def revit_list_ducts(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List duct curve instances with IDs and duct type IDs."""
    return _list_category_elements(document_runtime_id, "ducts", offset, limit)


@mcp.tool()
def revit_list_pipes(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List pipe curve instances with IDs and pipe type IDs."""
    return _list_category_elements(document_runtime_id, "pipes", offset, limit)


@mcp.tool()
def revit_list_duct_fittings(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List duct fitting instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "duct_fittings", offset, limit)


@mcp.tool()
def revit_list_pipe_fittings(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List pipe fitting instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "pipe_fittings", offset, limit)


@mcp.tool()
def revit_list_electrical_fixtures(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List electrical fixture instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "electrical_fixtures", offset, limit)


@mcp.tool()
def revit_list_cable_trays(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List cable tray instances with IDs and cable tray type IDs."""
    return _list_category_elements(document_runtime_id, "cable_trays", offset, limit)


@mcp.tool()
def revit_list_conduits(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List conduit instances with IDs and conduit type IDs."""
    return _list_category_elements(document_runtime_id, "conduits", offset, limit)


@mcp.tool()
def revit_list_generic_models(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List generic model instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "generic_models", offset, limit)


@mcp.tool()
def revit_list_levels(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List levels with elevations in millimetres."""
    return _list_category_elements(document_runtime_id, "levels", offset, limit)


@mcp.tool()
def revit_list_grids(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List grid instances with IDs and names."""
    return _list_category_elements(document_runtime_id, "grids", offset, limit)


@mcp.tool()
def revit_list_duct_terminals(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List air terminal instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "duct_terminals", offset, limit)


@mcp.tool()
def revit_list_sprinklers(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List sprinkler instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "sprinklers", offset, limit)


@mcp.tool()
def revit_list_fire_alarm_devices(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List fire alarm device instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "fire_alarm_devices", offset, limit)


@mcp.tool()
def revit_list_data_devices(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List data device instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "data_devices", offset, limit)


@mcp.tool()
def revit_list_lighting_devices(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List lighting device instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "lighting_devices", offset, limit)


@mcp.tool()
def revit_list_security_devices(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List security device instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "security_devices", offset, limit)


@mcp.tool()
def revit_list_cable_tray_fittings(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List cable tray fitting instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "cable_tray_fittings", offset, limit)


@mcp.tool()
def revit_list_conduit_fittings(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List conduit fitting instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "conduit_fittings", offset, limit)


@mcp.tool()
def revit_list_plumbing_equipment(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List plumbing equipment instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "plumbing_equipment", offset, limit)


@mcp.tool()
def revit_list_communication_devices(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List communication device instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "communication_devices", offset, limit)


@mcp.tool()
def revit_list_structural_foundations(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List structural foundation instances with IDs and type IDs."""
    return _list_category_elements(document_runtime_id, "structural_foundations", offset, limit)


@mcp.tool()
def revit_list_parking(document_runtime_id: int, offset: int = 0, limit: int = 25) -> dict:
    """List parking instances with IDs and family type IDs."""
    return _list_category_elements(document_runtime_id, "parking", offset, limit)


@mcp.tool()
def revit_get_element(document_runtime_id: int, element_id: int) -> dict:
    """Inspect an element's category, class and up to 100 parameters. Values use Revit display units."""
    return _request(json.dumps(dict(op="get_element", document_runtime_id=document_runtime_id, element_id=element_id)))


@mcp.tool()
def revit_preview_delete(document_runtime_id: int, element_id: int) -> dict:
    """Preview a deletion using a rolled-back transaction; returns dependent IDs. Inspect before deleting."""
    return _request(json.dumps(dict(op="preview_delete", document_runtime_id=document_runtime_id, element_id=element_id)))


@mcp.tool()
def revit_delete_element(document_runtime_id: int, element_id: int, expected_ids: list[int]) -> dict:
    """Delete an element only if the affected IDs still exactly match a recent preview. Changes the model."""
    if not expected_ids or len(expected_ids) > 100 or element_id not in expected_ids:
        return {"error": "Provide the affected IDs from a recent preview, including element_id (maximum 100)"}
    return _request(json.dumps(dict(op="delete_element", document_runtime_id=document_runtime_id, element_id=element_id, expected_ids=expected_ids)))


@mcp.tool()
def revit_set_text_parameter(document_runtime_id: int, element_id: int, parameter_id: int, value: str) -> dict:
    """Set a writable text parameter identified by its ID from revit_get_element. Changes the model."""
    if len(value) > 2000:
        return {"error": "Text exceeds 2000 characters"}
    return _request(json.dumps(dict(op="set_text_parameter", document_runtime_id=document_runtime_id, element_id=element_id, parameter_id=parameter_id, value=value), ensure_ascii=False))


def _transform(op: str, document_runtime_id: int, element_id: int, x_mm: float, y_mm: float, z_mm: float, degrees: float = 0) -> dict:
    if any(not math.isfinite(v) or abs(v) > 1000000 for v in (x_mm, y_mm, z_mm)) or not math.isfinite(degrees) or abs(degrees) > 36000:
        return {"error": "Invalid coordinates or angle"}
    return _request(json.dumps(dict(op=op, document_runtime_id=document_runtime_id, element_id=element_id, x_mm=x_mm, y_mm=y_mm, z_mm=z_mm, degrees=degrees), allow_nan=False))


@mcp.tool()
def revit_move_element(document_runtime_id: int, element_id: int, x_mm: float, y_mm: float, z_mm: float = 0) -> dict:
    """Move an element by the given X, Y, Z displacement in millimetres. Modifies the active document."""
    return _transform("move_element", document_runtime_id, element_id, x_mm, y_mm, z_mm)


@mcp.tool()
def revit_copy_element(document_runtime_id: int, element_id: int, x_mm: float, y_mm: float, z_mm: float = 0) -> dict:
    """Copy an element by the given X, Y, Z displacement in millimetres. Returns new element IDs."""
    return _transform("copy_element", document_runtime_id, element_id, x_mm, y_mm, z_mm)


@mcp.tool()
def revit_rotate_element(document_runtime_id: int, element_id: int, x_mm: float, y_mm: float, z_mm: float, degrees: float) -> dict:
    """Rotate an element around a vertical axis through the given point in millimetres; angle is in degrees."""
    return _transform("rotate_element", document_runtime_id, element_id, x_mm, y_mm, z_mm, degrees)


@mcp.tool()
def revit_create_level(document_runtime_id: int, elevation_mm: float) -> dict:
    """Create a level at the specified elevation in millimetres."""
    if not math.isfinite(elevation_mm) or abs(elevation_mm) > 1000000:
        return {"error": "Invalid level elevation"}
    return _request(json.dumps(dict(op="create_level", document_runtime_id=document_runtime_id, elevation_mm=elevation_mm)))


def _create_rect(op: str, document_runtime_id: int, level_id: int, type_id: int, x1_mm: float, y1_mm: float, x2_mm: float, y2_mm: float) -> dict:
    values = (x1_mm, y1_mm, x2_mm, y2_mm)
    if any(not math.isfinite(v) or abs(v) > 1000000 for v in values) or abs(x2_mm-x1_mm) < 100 or abs(y2_mm-y1_mm) < 100:
        return {"error": "Rectangle must be at least 100 mm per side and within coordinate limits"}
    return _request(json.dumps(dict(op=op, document_runtime_id=document_runtime_id, level_id=level_id, type_id=type_id, x1_mm=x1_mm, y1_mm=y1_mm, x2_mm=x2_mm, y2_mm=y2_mm)))


@mcp.tool()
def revit_create_floor(document_runtime_id: int, level_id: int, type_id: int, x1_mm: float, y1_mm: float, x2_mm: float, y2_mm: float) -> dict:
    """Create a rectangular floor at an existing level with a listed floor type."""
    return _create_rect("create_floor", document_runtime_id, level_id, type_id, x1_mm, y1_mm, x2_mm, y2_mm)


def revit_create_gable_roof(document_runtime_id: int, level_id: int, type_id: int, x1_mm: float, y1_mm: float, x2_mm: float, y2_mm: float, slope: float = 0.7) -> dict:
    """Create a rectangular gable roof. Slope is rise/run; ridge runs along Y. Experimental."""
    return {"error": "Roof creation is disabled pending live verification"}


@mcp.tool()
def revit_create_door_or_window(document_runtime_id: int, wall_id: int, type_id: int, offset_mm: float, sill_mm: float = 0) -> dict:
    """Place a loaded door or window family on a straight wall. Coordinates are millimetres. Experimental."""
    if not math.isfinite(offset_mm) or not math.isfinite(sill_mm) or offset_mm <= 0 or not 0 <= sill_mm <= 30000:
        return {"error": "Invalid wall offset or sill height"}
    return _request(json.dumps(dict(op="create_hosted",document_runtime_id=document_runtime_id,wall_id=wall_id,type_id=type_id,offset_mm=offset_mm,sill_mm=sill_mm),allow_nan=False))


def main():
    mcp.run(transport="stdio")

if __name__ == "__main__":
    main()
