#!/usr/bin/env python3
"""Protocol test for the Kallista stdio MCP server. Exits 0 only when every check holds."""

import json
import os
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from pathlib import Path, PurePosixPath

ROOT = Path(__file__).resolve().parents[2]
SERVER = Path(__file__).resolve().parent / "server.py"
PROTOCOL_VERSIONS = {"2024-11-05", "2025-03-26", "2025-06-18"}
TOOL_NAMES = ["list_exhibits", "build", "run", "read_notes"]


def fail(message):
    print(f"FAIL: {message}", file=sys.stderr)
    raise SystemExit(1)


def check_imports():
    if not hasattr(sys, "stdlib_module_names"):
        fail("python is too old to verify stdlib imports")
    allowed = sys.stdlib_module_names
    pattern = re.compile(r"^(?:import|from)\s+([A-Za-z0-9_\.]+)")
    for number, line in enumerate(SERVER.read_text(encoding="utf-8").splitlines(), 1):
        stripped = line.strip()
        if not stripped or stripped.startswith("#"):
            continue
        match = pattern.match(stripped)
        if match is None:
            if stripped.startswith("import ") or stripped.startswith("from "):
                fail(f"unparsed import on server.py:{number}: {stripped}")
            continue
        top = match.group(1).split(".")[0]
        if top in {"mcp", "dotnet"} or top not in allowed:
            fail(f"non-stdlib import {top!r} on server.py:{number}")
        if re.search(r"\b(mcp|dotnet)\b", stripped):
            fail(f"disallowed module on server.py:{number}: {stripped}")


def slnx_exhibit_projects():
    text = (ROOT / "Kallista.slnx").read_text(encoding="utf-8-sig")
    root = ET.fromstring(text)
    projects = []
    for project in root.iter("Project"):
        raw = project.attrib.get("Path", "").strip().replace("\\", "/")
        if raw.startswith("src/exhibits/"):
            projects.append(raw)
    return projects


def workspace_members():
    text = (ROOT / "chelys" / "Cargo.toml").read_text(encoding="utf-8-sig")
    match = re.search(r"(?m)^members\s*=\s*\[(.*?)\]", text, re.S)
    if not match:
        fail("chelys workspace members were not found")
    found = re.findall(r"""["']([^"']+)["']""", match.group(1))
    members = []
    for member in found:
        if member not in members:
            members.append(member)
    return members


def rust_exhibits():
    found = []
    for member in workspace_members():
        main_rs = ROOT / "chelys" / member / "src" / "main.rs"
        if not main_rs.is_file():
            continue
        cargo = (ROOT / "chelys" / member / "Cargo.toml").read_text(encoding="utf-8-sig")
        name_match = re.search(r"""(?m)^name\s*=\s*["']([^"']+)["']""", cargo)
        if not name_match:
            fail(f"missing package name in chelys/{member}")
        found.append(
            {
                "member": member,
                "name": name_match.group(1),
                "graphics": "wgpu" if "wgpu" in cargo else "none",
            }
        )
    return found


class Client:
    def __init__(self, proc):
        self.proc = proc
        self.next_id = 1

    def request(self, method, params=None):
        msg_id = self.next_id
        self.next_id += 1
        message = {"jsonrpc": "2.0", "id": msg_id, "method": method}
        if params is not None:
            message["params"] = params
        self.write(message)
        response = self.read()
        if response.get("id") != msg_id:
            fail(f"{method} response id {response.get('id')!r} != {msg_id}: {response}")
        return response

    def notify(self, method, params=None):
        message = {"jsonrpc": "2.0", "method": method}
        if params is not None:
            message["params"] = params
        self.write(message)

    def write(self, message):
        if self.proc.poll() is not None:
            fail(f"server exited before write: {self.proc.returncode}")
        self.proc.stdin.write(json.dumps(message) + "\n")
        self.proc.stdin.flush()

    def read(self):
        line = self.proc.stdout.readline()
        if line == "":
            err = ""
            if self.proc.stderr is not None:
                err = self.proc.stderr.read()
            fail(f"server closed stdout (exit {self.proc.poll()}): {err}")
        try:
            return json.loads(line)
        except json.JSONDecodeError:
            fail(f"response is not JSON: {line!r}")


