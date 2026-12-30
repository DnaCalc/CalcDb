# Linux Remote Environment & Dual-Repo Setup (`CalcDb` + `RoslynSkills`)

**Date:** 2026-12-30  
**Scope:** Operational setup for Antigravity Remote Linux (Ubuntu 24.04 x64) sessions running cross-platform `CalcDb` `.NET 11` work (e.g., `W-14B`) alongside live `DNAKode/RoslynSkills` improvements on Linux.

---

## 1. Project Resources (Dual-Repo Layout)

Attach both GitHub repositories to the Antigravity project's resources so the scoped GitHub token authorizes `git push` / `gh pr create` for both and every fresh remote VM mounts them side-by-side:

| Resource (`github/repo`) | VM Mount Path | Branch / Edit Policy |
| :--- | :--- | :--- |
| `DnaCalc/CalcDb` | `/home/antigravity/DnaCalc/CalcDb` | Integration checkout on `master` (or topic branch per slice/handoff rules) |
| `DNAKode/RoslynSkills` | `/home/antigravity/DNAKode/RoslynSkills` | Edits directly on `main` (per `AGENTS.md`: fix RoslynSkills issues upstream, never work around them in CalcDb) |

> **Default CWD note:** With two repositories attached, new sessions start in `/home/antigravity` instead of `/home/antigravity/DnaCalc/CalcDb`. Always pass explicit paths (`-C`, `--project`, `workspace_path`) or target directories when running commands.

---

## 2. Key Linux / `.NET 11` Findings (Why `env-setup.sh` Is Structured This Way)

1. **Base VM lacks `.NET 11` SDK and `pwsh`:**
   - The Ubuntu 24.04 remote base image ships only `.NET 8.0.134` and `.NET 10.0.115` under `/usr/lib/dotnet` (`DOTNET_ROOT=/usr/lib/dotnet`) and has no `pwsh`.
   - `CalcDb` pins SDK `11.0.100` in [global.json](../../global.json) and targets `<TargetFramework>net11.0</TargetFramework>` in [Directory.Build.props](../../Directory.Build.props). Any `dotnet` invocation whose CWD is inside `CalcDb` fails with exit code `155` until `.NET 11` SDK is installed and first on `PATH`.
2. **Self-contained `$HOME/.dotnet` (`.NET 11` SDK + `.NET 10` runtime, zero `sudo`):**
   - `dotnet-install.sh --channel 11.0 --install-dir "$HOME/.dotnet"` installs `.NET 11.0.101` SDK without needing root access.
   - `dotnet-install.sh --channel 10.0 --runtime dotnet --install-dir "$HOME/.dotnet"` provides the `net10.0` shared runtime so `RoslynSkills` (`net10.0`) binaries and test hosts can run under `DOTNET_ROOT=$HOME/.dotnet`.
3. **Critical `MSBuildLocator` fix (`DOTNET_ROLL_FORWARD=LatestMajor`):**
   - `RoslynSkills.McpServer`, `RoslynSkills.WorkspaceHost`, and `RoslynSkills.Cli` target `net10.0`.
   - On Linux, `Microsoft.Build.Locator.MSBuildLocator.QueryVisualStudioInstances()` (called in `RoslynSkills.Core/Commands/WorkspaceSemanticLoader.cs`) filters out .NET SDKs whose major version is greater than `Environment.Version.Major`. When `WorkspaceHost` runs on `.NET 10`, it ignores the `.NET 11.0.101` SDK and fails with:
     `MSBuild locator registration failed: No instances of MSBuild could be detected.`
   - Scoping `DOTNET_ROLL_FORWARD=LatestMajor` to `roslyn-mcp`, `roscli`, and the `mcp_config.json` `env` block rolls `RoslynSkills` onto the `.NET 11` runtime so `MSBuildLocator` discovers `.NET 11.0.101` SDK natively and loads `CalcDb` `net11.0` solutions cleanly — without polluting `CalcDb`'s own shell environment.
   - When running `dotnet test` inside `/home/antigravity/DNAKode/RoslynSkills` on this VM, also prefix `DOTNET_ROLL_FORWARD=LatestMajor` so `WorkspaceHost` / in-process `MSBuildLocator` tests discover the `.NET 11` SDK (or fix `RoslynSkills` upstream to add `<RollForward>LatestMajor</RollForward>` / explicit SDK fallback).
