#!/usr/bin/env bash
# Installs the Fuse tool packages in <feed> into a tool path and checks the installed command end to end, the way a
# harness runs it: the version, whether the command is the native client, an introduced error in a fresh repository,
# the pre-shell and post-edit hooks, the MCP server, and that every call reached one engine of the same build.
#
# Usage: .github/scripts/check-installed-tool.sh <feed> <version> <native|managed>
# Runs in bash on Linux, macOS and Windows (Git Bash). Needs the .NET SDK and git.
set -euo pipefail

feed=$(cd "${1:?feed}" && pwd)
version=${2:?version}
expect=${3:?native or managed}
work=$(mktemp -d)
tools="$work/tools"

dotnet tool install --tool-path "$tools" Fuse --version "$version" --add-source "$feed"
fuse="$tools/fuse"
[ -e "$fuse.exe" ] && fuse="$fuse.exe"
if [ ! -e "$fuse" ]; then
    echo "check: dotnet tool install created no fuse command in $tools:"; ls -la "$tools"; exit 1
fi

reported=$("$fuse" --version)
if [ "$reported" != "$version" ]; then echo "check: fuse --version printed '$reported', expected '$version'"; exit 1; fi

# The native client is megabytes; an apphost shim or the managed entry point is a few hundred kilobytes at most.
target=$fuse
if [ -L "$fuse" ]; then target="$tools/$(readlink "$fuse")"; fi
size=$(wc -c < "$target" | tr -d ' ')
if [ "$expect" = native ] && [ "$size" -lt 5000000 ]; then echo "check: $target is $size bytes; expected the native client"; exit 1; fi
if [ "$expect" = managed ] && [ "$size" -ge 5000000 ]; then echo "check: $target is $size bytes; expected no native client"; exit 1; fi
echo "check: the fuse command is $target ($size bytes, $expect)"

repo="$work/repo"
mkdir -p "$repo" && cd "$repo"
git init -q
git config user.email "ci@fuse.invalid"
git config user.name "Fuse CI"
dotnet new classlib -n Lib -o Lib >/dev/null
printf 'bin/\nobj/\n' > .gitignore
git add -A && git commit -qm init
dotnet restore Lib >/dev/null
echo 'namespace Lib; public class Broken { public int M() => missing; }' > Lib/Broken.cs

for attempt in 1 2; do
    set +e
    output=$("$fuse" check 2>&1)
    code=$?
    set -e
    echo "$output"
    if [ "$code" != "1" ]; then echo "check: fuse check exited $code, expected 1 (error introduced)"; exit 1; fi
done

# Git Bash, the shell Claude Code runs hooks in on Windows, finds the command by name on the PATH.
rewritten=$(echo '{"tool_input":{"command":"dotnet test"}}' | PATH="$tools:$PATH" fuse hook claude pre-shell)
case "$rewritten" in *'"command":"fuse test --from-rewrite"'*) ;; *) echo "check: pre-shell answered '$rewritten'"; exit 1 ;; esac

file=$(cd Lib && pwd)/Broken.cs
if command -v cygpath >/dev/null 2>&1; then file=$(cygpath -m "$file"); fi
set +e
report=$(printf '{"tool_input":{"file_path":"%s"},"cwd":"%s"}' "$file" "$(dirname "$file")" | "$fuse" hook claude post-edit 2>&1 >/dev/null)
code=$?
set -e
if [ "$code" != "2" ] || [[ "$report" != *CS0103* ]]; then echo "check: post-edit exited $code with '$report'"; exit 1; fi

# An MCP host keeps standard input open for the session; the server stops at its end without answering what is pending.
tools_list=$( { printf '%s\n' \
    '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"ci","version":"1"}}}' \
    '{"jsonrpc":"2.0","method":"notifications/initialized"}' \
    '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'; sleep 5; } | "$fuse" mcp)
for expected_tool in fuse_check fuse_inspect fuse_refactor_preview fuse_status fuse_judge fuse_plan fuse_test fuse_build fuse_refactor_apply fuse_session fuse_gate fuse_swarm; do
    case "$tools_list" in *"$expected_tool"*) ;; *) echo "check: the MCP server did not list '$expected_tool': '$tools_list'"; exit 1 ;; esac
done

# Smoke-test a frontend-only repository: fuse init, embedded worker extraction, and fuse status/outline/check.
if command -v node >/dev/null 2>&1; then
    fe_repo="$work/frontend-repo"
    mkdir -p "$fe_repo/src"
    (
        cd "$fe_repo"
        git init -q
        git config user.email "ci@fuse.invalid"
        git config user.name "Fuse CI"
        printf '{"name":"fe-smoke","private":true}\n' > package.json
        printf '{"compilerOptions":{"strict":true,"noEmit":true}}\n' > tsconfig.json
        printf 'export function add(a: number, b: number): number { return a + b; }\n' > src/math.ts
        mkdir -p .claude node_modules
        printf 'node_modules/\n' > .gitignore
        git add -A && git commit -qm init
        "$fuse" init >/dev/null
        status_out=$("$fuse" status)
        echo "$status_out"
        outline_out=$("$fuse" outline src/math.ts)
        echo "$outline_out"
        case "$outline_out" in *add*) ;; *) echo "check: frontend fuse outline did not report 'add': $outline_out"; exit 1 ;; esac
        # Trigger an edit and check (engine extracts embedded .mjs workers on startup or frontend request).
        printf 'export function add(a: number, b: number): number { return a + b + 1; }\n' > src/math.ts
        set +e
        fe_out=$("$fuse" check 2>&1)
        fe_code=$?
        set -e
        echo "$fe_out"
        if [ "$fe_code" != "0" ] && [ "$fe_code" != "1" ] && [ "$fe_code" != "2" ]; then
            echo "check: frontend fuse check exited unexpectedly with $fe_code"
            exit 1
        fi
        "$fuse" stop >/dev/null || true
    )
    worker_found=0
    for w in "${LOCALAPPDATA:-/nonexistent}"/fuse/workers/*/frontend-worker.mjs \
        "$HOME"/.local/share/fuse/workers/*/frontend-worker.mjs \
        "$HOME/Library/Application Support"/fuse/workers/*/frontend-worker.mjs; do
        if [ -f "$w" ]; then worker_found=1; break; fi
    done
    if [ "$worker_found" != "1" ]; then
        echo "check: embedded frontend-worker.mjs was not extracted to Fuse local state"
        exit 1
    fi
fi

# One engine served every call: an engine that saw a request of another build id would have restarted.
repo_path=$(pwd -P)
if command -v cygpath >/dev/null 2>&1; then repo_path=$(cygpath -w -l "$repo_path"); fi
log=$(for file in "${LOCALAPPDATA:-/nonexistent}"/fuse/repos/*/engine.log "$HOME"/.local/share/fuse/repos/*/engine.log \
    "$HOME/Library/Application Support"/fuse/repos/*/engine.log; do
    if [ -f "$file" ] && grep -qF "started for $repo_path (pid" "$file"; then cat "$file"; fi
done)
starts=$(echo "$log" | grep -cF "started for $repo_path (pid" || true)
if [ "$starts" != "1" ] || echo "$log" | grep -qF "differs; exiting"; then
    echo "check: the engine for $repo_path started $starts time(s), expected once for this build:"
    echo "$log"
    exit 1
fi

echo "check: the installed fuse $version passed"
