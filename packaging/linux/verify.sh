#!/usr/bin/env bash
set -euo pipefail

work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
trap 'printf "Failed check at line %s: %s\n" "$LINENO" "$BASH_COMMAND" >&2
    test ! -f "$work/check.json" || cat "$work/check.json" >&2
    find "$work" -name crash.log -exec cat {} \; >&2' ERR

export XDG_CONFIG_HOME="$work/config"
export XDG_STATE_HOME="$work/state"
export XDG_CACHE_HOME="$work/cache"
export XDG_RUNTIME_DIR="$work/runtime"
install -d -m 700 "$XDG_RUNTIME_DIR"

desktop-file-validate /usr/share/applications/wtf-netwatch.desktop
test -s /usr/share/icons/hicolor/scalable/apps/wtf-netwatch.svg
wtf-netwatch --autostart
desktop-file-validate "$XDG_CONFIG_HOME/autostart/wtf-netwatch.desktop"
wtf-netwatch --remove
test ! -e "$XDG_CONFIG_HOME/autostart/wtf-netwatch.desktop"
timeout 50 wtf-netwatch --self-check "$work/check.json"
grep -Eq '"ok"[[:space:]]*:[[:space:]]*true' "$work/check.json"
xvfb-run -a -s '-screen 0 1280x900x24' \
    timeout 45 wtf-netwatch --shot "$work/screens" --shotwait 8 --shotsize 1200 800
test "$(find "$work/screens" -maxdepth 1 -name '*.png' -size +0c | wc -l)" -ge 5

# Terminate a separate desktop instance while monitoring is active. Its exit
# code and final journal event must show that it finished its normal cleanup.
XDG_STATE_HOME="$work/term-state" xvfb-run -a timeout -k 3 20 bash -ec '
    wtf-netwatch --show &
    pid=$!
    trap "kill -KILL $pid 2>/dev/null || true" EXIT
    log="$XDG_STATE_HOME/wtf-netwatch/logs"
    for ((attempt=0; attempt<100; attempt++)); do
        if grep -qs "Rust-ядро запущено" "$log"/netwatch-core-*.jsonl; then break; fi
        kill -0 "$pid"
        sleep .1
    done
    grep -qs "Rust-ядро запущено" "$log"/netwatch-core-*.jsonl
    kill -TERM "$pid"
    wait "$pid"
    trap - EXIT
    grep -qs "Наблюдение остановлено" "$log"/netwatch-core-*.jsonl
'

test -s "$XDG_CONFIG_HOME/wtf-netwatch/settings.ini"
test -d "$XDG_STATE_HOME/wtf-netwatch/logs"
echo 'Desktop launcher, autostart, diagnostics, GUI rendering and SIGTERM shutdown passed'
