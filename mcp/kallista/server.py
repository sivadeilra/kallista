#!/usr/bin/env python3
"""Kallista stdio MCP server. Python standard library only."""

import json
import re
import shutil
import subprocess
import sys
import threading
import xml.etree.ElementTree as ET
from pathlib import Path, PurePosixPath

ROOT = Path(__file__).resolve().parents[2]

PROTOCOL_VERSIONS = ("2024-11-05", "2025-03-26", "2025-06-18")
DEFAULT_PROTOCOL = "2025-03-26"
SERVER_INFO = {"name": "kallista", "version": "0.1.0"}
INSTRUCTIONS = "Each tool runs a Kallista exhibit command or reads repo notes."

LIBRARY_NAMES = {"Kallista.Canvas", "Kallista.Gpu"}

_write_lock = threading.Lock()
_call_threads_lock = threading.Lock()
_call_threads = []


class ToolError(Exception):
    pass


def send(message):
    data = json.dumps(message, ensure_ascii=False) + "\n"
    with _write_lock:
        try:
            sys.stdout.write(data)
            sys.stdout.flush()
        except BrokenPipeError:
            return


def reply_result(msg_id, result):
    send({"jsonrpc": "2.0", "id": msg_id, "result": result})


def reply_error(msg_id, code, message):
    send({"jsonrpc": "2.0", "id": msg_id, "error": {"code": code, "message": message}})


def tool_result(text, is_error=False):
    return {"content": [{"type": "text", "text": text}], "isError": is_error}


def read_text(path):
    return path.read_text(encoding="utf-8-sig")


def name_is_rejected(name):
    return "/" in name or "\\" in name or ".." in name


def strip_toml_comments(text):
    lines = []
    for line in text.splitlines():
        in_quote = None
        out = []
        for ch in line:
            if in_quote is None and ch in ("'", '"'):
                in_quote = ch
                out.append(ch)
            elif in_quote == ch:
                in_quote = None
                out.append(ch)
            elif in_quote is None and ch == "#":
                break
            else:
                out.append(ch)
        lines.append("".join(out))
    return "\n".join(lines)


def parse_workspace_members(text):
    clean = strip_toml_comments(text)
    match = re.search(r"(?m)^members\s*=\s*\[(.*?)\]", clean, re.S)
    if not match:
        return []
    found = re.findall(r"""["']([^"']+)["']""", match.group(1))
    members = []
    seen = set()
    for member in found:
        if member not in seen:
            seen.add(member)
            members.append(member)
    return members


def parse_package_name(text):
    clean = strip_toml_comments(text)
    match = re.search(r"""(?m)^name\s*=\s*["']([^"']+)["']""", clean)
    if not match:
        return None
    return match.group(1)


def discover_exhibits():
    exhibits = []
    seen = set()
    slnx = read_text(ROOT / "Kallista.slnx")
    root = ET.fromstring(slnx)
    for project in root.iter("Project"):
        raw = project.attrib.get("Path", "").strip().replace("\\", "/")
        if not raw.startswith("src/exhibits/"):
            continue
        rel = PurePosixPath(raw)
        if len(rel.parts) < 4:
            continue
        name = rel.parent.name
        if name in LIBRARY_NAMES:
            continue
        if name in seen:
            continue
        seen.add(name)
        csproj = ROOT / rel
        try:
            text = read_text(csproj)
        except OSError:
            text = ""
        graphics = "d3d11" if "Kallista.Gpu" in text else "winforms"
        readme = (ROOT / "src" / "exhibits" / name / "README.md").is_file()
        exhibits.append(
            {
                "name": name,
                "language": "csharp",
                "project": rel.as_posix(),
                "readme": readme,
                "graphics": graphics,
                "run": [
                    "dotnet",
                    "run",
                    "--project",
                    rel.parent.as_posix(),
                    "-c",
                    "Release",
                ],
            }
        )

    workspace_text = read_text(ROOT / "chelys" / "Cargo.toml")
    for member in parse_workspace_members(workspace_text):
        member_rel = PurePosixPath("chelys") / member
        member_dir = ROOT / member_rel
        if not (member_dir / "src" / "main.rs").is_file():
            continue
        try:
            cargo_text = read_text(member_dir / "Cargo.toml")
        except OSError:
            cargo_text = ""
        package = parse_package_name(cargo_text) or PurePosixPath(member).name
        if package in seen:
            continue
        seen.add(package)
        graphics = "wgpu" if "wgpu" in cargo_text else "none"
        exhibits.append(
            {
                "name": package,
                "language": "rust",
                "project": member_rel.as_posix(),
                "readme": (member_dir / "README.md").is_file(),
                "graphics": graphics,
                "run": [
                    "cargo",
                    "run",
                    "--manifest-path",
                    "chelys/Cargo.toml",
                    "--release",
                    "-p",
                    package,
                ],
            }
        )

    exhibits.sort(key=lambda item: item["name"])
    return exhibits


