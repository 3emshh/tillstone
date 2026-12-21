#!/usr/bin/env bash
# Runs when a codespace opens: prepares the demo and prints links that work in the visitor's browser.
set -euo pipefail
cd "$(dirname "$0")/.."

if [ -n "${CODESPACE_NAME:-}" ]; then
  export DEMO_PUBLIC_URL="https://${CODESPACE_NAME}-14142.${GITHUB_CODESPACES_PORT_FORWARDING_DOMAIN}"
fi

docker compose -f demo/docker-compose.yml run --rm testpayer setup
