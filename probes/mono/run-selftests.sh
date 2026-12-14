#!/bin/sh
# T-U04 probe: run the engine self-tests and the image cycles of build\test-engine.ps1 under Mono, on plain files only.
#   run-selftests.sh "<exe> or <CliLauncher.exe> <exe>" <work dir>
# <exe> is an engine build that Mono can start (see FINDINGS.md: the unchanged test exe cannot). No disks are touched:
# every source and target is a regular file inside <work dir>. Prints one line per command: rc, command, last output line.
EXE="$1"; D="$2"
[ -n "$EXE" ] && [ -n "$D" ] || { echo "usage: $0 <exe> <work dir>"; exit 2; }
mkdir -p "$D"; rm -rf "$D"/*
export DDUP_TEST_LOGDIR="$D/diag"
export DISKDUPLICATOR_NO_STATS=1
export PW='s3cret pass'

# 67 MiB + 1536 bytes like test-engine.ps1: random, zeros, compressible text, random
SRC="$D/src.img"
head -c 12582912 /dev/urandom > "$SRC"
head -c 31457280 /dev/zero >> "$SRC"
i=0; while [ $i -lt 20 ]; do yes 'The quick brown fox jumps over the lazy dog.' | head -c 1048576 >> "$SRC"; i=$((i+1)); done
head -c 5244416 /dev/urandom >> "$SRC"
H=$(sha256sum "$SRC" | cut -d' ' -f1)

run() {     # run <name> <args...>
    name="$1"; shift
    start=$(date +%s.%N)
    mono $EXE "$@" > "$D/$name.out" 2>&1
    rc=$?
    t=$(echo "$(date +%s.%N) - $start" | bc 2>/dev/null || echo "?")
    last=$(grep -v '^\s*$' "$D/$name.out" | tail -n 1 | cut -c1-150)
    log=""
    [ -f "$D/$name.log" ] && log=$(grep -E 'selftest (OK|FAILED)|FAILED' "$D/$name.log" | head -n 1 | cut -c1-150)
    printf '%s\t%s\t%ss\t%s\t%s\n' "$rc" "$name" "$t" "$last" "$log"
}
same() { [ "$(sha256sum "$1" | cut -d' ' -f1)" = "$H" ] && echo "      $2: data identical" || echo "      $2: DATA DIFFERS"; }

echo "rc	command	time	last output line	log verdict"
run kdf            kdf-selftest --log "$D/kdf.log"
run pipeline       pipeline-selftest "$D" --log "$D/pipeline.log"
run health         health-selftest --log "$D/health.log"
DD_REPORTS_DIR="$D/reports" run report report-selftest --log "$D/report.log"
run identity       identity-selftest --log "$D/identity.log"
run protect        protect-selftest --log "$D/protect.log"
DDUP_TEST_TRANSIENT_READ=0 DDUP_TEST_TRANSIENT_READ_TIMES=1000000 DDUP_TEST_RETRY_MS=30000 run retry retry-selftest "$SRC" --log "$D/retry.log"
DDUP_TEST_SNAPFILE="$D/snapshots.txt" run snapreg snapreg-selftest --log "$D/snapreg.log"
mkdir -p "$D/t20e"
run diaglog        diaglog-selftest "$D/t20e" --log "$D/diaglog.log"
run io1            io-selftest --log "$D/io1.log"
DDUP_TEST_TRANSIENT_READ=0 DDUP_TEST_TRANSIENT_READ_TIMES=2 DDUP_TEST_TRANSIENT_MS=8000 DDUP_TEST_RETRY_MS=1 DDUP_TEST_FAIL_READ=0 DDUP_TEST_FAIL_READ_CODE=23 DDUP_TEST_FAIL_READ_MS=100 DDUP_TEST_FAIL_FLUSH=1784 run io2 io-selftest "$SRC" --log "$D/io2.log"
run rescue         rescue-selftest "$D" --log "$D/rescue.log"
run vss            vss-selftest "$D" --log "$D/vss.log"
run backuprescue   backuprescue-selftest "$D" --log "$D/backuprescue.log"
run stats          stats-selftest --log "$D/stats.log"
run part           part-selftest --log "$D/part.log"
run plan           plan-selftest --log "$D/plan.log"
run estimate       estimate "$SRC" --lang en --log "$D/estimate.log"
run where          where "$SRC" --log "$D/where.log"
run reporturl      report-url --log "$D/reporturl.log"
run backup-enc     backup "$SRC" "$D/a.ddup" --password-env PW --log "$D/backup-enc.log"
run verify-enc     verify "$D/a.ddup" --password-env PW --log "$D/verify-enc.log"
run verify-wrong   verify "$D/a.ddup" --password wrong --log "$D/verify-wrong.log"
run restore-enc    restore "$D/a.ddup" "$D/a.out" --password-env PW --log "$D/restore-enc.log"
[ -f "$D/a.out" ] && same "$D/a.out" "restore-enc"
run backup-plain   backup "$SRC" "$D/b.ddup" --no-compress --log "$D/backup-plain.log"
run restore-plain  restore "$D/b.ddup" "$D/b.out" --log "$D/restore-plain.log"
[ -f "$D/b.out" ] && same "$D/b.out" "restore-plain"
run backup-comp    backup "$SRC" "$D/c.ddup" --log "$D/backup-comp.log"
run verify-comp    verify "$D/c.ddup" --log "$D/verify-comp.log"
run clone          clone "$SRC" "$D/c.out" --lang en --log "$D/clone.log"
[ -f "$D/c.out" ] && same "$D/c.out" "clone"
run list           list --log "$D/list.log"
run health-cmd     health --log "$D/health-cmd.log"
