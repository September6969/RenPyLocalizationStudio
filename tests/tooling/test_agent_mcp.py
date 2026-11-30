"""通过独立 stdio 子进程验证已构建的 MCP 宿主及工具协议。"""
import json
import pathlib
import subprocess
import sys
import tempfile


def verify(cli, server, project):
    with tempfile.TemporaryDirectory() as root:
        manifest = json.loads(subprocess.check_output([
            "dotnet", cli, "agent", "export", project, "schinese", str(pathlib.Path(root) / "job"), "--revise"
        ], encoding="utf-8"))
        process = subprocess.Popen(
            ["dotnet", server, project, "schinese", manifest["jobId"]],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding="utf-8"
        )
        try:
            request_id = 0

            def send(message):
                process.stdin.write(json.dumps({"jsonrpc": "2.0", **message}) + "\n")
                process.stdin.flush()

            def request(method, params):
                nonlocal request_id
                request_id += 1
                send({"id": request_id, "method": method, "params": params})
                for line in process.stdout:
                    reply = json.loads(line)
                    if reply.get("id") == request_id:
                        if "error" in reply:
                            raise AssertionError(reply["error"])
                        return reply["result"]
                raise AssertionError("MCP 宿主提前退出")

            init = request("initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
                                          "clientInfo": {"name": "rls-test", "version": "1"}})
            assert "tools" in init["capabilities"]
            send({"method": "notifications/initialized"})
            tools = request("tools/list", {})["tools"]
            names = {tool["name"] for tool in tools if tool.get("inputSchema")}
            assert {"translation_next", "source_read", "translation_submit", "patch_preview"} <= names

            def call(name, args):
                return request("tools/call", {"name": name, "arguments": args})

            batch = call("translation_next", {})
            assert not batch.get("isError"), batch
            data = json.loads(batch["content"][0]["text"])
            target = data["targets"][0]
            key = target.get("key", target.get("Key"))
            original = target.get("original", target.get("Original"))
            result = {"jobId": manifest["jobId"], "language": "schinese", "batch": data["batch"],
                      "key": key, "translation": "修订 " + original, "reason": "协议测试"}
            submitted = call("translation_submit", {"jsonl": json.dumps(result)})
            assert not submitted.get("isError"), submitted
            assert call("changes_apply", {}).get("isError"), "无授权会话成功写入"
            state = json.loads(call("job_status", {})["content"][0]["text"])
            assert state["submitted"] == 1, state
            assert call("source_read", {"path": "../outside", "start": 1, "limit": 2}).get("isError")
            print(f"MCP stdio 通过，共发现 {len(names)} 项工具。")
        finally:
            process.stdin.close()
            try:
                process.wait(timeout=10)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    verify(*sys.argv[1:])

