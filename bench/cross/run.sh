#!/usr/bin/env bash
# Cross-engine benchmark: Jaunt vs Jint (.NET) vs moejs (Go) on bench/cross/workloads.
# usage: bench/cross/run.sh [extra runner args, e.g. --filter apps/ --samples 3]
set -euo pipefail
cd "$(dirname "$0")/../.."
OUT=artifacts/cross; mkdir -p $OUT
node bench/cross/tools/node-expected.mjs bench/cross/workloads bench/cross/expected.json >/dev/null
dotnet build -c Release bench/Jaunt.Benchmarks -v q --nologo | tail -1
EXE=""
case "$(uname -s)" in MINGW*|MSYS*|CYGWIN*) EXE=".exe";; esac
(cd bench/cross/moejs-runner && go build -o ../../../$OUT/moejs-runner$EXE .)
# Engines run one after another so they never compete for CPU.
dotnet bench/Jaunt.Benchmarks/bin/Release/net10.0/Jaunt.Benchmarks.dll --cross bench/cross/workloads bench/cross/expected.json --json $OUT/dotnet.jsonl "$@"
GO_ARGS=(); while [ $# -gt 0 ]; do case "$1" in --filter) GO_ARGS+=(-filter "$2"); shift 2;; --samples) GO_ARGS+=(-samples "$2"); shift 2;; --target-ms) GO_ARGS+=(-target-ms "$2"); shift 2;; --warm-ms) GO_ARGS+=(-warm-ms "$2"); shift 2;; *) shift;; esac; done
$OUT/moejs-runner$EXE -dir bench/cross/workloads -expected bench/cross/expected.json -json $OUT/moejs.jsonl ${GO_ARGS[@]+"${GO_ARGS[@]}"}
PYTHON="${PYTHON:-}"
if [ -z "$PYTHON" ]; then
  for candidate in python3 python; do
    if command -v "$candidate" >/dev/null 2>&1 && "$candidate" -c "import sys" >/dev/null 2>&1; then
      PYTHON="$candidate"; break
    fi
  done
fi
if [ -z "$PYTHON" ]; then echo "python3/python not found" >&2; exit 2; fi
"$PYTHON" bench/cross/report.py $OUT/summary.json $OUT/dotnet.jsonl $OUT/moejs.jsonl
