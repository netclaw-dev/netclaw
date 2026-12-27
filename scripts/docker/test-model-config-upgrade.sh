#!/usr/bin/env bash
# Verify that a new image starts with the configuration of a release, uses it, and does not change the file.
# Then verify that an explicit model command migrates the older inline model form and loses nothing.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=scripts/docker/lib/smoke-lib.sh
. "$SCRIPT_DIR/lib/smoke-lib.sh"

LOCAL_IMAGE="${1:?usage: test-model-config-upgrade.sh <local-image> [stable-image]}"
STABLE_IMAGE="${2:-ghcr.io/netclaw-dev/netclaw:latest}"
RUN_ID="model-upgrade-$PPID-$$"
CONTAINER="netclaw-$RUN_ID"
ROOT="$(mktemp -d -t netclaw-model-upgrade.XXXXXX)"

cleanup() {
    docker rm -f "$CONTAINER" >/dev/null 2>&1 || true
    docker run --rm --entrypoint chmod -v "$ROOT:/cleanup" "$LOCAL_IMAGE" \
        -R a+rwX /cleanup >/dev/null 2>&1 || true
    rm -rf "$ROOT"
}
trap cleanup EXIT

fail() {
    echo "ERROR: $1" >&2
    docker logs "$CONTAINER" 2>&1 | tail -50 >&2 || true
    exit 1
}

new_home() {
    mkdir -p "$ROOT/$1/config"
    chmod 0777 "$ROOT/$1" "$ROOT/$1/config"
}

run_cli() {
    local image="$1" home="$2"
    shift 2
    docker run --rm --entrypoint /usr/local/bin/netclaw -v "$ROOT/$home:/home/netclaw/.netclaw" "$image" "$@"
}

# Start the new daemon. It must run the configured model, not only answer the health check: a daemon with no model
# also reports "healthy".
assert_starts_unchanged() {
    local home="$1" config="$ROOT/$1/config/netclaw.json" before
    before="$(sha256sum <"$config")"
    docker run -d --name "$CONTAINER" -v "$ROOT/$home:/home/netclaw/.netclaw" "$LOCAL_IMAGE" >/dev/null
    netclaw_wait_healthy "$CONTAINER" 5199 60 || fail "the new daemon did not start with the configuration '$home'"
    docker exec "$CONTAINER" curl -fsS http://127.0.0.1:5199/api/health/status | jq -e '
        .configNotApplied == null and .model.provider == "vllm" and .model.modelId == "qwen-vl" and .model.contextWindow == 32768
    ' >/dev/null || fail "the new daemon does not use the model of the configuration '$home'"
    [[ "$(sha256sum <"$config")" == "$before" ]] || fail "the start changed the configuration '$home'"
    docker rm -f "$CONTAINER" >/dev/null
}

# The providers and the models of a file, in one form for the inline and the migrated shape.
models_of() {
    jq -S '.Models as $models | {
        Providers,
        Main: ($models.Main // $models.Definitions[$models.Roles.Main] | del(.Provenance)),
        Fallback: ($models.Fallback // $models.Definitions[$models.Roles.Fallback] | del(.Provenance))
    }' "$1"
}

echo "==> The new daemon starts with a configuration that the release wrote: $STABLE_IMAGE"
new_home written
run_cli "$STABLE_IMAGE" written provider add vllm openai-compatible --endpoint http://127.0.0.1:8000 >/dev/null
run_cli "$STABLE_IMAGE" written model set main vllm qwen-vl --context-window 32768 >/dev/null
run_cli "$STABLE_IMAGE" written model set fallback vllm llama-text >/dev/null
assert_starts_unchanged written

echo "==> The new daemon starts with the older inline model form"
new_home inline
CONFIG="$ROOT/inline/config/netclaw.json"
cat >"$CONFIG" <<'JSON'
{
  "configVersion": 1,
  "Providers": {
    "vllm": {
      "Type": "openai-compatible",
      "Endpoint": "http://127.0.0.1:8000"
    }
  },
  "Models": {
    "Main": {
      "Provider": "vllm",
      "ModelId": "qwen-vl",
      "ContextWindow": 32768,
      "InputModalities": "Text, Image",
      "OutputModalities": "Text"
    },
    "Fallback": {
      "Provider": "vllm",
      "ModelId": "llama-text"
    }
  }
}
JSON
chmod 0666 "$CONFIG"
[[ "$(run_cli "$STABLE_IMAGE" inline model list)" == *qwen-vl* ]] || fail "the release does not read the inline form"
assert_starts_unchanged inline

echo "==> An explicit model command migrates the file, and A -> B -> A keeps the overrides of A"
expected="$(models_of "$CONFIG")"
run_cli "$LOCAL_IMAGE" inline model set main vllm llama-text --context-window 65536 >/dev/null
run_cli "$LOCAL_IMAGE" inline model set main vllm qwen-vl >/dev/null
jq -e '.Models.Main == null and .Models.Fallback == null' "$CONFIG" >/dev/null || fail "the model command did not migrate the file"
# The command gave llama-text a context window, and the Fallback role uses the same definition.
expected="$(jq -S '.Fallback.ContextWindow = 65536' <<<"$expected")"
diff <(echo "$expected") <(models_of "$CONFIG") || fail "the migration changed a provider or a model"
jq -e '.Models.Main.ModelId == "qwen-vl"' "$CONFIG.legacy-models.bak" >/dev/null || fail "the backup does not hold the old form"

assert_starts_unchanged inline

echo "✓ the configuration of the release starts unchanged and in use, and migrates only on request with no loss"
