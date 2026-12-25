#!/usr/bin/env bash
# Runs when a codespace opens: prepares the demo and prints links that work in the visitor's browser.
set -euo pipefail
cd "$(dirname "$0")/.."

if [ -n "${CODESPACE_NAME:-}" ]; then
  export DEMO_PUBLIC_URL="https://${CODESPACE_NAME}-14142.${GITHUB_CODESPACES_PORT_FORWARDING_DOMAIN}"
fi

# The codespace also starts the demo by itself. Two starts at the same moment clash over the container names, so wait.
exec 9>/tmp/tillstone-demo.lock
if ! flock --nonblock 9; then
  echo "The demo is already starting. Waiting for it to finish..."
  flock 9
fi

docker compose -f demo/docker-compose.yml run --rm testpayer setup
