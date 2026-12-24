#!/usr/bin/env bash
# Run bridge-live-host-tests against a fake dotnet: the hang arguments it passes and how it reports a hang.
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
mkdir -p "$repo_root/.local"
scratch="$(mktemp -d "$repo_root/.local/test-validate-hang.XXXXXX")"
completed=false
trap 'rm -rf "$scratch"; if [[ "$completed" != true ]]; then
  echo "validate-hang-timeout self-test did not complete" >&2; exit 1
fi' EXIT
export TMPDIR="$scratch"
export RIG_EXEC_HELD=fixture
pass=0

mkdir -p "$scratch/bin" "$scratch/assemblies" "$scratch/repo/scripts"
# A copy, so the locked-ref retry below cleans a scratch tree and not this checkout's build outputs.
cp "$repo_root/scripts/validate.sh" "$scratch/repo/scripts/"
touch "$scratch/assemblies/sts2.dll" "$scratch/assemblies/GodotSharp.dll"
export FAKE_ARGV="$scratch/argv" FAKE_CALLS="$scratch/calls" FAKE_OUTPUT="$scratch/output"
export FAKE_LANGUAGES="$scratch/languages"
cat > "$scratch/bin/dotnet" <<'EOS'
#!/usr/bin/env bash
printf '%s\n' "$@" > "$FAKE_ARGV"
echo call >> "$FAKE_CALLS"
echo "${DOTNET_CLI_UI_LANGUAGE:-unset}" >> "$FAKE_LANGUAGES"
# Like dotnet, report in the UI language: none of this wording is the English one the wrapper reads.
if [[ "${DOTNET_CLI_UI_LANGUAGE:-${LANG:-}}" == de* ]]; then
  echo "Die angegebene Inaktivitätszeit von 45 Sekunden ist abgelaufen."
  exit 1
fi
cat "$FAKE_OUTPUT"
exit "${FAKE_STATUS:-0}"
EOS
chmod +x "$scratch/bin/dotnet"
export PATH="$scratch/bin:$PATH"

running="Spirectl.BridgeMod.Tests.Sts2RuntimeSceneWatcherLifecycleTests.StaleSuspendCannotDismantleAResubscribedGeneration"
sequence="$scratch/TestResults/c4363519/Sequence_68b5a9c3.xml"
passed='Passed!  - Failed:     0, Passed:     5, Skipped:     0, Total:     5, Duration: 581 ms - Spirectl.BridgeMod.Tests.dll (net9.0)'

write_crash_tail() {
  cat <<EOS
$passed
Test Run Aborted.

The active Test Run was aborted because the host process exited unexpectedly. Please inspect the call stack above, if available, to get more information about where the exception originated from.
The test running when the crash occurred:
$running

This test may, or may not be the source of the crash.

Attachments:
  $sequence
EOS
}
{
  cat <<'EOS'
Starting test execution, please wait...
A total of 1 test files matched the specified pattern.
The active test run was aborted. Reason: Test host process crashed
Data collector 'Blame' message: The specified inactivity time of 45 seconds has elapsed. Collecting hang dumps from testhost and its child processes.

EOS
  write_crash_tail
} > "$scratch/hang"
{
  echo "The active test run was aborted. Reason: Test host process crashed"
  write_crash_tail
} > "$scratch/crash"

run_leg() {
  status=0
  : > "$FAKE_CALLS"
  result="$(bash "$scratch/repo/scripts/validate.sh" bridge-live-host-tests --assemblies-dir "$scratch/assemblies" "$@" 2> "$scratch/stderr")" || status=$?
}

check() {
  if ! "$@" > /dev/null; then
    printf 'check failed: %s\nstatus %s\n%s\n' "$*" "$status" "$result" >&2
    cat "$scratch/stderr" "$FAKE_ARGV" >&2
    exit 1
  fi
  pass=$((pass + 1))
}

# The blame-hang arguments dotnet received, on one line.
hang_argv() {
  awk '/^--blame-hang/ { printf "%s%s", sep, $0; sep = " "; value = !/[=:]/ && !/^--blame-hang$/; next }
       value { printf " %s", $0; value = 0 }' "$FAKE_ARGV"
}
check_hang_argv() {
  local want="$1"
  shift
  run_leg "$@"
  check test "$status" = 0
  check test "$(hang_argv)" = "$want"
}

printf '%s\n' "$passed" > "$FAKE_OUTPUT"
check_hang_argv '--blame-hang --blame-hang-timeout 5m --blame-hang-dump-type none'
check_hang_argv '--blame-hang --blame-hang-timeout 90s --blame-hang-dump-type none' --hang-timeout 90s
check_hang_argv '--blame-hang-timeout 45s --blame-hang --blame-hang-dump-type none' \
  --hang-timeout 90s -- --blame-hang-timeout 45s
check_hang_argv '--blame-hang-timeout=45s --blame-hang-dump-type mini --blame-hang' \
  -- --blame-hang-timeout=45s --blame-hang-dump-type mini --blame-hang

run_leg --hang-timeout
check test "$status" = 2

cp "$scratch/hang" "$FAKE_OUTPUT"
export FAKE_STATUS=1
run_leg --json
check test "$status" = 1
check jq -e --arg running "$running" --arg sequence "$sequence" \
  '.status == "failed" and .code == "test_hang_timeout" and .runningTests == [$running]
   and .sequenceFile == $sequence and .tests == {passed: 5, failed: 0, skipped: 0, total: 5}
   and (.message | contains($running) and contains($sequence))' <<< "$result"
run_leg
check test "$status" = 1
check grep -qF "still running: $running; sequence file: $sequence" "$scratch/stderr"

# Lock and permission text in a hung run must not rerun it or reclassify it: a rerun costs another timeout.
{
  cat "$scratch/hang"
  echo 'warning MSB3021: cannot copy bridge-mod/src/Example/obj/Debug/ref/Example.dll: Permission denied'
} > "$FAKE_OUTPUT"
run_leg --json
check jq -e '.code == "test_hang_timeout" and .retried == false' <<< "$result"
check test "$(wc -l < "$FAKE_CALLS")" = 1

# A non-English parent environment still gets output the wrapper can read, on the locked-ref retry too.
printf '%s\n' 'error MSB3021: cannot copy bridge-mod/src/Example/obj/Debug/ref/Example.dll: the file is in use' \
  > "$FAKE_OUTPUT"
: > "$FAKE_LANGUAGES"
DOTNET_CLI_UI_LANGUAGE=de-DE LANG=de_DE.UTF-8 run_leg --json
check test "$(tr '\n' ' ' < "$FAKE_LANGUAGES")" = 'en-US en-US '
cp "$scratch/hang" "$FAKE_OUTPUT"
DOTNET_CLI_UI_LANGUAGE=de-DE LANG=de_DE.UTF-8 run_leg --json
check jq -e --arg running "$running" --arg sequence "$sequence" \
  '.code == "test_hang_timeout" and .runningTests == [$running] and .sequenceFile == $sequence
   and .tests == {passed: 5, failed: 0, skipped: 0, total: 5}' <<< "$result"

cp "$scratch/crash" "$FAKE_OUTPUT"
run_leg --json
check jq -e '.code == "validation_failed" and (has("runningTests") | not) and .tests.passed == 5' <<< "$result"

completed=true
echo "validate-hang-timeout self-test: $pass checks passed, 0 failures"
