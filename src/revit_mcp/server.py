"""MCP client for the locally running Revit add-in."""
from __future__ import annotations
import json
import math
import sys
import time
from mcp.server.fastmcp import FastMCP

mcp = FastMCP("revit-local-bridge")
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
            while len(data) < 65536:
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
        if sent and '"create_' in payload:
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
def revit_create_wall(document_runtime_id: int, x1_mm: float, y1_mm: float, x2_mm: float, y2_mm: float, height_mm: float = 3000) -> dict:
    """Create one straight wall in the active editable Revit project.

    Call revit_status first and pass its document.runtime_id. Coordinates and height
    are millimetres. Uses the lowest level and first basic wall type. This changes
    the current document and does not save it. If the outcome is unknown, inspect
    the model before retrying to avoid duplicate walls.
    """
    values = (x1_mm, y1_mm, x2_mm, y2_mm, height_mm)
    if any(not math.isfinite(v) for v in values):
        return {"error": "All dimensions must be finite"}
    if any(abs(v) > 1000000 for v in values[:4]) or not 100 <= height_mm <= 30000 or math.hypot(x2_mm-x1_mm, y2_mm-y1_mm) < 100:
        return {"error": "Wall length must be at least 100 mm, height 100-30000 mm, and coordinates within +/-1000000 mm"}
    payload = dict(op="create_wall", document_runtime_id=document_runtime_id, x1_mm=x1_mm, y1_mm=y1_mm, x2_mm=x2_mm, y2_mm=y2_mm, height_mm=height_mm)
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


def main():
    mcp.run(transport="stdio")

if __name__ == "__main__":
    main()
