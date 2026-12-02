import unittest
from unittest.mock import patch, AsyncMock
from revit_mcp.server import read_status

class McpErrorTests(unittest.IsolatedAsyncioTestCase):
    async def test_errors_are_marked_and_include_operation(self):
        from mcp.types import TextContent
        from revit_mcp.server import RevitFastMCP
        with patch('mcp.server.fastmcp.FastMCP.call_tool', new_callable=AsyncMock, return_value=[TextContent(type='text', text='{"error":"timeout","outcome_unknown":true}')]):
            result = await RevitFastMCP('test').call_tool('revit_copy_element', {})
        self.assertTrue(result.isError)
        self.assertEqual(result.structuredContent['code'], 'OUTCOME_UNKNOWN')
        self.assertEqual(result.structuredContent['operation'], 'revit_copy_element')

class ServerTests(unittest.TestCase):
    def test_delete_requires_complete_preview_and_text_limit(self):
        from revit_mcp.server import revit_delete_element, revit_set_text_parameter
        with patch('revit_mcp.server._request') as send:
            self.assertIn('error', revit_delete_element(1, 9, []))
            self.assertIn('error', revit_delete_element(1, 9, [7]))
            self.assertIn('error', revit_set_text_parameter(1, 9, -1, 'x' * 2001))
            send.assert_not_called()

    def test_delete_serializes_preview_ids(self):
        import json
        from revit_mcp.server import revit_delete_element
        with patch('revit_mcp.server._request', return_value={}) as send:
            revit_delete_element(1, 9, [9, 10])
            self.assertEqual(json.loads(send.call_args.args[0])['expected_ids'], [9, 10])
    def test_connection_loss_after_write_marks_mutation_unknown(self):
        import json
        from revit_mcp.server import _request
        with patch('win32pipe.WaitNamedPipe'), patch('win32file.CreateFile', return_value=123), patch('win32file.WriteFile', side_effect=OSError('connection lost')), patch('win32file.CloseHandle'):
            result = _request(json.dumps({'op': 'copy_element'}))
        self.assertTrue(result['outcome_unknown'])
        self.assertIn('connection lost', result['detail'])

    def test_connection_loss_before_send_is_known(self):
        from revit_mcp.server import _request
        with patch('win32pipe.WaitNamedPipe', side_effect=OSError('unavailable')):
            result = _request('{"op": "create_wall"}')
        self.assertNotIn('outcome_unknown', result)
    def test_wall_level_and_roof_validation(self):
        import json
        from revit_mcp.server import revit_create_wall, revit_create_gable_roof, revit_create_door_or_window
        with patch("revit_mcp.server._request", return_value={}) as send:
            revit_create_wall(1, 0, 0, 5000, 0, 3000, level_id=7, type_id=9)
            data = json.loads(send.call_args.args[0])
            self.assertEqual((data['level_id'], data['type_id']), (7, 9))
            send.reset_mock()
            self.assertIn('error', revit_create_gable_roof(1, 7, 9, 0, 0, 7000, 17000, float('nan')))
            self.assertIn('error', revit_create_door_or_window(1, 2, 3, -1))
            send.assert_not_called()
    def test_transform_validation_and_payload(self):
        import json
        from revit_mcp.server import revit_copy_element, revit_rotate_element
        with patch("revit_mcp.server._request", return_value={}) as send:
            self.assertIn("error", revit_copy_element(1, 2, float("nan"), 0))
            send.assert_not_called()
            revit_rotate_element(1, 2, 10, 20, 0, 90)
            result = json.loads(send.call_args.args[0])
            self.assertEqual((result["op"], result["element_id"], result["degrees"]), ("rotate_element", 2, 90))
    def test_element_queries_validate_and_serialize(self):
        import json
        from revit_mcp.server import revit_list_elements, revit_get_element
        with patch("revit_mcp.server._request", return_value={}) as send:
            self.assertIn("error", revit_list_elements(1, limit=51))
            send.assert_not_called()
            revit_list_elements(1, -2000011, 25, 10)
            self.assertEqual(json.loads(send.call_args.args[0]), {"op": "list_elements", "document_runtime_id": 1, "category_id": -2000011, "offset": 25, "limit": 10})
            revit_get_element(1, 123)
            self.assertEqual(json.loads(send.call_args.args[0]), {"op": "get_element", "document_runtime_id": 1, "element_id": 123})
    def test_other_platform(self):
        with patch("revit_mcp.server.sys.platform", "linux"):
            self.assertIn("requires Windows", read_status()["error"])

    def test_missing_pipe_is_an_error(self):
        with patch("revit_mcp.server.PIPE", r"\\.\pipe\RevitMcpBridge.not-running-test"):
            result = read_status()
            self.assertIn("error", result)

    def test_reads_named_pipe_response(self):
        import json, threading, uuid
        import win32file, win32pipe
        name = "RevitMcpBridge.test." + uuid.uuid4().hex
        path = r"\\.\pipe" + "\\" + name
        ready = threading.Event()
        errors = []
        def serve():
            try:
                pipe = win32pipe.CreateNamedPipe(path, win32pipe.PIPE_ACCESS_DUPLEX, win32pipe.PIPE_TYPE_BYTE | win32pipe.PIPE_READMODE_BYTE | win32pipe.PIPE_WAIT, 1, 4096, 4096, 0, None)
                ready.set()
                try:
                    win32pipe.ConnectNamedPipe(pipe, None)
                    _, data = win32file.ReadFile(pipe, 1024)
                    if data != b"status\n": raise AssertionError(data)
                    win32file.WriteFile(pipe, (json.dumps({"connected": True, "document": {"title": "Test"}}) + "\n").encode())
                finally:
                    win32file.CloseHandle(pipe)
            except Exception as exc:
                errors.append(exc); ready.set()
        thread = threading.Thread(target=serve, daemon=True); thread.start()
        self.assertTrue(ready.wait(5)); self.assertFalse(errors)
        with patch("revit_mcp.server.PIPE", path):
            self.assertEqual(read_status()["document"]["title"], "Test")
        thread.join(5); self.assertFalse(thread.is_alive()); self.assertFalse(errors)

    def test_create_wall_validates_before_ipc(self):
        from revit_mcp.server import revit_create_wall
        with patch("revit_mcp.server._request") as send:
            self.assertIn("error", revit_create_wall(123, 0, 0, 10, 0, 3000))
            self.assertIn("error", revit_create_wall(123, 0, 0, 500, 0, float("nan")))
            send.assert_not_called()

    def test_create_wall_serializes_explicit_document(self):
        import json
        from revit_mcp.server import revit_create_wall
        with patch("revit_mcp.server._request", return_value={"created": True}) as send:
            self.assertTrue(revit_create_wall(123, 0, 0, 5000, 0, 3000, level_id=7)["created"])
            data = json.loads(send.call_args.args[0])
            self.assertEqual((data["op"], data["document_runtime_id"], data["x2_mm"]), ("create_wall", 123, 5000))

    def test_get_wall_serializes_ids(self):
        import json
        from revit_mcp.server import revit_get_wall
        with patch("revit_mcp.server._request", return_value={"found": True}) as send:
            self.assertTrue(revit_get_wall(123, 456)["found"])
            self.assertEqual(json.loads(send.call_args.args[0]), {"op": "get_wall", "document_runtime_id": 123, "element_id": 456})

    def test_floor_rejects_invalid_rectangle(self):
        from revit_mcp.server import revit_create_floor
        with patch("revit_mcp.server._request") as send:
            self.assertIn("error", revit_create_floor(1, 2, 3, 0, 0, 10, 1000))
            send.assert_not_called()

    def test_inventory_tools_validate_pagination_before_ipc(self):
        from revit_mcp.server import (
            revit_list_categories, revit_list_families, revit_list_links,
            revit_list_schedules, revit_list_sheets, revit_list_spatial_elements,
            revit_list_views, revit_list_worksets,
        )
        tools = (
            revit_list_categories, revit_list_families, revit_list_links,
            revit_list_schedules, revit_list_sheets, revit_list_spatial_elements,
            revit_list_views, revit_list_worksets,
        )
        with patch("revit_mcp.server._request") as send:
            for tool in tools:
                with self.subTest(tool=tool.__name__):
                    self.assertIn("error", tool(1, offset=-1))
            self.assertIn("error", revit_list_spatial_elements(1, kind="invalid"))
            send.assert_not_called()

    def test_inventory_tools_serialize_operation_arguments(self):
        import json
        from revit_mcp.server import (
            revit_list_categories, revit_list_families, revit_list_links,
            revit_list_schedules, revit_list_sheets, revit_list_spatial_elements,
            revit_list_views, revit_list_worksets,
        )
        calls = (
            (revit_list_views, (8,), {}, "list_views"),
            (revit_list_sheets, (8,), {}, "list_sheets"),
            (revit_list_families, (8,), {"category_id": -2000011, "offset": 5, "limit": 10}, "list_families"),
            (revit_list_categories, (8,), {}, "list_categories"),
            (revit_list_spatial_elements, (8,), {"kind": "space"}, "list_spatial_elements"),
            (revit_list_links, (8,), {}, "list_links"),
            (revit_list_schedules, (8,), {}, "list_schedules"),
            (revit_list_worksets, (8,), {}, "list_worksets"),
        )
        with patch("revit_mcp.server._request", return_value={}) as send:
            for tool, args, kwargs, operation in calls:
                with self.subTest(tool=tool.__name__):
                    tool(*args, **kwargs)
                    payload = json.loads(send.call_args.args[0])
                    self.assertEqual(payload["op"], operation)
                    self.assertEqual(payload["document_runtime_id"], 8)
                    if "offset" in kwargs:
                        self.assertEqual(payload["offset"], kwargs["offset"])
                        self.assertEqual(payload["limit"], kwargs["limit"])
                    if "category_id" in kwargs:
                        self.assertEqual(payload["category_id"], kwargs["category_id"])
                    if "kind" in kwargs:
                        self.assertEqual(payload["kind"], kwargs["kind"])

    def test_category_inventory_tools_serialize_supported_categories(self):
        import json
        from revit_mcp.server import (
            revit_list_walls, revit_list_doors, revit_list_windows, revit_list_floors,
            revit_list_roofs, revit_list_ceilings, revit_list_columns, revit_list_structural_columns,
            revit_list_structural_framing, revit_list_furniture, revit_list_lighting_fixtures,
            revit_list_mechanical_equipment, revit_list_plumbing_fixtures, revit_list_ducts,
            revit_list_pipes, revit_list_duct_fittings, revit_list_pipe_fittings,
            revit_list_electrical_fixtures, revit_list_cable_trays, revit_list_conduits,
            revit_list_generic_models, revit_list_levels, revit_list_grids,
            revit_list_duct_terminals, revit_list_sprinklers, revit_list_fire_alarm_devices,
            revit_list_data_devices, revit_list_lighting_devices, revit_list_security_devices,
            revit_list_cable_tray_fittings, revit_list_conduit_fittings, revit_list_plumbing_equipment,
            revit_list_communication_devices, revit_list_structural_foundations, revit_list_parking,
        )
        tools = (
            (revit_list_walls, "walls"), (revit_list_doors, "doors"), (revit_list_windows, "windows"),
            (revit_list_floors, "floors"), (revit_list_roofs, "roofs"), (revit_list_ceilings, "ceilings"),
            (revit_list_columns, "columns"), (revit_list_structural_columns, "structural_columns"),
            (revit_list_structural_framing, "structural_framing"), (revit_list_furniture, "furniture"),
            (revit_list_lighting_fixtures, "lighting_fixtures"),
            (revit_list_mechanical_equipment, "mechanical_equipment"),
            (revit_list_plumbing_fixtures, "plumbing_fixtures"), (revit_list_ducts, "ducts"),
            (revit_list_pipes, "pipes"), (revit_list_duct_fittings, "duct_fittings"),
            (revit_list_pipe_fittings, "pipe_fittings"), (revit_list_electrical_fixtures, "electrical_fixtures"),
            (revit_list_cable_trays, "cable_trays"), (revit_list_conduits, "conduits"),
            (revit_list_generic_models, "generic_models"), (revit_list_levels, "levels"),
            (revit_list_grids, "grids"),
            (revit_list_duct_terminals, "duct_terminals"), (revit_list_sprinklers, "sprinklers"),
            (revit_list_fire_alarm_devices, "fire_alarm_devices"), (revit_list_data_devices, "data_devices"),
            (revit_list_lighting_devices, "lighting_devices"), (revit_list_security_devices, "security_devices"),
            (revit_list_cable_tray_fittings, "cable_tray_fittings"),
            (revit_list_conduit_fittings, "conduit_fittings"),
            (revit_list_plumbing_equipment, "plumbing_equipment"),
            (revit_list_communication_devices, "communication_devices"),
            (revit_list_structural_foundations, "structural_foundations"), (revit_list_parking, "parking"),
        )
        with patch("revit_mcp.server._request") as send:
            for tool, category_key in tools:
                with self.subTest(tool=tool.__name__):
                    tool(8, offset=5, limit=10)
                    payload = json.loads(send.call_args.args[0])
                    self.assertEqual(payload, {
                        "op": "list_category_elements", "document_runtime_id": 8,
                        "category_key": category_key, "offset": 5, "limit": 10,
                    })
            self.assertIn("error", revit_list_walls(8, offset=-1))

    def test_view_and_document_tools_validate_inputs(self):
        from revit_mcp.server import (
            revit_create_plan_view, revit_create_schedule, revit_create_sheet,
            revit_place_view_on_sheet,
        )
        with patch("revit_mcp.server._request") as send:
            self.assertIn("error", revit_create_plan_view(1, 0, 2))
            self.assertIn("error", revit_create_sheet(1, -1))
            self.assertIn("error", revit_place_view_on_sheet(1, 2, 3, float("nan"), 0))
            self.assertIn("error", revit_create_schedule(1, 0))
            send.assert_not_called()

    def test_view_and_document_tools_serialize_mutation_requests(self):
        import json
        from revit_mcp.server import (
            revit_create_plan_view, revit_create_schedule, revit_create_sheet,
            revit_list_view_types, revit_place_view_on_sheet,
        )
        calls = (
            (revit_list_view_types, (5,), {}, "list_view_types"),
            (revit_create_plan_view, (5, 6, 7), {}, "create_plan_view"),
            (revit_create_sheet, (5,), {"title_block_type_id": 8}, "create_sheet"),
            (revit_place_view_on_sheet, (5, 9, 10, 250, 400), {}, "place_view_on_sheet"),
            (revit_create_schedule, (5, -2000011), {}, "create_schedule"),
        )
        with patch("revit_mcp.server._request", return_value={}) as send:
            for tool, args, kwargs, operation in calls:
                with self.subTest(tool=tool.__name__):
                    tool(*args, **kwargs)
                    payload = json.loads(send.call_args.args[0])
                    self.assertEqual(payload["op"], operation)
                    self.assertEqual(payload["document_runtime_id"], 5)

    def test_mep_tools_validate_and_serialize(self):
        import json
        from revit_mcp.server import revit_create_duct, revit_create_pipe, revit_list_mep_types
        args = (5, 6, 7, 8, 0, 0, 0, 1000, 0, 0)
        with patch("revit_mcp.server._request", return_value={}) as send:
            self.assertIn("error", revit_create_pipe(5, 6, 7, 8, 0, 0, 0, 10, 0, 0))
            self.assertIn("error", revit_create_duct(5, 6, 7, 8, 0, 0, 0, float("inf"), 0, 0))
            send.assert_not_called()
            revit_list_mep_types(5)
            self.assertEqual(json.loads(send.call_args.args[0]), {"op": "list_mep_types", "document_runtime_id": 5})
            revit_create_pipe(*args)
            pipe_payload = json.loads(send.call_args.args[0])
            self.assertEqual(pipe_payload["op"], "create_pipe")
            self.assertEqual((pipe_payload["system_type_id"], pipe_payload["curve_type_id"], pipe_payload["level_id"]), (6, 7, 8))
            revit_create_duct(*args)
            duct_payload = json.loads(send.call_args.args[0])
            self.assertEqual(duct_payload["op"], "create_duct")
            self.assertEqual((duct_payload["start_x_mm"], duct_payload["end_x_mm"]), (0, 1000))

    def test_ui_command_tools_validate_and_serialize(self):
        import json
        from revit_mcp.server import revit_list_ui_commands, revit_post_ui_command
        with patch("revit_mcp.server._request") as send:
            self.assertIn("error", revit_list_ui_commands(offset=-1))
            self.assertIn("error", revit_post_ui_command(4, ""))
            self.assertIn("error", revit_post_ui_command(4, "NOT_A_REVIT_COMMAND"))
            send.assert_not_called()
            revit_list_ui_commands(50, 25)
            self.assertEqual(json.loads(send.call_args.args[0]), {
                "op": "list_ui_commands", "offset": 50, "limit": 25,
            })
            revit_post_ui_command(4, "ID_BUTTON_SELECT")
            self.assertEqual(json.loads(send.call_args.args[0]), {
                "op": "post_ui_command", "document_runtime_id": 4, "command_id": "ID_BUTTON_SELECT",
            })

    def test_ui_command_catalog_has_unique_ids_without_user_shortcuts(self):
        from revit_mcp.server import _load_ui_command_catalog
        commands = _load_ui_command_catalog()
        self.assertEqual(len(commands), 1867)
        self.assertEqual(len({command["command_id"] for command in commands}), 1867)
        self.assertTrue(all("Shortcuts" not in command for command in commands))

