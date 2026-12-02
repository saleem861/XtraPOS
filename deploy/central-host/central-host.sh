#!/usr/bin/env bash
# XtraPOS central host (owner note 21, 30 November 2026).
# A separate service on the Linux server that the phones ("follower devices") open over HTTPS.
# It works directly on the central database that the user enters on the first-setup screen.
#
# Run as root on the server:
#   sudo bash central-host.sh install <release.tar.gz> vellpos.com [certbot-email]
#     The app opens at https://app.<domain>; https://<domain> and https://www.<domain> redirect to it.
#   sudo bash central-host.sh update  <release.tar.gz>
#   sudo bash central-host.sh new-token        # a new one-time setup token (to set up again)
#   sudo bash central-host.sh status
#
# It never touches xtrapos-api.service (legacy production) or xtrapos-staging.service (test-pos),
# never opens SQL itself, and never writes a database password: the user enters it on the setup screen.
set -euo pipefail

SERVICE="xtrapos-central"
ROOT="/opt/xtrapos-central"
DATA="$ROOT/shared/data"
KEYS="$ROOT/shared/keys"
USER_NAME="xtrapos-central"
PORT="5090"
SITE="/etc/nginx/sites-available/xtrapos-central"
SITE_LINK="/etc/nginx/sites-enabled/xtrapos-central"
UNIT="/etc/systemd/system/$SERVICE.service"
ENV_FILE="/etc/xtrapos/central-host.env"

die() { echo "CENTRAL_HOST_ERROR: $*" >&2; exit 1; }
[[ "$(id -u)" -eq 0 ]] || die "run with sudo"

case "$SERVICE" in xtrapos-api|xtrapos-staging) die "refusing a protected service name" ;; esac

