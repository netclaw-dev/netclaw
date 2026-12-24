#!/usr/bin/env bash
set -euo pipefail

# Runs the focused Stryker gates that scripts/mutation-gates.json lists.
# TOOLING.md ("Focused Mutation Tests") describes the manifest fields and the targets.

usage() {
  cat <<'USAGE'
Usage: scripts/run-mutation-gates.sh [options] GATE...
       scripts/run-mutation-gates.sh [options] --group NAME
       scripts/run-mutation-gates.sh --list
       scripts/run-mutation-gates.sh --dry-run [GATE... | --group NAME]

  --group NAME   Run each gate of one CI group. Every gate runs, also after a failure.
  --list         Print each gate with its CI group and its expected result.
  --dry-run      Print the Stryker command, the spans, and the rules. Do not run Stryker.
  --verify-only  Check the reports of an earlier run. Do not run Stryker.
  --output DIR   Write the reports below DIR. The default is artifacts/stryker.
USAGE
}

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
output_root="$repo_root/artifacts/stryker"
mode=run
group=""
gates=()
while (( $# > 0 )); do
  case "$1" in
    --group) group="${2:?--group needs a name.}"; shift ;;
    --output) output_root="${2:?--output needs a directory.}"; shift ;;
    --list | --dry-run | --verify-only) mode="${1#--}" ;;
    -h | --help) usage; exit 0 ;;
    -*) echo "Unknown option: $1" >&2; usage >&2; exit 2 ;;
    *) gates+=("$1") ;;
  esac
  shift
