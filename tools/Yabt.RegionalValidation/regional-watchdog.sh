#!/bin/sh
# One Linux process group, one armed attempt. This layer remains live if
# .NET stalls. The platform must independently stop and remove the job.
set -eu
umask 077
export LC_ALL=C
export DOTNET_EnableDiagnostics=0 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

refuse() {
    echo 'Regional watchdog refused dispatch. Reconcile the armed attempt.' >&2
    exit 125
}

[ "$#" -eq 7 ] || refuse
case "$4" in 1|2|3|4) ;; *) refuse ;; esac
case "$5" in ''|*[!0-9a-f-]*) refuse ;; esac
worker="$(dirname "$0")/Yabt.RegionalValidation.dll"

# Only the worker reads credentials and authenticates the local ledger.
# A blocked ledger must never leave the status command running indefinitely.
status=$(timeout --signal=KILL 10s dotnet "$worker" status "$1" "$2" "$3" 2>/dev/null) || refuse
case "$status" in
    *'"Phase":"armed",'*) ;;
    *) refuse ;;
esac
case "$status" in
    *"\"Nonce\":\"$5\""*) ;;
    *) refuse ;;
esac
case "$status" in
    *"\"Attempt\":$4,\"Stage\":\"sample\","*) maximum=1800 ;;
    *"\"Attempt\":$4,\"Stage\":\"full\","*) maximum=172800 ;;
    *) refuse ;;
esac

# Read the fixed, authenticated UTC/offset field emitted by ledger.Status.
# Fail closed on unexpected formatting. No shell evaluation of status data.
stamp=$(printf '%s\n' "$status" | sed -nE 's/^.*"StopUtc":"([0-9T:Z.+-]+)".*$/\1/p')
case "$stamp" in ????-??-??T??:??:??*) ;; *) refuse ;; esac
stop=$(date -u -d "$stamp" +%s 2>/dev/null) || refuse
now=$(date -u +%s) || refuse
remaining=$((stop - now))
[ "$remaining" -le "$maximum" ] && [ "$remaining" -gt 5 ] || refuse

# Leave a margin for fractional seconds and dispatch overhead. Never use
# --foreground, which would let descendants escape the timed process group.
# Only the redacted success counters written on stdout may reach the caller.
exec timeout --signal=KILL "$((remaining - 5))s" dotnet "$worker" run "$@" 2>/dev/null
