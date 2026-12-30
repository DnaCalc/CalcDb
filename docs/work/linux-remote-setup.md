# Linux Remote Environment & Dual-Repo Setup (`CalcDb` + `RoslynSkills`)

**Date:** 2026-12-30  
**VM Profile Measured:** Ubuntu 24.04.5 LTS x64 · **4 vCPUs · 15 GiB RAM (14 GiB available) · 8 GiB swap · 80 GiB free overlay disk**  
**Scope:** Operational setup for Antigravity Remote Linux sessions running cross-platform `CalcDb` `.NET 11` work (e.g., `W-14B`) alongside live `DNAKode/RoslynSkills` improvements on Linux.

---

## 1. Project Resources (Dual-Repo Layout)

Attach both GitHub repositories to the Antigravity project's resources so the scoped GitHub token authorizes `git push` / `gh pr create` for both and every fresh remote VM mounts them side-by-side:

| Resource (`github/repo`) | VM Mount Path | Branch / Edit Policy |
| :--- | :--- | :--- |
| `DnaCalc/CalcDb` | `/home/antigravity/DnaCalc/CalcDb` | Integration checkout on `master` (or topic branch per slice/handoff rules) |
| `DNAKode/RoslynSkills` | `/home/antigravity/DNAKode/RoslynSkills` | Edits directly on `main` (per `AGENTS.md`: fix RoslynSkills issues upstream, never work around them in CalcDb) |

> **Default CWD & scoped-token notes:**
> - With two repositories attached, new sessions start in `/home/antigravity` instead of `/home/antigravity/DnaCalc/CalcDb`. Always pass explicit paths (`-C`, `--project`, `workspace_path`) when running commands.
> - A VM's scoped GitHub token is minted for the repositories attached when that VM starts (and granted to the Antigravity GitHub App installation). If `DNAKode/RoslynSkills` is attached mid-session, pushing to it requires a fresh session (and confirming `DNAKode/RoslynSkills` is enabled in the Antigravity GitHub App permissions if `403` persists).

---

## 2. Key Linux / `.NET 11` Findings & Performance Tuning

1. **Base VM lacks `.NET 11` SDK and `pwsh`:**
   - The Ubuntu 24.04 remote base image ships only `.NET 8.0.134` and `.NET 10.0.115` under `/usr/lib/dotnet` (`DOTNET_ROOT=/usr/lib/dotnet`) and has no `pwsh`.
   - `CalcDb` pins SDK `11.0.100` in [global.json](../../global.json) and targets `<TargetFramework>net11.0</TargetFramework>` in [Directory.Build.props](../../Directory.Build.props). Any `dotnet` invocation whose CWD is inside `CalcDb` fails with exit code `155` until `.NET 11` SDK is installed and first on `PATH`.
2. **Self-contained `$HOME/.dotnet` (`.NET 11` SDK + `.NET 10` runtime, zero `sudo`):**
   - `dotnet-install.sh --channel 11.0 --install-dir "$HOME/.dotnet"` installs `.NET 11.0.101` SDK without root access.
   - `dotnet-install.sh --channel 10.0 --runtime dotnet --install-dir "$HOME/.dotnet"` provides the `net10.0` shared runtime alongside `.NET 11` under `DOTNET_ROOT=$HOME/.dotnet`.
