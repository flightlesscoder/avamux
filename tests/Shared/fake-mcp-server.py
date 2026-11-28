#!/usr/bin/env python3
"""A stand-in MCP server for tests, on stdin/stdout: tools echo (read only), picture (a PNG), fail (an error) and
slow (waits). FAKE_MCP_LOG, when set, gets each method it was asked, one a line. FAKE_MCP_GREETING is echoed back."""
import base64, json, os, sys, time

PNG = base64.b64encode(bytes.fromhex(
    "89504e470d0a1a0a0000000d4948445200000001000000010806000000"
    "1f15c4890000000d49444154789c6360000002000154a24f5d0000000049454e44ae426082")).decode()

TOOLS = [
    {"name": "echo", "description": "Says the text back. With more words after.", "annotations": {"readOnlyHint": True},
     "inputSchema": {"type": "object", "properties": {"text": {"type": "string"}}, "required": ["text"]}},
    {"name": "picture", "description": "A one-pixel picture.", "inputSchema": {"type": "object", "properties": {}}},
    {"name": "fail", "description": "Always fails.", "annotations": {"destructiveHint": True}, "inputSchema": {"type": "object", "properties": {}}},
    {"name": "Slow-Thing", "description": "Waits a second.", "inputSchema": {"type": "object", "properties": {}}},
]

def log(method):
    if os.environ.get("FAKE_MCP_LOG"):
        with open(os.environ["FAKE_MCP_LOG"], "a") as f:
            f.write(method + "\n")

def send(obj):
    sys.stdout.write(json.dumps(obj) + "\n")
    sys.stdout.flush()

print("fake mcp server starting", file=sys.stderr, flush=True)
for line in sys.stdin:
    line = line.strip()
    if not line:
        continue
    msg = json.loads(line)
    method = msg.get("method")
    if method is None:
        continue
    log(method)
    if "id" not in msg:
        continue
    rid = msg["id"]
    if method == "initialize":
        send({"jsonrpc": "2.0", "id": rid, "result": {"protocolVersion": msg["params"]["protocolVersion"], "capabilities": {"tools": {}},
              "serverInfo": {"name": "fake", "version": "1"}}})
    elif method == "tools/list":
        cursor = (msg.get("params") or {}).get("cursor")
        if cursor is None:
            send({"jsonrpc": "2.0", "id": rid, "result": {"tools": TOOLS[:2], "nextCursor": "page2"}})
        else:
            send({"jsonrpc": "2.0", "id": rid, "result": {"tools": TOOLS[2:]}})
    elif method == "tools/call":
        name = msg["params"]["name"]
        args = msg["params"].get("arguments") or {}
        if name == "echo":
            greeting = os.environ.get("FAKE_MCP_GREETING", "")
            send({"jsonrpc": "2.0", "id": rid, "result": {"content": [{"type": "text", "text": greeting + args.get("text", "")}]}})
        elif name == "picture":
            send({"jsonrpc": "2.0", "id": rid, "result": {"content": [{"type": "text", "text": "here"}, {"type": "image", "data": PNG, "mimeType": "image/png"}]}})
        elif name == "Slow-Thing":
            time.sleep(1)
            send({"jsonrpc": "2.0", "id": rid, "result": {"content": [{"type": "text", "text": "done"}]}})
        else:
            send({"jsonrpc": "2.0", "id": rid, "result": {"content": [{"type": "text", "text": "it broke"}], "isError": True}})
    else:
        send({"jsonrpc": "2.0", "id": rid, "error": {"code": -32601, "message": "no " + method}})