done
[[ "$output_root" == /* ]] || output_root="$repo_root/$output_root"
if [[ -n "$group" ]] && (( ${#gates[@]} > 0 )); then
  echo "Give gates or --group, not both." >&2
  exit 2
fi

# plan select [GROUP]    checks the full manifest, and prints the gate ids (of one group)
# plan list              prints the gates and their expected results
# plan resolve GATE      prints the resolved gate as JSON: commands, spans, and rules
# plan describe GATE     prints the resolved gate as text
# Every error exits before Stryker starts.
plan() {
  python3 - "$repo_root" "$output_root" "$@" <<'PY'
import hashlib, json, shlex, sys
from pathlib import Path

root, output_root, action, *names = sys.argv[1:]
where = "manifest"

def need(condition, message):
    if not condition:
        sys.exit(f"mutation-gates.json: {where}: {message}")

def keys(entry, required, optional=""):
    need(isinstance(entry, dict), "an entry is not an object.")
    missing = set(required.split()) - set(entry)
    unknown = set(entry) - set(required.split()) - set(optional.split())
    need(not missing and not unknown, f"missing fields {sorted(missing)}, unknown fields {sorted(unknown)}.")

def count(value):
    return type(value) is int and value > 0

def check_target(target, run):
    keys(target, "file", "name pattern mutate after until from to before toEnd wholeFile text pick once contains "
                         "mutants match onlyMutator ignored named why")
    need(sum(form in target for form in ("text", "from", "wholeFile")) == 1, "a target needs one of text, from, wholeFile.")
    need(sum(end in target for end in ("to", "before", "toEnd")) == ("from" in target), "from needs one of to, before, toEnd.")
    need("until" not in target or "after" in target, "until needs after.")
    need("pick" not in target or "text" in target, "pick needs text.")
    need(all(isinstance(target[f], str) and target[f] for f in ("file", "after", "until", "from", "to", "before", "text", "pick")
             if f in target), "a selector is not text.")
    need(all(target.get(f, True) is True for f in ("toEnd", "wholeFile")) and target.get("mutate", False) is False,
         "toEnd and wholeFile accept only true, and mutate accepts only false.")
    need(all(isinstance(target.get(f, []), list) and all(isinstance(v, str) and v for v in target.get(f, []))
             and target.get(f) != [] for f in ("once", "contains")), "once and contains need a list of texts.")
    counted = "mutants" in target
    need(not counted or count(target["mutants"]), "mutants is not a positive number.")
    need(counted or not {"named", "ignored", "onlyMutator", "mutate"} & set(target), "a checked target needs mutants.")
    need(not counted and not run.get("insideTargets")
         or target.get("match", run.get("match")) in ("lines", "lines-before-end", "first-line", "span", "exact"),
         "match is missing or unknown.")
    for name in target.get("named", []):
        keys(name, "", "count mutator replacement replacementNoSpaces replacementContains exactSpan")
        need(set(name) - {"count"} and count(name.get("count", 1)), "a named mutant has no identity or no valid count.")
    if "ignored" in target:
        keys(target["ignored"], "count mutator reason")
        need(count(target["ignored"]["count"]), "the ignored count is not a positive number.")

def check_run(run):
    keys(run, "output project tests config total", "env args freshOutput verifySource consoleLog skip detected match "
                                                   "insideTargets targetsOf targets")
    need(set(run.get("skip", [])) <= {"Ignored", "CompileError"}, "skip accepts Ignored and CompileError.")
    need("Killed" in run.get("detected", ["Killed"]) and set(run.get("detected", [])) <= {"Killed", "Timeout"},
         "detected needs Killed and accepts Timeout.")
    need(run.get("targets"), "a run has no targets.")
    for target in run["targets"]:
        check_target(target, run)
    total = run["total"]
    if isinstance(total, dict):
        keys(total, "atLeast", "outsideTargets")
        need(count(total["atLeast"]) and total.get("outsideTargets", "unchecked") == "unchecked", "total is not valid.")
    else:
        need(count(total) or total == "targets-only", "total is not valid.")
    if total == "targets-only" or isinstance(total, dict) and "outsideTargets" in total:
        need(all("mutants" in target for target in run["targets"]), "each target needs mutants, because the total is open.")

def expected_sum(targets):
    mutated = [target for target in targets if target.get("mutate", True)]
    return sum(t["mutants"] for t in mutated) if all("mutants" in t and "onlyMutator" not in t for t in mutated) else None

try:
    manifest = json.loads((Path(root) / "scripts/mutation-gates.json").read_text(encoding="utf-8"))
except ValueError as error:
    need(False, f"the file is not valid JSON: {error}")
keys(manifest, "gates")
gates, outputs = {}, set()
for gate in manifest["gates"]:
    keys(gate, "id group why runs")
    where = gate["id"]
    need(where not in gates, "the gate id is not unique.")
    need(gate["group"] is None or isinstance(gate["group"], str) and gate["group"], "group is not a name or null.")
    need(gate["runs"], "the gate has no runs.")
    gates[where] = gate
    for run in gate["runs"]:
        check_run(run)
        need(run["output"] not in outputs, "the output is not unique.")
        outputs.add(run["output"])
for where, gate in gates.items():
    for run in gate["runs"]:
        imported = []
        for other in run.pop("targetsOf", []):
            need(other in gates, f"targetsOf names an unknown gate: {other}")
            imported += [t for r in gates[other]["runs"] for t in r["targets"]]
        run["targets"] = imported + run["targets"]
        total = expected_sum(run["targets"])
        need(total is None or not count(run["total"]) or total == run["total"], f"the target counts add up to {total}, not {run['total']}.")

def find(text, value, start, end, unique):
    at = text.find(value, start, end)
    need(at >= 0, f"a marker is missing: {value!r}")
    need(not unique or text.find(value, at + 1, end) < 0, f"a marker is duplicated: {value!r}")
    return at

def resolve_target(project, target, run):
    source = Path(root) / "src" / project / target["file"]
    need(source.is_file(), f"the source file is missing: {source}")
    raw = source.read_bytes()
    text = raw.decode("utf-8")
    # "after" and "until" occur once in the file. Without "after", each marker occurs once in the file.
    # With both, it occurs once between them. With "after" only, the first marker after it counts.
    # Each "once" text must occur one time in the file, also outside the span and the search limits.
    for value in target.get("once", []):
        find(text, value, 0, len(text), True)
    low, high, unique = 0, len(text), True
    if "after" in target:
        low = find(text, target["after"], 0, high, True)
        unique = "until" in target
        if unique:
            high = find(text, target["until"], 0, high, True)
            need(high > low, "the until marker comes before the after marker.")
    first = target.get("text", target.get("from"))
    if "wholeFile" in target:
        start, end = 0, len(text)
    else:
        start = find(text, first, low, high, unique)
        end = start + len(first)
        if "to" in target:
            end = find(text, target["to"], low if unique else start, high, unique) + len(target["to"])
        elif "before" in target:
            end = find(text, target["before"], low if unique else start, high, unique)
        elif "toEnd" in target:
            end = high
        if "pick" in target:
            start = find(text, target["pick"], start, end, True)
            end = start + len(target["pick"])
    need(end > start, "the end marker comes before the start marker.")
    for content in target.get("contains", []):
        find(text, content, start, end, True)

    # Roslyn and Stryker count UTF-16 units. Lines and columns start at 1.
    def units(value):
        return len(value.encode("utf-16-le")) // 2

    def point(offset):
        return [text.count("\n", 0, offset) + 1, units(text[text.rfind("\n", 0, offset) + 1:offset]) + 1]

    offsets = None if "wholeFile" in target else f"{units(text[:start])}..{units(text[:end])}"
    kept = {k: target[k] for k in ("name", "mutants", "onlyMutator", "ignored", "named") if k in target}
    return kept | {"source": str(source), "sha256": hashlib.sha256(raw).hexdigest(), "mutate": target.get("mutate", True),
                   "match": target.get("match", run.get("match")), "start": point(start), "end": point(end),
                   "pattern": target.get("pattern", target["file"]) + (f"{{{offsets}}}" if offsets else "")}

def resolve_run(gate, run):
    targets = [resolve_target(run["project"], target, run) for target in run["targets"]]
    output = f"{output_root}/{run['output']}"
    command = ["env", *(f"{k}={v}" for k, v in run["env"].items())] if "env" in run else []
    command += ["dotnet", "stryker", "--config-file", run["config"], "--project", f"{run['project']}.csproj"]
    for target in targets:
        command += ["--mutate", target["pattern"]] if target["mutate"] else []
    command += [*run.get("args", []), "--output", output, "--skip-version-check"]
    tests = Path(root) / "src" / run["tests"]
    need((tests / run["config"]).is_file(), f"the Stryker config is missing: {tests / run['config']}")
    kept = {k: run.get(k, False) for k in ("freshOutput", "verifySource", "consoleLog", "insideTargets")}
    return kept | {"gate": gate["id"], "run": run["output"], "output": output, "tests": str(tests), "command": command,
                   "skip": run.get("skip", []), "detected": run.get("detected", ["Killed"]), "total": run["total"], "targets": targets}

if action == "select":
    chosen = [gate["id"] for gate in gates.values() if not names or gate["group"] == names[0]]
    if not chosen:
        sys.exit(f"Unknown CI group: {names[0]}")
    print("\n".join(chosen))
elif action == "list":
    for gate in gates.values():
        totals = ", ".join(r["total"] if r["total"] == "targets-only" else json.dumps(r["total"]) for r in gate["runs"])
        print(f"{gate['id']:<30} {gate['group'] or '(local only)':<28} runs={len(gate['runs'])} expected={totals}")
else:
    where = names[0]
    if where not in gates:
        sys.exit(f"Unknown mutation gate: {where}. Use --list to see the gates.")
    runs = [resolve_run(gates[where], run) for run in gates[where]["runs"]]
    if action == "resolve":
        print(json.dumps({"runs": runs}))
    else:
        for run in runs:
            print(f"gate: {run['gate']}\n  directory: {run['tests']}\n  command: {shlex.join(run['command'])}")
            for target in run["targets"]:
                shown = {k: v for k, v in target.items() if k not in ("sha256", "pattern", "mutate")}
                print(f"  {'span' if target['mutate'] else 'check'}: {json.dumps(shown, ensure_ascii=False)}")
            print("  rule: " + json.dumps({k: run[k] for k in ("total", "detected", "skip", "insideTargets", "verifySource", "freshOutput")}))
PY
}

# Checks the report of one resolved run, and writes reports/gate-receipt.json next to it.
verify() {
  python3 - "$1" "$2" <<'PY'
import hashlib, json, sys
from pathlib import Path

run = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))["runs"][int(sys.argv[2])]
report_path = Path(run["output"]) / "reports/mutation-report.json"
if not report_path.is_file():
    sys.exit(f"{run['run']}: the mutation report is missing: {report_path}")
files = json.loads(report_path.read_text(encoding="utf-8"))["files"]
mutants = [(path, mutant) for path, data in files.items() for mutant in data["mutants"]]
failures = []

def point(value):
    return [value["line"], value["column"]]

def inside(target, path, mutant):
    first, last = point(mutant["location"]["start"]), point(mutant["location"]["end"])
    return path == target["source"] and {
        "lines": target["start"][0] <= first[0] <= target["end"][0],
        "lines-before-end": target["start"][0] <= first[0] < target["end"][0],
        "first-line": first[0] == target["start"][0],
        "span": target["start"] <= first and last <= target["end"],
        "exact": [first, last] == [target["start"], target["end"]],
    }[target["match"]]

def is_named(name, target, mutant):
    text = mutant.get("replacement") or ""
    return (name.get("mutator", mutant["mutatorName"]) == mutant["mutatorName"]
            and name.get("replacement", text) == text
            and name.get("replacementNoSpaces", "".join(text.split())) == "".join(text.split())
            and name.get("replacementContains", "") in text
            and (not name.get("exactSpan") or inside(target | {"match": "exact"}, target["source"], mutant)))

def show(found):
    return "".join(f"\n    {m['status']} line {m['location']['start']['line']}: {m['mutatorName']} -> {m.get('replacement')}"
                   for m in found)

checked = []
for target in run["targets"]:
    source = Path(target["source"])
    if run["verifySource"] and (hashlib.sha256(source.read_bytes()).hexdigest() != target["sha256"]
                                or files.get(target["source"], {}).get("source") != source.read_bytes().decode("utf-8")):
        failures.append(f"the report does not have the selected source of {source}.")
    if "mutants" not in target:
        continue
    found = [m for path, m in mutants if inside(target, path, m) and m["status"] not in run["skip"]
             and target.get("onlyMutator", m["mutatorName"]) == m["mutatorName"]]
    checked.append({k: target.get(k) for k in ("name", "source", "start", "end")} | {"mutants": found})
    label = f"{target.get('name', 'target')} at {source.name}:{target['start'][0]}"
    dead = [m for m in found if m["status"] in run["detected"]]
    ignored = target.get("ignored", {"count": 0})
    duplicates = [m for m in found if m["status"] == "Ignored" and m["mutatorName"] == ignored.get("mutator")
                  and m.get("statusReason") == ignored.get("reason")]
    if len(dead) != target["mutants"] or len(duplicates) != ignored["count"] or len(found) != len(dead) + len(duplicates):
        failures.append(f"{label}: expected {target['mutants']} detected mutants and {ignored['count']} ignored duplicates; "
                        f"found {len(dead)} detected from {len(found)}.{show(found)}")
    for name in target.get("named", []):
        if sum(is_named(name, target, m) for m in dead) != name.get("count", 1):
            failures.append(f"{label}: the expected mutant did not run and die: {json.dumps(name)}{show(found)}")
    # A compile error that overlaps an exact target can hide the target mutant.
    if target["match"] == "exact" and any(
            path == target["source"] and m["status"] == "CompileError" and point(m["location"]["start"]) < target["end"]
            and point(m["location"]["end"]) > target["start"] for path, m in mutants):
        failures.append(f"{label}: a compile error overlaps the target.")

tested = [(path, m) for path, m in mutants if m["status"] not in ("Ignored", "CompileError")]
survivors = [m for _, m in tested if m["status"] not in run["detected"]]
total = run["total"]
if total != "targets-only":
    exact = isinstance(total, int)
    if len(tested) != total if exact else len(tested) < total["atLeast"]:
        failures.append(f"expected {'exactly' if exact else 'at least'} {total if exact else total['atLeast']} tested mutants; found {len(tested)}.")
    if survivors and (exact or "outsideTargets" not in total):
        failures.append(f"{len(survivors)} of {len(tested)} tested mutants did not die.{show(survivors)}")
if run["insideTargets"]:
    outside = [m for path, m in tested if not any(t["mutate"] and inside(t, path, m) for t in run["targets"])]
    if outside:
        failures.append(f"{len(outside)} tested mutants are outside the targets.{show(outside)}")

receipt = {"gate": run["gate"], "run": run["run"], "passed": not failures, "failures": failures, "tested": len(tested), "targets": checked,
           "compileErrors": [{"file": path, **m} for path, m in mutants if m["status"] == "CompileError"]}
(report_path.parent / "gate-receipt.json").write_text(json.dumps(receipt, indent=2) + "\n", encoding="utf-8")
for failure in failures:
    print(f"{run['run']}: {failure}", file=sys.stderr)
if failures:
    sys.exit(1)
print(f"{run['run']}: passed, {len(tested)} tested mutants.")
PY
}

# "set -e" has no effect in a function that an "if" or "||" calls. Each step returns its own failure.
run_stryker() {
  local plan_file="$1" index="$2" output tests fresh console status=0
  local command=()
  IFS=$'\t' read -r output tests fresh console < <(
    jq -r ".runs[$index] | [.output, .tests, .freshOutput, .consoleLog] | @tsv" "$plan_file") || return 1
  mapfile -t command < <(jq -r ".runs[$index].command[]" "$plan_file")
  (( ${#command[@]} > 0 )) || return 1
  if [[ "$fresh" == true && -e "$output/reports" ]]; then
    echo "Select a fresh mutation output path. This one has reports: $output" >&2
    return 1
  fi
  # A report of an earlier run must not satisfy this run.
  rm -f "$output/reports/mutation-report.json" "$output/reports/gate-receipt.json" || return 1
  mkdir -p "$output" || return 1
  if [[ "$console" == true ]]; then
    (cd "$tests" && "${command[@]}") 2>&1 | tee "$output/console.log" || status=$?
  else
    (cd "$tests" && "${command[@]}") || status=$?
  fi
  if (( status != 0 )); then
    echo "Stryker failed with exit code $status: $output" >&2
    return 1
  fi
}

run_gate() {
  local gate="$1" plan_file="$work/$1.json" runs index failed=0
  plan resolve "$gate" > "$plan_file" || return 1
  runs="$(jq -e '.runs | length' "$plan_file")" || return 1
  for (( index = 0; index < runs; index++ )); do
    if [[ "$mode" == run ]]; then
      run_stryker "$plan_file" "$index" || failed=1
    fi
    # Check the report also after a Stryker failure, because it names the mutants that did not die.
    verify "$plan_file" "$index" || failed=1
  done
  return "$failed"
}

if [[ "$mode" == list ]]; then
  plan list
  exit 0
fi
selected="$(plan select ${group:+"$group"})"
if (( ${#gates[@]} == 0 )); then
  if [[ -z "$group" && "$mode" != dry-run ]]; then
    usage >&2
    exit 2
  fi
  mapfile -t gates <<< "$selected"
fi
if [[ "$mode" == dry-run ]]; then
  for gate in "${gates[@]}"; do
    plan describe "$gate"
  done
  exit 0
fi

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
summary="${GITHUB_STEP_SUMMARY:-/dev/null}"
failed=()
for gate in "${gates[@]}"; do
  echo "::group::$gate"
  if run_gate "$gate"; then
    echo "- \`$gate\`: passed" >> "$summary"
  else
    echo "- \`$gate\`: FAILED" >> "$summary"
    failed+=("$gate")
  fi
  echo "::endgroup::"
done
if (( ${#failed[@]} > 0 )); then
  echo "::error::Mutation gates failed: ${failed[*]}"
  exit 1
fi