3. **Critical `MSBuildLocator` fix (`RollForward=LatestMajor`):**
   - `RoslynSkills.McpServer`, `RoslynSkills.WorkspaceHost`, and `RoslynSkills.Cli` target `net10.0`.
   - On Linux, `Microsoft.Build.Locator.MSBuildLocator.QueryVisualStudioInstances()` (called in `RoslynSkills.Core/Commands/WorkspaceSemanticLoader.cs`) filters out .NET SDKs whose major version is greater than `Environment.Version.Major`. Without rolling forward onto `.NET 11`, `WorkspaceHost` ignores `.NET 11.0.101` and fails with `MSBuild locator registration failed: No instances of MSBuild could be detected.`
   - Upstream fix in `DNAKode/RoslynSkills` (`Directory.Build.props`): `<RollForward Condition="'$(RollForward)' == ''">LatestMajor</RollForward>` on `RoslynSkills.*` projects (plus filtering order-dependent `"auto_restore:"` entries in `DaemonEnvelopeParityTests.cs`). `env-setup.sh` also keeps `DOTNET_ROLL_FORWARD=LatestMajor` scoped to `roslyn-mcp`, `roscli`, and `mcp_config.json` as belt-and-suspenders (without polluting `CalcDb`'s own shell environment).
4. **Linux `inotify` watch limits (default `max_user_instances=128`):**
   - Default `fs.inotify.max_user_instances=128` can be exhausted by long-lived `RoslynSkills.WorkspaceHost` `FileSystemWatcher` instances alongside parallel `dotnet test` / xUnit hosts.
   - `env-setup.sh` raises `fs.inotify.max_user_instances=1024` and `fs.inotify.max_user_watches=524288` (best-effort via passwordless `sudo sysctl`).
5. **ReadyToRun (`PublishReadyToRun=true`) + 4-vCPU / 15 GiB daemon tuning:**
   - Publishing `RoslynSkills` with `-r linux-x64 --no-self-contained -p:PublishReadyToRun=true` cut cold `CalcDb.Sql.slnf` load from **`47.26 s` → `28.09 s`** (-41%) and warm `roslyn_search` from **`11.9 ms` → `7.1 ms`** (`6 ms` server-side).
   - `mcp_config.json`, `roslyn-mcp`, and `roscli` set:
     - `DOTNET_GCServer=0` (Workstation GC keeps steady-state Roslyn daemon RSS ~30–40% smaller on 15 GiB RAM)
     - `ROSLYNSKILLS_MAX_DAEMON_HOSTS=3` (down from default `8`, cleanly fitting `CalcDb.Sql.slnf` + `CalcDb.Isam.slnf` + `RoslynSkills.slnx`)
     - `ROSLYNSKILLS_DAEMON_IDLE_TIMEOUT_MINUTES=60` (up from default `30`, avoiding cold reloads across pauses/reviews)
   - `~/.bashrc` and `~/.profile` strip Ubuntu's non-interactive early-return guard and export `DOTNET_ROOT`, `DOTNET_CLI_TELEMETRY_OPTOUT=1`, `DOTNET_NOLOGO=1`, `DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1`, and `PATH`.
6. **Pre-restoring `CalcDb.Sql.slnf`, `CalcDb.Isam.slnf`, `CalcDb.Evidence.Tests`, and `CalcDb.Corpus.Tests`:**
   - Running `dotnet restore` for both cross-platform solution filters plus `CalcDb.Evidence.Tests` and `CalcDb.Corpus.Tests` inside `env-setup.sh` warms `~/.nuget/packages` and generates `obj/project.assets.json` before Turn 1 (preventing `WorkspaceAutoRestore` stalls on the first MCP call and allowing `dotnet build --no-restore` / `dotnet test --no-restore` immediately across all 8 portable test suites).
   - Never start a background Roslyn daemon inside `env-setup.sh` (provisioning teardown can terminate background processes and leave stale sockets).
7. **MCP vs. `roscli` on Antigravity-hosted Remote Agents vs. self-hosted Linux:**
   - **Antigravity cloud-hosted Remote Agents** does **not** load custom `mcp_config.json` / local `stdio` MCP servers (even when `env-setup.sh` writes `~/.gemini/{config,antigravity}/mcp_config.json` before Turn 1). In cloud Remote Agents sessions, use **`roscli`** against the same warm `RoslynSkills.WorkspaceHost` daemon (being optimized specifically for CLI use in that environment).
   - **Self-hosted Linux** (Antigravity App → Connect over SSH, local Linux/WSL2, or `agy` CLI) reads `mcp_config.json` at conversation start and attaches `roslynskills` MCP (`call_mcp_tool`) natively.

---

## 3. Authoritative `/home/antigravity/env-setup.sh`

Save this idempotent script as `/home/antigravity/env-setup.sh` (persisted automatically to the project's remote environment configuration at turn end):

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
export DOTNET_NOLOGO=1
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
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

# 3. Raise Linux inotify limits (default max_user_instances=128 can be exhausted by FileSystemWatcher + xUnit)
if command -v sudo >/dev/null 2>&1 && sudo -n true 2>/dev/null; then
  sudo sysctl -w fs.inotify.max_user_instances=1024 fs.inotify.max_user_watches=524288 >/dev/null 2>&1 || true
fi

# 4. Build & install RoslynSkills MCP Server + WorkspaceHost + CLI engine (ReadyToRun for fast Linux startup)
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
      -c Release -r linux-x64 --no-self-contained -p:PublishReadyToRun=true -o "$ROSLYN_ROOT/engine"
    "$DOTNET_DIR/dotnet" publish src/RoslynSkills.WorkspaceHost/RoslynSkills.WorkspaceHost.csproj \
      -c Release -r linux-x64 --no-self-contained -p:PublishReadyToRun=true -o "$ROSLYN_ROOT/engine"
    "$DOTNET_DIR/dotnet" publish src/RoslynSkills.Cli/RoslynSkills.Cli.csproj \
      -c Release -r linux-x64 --no-self-contained -p:PublishReadyToRun=true -o "$ROSLYN_ROOT/engine"
  )
fi

# Wrappers tune RoslynSkills for 4-vCPU / 15 GiB Linux VM (Workstation GC, max 3 daemons, 60m idle timeout)
cat > "$ROSLYN_ROOT/bin/roslyn-mcp" <<'EOF'
#!/usr/bin/env bash
export DOTNET_ROOT="$HOME/.dotnet"
export DOTNET_ROLL_FORWARD="LatestMajor"
export DOTNET_GCServer="0"
export ROSLYNSKILLS_MAX_DAEMON_HOSTS="3"
export ROSLYNSKILLS_DAEMON_IDLE_TIMEOUT_MINUTES="60"
export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$HOME/.local/bin:$PATH"
exec "$HOME/.dotnet/dotnet" "$HOME/.local/share/RoslynSkills/engine/RoslynSkills.McpServer.dll" --mode slim "$@"
EOF

cat > "$ROSLYN_ROOT/bin/roscli" <<'EOF'
#!/usr/bin/env bash
export DOTNET_ROOT="$HOME/.dotnet"
export DOTNET_ROLL_FORWARD="LatestMajor"
export DOTNET_GCServer="0"
export ROSLYNSKILLS_MAX_DAEMON_HOSTS="3"
export ROSLYNSKILLS_DAEMON_IDLE_TIMEOUT_MINUTES="60"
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
export DOTNET_NOLOGO=1
export PATH="$DOTNET_DIR:$DOTNET_DIR/tools:$HOME/.local/bin:$ROSLYN_ROOT/bin:$PATH"
"$ROSLYN_ROOT/bin/roscli" daemon.stop --all >/dev/null 2>&1 || true
(
  cd "$ROSLYN_SRC"
  "$DOTNET_DIR/dotnet" publish src/RoslynSkills.McpServer/RoslynSkills.McpServer.csproj \
    -c Release -r linux-x64 --no-self-contained -p:PublishReadyToRun=true -o "$ROSLYN_ROOT/engine" --verbosity minimal
  "$DOTNET_DIR/dotnet" publish src/RoslynSkills.WorkspaceHost/RoslynSkills.WorkspaceHost.csproj \
    -c Release -r linux-x64 --no-self-contained -p:PublishReadyToRun=true -o "$ROSLYN_ROOT/engine" --verbosity minimal
  "$DOTNET_DIR/dotnet" publish src/RoslynSkills.Cli/RoslynSkills.Cli.csproj \
    -c Release -r linux-x64 --no-self-contained -p:PublishReadyToRun=true -o "$ROSLYN_ROOT/engine" --verbosity minimal
)
echo "Rebuilt RoslynSkills engine (ReadyToRun) from $ROSLYN_SRC"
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

# 5. Register RoslynSkills MCP in BOTH Antigravity MCP config paths with tuned .NET 11 / Linux env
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
        "DOTNET_GCServer": "0",
        "ROSLYNSKILLS_MAX_DAEMON_HOSTS": "3",
        "ROSLYNSKILLS_DAEMON_IDLE_TIMEOUT_MINUTES": "60",
        "PATH": mcp_path,
    },
}
with open(cfg_path, "w", encoding="utf-8") as f:
    json.dump(data, f, indent=2)
    f.write("\n")
