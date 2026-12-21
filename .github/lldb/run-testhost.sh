#!/bin/sh
set -eu

if [ -n "${RWD_LOG_PREFIX:-}" ]; then
    exec > "$RWD_LOG_PREFIX.$$.log" 2>&1
fi

script_dir=$(CDPATH= cd "$(dirname "$0")" && pwd)
RWD_COMMAND=$(python3 -c 'import json, sys; print(json.dumps(sys.argv[1:]))' "$(command -v dotnet)" "$@")
export RWD_COMMAND

exec "${RWD_LLDB:-lldb}" -x -b -o "command script import '$script_dir/run_with_dumps.py'"
