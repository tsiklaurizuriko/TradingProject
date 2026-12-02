#!/usr/bin/env bash
# Run from the repository root on a fresh Ubuntu server: sudo bash deploy/start.sh
# Safe to run again after a git pull; existing .env and data are kept.
set -euo pipefail

cd "$(dirname "$0")/.."

if ! command -v docker >/dev/null 2>&1; then
    echo "Installing Docker..."
    curl -fsSL https://get.docker.com | sh
fi

if [ ! -f .env ]; then
    echo "Creating .env with new random secrets..."
    random() { openssl rand -base64 "$1" | tr -d '/+=\n'; }
    admin_password="$(random 18)"
    cat > .env <<EOF
POSTGRES_DB=TradingProject
POSTGRES_USER=admin
POSTGRES_PASSWORD=$(random 24)

Jwt__SigningKey=$(random 48)
Credentials__EncryptionKey=$(openssl rand -base64 32)

Seed__AdminEmail=admin@localhost
Seed__AdminPassword=${admin_password}

# Real orders are sent only when this is true. Change it, then run this script again.
LIVE_TRADING_ENABLED=false

# Optional: OpenAI key for news analysis.
News__Ai__ApiKey=
EOF
    chmod 600 .env
    echo
    echo "=============================================="
    echo " Admin login: admin@localhost"
    echo " Password:    ${admin_password}"
    echo " (also stored in .env)"
    echo "=============================================="
    echo
fi

docker compose -f docker-compose.prod.yml up -d --build --remove-orphans
docker image prune -f >/dev/null

ip="$(curl -fsS https://api.ipify.org 2>/dev/null || hostname -I | awk '{print $1}')"
echo
echo "Started. Open http://${ip} in the browser."
echo "Logs: docker compose -f docker-compose.prod.yml logs -f api"