def exhibit_map():
    return {item["name"]: item for item in discover_exhibits()}


def known_names():
    return [item["name"] for item in discover_exhibits()]


def format_names(names):
    return ", ".join(names)


def require_object(arguments):
    if arguments is None:
        return {}
    if not isinstance(arguments, dict):
        raise ToolError("arguments must be an object")
    return arguments


def reject_unknown_keys(arguments, allowed):
    extra = sorted(set(arguments) - set(allowed))
    if extra:
        raise ToolError("unknown arguments: " + ", ".join(extra))


def require_exhibit(name):
    if not isinstance(name, str) or name == "":
        raise ToolError("name must be a non-empty string")
    if name_is_rejected(name):
        raise ToolError(
            f"Rejected name {name!r}: a name must not contain '/', '\\', or '..'. "
            f"Known exhibits: {format_names(known_names())}."
        )
    found = exhibit_map().get(name)
    if found is None:
        raise ToolError(
            f"Unknown exhibit {name!r}. Known exhibits: {format_names(known_names())}."
        )
    return found


def gallery_bullet(name):
    pattern = re.compile(
        r"\]\(\./src/exhibits/" + re.escape(name) + r"(?:/[^)]*)?\)"
    )
    try:
        text = read_text(ROOT / "README.md")
    except OSError as exc:
        raise ToolError(f"could not read README.md: {exc}") from exc
    for line in text.splitlines():
        if line.lstrip().startswith("- ") and pattern.search(line):
            return line
    return ""


def leading_rust_docs(text):
    lines = []
    for line in text.splitlines():
        if not line.startswith("//!"):
            break
        lines.append(line[len("//!") :])
    if not lines:
        return None
    return "\n".join(lines)


def tool_list_exhibits():
    return tool_result(json.dumps({"exhibits": discover_exhibits()}, ensure_ascii=False))


def configuration_of(arguments):
    if "configuration" not in arguments:
        return "Release"
    value = arguments["configuration"]
    if value not in ("Release", "Debug"):
        raise ToolError("configuration must be Release or Debug")
    return value


def build_argv(target, configuration):
    # Debug is the tool default for these commands: do not pass -c Debug or --release.
    release = configuration == "Release"
    if target == "dotnet":
        argv = ["dotnet", "build", "Kallista.slnx"]
        if release:
            argv.extend(["-c", "Release"])
        return argv
    if target == "chelys":
        argv = ["cargo", "build", "--manifest-path", "chelys/Cargo.toml"]
        if release:
            argv.append("--release")
        return argv
    exhibit = require_exhibit(target)
    if exhibit["language"] == "csharp":
        argv = ["dotnet", "build", exhibit["project"]]
        if release:
            argv.extend(["-c", "Release"])
        return argv
    argv = ["cargo", "build", "--manifest-path", "chelys/Cargo.toml"]
    if release:
        argv.append("--release")
    argv.extend(["-p", exhibit["name"]])
    return argv


def run_argv(exhibit, args):
    if exhibit["language"] == "csharp":
        argv = [
            "dotnet",
            "run",
            "--project",
            str(PurePosixPath(exhibit["project"]).parent.as_posix()),
            "-c",
            "Release",
        ]
    else:
        argv = [
            "cargo",
            "run",
            "--manifest-path",
            "chelys/Cargo.toml",
            "--release",
            "-p",
            exhibit["name"],
        ]
    if args:
        argv.append("--")
        argv.extend(args)
    return argv