4. **Non-interactive `run_command` shells & symlinks:**
   - Ubuntu's default `~/.bashrc` has an early-return guard (`case $- in *i*) ;; *) return;; esac`) that skips `PATH` exports in non-interactive shells. `env-setup.sh` strips that guard and appends `DOTNET_ROOT` and `PATH` idempotently to both `~/.bashrc` and `~/.profile`.
   - Symlinking `dotnet`, `pwsh`, `roscli`, `roslyn-mcp`, and `roslyn-rebuild` into `~/.local/bin` (and best-effort `/usr/local/bin` when passwordless `sudo` is available) ensures non-login subshells also find them.
5. **MCP server attachment timing (`this session` vs `new session`):**
   - Antigravity discovers MCP servers (`call_mcp_tool` -> `roslynskills`) only at **conversation start** (after `env-setup.sh` finishes before Turn 1).
   - If a session is configured mid-flight (without restarting), `dotnet`, `pwsh`, `roscli`, and `roslyn-rebuild` are immediately usable, and `roscli` talks to the exact same warm `WorkspaceHost` daemon (`~11 ms` search, `~1.5 s` semantic diagnostics on `CalcDb.Sql.slnf`). Starting a new session picks up `~/.gemini/config/mcp_config.json` and `~/.gemini/antigravity/mcp_config.json` automatically before Turn 1.

---

## 3. Authoritative `/home/antigravity/env-setup.sh`

