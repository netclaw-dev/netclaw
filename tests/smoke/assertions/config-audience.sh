#!/usr/bin/env bash
# config-audience.tape post-tape assertion.

set -euo pipefail

. "$(dirname "$0")/_lib.sh"

assert_fail=0

echo "config-audience: reading produced config..."
if [[ ! -f "$CONFIG_PATH" ]]; then
  echo "FAIL: ${CONFIG_PATH} does not exist." >&2
  exit 1
fi

config_json="$(read_config_json)"

# "Reset overrides" deletes the stored profile, with its hidden MCP and approval keys. The daemon
# then computes the profile from the posture.
assert_field '.Security.DeploymentPosture' 'Team' "$config_json" || :
assert_field '(.Tools.AudienceProfiles // {} | has("Team"))' 'false' "$config_json" || :

if (( assert_fail )); then
  printf -- '--- netclaw.json contents ---\n%s\n' "$config_json" >&2
  exit 1
fi

echo "config-audience: assertions passed."
