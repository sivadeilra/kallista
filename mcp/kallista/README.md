# Kallista MCP

Stdio MCP server for this repository. It speaks newline-delimited JSON-RPC 2.0 and uses only the Python standard library. The process working directory is ignored: the server finds the repo from its own file path. Logs, if any, go to stderr. Stdout is protocol messages only.

Supported protocol versions are `2024-11-05`, `2025-03-26`, and `2025-06-18`. A client version outside that list is answered as `2025-03-26`. The server name is `kallista`, version `0.1.0`.

`ping` returns an empty object. A message with no `id` is a notification and gets no reply. Unknown methods return JSON-RPC error `-32601`. A line that is not JSON returns `-32700`. Tool failures set `isError` on the result and do not stop the server. `tools/call` runs on a side thread, so `ping` still gets a reply while a build or a run is in progress.

## Register

Start the client with its working directory at the repository root. The example config uses a relative script path. [`grok.example.toml`](./grok.example.toml) is an example only:

```toml
[mcp_servers.kallista]
command = "python3"
args = ["mcp/kallista/server.py"]
enabled = true
```

Any MCP client that launches a stdio server can use the same command: `python3 mcp/kallista/server.py` (or `python mcp/kallista/server.py` on Windows, where `python3` may point to the Microsoft Store stub). An absolute path to `server.py` also works if the client is not started from the repo root.

C# exhibits still need Windows, the .NET 10 SDK, and a Direct3D 11 GPU. The Chelys crates are a separate Rust workspace and use wgpu. This server does not add a timeout or a kill switch. A build or a run blocks that tool call until the process exits.

## Discovery

The exhibit list is read from the repo. It is not hardcoded.

C# exhibits are `<Project Path="...">` entries in `Kallista.slnx` whose path is under `src/exhibits/`. The exhibit name is that directory name (`Almost`, `Hailstone`, `Leeward`, and the rest). Projects outside `src/exhibits/` (such as `src/Kallista.Canvas`, `src/Kallista.Gpu`, and `src/TourGuide`) are skipped. Graphics is `d3d11` when the exhibit project file references `Kallista.Gpu`, otherwise `winforms`. `readme` is true only when `src/exhibits/<Name>/README.md` exists.

Rust exhibits are members of `chelys/Cargo.toml` that contain `src/main.rs`. `chelys/core` has no `src/main.rs` and is not an exhibit. The name is the `name = "..."` package field (shaped `chelys-...`). The project path is the member directory, such as `chelys/tonegen`. Graphics is `wgpu` when that member's `Cargo.toml` mentions wgpu, otherwise `none`. Rust crates have no README; notes come from the leading `//!` lines of `src/main.rs`.

Names that contain `/`, `\`, or `..` are rejected. An unknown exhibit name is an error, and the error text lists the known names.

## Tools

`tools/list` returns `list_exhibits`, `build`, `run`, and `read_notes`.

### list_exhibits

No arguments. The text is JSON, sorted by name, case-sensitive:

```json
{"exhibits":[{"name":"Almost","language":"csharp","project":"src/exhibits/Almost/Almost.csproj","readme":false,"graphics":"d3d11","run":["dotnet","run","--project","src/exhibits/Almost","-c","Release"]}]}
```

`language` is `csharp` or `rust`. `project` is the repo-relative csproj, or the Chelys member directory. `run` is the argv used with no extra user arguments. `graphics` is `d3d11`, `winforms`, `wgpu`, or `none`.

### build

| Argument | Required | Values |
| --- | --- | --- |
| `target` | yes | `dotnet` (whole `Kallista.slnx`), `chelys` (whole Rust workspace), or one exhibit name |
| `configuration` | no | `Release` (default) or `Debug`. Anything else is an error |

Commands run with no shell, with the working directory at the repo root:

| Target | Release | Debug |
| --- | --- | --- |
| `dotnet` | `dotnet build Kallista.slnx -c Release` | `dotnet build Kallista.slnx` |
| one C# exhibit | `dotnet build <csproj> -c Release` | `dotnet build <csproj>` |
| `chelys` | `cargo build --manifest-path chelys/Cargo.toml --release` | `cargo build --manifest-path chelys/Cargo.toml` |
| one crate | `cargo build --manifest-path chelys/Cargo.toml --release -p <package>` | the same argv without `--release` |

Debug does not pass `-c Debug`. It omits the configuration flag because Debug is already the tool default.

The result text is JSON: `{"argv":[...],"exit_code":N,"stdout":"...","stderr":"..."}`. `isError` is true when `exit_code` is not 0.

### run

| Argument | Required | Values |
| --- | --- | --- |
| `name` | yes | one exhibit name |
| `args` | no | array of strings, appended after `--`. Non-strings are an error. When `args` is missing or empty, `--` is omitted |

C# always runs Release:

`dotnet run --project src/exhibits/<Name> -c Release -- <args...>`

Rust:

`cargo run --manifest-path chelys/Cargo.toml --release -p <package-name> -- <args...>`

The call blocks until the exhibit exits. A live window stays up until the person closes it. There is no timeout and no kill switch. The result uses the same JSON shape as `build`. Console output is captured into that JSON; the window itself is the exhibit's.

### read_notes

| Argument | Required | Values |
| --- | --- | --- |
| `name` | no | exhibit name. Omit it, or pass `""`, to read the root `README.md` |

- A C# exhibit with `src/exhibits/<Name>/README.md` returns that file.
- A C# exhibit without one returns JSON `{"readme": false, "gallery": "<bullet>"}`. The bullet is the single markdown list item in the root README that links to `./src/exhibits/<Name>`, or `""` when no such bullet exists. The tool does not invent prose.
- A Rust exhibit returns the leading `//!` lines of `src/main.rs` with the `//!` prefix removed, joined by newlines. The space after the marker, when present, is kept. If there are no leading `//!` lines, the result is `{"readme": false, "doc": ""}`.

## License

The MCP server is dual-licensed under MIT OR Apache-2.0, at your option, the same as the rest of Kallista. See [../../LICENSE](../../LICENSE).
