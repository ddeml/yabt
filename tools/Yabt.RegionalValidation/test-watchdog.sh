#!/bin/sh
# Offline process tests. The production guard has no test mode or overrides.
# Run this file only in an isolated Linux test container with disposable /tmp.
set -eu
guard="$(dirname "$0")/regional-watchdog.sh"
temp=$(mktemp -d /tmp/watchdog.XXXXXXXX)
export PATH="$temp:$PATH" RESULT="$temp/launched" NONCE=11111111-2222-4333-8444-555555555555
cat >"$temp/dotnet" <<'STUB'
#!/bin/sh
set -eu
case "$2" in
    status)
        if [ "$MODE" = blocked ]; then sleep 60; exit 1; fi
        if [ "$MODE" = corrupt ]; then echo 'private error text' >&2; exit 1; fi
        phase=armed
        [ "$MODE" != reused ] || phase=running
        stop=$(date -u -d "@$(($(date -u +%s) + WINDOW))" +%Y-%m-%dT%H:%M:%S.1234567+00:00)
        printf '{"Phase":"%s","Attempt":1,"Stage":"%s","StopUtc":"%s","Nonce":"%s","ReservedEuro":0.1}\n' "$phase" "$STAGE" "$stop" "$NONCE"
        ;;
    run)
        [ "$#" = 9 ] && [ "$3" = plan ] && [ "$7" = "$NONCE" ] && [ "$9" = out ] || exit 126
        echo 1 >>"$RESULT"
        echo 'private error text' >&2
        if [ "$MODE" = hang ]; then trap '' TERM; sleep 60; fi
        if [ "$MODE" = fail ]; then exit 23; fi
        ;;
    *) exit 126 ;;
esac
STUB
chmod +x "$temp/dotnet"

check() {
    export MODE="$1" STAGE="$2" WINDOW="$3"
    : >"$RESULT"
    status=0
    sh "$guard" plan ledger key "$4" "${7-$NONCE}" sas out >"$temp/log" 2>&1 || status=$?
    [ "$status" = "$5" ] || { echo "unexpected exit $status for $MODE"; exit 1; }
    [ "$(wc -l <"$RESULT")" = "$6" ] || { echo "dispatch count mismatch for $MODE"; exit 1; }
    if grep -q 'private error text' "$temp/log"; then exit 1; fi
}

check ok sample 30 1 0 1
check ok full 3600 1 0 1
check fail sample 30 1 23 1
check reused sample 30 1 125 0
check corrupt sample 30 1 125 0
check ok sample 30 2 125 0
check ok sample 30 1 125 0 11111111-2222-4333-8444-555555555556
check ok sample -1 1 125 0
check ok sample 4 1 125 0
check ok sample 1900 1 125 0
check ok full 180000 1 125 0
start=$(date -u +%s)
check hang sample 8 1 137 1
[ "$(($(date -u +%s) - start))" -lt 8 ]
start=$(date -u +%s)
check blocked sample 60 1 125 0
[ "$(($(date -u +%s) - start))" -lt 15 ]
echo '13 watchdog cases passed, including stale nonce, stalled worker and blocked status.'