def command_result(argv):
    # No timeout: a build or a live exhibit runs until the process exits.
    # stdin is closed so the child cannot read the MCP stream.
    executable = shutil.which(argv[0]) or argv[0]
    try:
        completed = subprocess.run(
            [executable, *argv[1:]],
            cwd=ROOT,
            stdin=subprocess.DEVNULL,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
        )
    except OSError as exc:
        raise ToolError(f"could not execute {argv[0]!r}: {exc}") from exc
    payload = {
        "argv": argv,
        "exit_code": completed.returncode,
        "stdout": completed.stdout,
        "stderr": completed.stderr,
    }
    return tool_result(
        json.dumps(payload, ensure_ascii=False),
        completed.returncode != 0,
    )


def tool_build(arguments):
    arguments = require_object(arguments)
    reject_unknown_keys(arguments, {"target", "configuration"})
    if "target" not in arguments:
        raise ToolError("target is required")
    target = arguments["target"]
    if not isinstance(target, str) or target == "":
        raise ToolError("target must be a non-empty string")
    configuration = configuration_of(arguments)
    if name_is_rejected(target):
        raise ToolError(
            f"Rejected target {target!r}: a name must not contain '/', '\\', or '..'. "
            f"Known targets: dotnet, chelys, {format_names(known_names())}."
        )
    if target not in ("dotnet", "chelys") and target not in exhibit_map():
        raise ToolError(
            f"Unknown target {target!r}. "
            f"Known targets: dotnet, chelys, {format_names(known_names())}."
        )
    return command_result(build_argv(target, configuration))


def tool_run(arguments):
    arguments = require_object(arguments)
    reject_unknown_keys(arguments, {"name", "args"})
    if "name" not in arguments:
        raise ToolError("name is required")
    exhibit = require_exhibit(arguments["name"])
    args = []
    if "args" in arguments:
        args = arguments["args"]
        if not isinstance(args, list) or not all(isinstance(item, str) for item in args):
            raise ToolError("args must be an array of strings")
    return command_result(run_argv(exhibit, args))


def tool_read_notes(arguments):
    arguments = require_object(arguments)
    reject_unknown_keys(arguments, {"name"})
    if "name" not in arguments or arguments["name"] == "":
        if "name" in arguments and not isinstance(arguments["name"], str):
            raise ToolError("name must be a string")
        try:
            return tool_result(read_text(ROOT / "README.md"))
        except OSError as exc:
            raise ToolError(f"could not read README.md: {exc}") from exc
    name = arguments["name"]
    exhibit = require_exhibit(name)
    if exhibit["language"] == "csharp":
        readme_path = ROOT / "src" / "exhibits" / name / "README.md"
        if readme_path.is_file():
            try:
                return tool_result(read_text(readme_path))
            except OSError as exc:
                raise ToolError(f"could not read {readme_path.name}: {exc}") from exc
        payload = {"readme": False, "gallery": gallery_bullet(name)}
        return tool_result(json.dumps(payload, ensure_ascii=False))
    main_rs = ROOT / exhibit["project"] / "src" / "main.rs"
    try:
        docs = leading_rust_docs(read_text(main_rs))
    except OSError as exc:
        raise ToolError(f"could not read main.rs: {exc}") from exc
    if docs is None:
        return tool_result(json.dumps({"readme": False, "doc": ""}, ensure_ascii=False))
    return tool_result(docs)


TOOLS = [
    {
        "name": "list_exhibits",
        "description": (
            "List Kallista exhibits discovered from Kallista.slnx and the Chelys "
            "workspace. The result text is JSON with an exhibits array."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {},
            "additionalProperties": False,
        },
    },
    {
        "name": "build",
        "description": (
            "Build Kallista.slnx (target dotnet), the Chelys workspace (target chelys), "
            "or one exhibit. configuration is Release or Debug; Release is the default. "
            "Debug omits -c and --release. No timeout. The result text is JSON with "
            "argv, exit_code, stdout, and stderr."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "target": {
                    "type": "string",
                    "description": "dotnet, chelys, or an exhibit name.",
                },
                "configuration": {
                    "type": "string",
                    "enum": ["Release", "Debug"],
                    "description": "Defaults to Release.",
                },
            },
            "required": ["target"],
            "additionalProperties": False,
        },
    },
    {
        "name": "run",
        "description": (
            "Run one exhibit in Release and block until that process exits. A live "
            "window stays up until the person closes it. There is no timeout and no "
            "kill switch. args is an array of strings appended after --; -- is omitted "
            "when args is empty."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "Exhibit name."},
                "args": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Extra arguments appended after --.",
                },
            },
            "required": ["name"],
            "additionalProperties": False,
        },
    },
    {
        "name": "read_notes",
        "description": (
            "Read the root README, a C# exhibit README or gallery bullet, or the "
            "leading //! notes of a Chelys exhibit. Omit name, or pass an empty "
            "string, for the root README."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "name": {
                    "type": "string",
                    "description": "Exhibit name. Empty reads the root README.",
                }
            },
            "additionalProperties": False,
        },
    },
]

