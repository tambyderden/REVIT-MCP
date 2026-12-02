[README.md](https://github.com/user-attachments/files/35764751/README.md)
# Revit MCP Bridge

An experimental, local MCP bridge for Autodesk Revit 2027 on Windows. The Python MCP server communicates with a C# Revit add-in over a current-user named pipe. Revit API work is dispatched to Revit's main thread through `ExternalEvent`.

This project exposes a typed set of 71 MCP tools plus a catalog of 1,867 Revit UI command IDs. It is not a wrapper for the entire Revit API, and it is not affiliated with Autodesk.

## Requirements

- Windows and Autodesk Revit 2027.
- .NET 10 SDK for building the add-in.
- Python 3.10 or later for the MCP server.
- Revit API assemblies from the local Revit installation; they are not included in this repository.
- An MCP client that supports local stdio servers.

Only Revit 2027 has been targeted and tested. Other Revit versions use different API/runtime baselines and need their own adapter and live validation.

## Build and install

Build from the project directory in PowerShell:

```powershell
dotnet build .\addin\RevitBridge.csproj -c Release
$addinDir = Join-Path $env:APPDATA 'Autodesk\Revit\Addins\2027'
New-Item -ItemType Directory -Force -Path $addinDir
```

Create `%APPDATA%\Autodesk\Revit\Addins\2027\RevitMcpBridge.addin`. Set `Assembly` to the absolute path of the DLL produced by the build:

```xml
<?xml version="1.0" encoding="utf-8"?>
<RevitAddIns>
  <AddIn Type="Application">
    <Name>Revit MCP Bridge</Name>
    <Assembly>C:\path\to\revit-mcp\addin\bin\Release\net10.0-windows\RevitBridge.dll</Assembly>
    <AddInId>86B61D9C-CE59-4D49-8B29-CA6DD686BDB4</AddInId>
    <FullClassName>RevitBridge.App</FullClassName>
    <VendorId>RMCP</VendorId>
    <VendorDescription>Revit MCP Bridge</VendorDescription>
  </AddIn>
</RevitAddIns>
```

Replace the example path with the actual path and XML-escape special characters such as `&`. Restart Revit to load the add-in. Review the source before trusting the unsigned add-in.

Install the Python server in a virtual environment:

```powershell
py -3 -m venv .venv
.\.venv\Scripts\python.exe -m pip install .
```

### MCP client configuration

For Codex, add the following to `%USERPROFILE%\.codex\config.toml` and replace the executable path:

```toml
[mcp_servers.revit]
command = 'C:\path\to\revit-mcp\.venv\Scripts\python.exe'
args = ['-m', 'revit_mcp.server']
```

For Claude Code, add this to `.mcp.json` and replace the path (JSON paths use doubled backslashes):

```json
{
  "mcpServers": {
    "revit": {
      "command": "C:\\path\\to\\revit-mcp\\.venv\\Scripts\\python.exe",
      "args": ["-m", "revit_mcp.server"]
    }
  }
}
```

Restart the MCP client and call `revit_status`. A `document: null` response means Revit is connected but has no active document.

## MCP tool inventory

### Connection, UI commands, and diagnostics

| Tool | Purpose |
| --- | --- |
| `revit_status` | Read Revit version and active-document metadata. |
| `revit_list_ui_commands` | Page through the bundled UI-command catalog and query whether each command is found and postable now. |
| `revit_post_ui_command` | Queue a catalogued UI command in Revit. |
| `revit_get_warnings` | Read recorded model warnings and involved element IDs; this is not a complete clash check. |

### Project, view, and type inventory

| Tool | Purpose |
| --- | --- |
| `revit_list_views` | List non-template views, types, and scales. |
| `revit_list_view_types` | List view-family types usable for creating plans. |
| `revit_list_sheets` | List sheets and placed view IDs. |
| `revit_list_families` | List loaded family types, optionally filtered by category. |
| `revit_list_categories` | List project categories and category IDs. |
| `revit_list_spatial_elements` | List rooms or MEP spaces with area, level, and location. |
| `revit_list_links` | List model-link instances and load state without exposing linked file paths. |
| `revit_list_schedules` | List schedules and field names. |
| `revit_list_worksets` | List user worksets in workshared documents. |
| `revit_list_types` | List levels, floor/roof types, and loaded door/window family types. |
| `revit_list_mep_types` | List pipe/duct types and piping/duct system types. |
| `revit_list_elements` | List instances, optionally filtered by category ID. |
| `revit_get_wall` | Read the endpoints and height of a straight wall. |
| `revit_get_element` | Read element identity and up to 100 parameters. |

### Category inventory

These are read-only, paginated instance inventories:

- Architecture: `revit_list_walls`, `revit_list_doors`, `revit_list_windows`, `revit_list_floors`, `revit_list_roofs`, `revit_list_ceilings`, `revit_list_columns`, `revit_list_furniture`, `revit_list_generic_models`, `revit_list_levels`, `revit_list_grids`, `revit_list_parking`.
- Structure: `revit_list_structural_columns`, `revit_list_structural_framing`, `revit_list_structural_foundations`.
- Mechanical and plumbing: `revit_list_ducts`, `revit_list_duct_fittings`, `revit_list_duct_terminals`, `revit_list_pipes`, `revit_list_pipe_fittings`, `revit_list_sprinklers`, `revit_list_mechanical_equipment`, `revit_list_plumbing_equipment`, `revit_list_plumbing_fixtures`.
- Electrical and communications: `revit_list_electrical_fixtures`, `revit_list_lighting_fixtures`, `revit_list_lighting_devices`, `revit_list_fire_alarm_devices`, `revit_list_data_devices`, `revit_list_security_devices`, `revit_list_communication_devices`.
- Containment: `revit_list_cable_trays`, `revit_list_cable_tray_fittings`, `revit_list_conduits`, `revit_list_conduit_fittings`.

### Project and model authoring

These tools can change the active document unless stated otherwise. Changes are not automatically saved.

| Tool | Purpose |
| --- | --- |
| `revit_create_plan_view` | Create a floor or ceiling plan from a listed view type and level. |
| `revit_create_sheet` | Create a sheet with a title block, or without one. |
| `revit_place_view_on_sheet` | Place an existing view on a sheet at millimetre coordinates. |
| `revit_create_schedule` | Create a category schedule; field configuration is not exposed. |
| `revit_create_wall` | Create a straight wall with explicit level and optional type. |
| `revit_create_door_or_window` | Place a loaded door/window family on a straight wall (experimental). |
| `revit_create_level` | Create a level at a millimetre elevation. |
| `revit_create_floor` | Create a rectangular floor using a listed type and level. |
| `revit_create_pipe` | Create one straight pipe segment from explicit type, system, level, and endpoints. |
| `revit_create_duct` | Create one straight duct segment from explicit type, system, level, and endpoints. |
| `revit_open_project` | Open and activate an existing project or template by absolute path. |
| `revit_save_as` | Save to a new absolute `.rvt` path; existing files are not overwritten. |

### Element editing

| Tool | Purpose |
| --- | --- |
| `revit_move_element` | Move an element by an X/Y/Z displacement in millimetres. |
| `revit_copy_element` | Copy an element by an X/Y/Z displacement in millimetres. |
| `revit_rotate_element` | Rotate an element around a vertical axis; coordinates are millimetres and angle is degrees. |
| `revit_set_text_parameter` | Set a writable text parameter by parameter ID. |
| `revit_preview_delete` | Preview deletion in a rolled-back transaction and return affected IDs. |
| `revit_delete_element` | Delete only when affected IDs still match a recent preview. |

## Revit 2027 UI command catalog

`src/revit_mcp/data/revit_2027_ui_commands.json` contains 1,867 command entries derived from the supplied Revit 2027 `KeyboardShortcuts.xml`. It includes command IDs, labels, and ribbon paths; per-user keyboard shortcut assignments are intentionally excluded.

Use `revit_list_ui_commands(offset, limit)` to page through the catalog (`limit` is 1–50). Each entry includes:

- `found`: whether the running Revit build recognizes the command ID.
- `can_post`: whether Revit says the command can be queued in the current UI context.

Continue with the next `offset` until `has_more` is false. To queue a command, pass its `command_id` and the current `document.runtime_id` from `revit_status` to `revit_post_ui_command`. The bridge validates the ID against the bundled catalog, checks the active document and `UIApplication.CanPostCommand`, then calls `PostCommand`.

**A successful response means only that the command was queued.** It does not confirm that Revit completed it. A command may open a dialog, start an interactive mode, or modify the model. Do not automatically execute every postable command.

In the live Revit 2027.4 build `27.4.0.31`, the catalog preflight found 1,856 of 1,867 IDs and marked 604 postable in the tested document/context. The following 11 IDs were not recognized in that run:

```text
ID_PATH_LENGTH
ID_PATH_OFFSET
ID_PARALLEL_CONDUITS_HORIZONTAL_NUMBER
ID_PARALLEL_CONDUITS_VERTICAL_NUMBER
ID_PARALLEL_CONDUITS_HORIZONTAL_OFFSET
ID_PARALLEL_CONDUITS_VERTICAL_OFFSET
ID_PARALLEL_PIPES_HORIZONTAL_NUMBER
ID_PARALLEL_PIPES_VERTICAL_NUMBER
ID_PARALLEL_PIPES_HORIZONTAL_OFFSET
ID_PARALLEL_PIPES_VERTICAL_OFFSET
Dialog_Family_FamInstDbarRvtLink:Control_Family_EditInplaceFamRvtLink
```

These results can vary by Revit build and current UI context; `can_post` is not a guarantee of successful completion.

## Safety and limitations

- Call `revit_status` first and use the active document's `runtime_id`. Confirm the document before any write.
- Modeling, transform, parameter, and delete operations modify the active document and are not automatically saved. Test them in a disposable project.
- A timeout or lost connection after sending a write can leave the outcome unknown. Inspect the model before retrying to avoid duplicate changes.
- `revit_preview_delete` rolls back its preview. Review its full affected-ID list before calling `revit_delete_element`.
- The named pipe is local to the current Windows user, but other processes running as that user may access it. Only one add-in instance is supported.
- This is a practical typed toolset, not all Revit functionality or unrestricted Revit API execution. Roof creation, full MEP routing, schedule field configuration, and many other workflows are not exposed.

## Verification

Run the Python tests:

```powershell
.\.venv\Scripts\python.exe -m unittest discover -s tests -v
```

The add-in and MCP server were live-tested with Revit 2027.4 on Windows. In that run, all 52 read-only MCP calls succeeded on an Autodesk sample project, the Properties palette UI command executed, and the sample document remained unmodified. These checks do not prove every model-changing operation works for every project.

## License and references

Bridge code is provided under the MIT License. Autodesk Revit remains subject to Autodesk's terms. This project is independent of Autodesk.

- [Autodesk Revit Public MCP Server](https://help.autodesk.com/view/ADSKMCP/ENU/?guid=ADSKMCP_RevitMcp_revit_mcp_server_html)
- [Revit API External Events](https://help.autodesk.com/cloudhelp/2026/ENU/Revit-API/files/Revit_API_Developers_Guide/Advanced_Topics/Revit_API_Revit_API_Developers_Guide_Advanced_Topics_External_Events_html.html)
- [Revit add-in registration](https://help.autodesk.com/cloudhelp/2026/ENU/Revit-API/files/Revit_API_Developers_Guide/Introduction/Add_In_Integration/Revit_API_Revit_API_Developers_Guide_Introduction_Add_In_Integration_Add_in_Registration_html.html)
