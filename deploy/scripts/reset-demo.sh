#!/usr/bin/env bash
# Starts the demo site, or throws its data away and starts it again. Run it every night from cron.
#   reset-demo.sh           reset the data
#   reset-demo.sh --build   first build the images again: the first start, and after an update
# It only touches the compose project "erp-demo" and that project's volumes.
set -euo pipefail
cd "$(dirname "$0")/.."
[ -f .env.demo ] || { echo "deploy/.env.demo is missing; copy .env.demo.example"; exit 1; }
set -a; source .env.demo; set +a
compose() { docker compose -p erp-demo -f compose.prod.yaml -f compose.demo.yaml --env-file .env.demo "$@"; }

[ "${1:-}" != "--build" ] || compose build   # while the old site still runs

compose down --volumes --remove-orphans

# Port 80 is free now, which is what Let's Encrypt needs. It only asks for a new certificate near the end of the old one.
if [ -n "${CERT_EMAIL:-}" ]; then
  mkdir -p certs
  docker run --rm -p 80:80 -v erp-demo-letsencrypt:/etc/letsencrypt -v "$PWD/certs:/certs" \
    -e PUBLIC_HOST -e CERT_EMAIL --entrypoint sh certbot/certbot -ec '
      certbot certonly --standalone --non-interactive --agree-tos --keep-until-expiring -m "$CERT_EMAIL" -d "$PUBLIC_HOST"
      cp -L "/etc/letsencrypt/live/$PUBLIC_HOST/fullchain.pem" /certs/erp.crt
      cp -L "/etc/letsencrypt/live/$PUBLIC_HOST/privkey.pem" /certs/erp.key' \
    || echo "WARNING: the certificate was not renewed; starting with the old one"
fi
[ -f certs/erp.crt ] || { echo "No certificate in deploy/certs"; exit 1; }

compose up -d   # returns once the data is seeded and the api is healthy
echo "The demo site is ready: https://$PUBLIC_HOST"