PY
done

# 6. Persist DOTNET_* and PATH in ~/.bashrc (for non-interactive shells) and ~/.profile
sed -i '/case \$- in/,/esac/d' "$HOME/.bashrc" 2>/dev/null || true
ENV_LINES=(
  'export DOTNET_ROOT="$HOME/.dotnet"'
  'export DOTNET_CLI_TELEMETRY_OPTOUT=1'
  'export DOTNET_NOLOGO=1'
  'export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1'
  'export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$HOME/.local/bin:$HOME/.local/share/RoslynSkills/bin:$PATH"'
)
for RC in "$HOME/.bashrc" "$HOME/.profile"; do
  touch "$RC"
  for LINE in "${ENV_LINES[@]}"; do
    grep -qxF "$LINE" "$RC" || echo "$LINE" >> "$RC"
  done
done

# 7. Pre-restore CalcDb cross-platform solution filters and portable test projects so Turn 1 starts with warm NuGet & project.assets.json
CALCDB_DIR="$HOME/DnaCalc/CalcDb"
if [ -d "$CALCDB_DIR" ]; then
  for TARGET in \
    CalcDb.Sql.slnf \
    CalcDb.Isam.slnf \
    tests/CalcDb.Evidence.Tests/CalcDb.Evidence.Tests.csproj \
    tests/CalcDb.Corpus.Tests/CalcDb.Corpus.Tests.csproj; do
    if [ -f "$CALCDB_DIR/$TARGET" ]; then
      "$DOTNET_DIR/dotnet" restore "$CALCDB_DIR/$TARGET" --nologo -v q
    fi
  done
