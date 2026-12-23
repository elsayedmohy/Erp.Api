#!/usr/bin/env bash
# Puts the demo site on MonsterASP.NET (IIS, no Docker): the API with the portal in its wwwroot.
# Every run builds both, EMPTIES the demo database, seeds it and uploads. The site is down meanwhile.
# Needs dotnet, node, docker (for psql), jq and curl.
set -euo pipefail
cd "$(dirname "$0")/.."
env_file="${1:-.env.monsterasp}"
[ -f "$env_file" ] || { echo "deploy/$env_file is missing; copy .env.monsterasp.example"; exit 1; }
set -a; source "./$env_file"; set +a
for name in PUBLIC_HOST FTP_HOST FTP_USER FTP_PASSWORD DB_HOST DB_NAME DB_USER DB_PASSWORD JWT_KEY ADMIN_EMAIL ADMIN_PASSWORD; do
  [ -n "${!name:-}" ] || { echo "$name is empty in deploy/$env_file"; exit 1; }
done
export DB_PORT="${DB_PORT:-5432}" DB_PUBLIC_HOST="${DB_PUBLIC_HOST:-$DB_HOST}"
portal_dir="$(cd "${PORTAL_DIR:-../../ERP-Portal}" && pwd)"
work="$(mktemp -d)"; trap 'rm -rf "$work"' EXIT
site="$work/site"

psql_() {
  docker run --rm -i -e PGPASSWORD="$DB_PASSWORD" postgres:17-alpine \
    psql -h "$DB_PUBLIC_HOST" -p "$DB_PORT" -U "$DB_USER" -d "$DB_NAME" -v ON_ERROR_STOP=1 -qAt "$@"
}
# The login goes through stdin, so it never shows in the process list.
ftp_() {
  printf 'user = %s\n' "$(jq -rn '"\(env.FTP_USER):\(env.FTP_PASSWORD)" | @json')" \
    | curl -sS -K - --ssl-reqd --ftp-create-dirs --retry 3 "$@"
}
ftp_root="ftp://$FTP_HOST/${FTP_DIR:-wwwroot}"

# Only an empty database or an earlier demo may be emptied.
tables=$(psql_ -c "select count(*) from information_schema.tables where table_schema = 'public'")
if [ "$tables" != 0 ]; then
  demo=$(psql_ -c "select count(*) from \"AspNetUsers\" where \"Email\" = 'manager@demo.example'" || true)
  [ "$demo" = 1 ] || { echo "Database $DB_NAME has tables but is not the demo; nothing was changed."; exit 1; }
fi

echo "Building the API and the portal..."
dotnet publish ../src/ErpDashboard.Api -c Release -o "$site" -p:EnvironmentName=Demo \
  -p:ServerGarbageCollection=false -v quiet -nologo -clp:ErrorsOnly & api=$!
(cd "$portal_dir" && npx ng build --configuration production --output-path "$work/portal" > "$work/portal.log" 2>&1) \
  || { cat "$work/portal.log"; wait "$api" || true; exit 1; }
wait "$api"
mkdir -p "$site/wwwroot"
cp -R "$work/portal/browser/." "$site/wwwroot/"

settings() {   # $1: database host
  DB_AT="$1" jq -n 'def q: "\"" + gsub("\""; "\"\"") + "\"";
  {
    ConnectionStrings: { DefaultConnection:
      "Host=\(env.DB_AT);Port=\(env.DB_PORT);Database=\(env.DB_NAME);Username=\(env.DB_USER | q);Password=\(env.DB_PASSWORD | q);Maximum Pool Size=20" },
    Jwt: { Key: env.JWT_KEY, Issuer: "ErpDashboard", Audience: "ErpDashboard" },
    Seed: { AdminEmail: env.ADMIN_EMAIL, AdminPassword: env.ADMIN_PASSWORD },
    ApiSettings: { BaseUrl: "https://\(env.PUBLIC_HOST)" },
    Cors: { AllowedOrigins: ["https://\(env.PUBLIC_HOST)"] },
    Database: { MigrateOnStartup: false },
    HTTPS_PORT: 443,
    RateLimits: { PerClient: { PermitLimit: 6000 } }
  }' > "$site/appsettings.Demo.json"
}

echo "Taking the site offline..."
echo "The demo is being updated. Try again in a few minutes." > "$work/app_offline.htm"
ftp_ -T "$work/app_offline.htm" "$ftp_root/app_offline.htm"

echo "Resetting the demo data..."
psql_ -c 'drop schema public cascade; create schema public;'
settings "$DB_PUBLIC_HOST"
(cd "$site" && ASPNETCORE_ENVIRONMENT=Demo Database__MigrateOnStartup=true dotnet ErpDashboard.Api.dll seed-demo site > "$work/seed.log") \
  || { tail -20 "$work/seed.log"; exit 1; }
settings "$DB_HOST"

echo "Uploading..."
find "$site/runtimes" -mindepth 1 -maxdepth 1 ! -name 'win*' -exec rm -rf {} + 2>/dev/null || true   # the host is Windows
(cd "$site" && find . -type f ! -name '*.pdb' | sed 's|^\./||' | while IFS= read -r file; do
  printf 'upload-file = "%s"\nurl = "%s/%s"\n' "$file" "$ftp_root" "$file"
done > "$work/uploads"
ftp_ --parallel --parallel-max 4 --fail-early -K "$work/uploads")
ftp_ -o /dev/null -Q "-DELE app_offline.htm" "$ftp_root/"

echo "Waiting for the site..."
for _ in $(seq 20); do
  if curl -fsS -m 10 -o /dev/null "https://$PUBLIC_HOST/health/ready" 2>/dev/null; then
    curl -fsS "https://$PUBLIC_HOST/" | grep '<app-root' > /dev/null || { echo "The portal is not served"; exit 1; }
    curl -fsS -o /dev/null "https://$PUBLIC_HOST/api/auth/login" -H 'Content-Type: application/json' \
      -d '{"email":"manager@demo.example","password":"Try-the-demo-1"}' || { echo "The demo sign-in fails"; exit 1; }
    echo "The demo site is ready: https://$PUBLIC_HOST"; exit 0
  fi
  sleep 3
done
echo "Not ready: https://$PUBLIC_HOST/health/ready"; exit 1
