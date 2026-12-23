#!/usr/bin/env bash
# After every deploy: is it up, behind TLS, with the headers, and can the admin log in?
#   smoke.sh [env file]   e.g. smoke.sh .env.demo on the demo server
set -euo pipefail
cd "$(dirname "$0")/.."
set -a; source "./${1:-.env.prod}"; set +a
port="${HTTPS_PORT:-443}"
base="https://${PUBLIC_HOST:-erp.local}:$port"
curl_() { curl -sS --cacert certs/erp.crt --resolve "${PUBLIC_HOST:-erp.local}:$port:127.0.0.1" "$@"; }
fail() { echo "FAIL: $*"; exit 1; }

code=$(curl -s -o /dev/null -w '%{http_code}' -H "Host: ${PUBLIC_HOST:-erp.local}" "http://127.0.0.1:${HTTP_PORT:-80}/api/orders")
[ "$code" = "301" ] || fail "http should redirect to https, got $code"

[ "$(curl_ -s -o /dev/null -w '%{http_code}' "$base/health/ready")" = "200" ] || fail "not ready"

headers=$(curl_ -sI "$base/health/live")
grep -qi '^x-content-type-options: nosniff' <<<"$headers" || fail "security headers missing"
grep -qi '^server: kestrel' <<<"$headers" && fail "Kestrel server header leaks"

# The portal: any address serves its page, also one the browser opens directly.
for path in / /payment-result; do
  page=$(curl_ "$base$path")
  grep -q '<app-root' <<<"$page" || fail "$path does not serve the portal"
done
headers=$(curl_ -I "$base/")
grep -qi '^content-security-policy:' <<<"$headers" || fail "the portal has no content policy"
grep -qi '^cache-control: no-cache' <<<"$headers" || fail "index.html must not be cached"
script=$(grep -oE 'src="main-[^"]+' <<<"$page" | cut -d'"' -f2)
headers=$(curl_ -I "$base/$script")
grep -qi '^content-type: .*javascript' <<<"$headers" || fail "the portal's script is not served"
grep -qi '^cache-control: .*immutable' <<<"$headers" || fail "hashed files should be cached"
code=$(curl_ -o /dev/null -w '%{http_code}' "$base/main-GONE0000.js")
[ "$code" = "404" ] || fail "a missing file should be 404, got $code"

# An unknown path answers 200 with the portal's page, so look at what came back, not at the code.
for path in /swagger/index.html /swagger/v1/swagger.json /api/swagger/v1/swagger.json; do
  body=$(curl_ "$base$path")
  ! grep -qiE 'swagger-ui|"openapi"' <<<"$body" || fail "swagger is exposed ($path)"
done

token=$(curl_ -s -X POST "$base/api/auth/login" -H 'Content-Type: application/json' \
  -d "{\"email\":\"$ADMIN_EMAIL\",\"password\":\"$ADMIN_PASSWORD\"}" | jq -r .accessToken)
[ -n "$token" ] && [ "$token" != "null" ] || fail "admin login failed"
[ "$(curl_ -s -o /dev/null -w '%{http_code}' -H "Authorization: Bearer $token" "$base/api/dashboard")" = "200" ] \
  || fail "dashboard failed"

echo "Smoke test passed: $base"