fi

# 8. Smoke-check installed tools + live 15-tool MCP stdio handshake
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
env["DOTNET_GCServer"] = "0"
env["ROSLYNSKILLS_MAX_DAEMON_HOSTS"] = "3"
env["ROSLYNSKILLS_DAEMON_IDLE_TIMEOUT_MINUTES"] = "60"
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

## 4. High-Performance C# / RoslynSkills Workflow on This 4-vCPU / 15 GiB Linux VM

- **Pin `CalcDb.Sql.slnf` for `w14b/engine-core`:** [CalcDb.Sql.slnf](../../CalcDb.Sql.slnf) already includes all cross-platform engine projects (`Foundation`, `Values`, `Format`, `Storage`, `Isam`, `Catalog`, `Expressions`, `Sql`, `Expressions.Tests`, `Sql.Tests`). Reuse that single `workspace_path` across Writer → Gate 4 Reviewer → Fix so every turn shares one warm daemon (`~7 ms` search, `~1.5 s` semantic diagnostics) instead of loading full `CalcDb.slnx`.
- **Inner-loop discipline on 4 vCPUs:** Edit with `roscli edit.transaction` + `roscli diag.get_workspace_snapshot` on cloud-hosted Remote Agents (or `roslyn_edit_transaction` + `roslyn_diag_snapshot` via MCP on self-hosted Linux/SSH); verify with targeted `dotnet test <proj> --no-restore --filter ...`. Avoid running multiple concurrent `dotnet test` suites alongside a cold Roslyn workspace load.
- **Iterating on `DNAKode/RoslynSkills` (`main`):**
  1. Edit directly on `main` in `/home/antigravity/DNAKode/RoslynSkills`.
  2. Test with `dotnet test tests/RoslynSkills.Cli.Tests/RoslynSkills.Cli.Tests.csproj --verbosity minimal` (once `<RollForward>LatestMajor</RollForward>` is in `Directory.Build.props`, no env override is needed).
  3. Rebuild and deploy ReadyToRun binaries via `roslyn-rebuild` (stops active daemons automatically; `roscli` and new `WorkspaceHost` daemons pick up the new build immediately).
  4. Commit and push directly to `origin/main`.

---

## 5. Verified Baseline (2026-12-30, Ubuntu 24.04 x64, ReadyToRun)

| Verification | Result |
| :--- | :--- |
| `env-setup.sh` × 2 (idempotency + pre-restore + MCP handshake) | Exit `0` on both runs (`3.6 s` warm re-run) |
| `.NET` SDK / `pwsh` / `roscli` | `11.0.101`, `PowerShell 7.7.1`, `roscli 0.2.0-dev` (ReadyToRun, `108 MB` engine dir) |
| Linux `inotify` limits | `max_user_instances=1024`, `max_user_watches=524288` (up from `128` / `127,862`) |
| `CalcDb.Sql.Tests` (`--filter "FullyQualifiedName~W14"`) | `53/53` passed (`10 s`, `net11.0`) |
| `RoslynSkills.McpServer --mode slim` stdio handshake | `15` slim tools exposed |
| `roslyn_search("TryFindJoinIndex")` on `CalcDb.Sql.slnf` | Cold **`28.09 s`** (down from `47.26 s`) / **Warm `7.1 ms`** (`6 ms` server-side, `overlay 484 docs`, 2 matches) |
| `roslyn_diag_snapshot` on `DpccpJoinEnumerator.cs` (`require_workspace: true`) | **`1.49 s` — `clean` (0 errors, 1 proj, 1 file)** |
| `daemon.stop` + `daemon.list` | `stopped=True`, `active=0` |
| `RoslynSkills.Cli.Tests` (with `Directory.Build.props` `RollForward=LatestMajor`, `DOTNET_ROLL_FORWARD` unset) | **`165/165` passed** (`0` failed, up from `142/165`) |
| `RoslynSkills.Core.Tests` (`DOTNET_ROLL_FORWARD` unset) | `177/179` passed (`2` pre-existing `.NET 11`-only / VB fixture assertions) |