def tool_text(response):
    if "error" in response:
        fail(f"unexpected JSON-RPC error: {response['error']}")
    result = response.get("result")
    if not isinstance(result, dict):
        fail(f"missing result: {response}")
    content = result.get("content")
    if not isinstance(content, list) or len(content) != 1:
        fail(f"content must be one item: {result}")
    item = content[0]
    if item.get("type") != "text" or not isinstance(item.get("text"), str):
        fail(f"content item must be text: {item}")
    if not isinstance(result.get("isError"), bool):
        fail(f"isError must be a boolean: {result}")
    return result["isError"], item["text"]


def install_fake_tools(bin_dir, calls_log):
    bin_dir.mkdir(parents=True, exist_ok=True)
    helper = bin_dir / "_fake_tool.py"
    helper.write_text(
        "import json\n"
        "import os\n"
        "import pathlib\n"
        "import sys\n"
        f"log_path = pathlib.Path({str(calls_log)!r})\n"
        "entry = {'tool': sys.argv[1], 'args': sys.argv[2:], 'cwd': os.getcwd()}\n"
        "with log_path.open('a', encoding='utf-8') as handle:\n"
        "    handle.write(json.dumps(entry) + '\\n')\n"
        "print('fake-stdout ' + sys.argv[1])\n",
        encoding="utf-8",
    )
    for name in ("dotnet", "cargo"):
        posix_shim = bin_dir / name
        posix_shim.write_text(
            f"#!{sys.executable}\n"
            "import os\n"
            "import subprocess\n"
            "import sys\n"
            f"raise SystemExit(subprocess.call([{sys.executable!r}, {str(helper)!r}, {name!r}, *sys.argv[1:]]))\n",
            encoding="utf-8",
        )
        posix_shim.chmod(posix_shim.stat().st_mode | stat.S_IEXEC)
        if os.name == "nt":
            cmd_shim = bin_dir / f"{name}.cmd"
            cmd_shim.write_text(
                f'@"{sys.executable}" "{helper}" {name} %*\r\n',
                encoding="utf-8",
            )


def read_logged_calls(calls_log):
    if not calls_log.is_file():
        return []
    return [
        json.loads(line)
        for line in calls_log.read_text(encoding="utf-8").splitlines()
        if line.strip()
    ]


def start_server(server_script, work_dir, bin_dir):
    env = os.environ.copy()
    env["PATH"] = str(bin_dir) + os.pathsep + env.get("PATH", "")
    env["PYTHONUNBUFFERED"] = "1"
    return subprocess.Popen(
        [sys.executable, "-u", str(server_script)],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        cwd=str(work_dir),
        env=env,
        text=True,
        encoding="utf-8",
        bufsize=1,
    )


def shutdown_server(proc):
    proc.stdin.close()
    stderr = proc.stderr.read()
    code = proc.wait()
    if code != 0:
        fail(f"server exit code {code}: {stderr}")


