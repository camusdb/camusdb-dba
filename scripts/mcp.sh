#!/bin/sh
#
# Starts the camusdb-dba MCP server over stdio for Claude Code (.mcp.json) or Codex.
#
# It runs the published binary in .local/bin when it exists, and builds it once when it does not.
# It never uses `dotnet run`: build output on stdout would corrupt the MCP protocol stream.
#
# CAMUS_DBA_CONFIG selects the configuration file (default: camusdb-dba.json in the repository).
set -eu

root="$(cd "$(dirname "$0")/.." && pwd)"
bin="$root/.local/bin/camusdb-dba"

if [ ! -x "$bin" ]; then
  dotnet publish "$root/src/CamusDB.Dba" -c Release -o "$root/.local/bin" >&2
fi

export CAMUS_DBA_CONFIG="${CAMUS_DBA_CONFIG:-$root/camusdb-dba.json}"
exec "$bin" mcp "$@"
