#!/usr/bin/env bash
# Deep performance suite: build Release and run bench/Jaunt.Benchmarks --deep <args>.
# usage: bench/deep/run.sh [dimensions] [options]   (no arguments = all dimensions)
set -euo pipefail
cd "$(dirname "$0")/../.."
dotnet build -c Release bench/Jaunt.Benchmarks -v q --nologo >/dev/null
DLL=bench/Jaunt.Benchmarks/bin/Release/net10.0/Jaunt.Benchmarks.dll
mkdir -p artifacts/deep
exec dotnet "$DLL" --deep "$@"