def check_hermetic_fixture():
    with tempfile.TemporaryDirectory(prefix="kallista-mcp-fixture-") as tmp:
        tmp_path = Path(tmp)
        repo = tmp_path / "repo"
        work_dir = tmp_path / "cwd"
        work_dir.mkdir()
        bin_dir = tmp_path / "bin"
        calls_log = tmp_path / "calls.jsonl"
        install_fake_tools(bin_dir, calls_log)

        server_copy = repo / "mcp" / "kallista" / "server.py"
        server_copy.parent.mkdir(parents=True)
        shutil.copyfile(SERVER, server_copy)

        (repo / "README.md").write_text(
            "# Fixture Gallery\n\n"
            "- **[Alpha](./src/exhibits/Alpha)** — GPU fixture exhibit.\n"
            "- **[Beta](./src/exhibits/Beta)** — WinForms fixture exhibit.\n",
            encoding="utf-8",
        )
        slnx_path = repo / "Kallista.slnx"
        slnx_path.write_text(
            "<Solution>\n"
            '  <Folder Name="/src/">\n'
            '    <Project Path="src/Kallista.Canvas/Kallista.Canvas.csproj" />\n'
            '    <Project Path="src/Kallista.Gpu/Kallista.Gpu.csproj" />\n'
            '    <Project Path="src/TourGuide/TourGuide.csproj" />\n'
            "  </Folder>\n"
            '  <Folder Name="/src/exhibits/">\n'
            '    <Project Path="src/exhibits/Alpha/Alpha.csproj" />\n'
            '    <Project Path="src/exhibits/Beta/Beta.csproj" />\n'
            "  </Folder>\n"
            "</Solution>\n",
            encoding="utf-8",
        )
        alpha_dir = repo / "src" / "exhibits" / "Alpha"
        alpha_dir.mkdir(parents=True)
        (alpha_dir / "Alpha.csproj").write_text(
            '<Project><ItemGroup><ProjectReference Include="..\\..\\Kallista.Gpu\\Kallista.Gpu.csproj" /></ItemGroup></Project>\n',
            encoding="utf-8",
        )
        (alpha_dir / "README.md").write_text("# Alpha Notes\n\nFixture readme.\n", encoding="utf-8")

        beta_dir = repo / "src" / "exhibits" / "Beta"
        beta_dir.mkdir(parents=True)
        (beta_dir / "Beta.csproj").write_text("<Project />\n", encoding="utf-8")

        # Unlisted WIP folder on disk must NOT be discovered unless in Kallista.slnx.
        unlisted_dir = repo / "src" / "exhibits" / "UnlistedDraft"
        unlisted_dir.mkdir(parents=True)
        (unlisted_dir / "UnlistedDraft.csproj").write_text("<Project />\n", encoding="utf-8")

        chelys_dir = repo / "chelys"
        chelys_dir.mkdir(parents=True)
        (chelys_dir / "Cargo.toml").write_text(
            "[workspace]\n"
            "members = [\n"
            '    "core",\n'
            '    # "commented_out",\n'
            '    "prism",\n'
            '    "pulse",\n'
            "]\n",
            encoding="utf-8",
        )
        (chelys_dir / "core" / "src").mkdir(parents=True)
        (chelys_dir / "core" / "Cargo.toml").write_text('[package]\nname = "chelys-core"\n', encoding="utf-8")
        (chelys_dir / "core" / "src" / "lib.rs").write_text("", encoding="utf-8")

        (chelys_dir / "commented_out" / "src").mkdir(parents=True)
        (chelys_dir / "commented_out" / "Cargo.toml").write_text('[package]\nname = "chelys-commented"\n', encoding="utf-8")
        (chelys_dir / "commented_out" / "src" / "main.rs").write_text("fn main() {}\n", encoding="utf-8")

        (chelys_dir / "prism" / "src").mkdir(parents=True)
        (chelys_dir / "prism" / "Cargo.toml").write_text(
            '[package]\nname = "chelys-prism"\n[dependencies]\nwgpu.workspace = true\n',
            encoding="utf-8",
        )
        (chelys_dir / "prism" / "src" / "main.rs").write_text("//! Prism notes\nfn main() {}\n", encoding="utf-8")

        (chelys_dir / "pulse" / "src").mkdir(parents=True)
        (chelys_dir / "pulse" / "Cargo.toml").write_text('[package]\nname = "chelys-pulse"\n', encoding="utf-8")
        (chelys_dir / "pulse" / "src" / "main.rs").write_text("fn main() {}\n", encoding="utf-8")

        proc = start_server(server_copy, work_dir, bin_dir)
        client = Client(proc)
        try:
            client.request(
                "initialize",
                {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "fixture", "version": "0"}},
            )
            client.notify("notifications/initialized")

            is_error, text = tool_text(client.request("tools/call", {"name": "list_exhibits", "arguments": {}}))
            if is_error:
                fail(f"fixture list_exhibits failed: {text}")
            items = json.loads(text)["exhibits"]
            names = [item["name"] for item in items]
            if names != ["Alpha", "Beta", "chelys-prism", "chelys-pulse"]:
                fail(f"fixture exhibits mismatch: {names}")
            by_name = {item["name"]: item for item in items}
            if by_name["Alpha"]["graphics"] != "d3d11" or not by_name["Alpha"]["readme"]:
                fail(f"fixture Alpha wrong: {by_name['Alpha']}")
            if by_name["Beta"]["graphics"] != "winforms" or by_name["Beta"]["readme"]:
                fail(f"fixture Beta wrong: {by_name['Beta']}")
            if by_name["chelys-prism"]["graphics"] != "wgpu" or by_name["chelys-pulse"]["graphics"] != "none":
                fail(f"fixture rust graphics wrong: {items}")

            # Adding a new exhibit to Kallista.slnx is picked up immediately with no code change.
            gamma_dir = repo / "src" / "exhibits" / "Gamma"
            gamma_dir.mkdir(parents=True)
            (gamma_dir / "Gamma.csproj").write_text("<Project />\n", encoding="utf-8")
            slnx_path.write_text(
                slnx_path.read_text(encoding="utf-8").replace(
                    '    <Project Path="src/exhibits/Beta/Beta.csproj" />\n',
                    '    <Project Path="src/exhibits/Beta/Beta.csproj" />\n'
                    '    <Project Path="src/exhibits/Gamma/Gamma.csproj" />\n',
                ),
                encoding="utf-8",
            )
            is_error, text = tool_text(client.request("tools/call", {"name": "list_exhibits", "arguments": {}}))
            if is_error:
                fail(f"fixture list_exhibits after add failed: {text}")
            names_after = [item["name"] for item in json.loads(text)["exhibits"]]
            if names_after != ["Alpha", "Beta", "Gamma", "chelys-prism", "chelys-pulse"]:
                fail(f"fixture dynamic discovery mismatch: {names_after}")

            # Verify build & run argv construction and repo-root working directory via fake shims.
            is_error, text = tool_text(client.request("tools/call", {"name": "build", "arguments": {"target": "dotnet"}}))
            if is_error or json.loads(text)["argv"] != ["dotnet", "build", "Kallista.slnx", "-c", "Release"]:
                fail(f"fixture build dotnet Release wrong: {text}")

            is_error, text = tool_text(
                client.request("tools/call", {"name": "build", "arguments": {"target": "Alpha", "configuration": "Debug"}})
            )
            if is_error or json.loads(text)["argv"] != ["dotnet", "build", "src/exhibits/Alpha/Alpha.csproj"]:
                fail(f"fixture build Alpha Debug wrong: {text}")

            is_error, text = tool_text(
                client.request("tools/call", {"name": "run", "arguments": {"name": "Alpha", "args": ["--capture", "two words"]}})
            )
            if is_error or json.loads(text)["argv"] != [
                "dotnet",
                "run",
                "--project",
                "src/exhibits/Alpha",
                "-c",
                "Release",
                "--",
                "--capture",
                "two words",
            ]:
                fail(f"fixture run Alpha with args wrong: {text}")

            is_error, text = tool_text(
                client.request("tools/call", {"name": "run", "arguments": {"name": "chelys-prism", "args": []}})
            )
            if is_error or json.loads(text)["argv"] != [
                "cargo",
                "run",
                "--manifest-path",
                "chelys/Cargo.toml",
                "--release",
                "-p",
                "chelys-prism",
            ]:
                fail(f"fixture run chelys-prism empty args wrong: {text}")

            logged = read_logged_calls(calls_log)
            if len(logged) != 4:
                fail(f"expected 4 fake tool calls, got {len(logged)}: {logged}")
            expected_cwd = str(repo.resolve())
            for call in logged:
                if str(Path(call["cwd"]).resolve()) != expected_cwd:
                    fail(f"tool ran in {call['cwd']!r}, expected repo root {expected_cwd!r}")
            if logged[2]["args"] != ["run", "--project", "src/exhibits/Alpha", "-c", "Release", "--", "--capture", "two words"]:
                fail(f"shim received wrong args: {logged[2]}")

            shutdown_server(proc)
        except BaseException:
            if proc.poll() is None:
                proc.kill()
                proc.wait()
            raise


