#!/bin/bash
# Build and run every test project, and print one summary line per project (review, 2026-11: publish them all).
# Run it in the .NET 10 SDK image with Mono (the contract tool runs on Mono):
#   docker run --rm -v "$PWD":/src -w /src mcr.microsoft.com/dotnet/sdk:10.0 bash -c \
#     'apt-get update -qq && apt-get install -y -qq mono-devel liblmdb-dev libgomp1 >/dev/null && bash scripts/run-tests.sh'
# Results: tests-out/<project>.txt and tests-out/SUMMARY.txt. A failing project does not stop the others.
set -u
OUT=tests-out; rm -rf "$OUT"; mkdir -p "$OUT"
dotnet build src/ContractTool/ContractTool.fsproj -c Debug -v minimal > "$OUT/contract-tool-build.txt" 2>&1 \
  || { echo "contract tool build FAILED"; tail -30 "$OUT/contract-tool-build.txt"; exit 1; }
PROJECTS="Zulib.Tests Infrastructure.Tests Consensus.Tests Consensus.Features.Tests Blockchain.Tests Wallet.Tests AddressDB.Tests
Network.Tests Api.Tests Helper.Tests"
: > "$OUT/SUMMARY.txt"
for p in $PROJECTS; do
  f=$(ls src/$p/*.fsproj src/$p/*.csproj 2>/dev/null | head -1)
  [ -n "$f" ] || { echo "$p: no project file" >> "$OUT/SUMMARY.txt"; continue; }
  timeout 3600 dotnet test "$f" -c Debug --logger "console;verbosity=normal" > "$OUT/$p.txt" 2>&1
  rc=$?
  line=$(grep -E "^(Passed|Failed)!|Total tests|error (FS|CS|NU|MSB)|Test Run Aborted|No test is available" "$OUT/$p.txt" | head -3 | tr '\n' ' ')
  passed=$(grep -cE "^\s+Passed " "$OUT/$p.txt"); failed=$(grep -cE "^\s+Failed " "$OUT/$p.txt"); skipped=$(grep -cE "^\s+Skipped " "$OUT/$p.txt")
  line="passed $passed, failed $failed, skipped $skipped. $line"
  echo "$p: exit $rc $line" >> "$OUT/SUMMARY.txt"
done
cat "$OUT/SUMMARY.txt"