TOOL_FUNCS = {
    "list_exhibits": tool_list_exhibits,
    "build": tool_build,
    "run": tool_run,
    "read_notes": tool_read_notes,
}


def dispatch_tool_call(params):
    if params is None:
        params = {}
    if not isinstance(params, dict):
        return tool_result("tools/call params must be an object", True)
    name = params.get("name")
    if not isinstance(name, str) or name == "":
        return tool_result("tools/call requires a string name", True)
    if "arguments" in params and params["arguments"] is not None:
        arguments = params["arguments"]
    else:
        arguments = {}
    func = TOOL_FUNCS.get(name)
    if func is None:
        known = ", ".join(tool["name"] for tool in TOOLS)
        return tool_result(f"Unknown tool {name!r}. Tools: {known}.", True)
    try:
        if name == "list_exhibits":
            arguments = require_object(arguments)
            reject_unknown_keys(arguments, set())
            return func()
        return func(arguments)
    except ToolError as exc:
        return tool_result(str(exc), True)


def start_tool_call(msg_id, params):
    def worker():
        try:
            reply_result(msg_id, dispatch_tool_call(params))
        except Exception as exc:
            reply_result(msg_id, tool_result(f"internal error: {exc}", True))
        finally:
            current = threading.current_thread()
            with _call_threads_lock:
                try:
                    _call_threads.remove(current)
                except ValueError:
                    pass

    thread = threading.Thread(target=worker, name="tools-call", daemon=True)
    with _call_threads_lock:
        _call_threads.append(thread)
    thread.start()


def join_tool_calls():
    with _call_threads_lock:
        threads = list(_call_threads)
    for thread in threads:
        thread.join()


def protocol_version(params):
    if not isinstance(params, dict):
        return DEFAULT_PROTOCOL
    requested = params.get("protocolVersion")
    if requested in PROTOCOL_VERSIONS:
        return requested
    return DEFAULT_PROTOCOL


def handle_message(message):
    if not isinstance(message, dict):
        reply_error(None, -32600, "Invalid Request")
        return
    has_id = "id" in message
    msg_id = message.get("id")
    method = message.get("method")
    if not isinstance(method, str):
        if has_id:
            reply_error(msg_id, -32600, "Invalid Request")
        return
    if not has_id:
        return
    params = message.get("params")
    if method == "initialize":
        reply_result(
            msg_id,
            {
                "protocolVersion": protocol_version(params),
                "capabilities": {"tools": {}},
                "serverInfo": SERVER_INFO,
                "instructions": INSTRUCTIONS,
            },
        )
        return
    if method == "ping":
        reply_result(msg_id, {})
        return
    if method == "tools/list":
        reply_result(msg_id, {"tools": TOOLS})
        return
    if method == "tools/call":
        start_tool_call(msg_id, params)
        return
    reply_error(msg_id, -32601, f"Method not found: {method}")


def serve():
    for line in sys.stdin:
        text = line.strip()
        if not text:
            continue
        try:
            message = json.loads(text)
        except json.JSONDecodeError:
            reply_error(None, -32700, "Parse error")
            continue
        try:
            handle_message(message)
        except Exception as exc:
            if isinstance(message, dict) and "id" in message:
                reply_error(message.get("id"), -32603, f"Internal error: {exc}")
            else:
                sys.stderr.write(f"internal error: {exc}\n")
                sys.stderr.flush()
    join_tool_calls()


def main():
    try:
        sys.stdin.reconfigure(encoding="utf-8", newline="\n")
        sys.stdout.reconfigure(encoding="utf-8", newline="\n", line_buffering=True)
    except (AttributeError, OSError):
        pass
    try:
        serve()
    except BrokenPipeError:
        return


if __name__ == "__main__":
    main()