Save this idempotent script as `/home/antigravity/env-setup.sh` (Antigravity persists it to the project's remote environment configuration at turn end so every fresh VM runs it automatically):

```bash
#!/usr/bin/env bash
set -euo pipefail

DOTNET_DIR="$HOME/.dotnet"
LOCAL_BIN="$HOME/.local/bin"
ROSLYN_ROOT="$HOME/.local/share/RoslynSkills"
PWSH_VERSION="7.7.1"
PWSH_DIR="$HOME/.local/share/powershell"

mkdir -p "$DOTNET_DIR" "$LOCAL_BIN" "$ROSLYN_ROOT/bin" "$ROSLYN_ROOT/engine"

# 1. Install .NET 11 SDK (CalcDb net11.0 / global.json) and .NET 10 runtime (RoslynSkills net10.0 tests)
NEED_NET11_SDK=0
NEED_NET10_RT=0
if ! compgen -G "$DOTNET_DIR/sdk/11.*" >/dev/null; then
  NEED_NET11_SDK=1
fi
if ! compgen -G "$DOTNET_DIR/shared/Microsoft.NETCore.App/10.*" >/dev/null; then
  NEED_NET10_RT=1
fi

if [ "$NEED_NET11_SDK" -eq 1 ] || [ "$NEED_NET10_RT" -eq 1 ]; then
  INSTALLER="$(mktemp /tmp/dotnet-install.XXXXXX.sh)"
  trap 'rm -f "$INSTALLER"' EXIT
  curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$INSTALLER"
  chmod +x "$INSTALLER"
  if [ "$NEED_NET11_SDK" -eq 1 ]; then
    bash "$INSTALLER" --channel 11.0 --install-dir "$DOTNET_DIR" --architecture x64
  fi
  if [ "$NEED_NET10_RT" -eq 1 ]; then
    bash "$INSTALLER" --channel 10.0 --runtime dotnet --install-dir "$DOTNET_DIR" --architecture x64
  fi
  rm -f "$INSTALLER"
  trap - EXIT
fi

ln -sfn "$DOTNET_DIR/dotnet" "$LOCAL_BIN/dotnet"
export DOTNET_ROOT="$DOTNET_DIR"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export PATH="$DOTNET_DIR:$DOTNET_DIR/tools:$LOCAL_BIN:$ROSLYN_ROOT/bin:$PATH"

# 2. Install PowerShell 7 (pwsh) portable Linux x64 release (no sudo required)
if [ ! -x "$PWSH_DIR/pwsh" ]; then
  mkdir -p "$PWSH_DIR"
  PWSH_TGZ="$(mktemp /tmp/powershell.XXXXXX.tar.gz)"
  trap 'rm -f "$PWSH_TGZ"' EXIT
  curl -fsSL "https://github.com/PowerShell/PowerShell/releases/download/v${PWSH_VERSION}/powershell-${PWSH_VERSION}-linux-x64.tar.gz" \
    -o "$PWSH_TGZ"
  tar -xzf "$PWSH_TGZ" -C "$PWSH_DIR"
  chmod +x "$PWSH_DIR/pwsh"
  rm -f "$PWSH_TGZ"
  trap - EXIT
fi
ln -sfn "$PWSH_DIR/pwsh" "$LOCAL_BIN/pwsh"

# 3. Build & install RoslynSkills MCP Server + WorkspaceHost + CLI engine
# Prefer the project-mounted repo (/home/antigravity/DNAKode/RoslynSkills); fall back to ~/RoslynSkills.
if [ -d "$HOME/DNAKode/RoslynSkills/.git" ]; then
  ROSLYN_SRC="$HOME/DNAKode/RoslynSkills"
else
  ROSLYN_SRC="$HOME/RoslynSkills"
  if [ ! -d "$ROSLYN_SRC/.git" ]; then
    rm -rf "$ROSLYN_SRC"
    git clone --depth 1 https://github.com/DNAKode/RoslynSkills.git "$ROSLYN_SRC"
  fi
fi

if [ ! -f "$ROSLYN_ROOT/engine/RoslynSkills.McpServer.dll" ] \
   || [ ! -f "$ROSLYN_ROOT/engine/RoslynSkills.WorkspaceHost.dll" ] \
   || [ ! -f "$ROSLYN_ROOT/engine/RoslynSkills.Cli.dll" ]; then
  (
    cd "$ROSLYN_SRC"
    "$DOTNET_DIR/dotnet" publish src/RoslynSkills.McpServer/RoslynSkills.McpServer.csproj \
      -c Release -o "$ROSLYN_ROOT/engine"
    "$DOTNET_DIR/dotnet" publish src/RoslynSkills.WorkspaceHost/RoslynSkills.WorkspaceHost.csproj \
      -c Release -o "$ROSLYN_ROOT/engine"
    "$DOTNET_DIR/dotnet" publish src/RoslynSkills.Cli/RoslynSkills.Cli.csproj \
      -c Release -o "$ROSLYN_ROOT/engine"
  )
fi

# Roll RoslynSkills (net10.0) onto the .NET 11 runtime so MSBuildLocator discovers the .NET 11 SDK
cat > "$ROSLYN_ROOT/bin/roslyn-mcp" <<'EOF'
#!/usr/bin/env bash
export DOTNET_ROOT="$HOME/.dotnet"
export DOTNET_ROLL_FORWARD="LatestMajor"
export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$HOME/.local/bin:$PATH"
exec "$HOME/.dotnet/dotnet" "$HOME/.local/share/RoslynSkills/engine/RoslynSkills.McpServer.dll" --mode slim "$@"
EOF

cat > "$ROSLYN_ROOT/bin/roscli" <<'EOF'
#!/usr/bin/env bash
export DOTNET_ROOT="$HOME/.dotnet"
export DOTNET_ROLL_FORWARD="LatestMajor"
export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$HOME/.local/bin:$PATH"
exec "$HOME/.dotnet/dotnet" "$HOME/.local/share/RoslynSkills/engine/RoslynSkills.Cli.dll" "$@"
EOF

cat > "$ROSLYN_ROOT/bin/roslyn-rebuild" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
DOTNET_DIR="$HOME/.dotnet"
ROSLYN_ROOT="$HOME/.local/share/RoslynSkills"
if [ -d "$HOME/DNAKode/RoslynSkills/.git" ]; then
  ROSLYN_SRC="$HOME/DNAKode/RoslynSkills"
elif [ -d "$HOME/RoslynSkills/.git" ]; then
  ROSLYN_SRC="$HOME/RoslynSkills"
else
  echo "RoslynSkills checkout not found." >&2
  exit 1
fi
export DOTNET_ROOT="$DOTNET_DIR"
export PATH="$DOTNET_DIR:$DOTNET_DIR/tools:$HOME/.local/bin:$ROSLYN_ROOT/bin:$PATH"
"$ROSLYN_ROOT/bin/roscli" daemon.stop --all >/dev/null 2>&1 || true
(
  cd "$ROSLYN_SRC"
  "$DOTNET_DIR/dotnet" publish src/RoslynSkills.McpServer/RoslynSkills.McpServer.csproj \
    -c Release -o "$ROSLYN_ROOT/engine" --verbosity minimal
  "$DOTNET_DIR/dotnet" publish src/RoslynSkills.WorkspaceHost/RoslynSkills.WorkspaceHost.csproj \
    -c Release -o "$ROSLYN_ROOT/engine" --verbosity minimal
  "$DOTNET_DIR/dotnet" publish src/RoslynSkills.Cli/RoslynSkills.Cli.csproj \
    -c Release -o "$ROSLYN_ROOT/engine" --verbosity minimal
)
echo "Rebuilt RoslynSkills engine from $ROSLYN_SRC"
"$ROSLYN_ROOT/bin/roscli" --version
EOF

chmod +x "$ROSLYN_ROOT/bin/roslyn-mcp" "$ROSLYN_ROOT/bin/roscli" "$ROSLYN_ROOT/bin/roslyn-rebuild"
ln -sfn "$ROSLYN_ROOT/bin/roslyn-mcp" "$LOCAL_BIN/roslyn-mcp"
ln -sfn "$ROSLYN_ROOT/bin/roscli" "$LOCAL_BIN/roscli"
ln -sfn "$ROSLYN_ROOT/bin/roslyn-rebuild" "$LOCAL_BIN/roslyn-rebuild"

# Best-effort /usr/local/bin symlinks if passwordless sudo is available
if command -v sudo >/dev/null 2>&1 && sudo -n true 2>/dev/null; then
  sudo ln -sfn "$DOTNET_DIR/dotnet" /usr/local/bin/dotnet
  sudo ln -sfn "$PWSH_DIR/pwsh" /usr/local/bin/pwsh
  sudo ln -sfn "$ROSLYN_ROOT/bin/roslyn-mcp" /usr/local/bin/roslyn-mcp
  sudo ln -sfn "$ROSLYN_ROOT/bin/roscli" /usr/local/bin/roscli
  sudo ln -sfn "$ROSLYN_ROOT/bin/roslyn-rebuild" /usr/local/bin/roslyn-rebuild
fi

# 4. Register RoslynSkills MCP in BOTH Antigravity MCP config paths with explicit .NET 11 env
MCP_PATH="$DOTNET_DIR:$DOTNET_DIR/tools:$LOCAL_BIN:$ROSLYN_ROOT/bin:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin"
for CFG in "$HOME/.gemini/config/mcp_config.json" "$HOME/.gemini/antigravity/mcp_config.json"; do
  mkdir -p "$(dirname "$CFG")"
  python3 - "$CFG" "$DOTNET_DIR/dotnet" "$ROSLYN_ROOT/engine/RoslynSkills.McpServer.dll" "$DOTNET_DIR" "$MCP_PATH" <<'PY'
import json, os, sys
cfg_path, dotnet_bin, dll_path, dotnet_root, mcp_path = sys.argv[1:6]
data = {}
if os.path.exists(cfg_path):
    try:
        with open(cfg_path, "r", encoding="utf-8") as f:
            data = json.load(f)
    except Exception:
        data = {}
data.setdefault("mcpServers", {})["roslynskills"] = {
    "command": dotnet_bin,
    "args": [dll_path, "--mode", "slim"],
    "env": {
        "DOTNET_ROOT": dotnet_root,
        "DOTNET_ROLL_FORWARD": "LatestMajor",
        "PATH": mcp_path,
    },
}
with open(cfg_path, "w", encoding="utf-8") as f:
    json.dump(data, f, indent=2)
    f.write("\n")
PY
done

# 5. Persist DOTNET_ROOT and PATH in ~/.bashrc (for non-interactive shells) and ~/.profile
sed -i '/case \$- in/,/esac/d' "$HOME/.bashrc" 2>/dev/null || true
ENV_LINE_ROOT='export DOTNET_ROOT="$HOME/.dotnet"'
ENV_LINE_PATH='export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$HOME/.local/bin:$HOME/.local/share/RoslynSkills/bin:$PATH"'
for RC in "$HOME/.bashrc" "$HOME/.profile"; do
  touch "$RC"
  grep -qxF "$ENV_LINE_ROOT" "$RC" || echo "$ENV_LINE_ROOT" >> "$RC"
  grep -qxF "$ENV_LINE_PATH" "$RC" || echo "$ENV_LINE_PATH" >> "$RC"
done

# 6. Smoke-check installed tools + live 15-tool MCP stdio handshake
"$DOTNET_DIR/dotnet" --list-sdks
"$LOCAL_BIN/pwsh" --version
"$LOCAL_BIN/roscli" --version
DOTNET_ROLL_FORWARD=LatestMajor "$DOTNET_DIR/dotnet" "$ROSLYN_ROOT/engine/RoslynSkills.McpServer.dll" --version
python3 - "$DOTNET_DIR/dotnet" "$ROSLYN_ROOT/engine/RoslynSkills.McpServer.dll" "$DOTNET_DIR" "$MCP_PATH" <<'PY'
import json, os, subprocess, sys
dotnet_bin, dll_path, dotnet_root, mcp_path = sys.argv[1:5]
env = os.environ.copy()
env["DOTNET_ROOT"] = dotnet_root
env["DOTNET_ROLL_FORWARD"] = "LatestMajor"
env["PATH"] = mcp_path
p = subprocess.Popen(
    [dotnet_bin, dll_path, "--mode", "slim"],
    stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
    text=True, env=env
)
reqs = "\n".join([
    json.dumps({"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"smoke","version":"1"}}}),
    json.dumps({"jsonrpc":"2.0","method":"notifications/initialized"}),
    json.dumps({"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}),
]) + "\n"
out, err = p.communicate(reqs, timeout=30)
tools = None
for line in out.splitlines():
    if not line.strip():
        continue
    msg = json.loads(line)
    if msg.get("id") == 2:
        tools = [t["name"] for t in msg.get("result", {}).get("tools", [])]
        print(f"MCP handshake OK ({len(tools)} tools): {', '.join(tools)}")
if err.strip():
    print("MCP stderr:", err[:500])
if not tools or len(tools) < 15:
    sys.exit(f"MCP handshake failed: expected >=15 tools, got {tools!r}")
PY
```

---

## 4. Iterating on `DNAKode/RoslynSkills` on Linux

1. Edit directly on `main` in `/home/antigravity/DNAKode/RoslynSkills`.
2. Run tests with `DOTNET_ROLL_FORWARD=LatestMajor`:
   ```bash
   DOTNET_ROLL_FORWARD=LatestMajor dotnet test tests/RoslynSkills.Cli.Tests/RoslynSkills.Cli.Tests.csproj --verbosity minimal
   ```
3. Rebuild and deploy into the active engine directory (automatically stops active daemons first):
   ```bash
   roslyn-rebuild
   ```
   - `roscli` picks up the new `Cli` / `WorkspaceHost` / `Core` binaries immediately.
   - An existing MCP server process spawns a fresh `WorkspaceHost` daemon on the next call (so `Core` / `WorkspaceHost` edits hot-reload immediately); only edits to `RoslynSkills.McpServer` itself require restarting the MCP host (new session) or verifying via stdio.
4. Commit and push directly to `origin/main` in `/home/antigravity/DNAKode/RoslynSkills`.

---

## 5. Verified Baseline (2026-12-30, Ubuntu 24.04 x64)

| Verification | Result |
| :--- | :--- |
| `env-setup.sh` × 2 (idempotency) | Exit `0` on both runs (~1.1 s on warm re-run) |
| `.NET` SDK / `pwsh` / `roscli` | `11.0.101`, `PowerShell 7.7.1`, `roscli 0.2.0-dev+c2920c0` |
| `CalcDb.Sql.Tests` (`--filter "FullyQualifiedName~W14"`) | `53/53` passed (`10 s`, `net11.0`) |
| `RoslynSkills.McpServer --mode slim` stdio handshake | `15` slim tools exposed |
| `roslyn_search("TryFindJoinIndex")` on `CalcDb.Sql.slnf` | Cold `47.26 s` / **Warm `11.9 ms`** (`overlay 484 docs`, 2 matches) |
| `roslyn_diag_snapshot` on `DpccpJoinEnumerator.cs` (`require_workspace: true`) | **`1.50 s` — `clean` (0 errors, 1 proj, 1 file)** |
| `daemon.stop` + `daemon.list` | `stopped=True`, `active=0` |
| `roslyn-rebuild` from `/home/antigravity/DNAKode/RoslynSkills` | Built & deployed cleanly into `~/.local/share/RoslynSkills/engine/` |
| `RoslynSkills.Cli.Tests` (`DOTNET_ROLL_FORWARD=LatestMajor`) | `164/165` passed (`1` pre-existing `DaemonEnvelopeParityTests` `auto_restore` diagnostic diff; eliminates all `23` `msbuild_registration_failed` failures seen without `LatestMajor`) |
