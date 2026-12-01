import unittest
from unittest.mock import patch
from revit_mcp.server import read_status

class ServerTests(unittest.TestCase):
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
            self.assertTrue(revit_create_wall(123, 0, 0, 5000, 0, 3000)["created"])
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