def check_live_repo():
    projects = slnx_exhibit_projects()
    if not projects:
        fail("Kallista.slnx has no exhibit projects under src/exhibits/")
    for project in projects:
        if not (ROOT / project).is_file():
            fail(f"Kallista.slnx references missing exhibit file: {project}")
    slnx_text = (ROOT / "Kallista.slnx").read_text(encoding="utf-8-sig")
    for non_exhibit in ("Kallista.Canvas", "Kallista.Gpu", "TourGuide"):
        if non_exhibit not in slnx_text:
            fail(f"non-exhibit project {non_exhibit} is missing from Kallista.slnx")
    members = workspace_members()
    if "core" not in members:
        fail("chelys workspace has no core member")
    if (ROOT / "chelys" / "core" / "src" / "main.rs").is_file():
        fail("chelys/core has src/main.rs; it would be an exhibit")
    rust = rust_exhibits()
    if not rust:
        fail("chelys workspace has no runnable exhibits")
    expected_count = len(projects) + len(rust)

    penrose_readme = ROOT / "src" / "exhibits" / "Penrose" / "README.md"
    if penrose_readme.is_file():
        fail("Penrose has a README.md; the readme-false check does not apply")
    chorus_readme = ROOT / "src" / "exhibits" / "Chorus" / "README.md"
    chorus_heading = None
    for line in chorus_readme.read_text(encoding="utf-8-sig").splitlines():
        if line.startswith("#"):
            chorus_heading = line
            break
    if not chorus_heading:
        fail("Chorus README has no heading")
    tonegen_main = (ROOT / "chelys" / "tonegen" / "src" / "main.rs").read_text(
        encoding="utf-8-sig"
    )
    tonegen_first = tonegen_main.splitlines()[0]
    if not tonegen_first.startswith("//!"):
        fail("tonegen main.rs does not start with //!")

    with tempfile.TemporaryDirectory(prefix="kallista-mcp-") as tmp:
        tmp_path = Path(tmp)
        work_dir = tmp_path / "cwd"
        work_dir.mkdir()
        calls_log = tmp_path / "launched.jsonl"
        bin_dir = tmp_path / "bin"
        install_fake_tools(bin_dir, calls_log)
        proc = start_server(SERVER, work_dir, bin_dir)
        client = Client(proc)
        try:
            init = client.request(
                "initialize",
                {
                    "protocolVersion": "2025-06-18",
                    "capabilities": {},
                    "clientInfo": {"name": "kallista-test", "version": "0"},
                },
            )
            if "error" in init:
                fail(f"initialize failed: {init['error']}")
            result = init["result"]
            if result.get("protocolVersion") not in PROTOCOL_VERSIONS:
                fail(f"unsupported protocolVersion: {result.get('protocolVersion')!r}")
            if result.get("protocolVersion") != "2025-06-18":
                fail("initialize did not echo protocolVersion 2025-06-18")
            if result.get("serverInfo", {}).get("name") != "kallista":
                fail(f"serverInfo name is {result.get('serverInfo')!r}")
            if result.get("capabilities") != {"tools": {}}:
                fail(f"capabilities are {result.get('capabilities')!r}")
            instructions = result.get("instructions", "")
            if instructions.count(".") != 1:
                fail(f"instructions must be one sentence: {instructions!r}")

            fallback = client.request(
                "initialize",
                {"protocolVersion": "1999-01-01", "capabilities": {}, "clientInfo": {}},
            )
            if fallback.get("result", {}).get("protocolVersion") != "2025-03-26":
                fail(f"unexpected fallback protocol: {fallback}")

            client.notify("notifications/initialized")
            listed = client.request("tools/list")
            if "error" in listed:
                fail(f"tools/list failed: {listed['error']}")
            names = [tool.get("name") for tool in listed["result"].get("tools", [])]
            if names != TOOL_NAMES:
                fail(f"tool names {names} != {TOOL_NAMES}")

            ping = client.request("ping")
            if ping.get("result") != {}:
                fail(f"ping result is {ping!r}")

            proc.stdin.write("not json\n")
            proc.stdin.flush()
            parse_error = client.read()
            if parse_error.get("error", {}).get("code") != -32700:
                fail(f"parse error was {parse_error}")

            unknown = client.request("no-such-method")
            if unknown.get("error", {}).get("code") != -32601:
                fail(f"unknown method was {unknown}")

            is_error, text = tool_text(
                client.request("tools/call", {"name": "list_exhibits", "arguments": {}})
            )
            if is_error:
                fail(f"list_exhibits error: {text}")
            payload = json.loads(text)
            exhibits = payload["exhibits"]
            by_name = {item["name"]: item for item in exhibits}
            if len(exhibits) != expected_count:
                fail(
                    f"exhibit count {len(exhibits)} != discovery {expected_count} "
                    f"({len(projects)} C# + {len(rust)} rust)"
                )
            csharp = [item for item in exhibits if item["language"] == "csharp"]
            rust_items = [item for item in exhibits if item["language"] == "rust"]
            if len(csharp) != len(projects) or len(rust_items) != len(rust):
                fail(
                    f"language split csharp={len(csharp)} rust={len(rust_items)} "
                    f"discovery csharp={len(projects)} rust={len(rust)}"
                )
            if {item["project"] for item in csharp} != set(projects):
                fail("C# exhibit project set does not match Kallista.slnx")
            ordered = [item["name"] for item in exhibits]
            if ordered != sorted(ordered):
                fail(f"exhibits are not sorted: {ordered}")
            for anchor in ("Almost", "Chorus", "FlowFieldCpu", "Hailstone", "Penrose"):
                if anchor not in by_name:
                    fail(f"anchor C# exhibit {anchor} is missing")
            almost = by_name["Almost"]
            if almost["language"] != "csharp" or almost["graphics"] != "d3d11":
                fail(f"Almost fields are wrong: {almost}")
            if almost["project"] != "src/exhibits/Almost/Almost.csproj":
                fail(f"Almost project is {almost['project']!r}")
            if almost["run"] != [
                "dotnet",
                "run",
                "--project",
                "src/exhibits/Almost",
                "-c",
                "Release",
            ]:
                fail(f"Almost run argv is {almost['run']!r}")
            flow = by_name["FlowFieldCpu"]
            if flow["language"] != "csharp" or flow["graphics"] != "winforms":
                fail(f"FlowFieldCpu fields are wrong: {flow}")
            if flow["project"] != "src/exhibits/FlowFieldCpu/FlowFieldCpu.csproj":
                fail(f"FlowFieldCpu project is {flow['project']!r}")
            if not any(
                item["language"] == "rust" and str(item["name"]).startswith("chelys-")
                for item in exhibits
            ):
                fail("no rust exhibit name starts with chelys-")
            for banned in ("Kallista.Canvas", "Kallista.Gpu", "TourGuide", "chelys-core"):
                if banned in by_name:
                    fail(f"{banned} was listed")
            if any(item["project"] == "chelys/core" for item in exhibits):
                fail("chelys/core was listed")
            for expected in rust:
                item = by_name.get(expected["name"])
                if item is None:
                    fail(f"missing rust exhibit {expected['name']}")
                if item["language"] != "rust" or item["graphics"] != expected["graphics"]:
                    fail(f"rust fields for {expected['name']}: {item}")
                if item["project"] != f"chelys/{expected['member']}":
                    fail(f"rust project for {expected['name']}: {item['project']}")
                if not str(item["name"]).startswith("chelys-"):
                    fail(f"rust package name {item['name']!r} does not start with chelys-")
            for project in projects:
                rel = PurePosixPath(project)
                item = by_name.get(rel.parent.name)
                if item is None:
                    fail(f"missing C# exhibit for {project}")
                if item["language"] != "csharp" or item["project"] != project:
                    fail(f"C# fields for {project}: {item}")
                csproj_text = (ROOT / project).read_text(encoding="utf-8-sig")
                graphics = "d3d11" if "Kallista.Gpu" in csproj_text else "winforms"
                if item["graphics"] != graphics:
                    fail(f"graphics for {item['name']} is {item['graphics']} not {graphics}")

            is_error, text = tool_text(
                client.request("tools/call", {"name": "read_notes"})
            )
            if is_error or "Notes for AI" not in text:
                fail("read_notes without a name did not return the root README")

            is_error, text = tool_text(
                client.request(
                    "tools/call",
                    {"name": "read_notes", "arguments": {"name": "Chorus"}},
                )
            )
            if is_error or chorus_heading not in text:
                fail("read_notes Chorus did not contain the README heading")

            is_error, text = tool_text(
                client.request(
                    "tools/call",
                    {"name": "read_notes", "arguments": {"name": "Penrose"}},
                )
            )
            if is_error:
                fail(f"read_notes Penrose failed: {text}")
            penrose = json.loads(text)
            if penrose.get("readme") is not False or "Penrose" not in penrose.get("gallery", ""):
                fail(f"Penrose fallback notes wrong: {penrose}")

            is_error, text = tool_text(
                client.request(
                    "tools/call",
                    {"name": "read_notes", "arguments": {"name": "chelys-tonegen"}},
                )
            )
            if is_error:
                fail(f"read_notes chelys-tonegen failed: {text}")
            if text.splitlines()[0] != tonegen_first[len("//!") :]:
                fail("tonegen notes did not keep the line with only //! removed")

            is_error, text = tool_text(
                client.request(
                    "tools/call",
                    {"name": "build", "arguments": {"target": "nope"}},
                )
            )
            if not is_error:
                fail(f"build nope was not an error: {text}")
            if "nope" not in text or "Almost" not in text:
                fail(f"build nope did not explain the unknown target: {text}")
            if "exit_code" in text or calls_log.exists():
                fail("build nope launched dotnet or cargo")

            is_error, text = tool_text(
                client.request(
                    "tools/call",
                    {"name": "run", "arguments": {"name": "../Almost", "args": ["--help"]}},
                )
            )
            if not is_error or calls_log.exists():
                fail(f"rejected run launched a program: {text}")

            is_error, text = tool_text(
                client.request(
                    "tools/call",
                    {"name": "run", "arguments": {"name": "Almost", "args": [1]}},
                )
            )
            if not is_error or calls_log.exists():
                fail(f"bad run args launched a program: {text}")

            if calls_log.exists():
                fail("dotnet or cargo was launched during live repo rejection tests")

            shutdown_server(proc)
        except SystemExit:
            if proc.poll() is None:
                proc.kill()
                proc.wait()
            raise
        except Exception as exc:
            if proc.poll() is None:
                proc.kill()
                proc.wait()
            err = ""
            try:
                err = proc.stderr.read()
            except Exception:
                pass
            fail(f"{exc}\nserver stderr: {err}")

    return len(projects), len(rust)


def main():
    check_imports()
    check_hermetic_fixture()
    csharp_count, rust_count = check_live_repo()
    print(f"observed exhibits: {csharp_count + rust_count} (csharp {csharp_count}, rust {rust_count})")


if __name__ == "__main__":
    main()
