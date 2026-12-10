#!/bin/sh
#
# Starts the camusdb-dba MCP server over stdio for Claude Code (.mcp.json) or Codex.
#
# It runs the published binary in .local/bin when it exists, and builds it once when it does not.
# It never uses `dotnet run`: build output on stdout would corrupt the MCP protocol stream.
#
# CAMUS_DBA_CONFIG selects the configuration file (default: camusdb-dba.json in the repository).
# The file must exist: the server does not fall back to an unauthenticated local cluster when a
# named file is missing. In a headless run, the run file in CAMUS_DBA_RUN_FILE names the file the
# collector read, and that file comes first.
set -eu

root="$(cd "$(dirname "$0")/.." && pwd)"
bin="$root/.local/bin/camusdb-dba"

if [ ! -x "$bin" ]; then
  dotnet publish "$root/src/CamusDB.Dba" -c Release -o "$root/.local/bin" >&2
fi

export CAMUS_DBA_CONFIG="${CAMUS_DBA_CONFIG:-$root/camusdb-dba.json}"
exec "$bin" mcp "$@"