unpack() {
  local archive="$1" version target
  [[ -f "$archive" ]] || die "release archive not found: $archive"
  version="$(date -u +%Y%m%d-%H%M%S)"
  target="$ROOT/releases/$version"
  mkdir -p "$target"
  tar -xzf "$archive" -C "$target"
  [[ -f "$target/XtraPOS.Api.dll" ]] || die "the archive has no XtraPOS.Api.dll at its root"
  [[ -f "$target/wwwroot/index.html" ]] || die "the archive has no wwwroot/index.html"
  chown -R root:"$USER_NAME" "$target"
  chmod -R g+rX,o-rwx "$target"
  ln -sfn "$target" "$ROOT/current.new"
  mv -Tf "$ROOT/current.new" "$ROOT/current"
  echo "release: $version"
  # Keep the last five releases.
  ls -1dt "$ROOT"/releases/* 2>/dev/null | tail -n +6 | xargs -r rm -rf
}

write_unit() {
  mkdir -p /etc/xtrapos
  if [[ ! -f "$ENV_FILE" ]]; then
    cat >"$ENV_FILE" <<EOF
ASPNETCORE_ENVIRONMENT=Production
ASPNETCORE_URLS=http://127.0.0.1:$PORT
XtraPOS__Mode=CentralHost
CentralHost__DataDirectory=$DATA
DataProtection__KeyPath=$KEYS
DataProtection__ApplicationName=XtraPOS.CentralHost
EOF
    chmod 600 "$ENV_FILE"
  fi

  cat >"$UNIT" <<EOF
[Unit]
Description=XtraPOS central host (phones as follower devices)
After=network-online.target
Wants=network-online.target

[Service]
User=$USER_NAME
Group=$USER_NAME
WorkingDirectory=$ROOT/current
EnvironmentFile=$ENV_FILE
ExecStart=/usr/bin/env dotnet $ROOT/current/XtraPOS.Api.dll --central-host
Restart=always
RestartSec=5
NoNewPrivileges=true
PrivateTmp=true
ProtectSystem=full
ReadWritePaths=$ROOT/shared

[Install]
WantedBy=multi-user.target
EOF
  systemctl daemon-reload
}

write_site() {
  local domain="$1" app="app.$1"
  [[ "$domain" =~ ^[a-z0-9-]+(\.[a-z0-9-]+)*\.[a-z]{2,}$ ]] || die "domain looks wrong: $domain"
  if [[ -f "$SITE" ]] && grep -q "ssl_certificate" "$SITE"; then
    echo "nginx: $SITE already has a certificate; kept as is."
    return
  fi
  cat >"$SITE" <<EOF
# XtraPOS (owner note 21): one site for computers and phones.
server {
    listen 80;
    listen [::]:80;
    server_name $app;

    client_max_body_size 10m;

    location / {
        proxy_pass http://127.0.0.1:$PORT;
        proxy_http_version 1.1;
        proxy_set_header Host \$host;
        proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto \$scheme;
        proxy_read_timeout 120s;
    }
}

server {
    listen 80;
    listen [::]:80;
    server_name $domain www.$domain;
    return 301 https://$app\$request_uri;
}
EOF
  ln -sfn "$SITE" "$SITE_LINK"
  nginx -t || die "nginx configuration test failed; nothing was reloaded"
  systemctl reload nginx
}

certificate() {
  local domain="$1" email="${2:-}"
  local names=(-d "app.$domain" -d "$domain" -d "www.$domain")
  if ! command -v certbot >/dev/null 2>&1; then
    echo "certbot is not installed. Install it (apt install certbot python3-certbot-nginx) and run:"
    echo "  sudo certbot --nginx -d app.$domain -d $domain -d www.$domain --redirect"
    return
  fi
  if [[ -n "$email" ]]; then
    certbot --nginx "${names[@]}" --non-interactive --agree-tos -m "$email" --redirect
  else
    certbot --nginx "${names[@]}" --redirect
  fi
}

new_token() {
  mkdir -p "$DATA"
  local token
  token="$(head -c 24 /dev/urandom | base64 | tr '+/' '-_' | tr -d '=\n')"
  printf '%s' "$token" >"$DATA/setup-token"
  chown "$USER_NAME":"$USER_NAME" "$DATA/setup-token"
  chmod 600 "$DATA/setup-token"
  echo
  echo "================ XtraPOS central setup token ================"
  echo "$token"
  echo "Enter it on the setup screen. It works once, then it is deleted."
  echo "=============================================================="
}

health() {
  for attempt in 1 2 3 4 5 6 7 8 9 10; do
    if curl -fsS "http://127.0.0.1:$PORT/health" >/dev/null 2>&1; then
      echo "health: ok"
      return 0
    fi
    sleep 2
  done
  echo "health: the service did not answer. Logs: journalctl -u $SERVICE -n 80 --no-pager" >&2
  return 1
}

command="${1:-}"
case "$command" in
  install)
    archive="${2:-}"; domain="${3:-}"; email="${4:-}"
    [[ -n "$archive" && -n "$domain" ]] || die "usage: install <release.tar.gz> vellpos.com [certbot-email]"
    command -v dotnet >/dev/null 2>&1 || die "dotnet (ASP.NET Core 8 runtime) is not installed on this server"
    command -v nginx >/dev/null 2>&1 || die "nginx is not installed on this server"
    getent group "$USER_NAME" >/dev/null || groupadd --system "$USER_NAME"
    id "$USER_NAME" >/dev/null 2>&1 || useradd --system --gid "$USER_NAME" --home-dir "$ROOT" --shell /usr/sbin/nologin "$USER_NAME"
    usermod -g "$USER_NAME" "$USER_NAME"
    mkdir -p "$ROOT/releases" "$DATA" "$KEYS"
    chown -R "$USER_NAME":"$USER_NAME" "$ROOT/shared"
    chmod 700 "$DATA" "$KEYS"
    unpack "$archive"
    write_unit
    systemctl enable "$SERVICE" >/dev/null
    systemctl restart "$SERVICE"
    health || true
    write_site "$domain"
    certificate "$domain" "$email"
    if [[ ! -f "$DATA/central-connection.json" ]]; then
      new_token
    fi
    echo "Open https://app.$domain from a browser to finish the first setup."
    ;;
  update)
    archive="${2:-}"
    [[ -n "$archive" ]] || die "usage: update <release.tar.gz>"
    [[ -f "$UNIT" ]] || die "not installed yet; run install first"
    unpack "$archive"
    systemctl restart "$SERVICE"
    health
    ;;
  new-token)
    [[ -f "$UNIT" ]] || die "not installed yet; run install first"
    new_token
    ;;
  status)
    systemctl --no-pager status "$SERVICE" | head -n 12 || true
    readlink -f "$ROOT/current" || true
    [[ -f "$DATA/central-connection.json" ]] && echo "database: configured" || echo "database: not configured yet"
    [[ -f "$DATA/setup-token" ]] && echo "setup token: waiting to be used" || echo "setup token: none"
    ;;
  *)
    die "usage: install <release.tar.gz> <domain> [email] | update <release.tar.gz> | new-token | status"
    ;;
esac
