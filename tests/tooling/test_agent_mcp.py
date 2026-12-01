"""通过独立 stdio 子进程验证已构建的 MCP 宿主及工具协议。"""
import json
import os
import pathlib
import subprocess
import sys
import tempfile


def verify(cli, server, project):
    with tempfile.TemporaryDirectory() as root:
        # 任务登记隔离到临时目录：CLI 与 MCP 子进程共用，测试结束不会残留用户任务。
        environment = dict(os.environ, RLS_AGENT_REGISTRY=str(pathlib.Path(root) / "registry"))
        manifest = json.loads(subprocess.check_output([
            "dotnet", cli, "agent", "export", project, "schinese", str(pathlib.Path(root) / "job"), "--revise"
        ], encoding="utf-8", env=environment))
        process = subprocess.Popen(
            ["dotnet", server, project, "schinese", manifest["jobId"]],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding="utf-8", env=environment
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
            assert {"translation_next", "source_read", "translation_submit", "patch_preview",
                    "changes_list", "application_list", "proofread_mark", "patch_refresh"} <= names

            def call(name, args):
                return request("tools/call", {"name": name, "arguments": args})

            # 同基线刷新保持提案 ID；新差异仍不能在无授权时应用。
            proposed = call("patch_propose", {"proposal": {"kind": "DefaultLanguage", "reason": "刷新测试"}})
            assert not proposed.get("isError"), proposed
            patch_id = json.loads(proposed["content"][0]["text"])["id"]
            refreshed = call("patch_refresh", {"id": patch_id})
            assert not refreshed.get("isError"), refreshed
            assert json.loads(refreshed["content"][0]["text"])["id"] == patch_id
            cli_refresh = subprocess.check_output([
                "dotnet", cli, "patch", "refresh", project, "schinese", manifest["jobId"], patch_id
            ], encoding="utf-8", env=environment)
            assert json.loads(cli_refresh)["id"] == patch_id
            assert call("patch_apply", {"id": patch_id}).get("isError"), "重新预览不应授予写权限"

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
            # 三端共用同一任务进度与统一变更集：GUI/CLI/MCP 读取的是同一批记录。
            progress = state["progress"]
            # 报名取自导出清单；已提交 1 条后，待领取 + 已提交必须覆盖全部目标。
            assert progress["targets"] >= 1 and progress["remaining"] == state["remaining"], progress
            assert progress["submitted"] == 1 and progress["unclaimed"] + progress["submitted"] == progress["targets"], progress
            changes = json.loads(call("changes_list", {})["content"][0]["text"])
            assert any(item["state"] in ("Pending", "pending") for item in changes), changes
            applications = json.loads(call("application_list", {"state": "Pending"})["content"][0]["text"])
            assert len(applications) >= 1, applications
            # 未知条目不能标记校对：越权条目被拒绝且不产生记录。
            assert call("proofread_mark", {"keys": ["s:not-a-target"]}).get("isError")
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

