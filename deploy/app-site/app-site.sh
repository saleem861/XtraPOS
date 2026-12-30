#!/usr/bin/env bash
# VellPOS real site (address since 3 December 2026): https://app.vellpos.com on the fixed server 69.197.178.239.
# The same application as test-pos, in the "Public" environment, on the real databases.
# install: vellpos.com and www.vellpos.com redirect to app.vellpos.com. On the live server (3 December 2026)
# they serve the landing page instead, and app.xtrapos.uk still serves the application (old address).
#
# Run as root on the server:
#   sudo bash app-site.sh install <release.tar.gz> vellpos.com [certbot-email]
#   sudo bash app-site.sh update  <release.tar.gz>
#   sudo bash app-site.sh central          # enter the central database address and name again
#   sudo bash app-site.sh platform         # the vendor platform database (licenses): XtraPOS_Platform
#   sudo bash app-site.sh vendor <name>    # create the vendor account (or reset its password)
#   sudo bash app-site.sh license-key      # license signing key (created once), prints the public key
#   sudo bash app-site.sh whatsapp         # receive WhatsApp messages: Meta App Secret (hidden), prints the webhook URL and verify token
#   sudo bash app-site.sh portal           # subscription portal keys (Lahza, Twilio, Google, Apple, SQL, messages)
#   sudo bash app-site.sh portal on|off    # open or close the portal for customers
#   sudo bash app-site.sh portal-headers   # nginx protection headers for /account and /vendor
#   sudo bash app-site.sh vendor-keys-reset <name>  # remove lost security keys of a vendor user
#   sudo bash app-site.sh status
#
# It asks for the SQL server, the account, and the database names. Passwords are typed by the owner,
# never printed, and kept only in /etc/xtrapos/app.env (root only) and the encrypted central file.
# It never touches xtrapos-api.service (legacy inventory), xtrapos-staging.service (test-pos),
# or their nginx sites. The test-pos nginx block is only read, to copy its rules.
set -euo pipefail

SERVICE="xtrapos-app"
ROOT="/opt/xtrapos-app"
SHARED="$ROOT/shared"
APP_DATA="$SHARED/App_Data"
KEYS="$SHARED/keys"
USER_NAME="xtrapos-app"
PORT="5095"
SITE="/etc/nginx/sites-available/xtrapos-app"
SITE_LINK="/etc/nginx/sites-enabled/xtrapos-app"
UNIT="/etc/systemd/system/$SERVICE.service"
ENV_FILE="/etc/xtrapos/app.env"
TEST_HOST="test-pos.sharbelfashion.com"

die() { echo "APP_SITE_ERROR: $*" >&2; exit 1; }
[[ "$(id -u)" -eq 0 ]] || die "run with sudo"

ask() {
  local prompt="$1" default="${2:-}" value
  if [[ -n "$default" ]]; then
    read -r -p "$prompt [$default]: " value
    printf '%s' "${value:-$default}"
  else
    read -r -p "$prompt: " value
    printf '%s' "$value"
  fi
}

ask_secret() {
  local prompt="$1" value
  read -r -s -p "$prompt: " value
  echo >&2
  [[ -n "$value" ]] || die "empty password"
  [[ "$value" != *"'"* && "$value" != *$'\n'* ]] || die "the password must not contain a single quote"
  printf '%s' "$value"
}

safe_name() { [[ "$1" =~ ^[A-Za-z][A-Za-z0-9_]{0,127}$ ]]; }

unpack() {
  local archive="$1" version target
  [[ -f "$archive" ]] || die "release archive not found: $archive"
  version="$(date -u +%Y%m%d-%H%M%S)"
  target="$ROOT/releases/$version"
  mkdir -p "$target"
  tar -xzf "$archive" -C "$target"
  [[ -f "$target/api/XtraPOS.Api.dll" ]] || die "the archive has no api/XtraPOS.Api.dll"
  [[ -f "$target/web/index.html" ]] || die "the archive has no web/index.html"
  # Setup state and the encrypted central connection live outside the release.
  rm -rf "$target/api/App_Data"
  ln -s "$APP_DATA" "$target/api/App_Data"
  chown -R root:"$USER_NAME" "$target"
  chmod -R g+rX,o+rX "$target"
  ln -sfn "$target" "$ROOT/current.new"
  mv -Tf "$ROOT/current.new" "$ROOT/current"
  echo "release: $version"
  ls -1dt "$ROOT"/releases/* 2>/dev/null | tail -n +6 | xargs -r rm -rf
}

write_env() {
  local domain="$1" app="app.$1" server port user password site_db
  echo
  echo "The site's own database (like test-pos has its own). The SQL account needs CREATE DATABASE once."
  server="$(ask "SQL server address" "69.30.235.148")"
  port="$(ask "SQL server port" "10173")"
  [[ "$port" =~ ^[0-9]{1,5}$ ]] || die "port must be a number"
  user="$(ask "SQL user")"
  [[ -n "$user" && "$user" != *"'"* ]] || die "SQL user is required"
  password="$(ask_secret "SQL password (not shown)")"
  site_db="$(ask "Site database name" "XtraPOS_Branch_90")"
  [[ "$site_db" =~ ^XtraPOS_Branch(_[0-9]{2,})?$ ]] || die "the site database must be XtraPOS_Branch or XtraPOS_Branch_<number>"

  mkdir -p /etc/xtrapos
  umask 077
  cat >"$ENV_FILE" <<EOF
ASPNETCORE_ENVIRONMENT='Public'
ASPNETCORE_URLS='http://127.0.0.1:$PORT'
DataProtection__KeyPath='$KEYS'
DataProtection__ApplicationName='XtraPOS.Public'
SqlServer__Server='$server,$port'
SqlServer__Database='$site_db'
SqlServer__User='$user'
SqlServer__Password='$password'
Passkey__RpId='$app'
Passkey__PublicBaseUrl='https://$app'
Passkey__Origins__0='https://$app'
Membership__PublicOrigin='https://$app'
CreditSales__Enabled='true'
CreditCollections__Enabled='true'
EOF
  chmod 600 "$ENV_FILE"
  umask 022
  password=""
}

# Receiving WhatsApp messages (customer verification, 25 December 2026). The App Secret is typed by the owner and not
# shown; the verify token is created here and shown once, to paste in Meta with the callback URL.
write_whatsapp() {
  local number phone_id secret verify next origin
  number="$(ask "WhatsApp number with country code, digits only" "972593676848")"
  [[ "$number" =~ ^[0-9]{8,15}$ ]] || die "number must be digits only"
  phone_id="$(ask "Phone Number ID" "1600253223165097")"
  [[ "$phone_id" =~ ^[0-9]{5,30}$ ]] || die "Phone Number ID must be digits only"
  secret="$(ask_secret "Meta App Secret (not shown)")"
  [[ "$secret" =~ ^[0-9a-fA-F]{32}$ ]] || die "the App Secret must be 32 letters and digits, copied from Meta: App settings, Basic"
  verify="$(od -An -N24 -tx1 /dev/urandom | tr -d ' \n')"
  next="$(mktemp "$ENV_FILE.XXXXXX")"
  chmod 600 "$next"
  { grep -vE '^WhatsApp__(BusinessNumber|PhoneNumberId|AppSecret|WebhookVerifyToken)=' "$ENV_FILE" || true; } >"$next"
  cat >>"$next" <<EOF
WhatsApp__BusinessNumber='$number'
WhatsApp__PhoneNumberId='$phone_id'
WhatsApp__AppSecret='$secret'
WhatsApp__WebhookVerifyToken='$verify'
EOF
  mv -f "$next" "$ENV_FILE"
  secret=""
  origin="$(sed -n "s/^Membership__PublicOrigin='\(.*\)'$/\1/p" "$ENV_FILE" | tail -n 1)"
  echo
  echo "Paste these two in Meta (WhatsApp > Configuration > Webhook), then subscribe to: messages"
  echo "Callback URL: ${origin:-https://app.vellpos.com}/api/membership/whatsapp/webhook"
  echo "Verify token: $verify"
  echo
}

write_central() {
  local server port user password database
  echo
  echo "The central database (the real one). Its address and name are yours to enter."
  server="$(ask "Central SQL server address" "69.30.235.148")"
  port="$(ask "Central SQL server port" "10173")"
  [[ "$port" =~ ^[0-9]{1,5}$ ]] || die "port must be a number"
  database="$(ask "Central database name" "XtraPOS_Central")"
  safe_name "$database" || die "database name looks wrong"
  user="$(ask "Central SQL user")"
  [[ -n "$user" ]] || die "SQL user is required"
  password="$(ask_secret "Central SQL password (not shown)")"
  (
    set -a
    # shellcheck disable=SC1090
    . "$ENV_FILE"
    set +a
    cd "$ROOT/current/api"
    export HOME="$SHARED"
    printf '%s\n' "$password" | runuser -u "$USER_NAME" -p -- dotnet XtraPOS.Api.dll \
      --write-public-central-connection --server "$server" --port "$port" --database "$database" --username "$user"
  ) || die "the central connection was not saved"
  password=""
}

write_platform() {
  local server port user password database
  echo
  echo "The vendor platform database (licenses, companies, devices). It is created on first start."
  echo "The SQL account needs CREATE DATABASE once."
  server="$(ask "Platform SQL server address" "69.30.235.148")"
  port="$(ask "Platform SQL server port" "10173")"
  [[ "$port" =~ ^[0-9]{1,5}$ ]] || die "port must be a number"
  database="$(ask "Platform database name" "XtraPOS_Platform")"
  safe_name "$database" || die "database name looks wrong"
  user="$(ask "Platform SQL user")"
  [[ -n "$user" && "$user" != *"'"* ]] || die "SQL user is required"
  password="$(ask_secret "Platform SQL password (not shown)")"
  [[ -f "$ENV_FILE" ]] || die "settings file not found: $ENV_FILE"
  umask 077
  grep -v -E '^Platform__(Server|Database|User|Password)=' "$ENV_FILE" >"$ENV_FILE.new" || true
  {
    printf "Platform__Server='%s,%s'\n" "$server" "$port"
    printf "Platform__Database='%s'\n" "$database"
    printf "Platform__User='%s'\n" "$user"
    printf "Platform__Password='%s'\n" "$password"
  } >>"$ENV_FILE.new"
  chmod 600 "$ENV_FILE.new"
  mv -f "$ENV_FILE.new" "$ENV_FILE"
  umask 022
  password=""
  echo "platform: saved in $ENV_FILE"
}

# The site signs each computer's license status with this private key (ECDSA P-256). It is created once,
# never leaves the server, and is never replaced: the computers carry the matching public key, so a new
# key would stop every computer. The public key is printed to paste into the program (LicenseSignature.cs).
license_key() {
  local key="$KEYS/license-signing.pem"
  command -v openssl >/dev/null 2>&1 || die "openssl is not installed"
  mkdir -p "$KEYS"
  if [[ -f "$key" ]]; then
    echo "license key: already exists, kept ($key)"
  else
    umask 077
    openssl ecparam -name prime256v1 -genkey -noout -out "$key"
    umask 022
    echo "license key: created ($key)"
  fi
  chown "$USER_NAME":"$USER_NAME" "$KEYS" "$key"
  chmod 700 "$KEYS"
  chmod 600 "$key"
  [[ -f "$ENV_FILE" ]] || die "settings file not found: $ENV_FILE"
  umask 077
  grep -v '^Platform__LicenseSigningKeyPath=' "$ENV_FILE" >"$ENV_FILE.new" || true
  printf "Platform__LicenseSigningKeyPath='%s'\n" "$key" >>"$ENV_FILE.new"
  chmod 600 "$ENV_FILE.new"
  mv -f "$ENV_FILE.new" "$ENV_FILE"
  umask 022
  echo
  echo "PUBLIC KEY (safe to share; send it to be built into the program):"
  openssl ec -in "$key" -pubout 2>/dev/null
}

# One setting in the environment file. The value never appears on the command line or the screen.
set_env() {
  local key="$1" value="$2"
  [[ "$value" != *"'"* && "$value" != *$'\n'* ]] || die "$key must not contain a single quote"
  umask 077
  grep -v "^$key=" "$ENV_FILE" >"$ENV_FILE.new" || true
  printf "%s='%s'\n" "$key" "$value" >>"$ENV_FILE.new"
  chmod 600 "$ENV_FILE.new"
  mv -f "$ENV_FILE.new" "$ENV_FILE"
  umask 022
}

# Enter keeps what is already saved. A secret is never shown, only whether it is saved.
keep_or_set() {
  local key="$1" prompt="$2" secret="${3:-}" value state="empty"
  grep -q "^$key='..*'" "$ENV_FILE" && state="saved"
  if [[ -n "$secret" ]]; then
    read -r -s -p "$prompt [$state, Enter = keep]: " value; echo >&2
  else
    read -r -p "$prompt [$state, Enter = keep]: " value
  fi
  [[ -z "$value" ]] || set_env "$key" "$value"
  value=""
}

# Subscription portal settings. Nothing opens for customers until: app-site.sh portal on
portal_settings() {
  [[ -f "$ENV_FILE" ]] || die "settings file not found: $ENV_FILE"
  grep -q '^Platform__Server=' "$ENV_FILE" || die "run first: app-site.sh platform"
  local S="Subscriptions__"
  grep -q "^${S}Enabled=" "$ENV_FILE" || set_env "${S}Enabled" "false"
  echo; echo "General"
  keep_or_set "${S}SupportPhone" "Support phone, digits with country code (970...)"
  keep_or_set "${S}AdminEmail" "Email for owner alerts"
  echo; echo "Lahza (live secret key; a test key is refused on this site)"
  keep_or_set "${S}Lahza__SecretKey" "Lahza secret key" secret
  echo; echo "Twilio Verify (6 digit service with WhatsApp and SMS)"
  keep_or_set "${S}Otp__AccountSid" "Twilio Account SID (AC...)"
  keep_or_set "${S}Otp__ApiKeySid" "Twilio API key SID (SK...)"
  keep_or_set "${S}Otp__ApiKeySecret" "Twilio API key secret" secret
  keep_or_set "${S}Otp__ServiceSid" "Verify service SID (VA...)"
  echo; echo "Google sign-in"
  keep_or_set "${S}Google__ClientId" "Google client ID"
  keep_or_set "${S}Google__ClientSecret" "Google client secret" secret
  echo; echo "Apple sign-in (put the .p8 file in $KEYS first, owned by $USER_NAME, mode 600)"
  keep_or_set "${S}Apple__ClientId" "Apple Services ID"
  keep_or_set "${S}Apple__TeamId" "Apple Team ID"
  keep_or_set "${S}Apple__KeyId" "Apple Key ID"
  keep_or_set "${S}Apple__PrivateKeyPath" "Path of the .p8 file"
  echo; echo "SQL server where a new Central customer gets a database"
  keep_or_set "${S}CentralHosting__Server" "SQL server address"
  keep_or_set "${S}CentralHosting__Port" "SQL server port"
  keep_or_set "${S}CentralHosting__User" "SQL user (create databases and logins only, not sa)"
  keep_or_set "${S}CentralHosting__Password" "SQL password" secret
  echo; echo "Reminder messages"
  keep_or_set "${S}Messaging__WhatsAppFrom" "Twilio WhatsApp sender (+...)"
  keep_or_set "${S}Messaging__SmsFrom" "Twilio SMS sender"
  local kind
  for kind in Subscribed Renewed Upgraded Expiring PaymentFailed; do
    keep_or_set "${S}Messaging__Templates__$kind" "Approved WhatsApp template for $kind (HX...)"
  done
  keep_or_set "${S}Messaging__SmtpHost" "SMTP host"
  keep_or_set "${S}Messaging__SmtpUser" "SMTP user"
  keep_or_set "${S}Messaging__SmtpPassword" "SMTP password" secret
  keep_or_set "${S}Messaging__EmailFrom" "Sender email"
  echo "portal: saved in $ENV_FILE. Check https://app.vellpos.com/vendor (summary), then: app-site.sh portal on"
}

# HSTS, CSP and anti-framing on the two pages that hold accounts and money. The shop screens are not changed.
portal_headers() {
  local snippet="/etc/nginx/snippets/vellpos-portal.conf" app="${1:-app.vellpos.com}" page backup old=""
  [[ -f "$SITE" ]] || die "nginx site not found: $SITE"
  mkdir -p "$(dirname "$snippet")"
  backup="$(mktemp)"; cp "$SITE" "$backup"
  [[ -f "$snippet" ]] && old="$(mktemp)" && cp "$snippet" "$old"
  {
    for page in account account/ vendor vendor/; do
      cat <<'EOF' | sed "s#PAGE#$page#"
location = /PAGE {
    add_header Strict-Transport-Security "max-age=31536000" always;
    add_header Content-Security-Policy "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self'; connect-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'" always;
    add_header X-Content-Type-Options "nosniff" always;
    add_header X-Frame-Options "DENY" always;
    add_header Referrer-Policy "strict-origin-when-cross-origin" always;
    add_header Cache-Control "no-cache" always;
    try_files /index.html =404;
}
EOF
    done
  } >"$snippet"
  if ! grep -q "include $snippet;" "$SITE"; then
    # Only the HTTPS block: its server_name line gets the include when that block has the certificate.
    awk -v name="server_name $app;" -v line="    include $snippet;" '
      /^[[:space:]]*server[[:space:]]*\{/ && !inside { inside = 1; depth = 0; buffer = "" }
      {
        if (!inside) { print; next }
        buffer = buffer $0 "\n"
        text = $0; depth += gsub(/\{/, "", text); text = $0; depth -= gsub(/\}/, "", text)
        if (depth == 0) {
          at = index(buffer, name)
          if (at && buffer ~ /ssl_certificate/) buffer = substr(buffer, 1, at + length(name)) line "\n" substr(buffer, at + length(name) + 1)
          printf "%s", buffer; inside = 0
        }
      }' "$backup" >"$SITE"
  fi
  if ! grep -q "include $snippet;" "$SITE" || ! nginx -t; then
    cat "$backup" >"$SITE"
    if [[ -n "$old" ]]; then cp "$old" "$snippet"; else rm -f "$snippet"; fi
    die "nginx was not changed; the previous configuration was restored"
  fi
  systemctl reload nginx
  echo "headers: active on https://$app/account and https://$app/vendor"
}

reset_vendor_keys() {
  local name="$1"
  [[ "$name" =~ ^[A-Za-z0-9._@-]{1,100}$ ]] || die "usage: vendor-keys-reset <username>"
  (
    set -a
    # shellcheck disable=SC1090
    . "$ENV_FILE"
    set +a
    cd "$ROOT/current/api"
    export HOME="$SHARED"
    runuser -u "$USER_NAME" -p -- dotnet XtraPOS.Api.dll "--reset-vendor-passkeys=$name"
  ) || die "the keys were not removed"
}

create_vendor() {
  local name="$1" password confirm
  [[ "$name" =~ ^[A-Za-z0-9._@-]{1,100}$ ]] || die "usage: vendor <username> (letters, digits, . _ @ -)"
  grep -q '^Platform__Server=' "$ENV_FILE" 2>/dev/null || die "run first: app-site.sh platform"
  password="$(ask_secret "Vendor password for $name, 12+ characters (not shown)")"
  confirm="$(ask_secret "Repeat the password")"
  [[ "$password" == "$confirm" ]] || die "the passwords do not match"
  [[ ${#password} -ge 12 ]] || die "the password must be at least 12 characters"
  confirm=""
  (
    set -a
    # shellcheck disable=SC1090
    . "$ENV_FILE"
    set +a
    cd "$ROOT/current/api"
    export HOME="$SHARED"
    printf '%s\n' "$password" | runuser -u "$USER_NAME" -p -- dotnet XtraPOS.Api.dll --create-vendor-user --username "$name"
  ) || die "the vendor account was not saved"
  password=""
  echo "Open https://app.vellpos.com/vendor"
}

write_unit() {
  cat >"$UNIT" <<EOF
[Unit]
Description=XtraPOS real site (app.vellpos.com)
After=network-online.target
Wants=network-online.target

[Service]
User=$USER_NAME
Group=$USER_NAME
WorkingDirectory=$ROOT/current/api
EnvironmentFile=$ENV_FILE
Environment=DOTNET_NOLOGO=1
ExecStart=/usr/bin/env dotnet $ROOT/current/api/XtraPOS.Api.dll
Restart=always
RestartSec=5
NoNewPrivileges=true
PrivateTmp=true
ProtectSystem=full
ReadWritePaths=$SHARED

[Install]
WantedBy=multi-user.target
EOF
  systemctl daemon-reload
}

# Copy the test-pos HTTPS server block exactly, changing only the name, the paths and the port.
copied_block() {
  local app="$1"
  nginx -T 2>/dev/null | awk -v host="$TEST_HOST" '
    BEGIN { depth = 0; inside = 0 }
    {
      line = $0
      if (!inside && line ~ /^[[:space:]]*server[[:space:]]*\{/) { inside = 1; buffer = ""; depth = 0 }
      if (inside) {
        buffer = buffer line "\n"
        opens = gsub(/\{/, "{", line); closes = gsub(/\}/, "}", line)
        depth += opens - closes
        if (depth == 0) {
          inside = 0
          if (index(buffer, "server_name " host ";") && index(buffer, "/opt/xtrapos-staging/current/web")) { printf "%s", buffer; exit }
        }
      }
    }' | sed \
      -e "s#server_name $TEST_HOST;#server_name $app;#" \
      -e "s#$TEST_HOST#$app#g" \
      -e "s#/opt/xtrapos-staging/#$ROOT/#g" \
      -e "s#127\.0\.0\.1:5088#127.0.0.1:$PORT#g" \
      -e "s#localhost:5088#127.0.0.1:$PORT#g" \
      -e '/listen[^;]*443/d' \
      -e '/^[[:space:]]*ssl_/d' \
      -e '/include \/etc\/letsencrypt/d' \
      -e '/http2 on;/d' \
      -e '0,/server[[:space:]]*{/s//server {\n    listen 80;\n    listen [::]:80;/'
}

fallback_block() {
  local app="$1"
  cat <<EOF
server {
    listen 80;
    listen [::]:80;
    server_name $app;
    root $ROOT/current/web;
    index index.html;
    client_max_body_size 20m;

    location = /release.json {
        default_type application/json;
        add_header Cache-Control "no-store";
        try_files /release.json =404;
    }

    location /api/ {
        proxy_pass http://127.0.0.1:$PORT;
        proxy_http_version 1.1;
        proxy_set_header Host \$host;
        proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto \$scheme;
        proxy_buffering off;
        proxy_read_timeout 600s;
    }

    location /health {
        proxy_pass http://127.0.0.1:$PORT;
    }

    location / {
        try_files \$uri \$uri/ /index.html;
    }
}
EOF
}

write_site() {
  local domain="$1" app="app.$1" block backup=""
  [[ "$domain" =~ ^[a-z0-9-]+(\.[a-z0-9-]+)*\.[a-z]{2,}$ ]] || die "domain looks wrong: $domain"
  if [[ -f "$SITE" ]] && grep -q "ssl_certificate" "$SITE"; then
    echo "nginx: $SITE already has a certificate; kept as is."
    return
  fi
  block="$(copied_block "$app" || true)"
  if [[ -z "$block" ]] || ! grep -q "server_name $app;" <<<"$block"; then
    echo "nginx: the test-pos block was not found; using the standard site layout."
    block="$(fallback_block "$app")"
  else
    echo "nginx: copied the test-pos rules for $app."
  fi
  [[ -f "$SITE" ]] && backup="$(mktemp)" && cp "$SITE" "$backup"
  {
    echo "# XtraPOS real site. Copied from test-pos; only name, paths and port changed."
    printf '%s\n\n' "$block"
    cat <<EOF
server {
    listen 80;
    listen [::]:80;
    server_name $domain www.$domain;
    return 301 https://$app\$request_uri;
}
EOF
  } >"$SITE"
  ln -sfn "$SITE" "$SITE_LINK"
  if ! nginx -t; then
    if [[ -n "$backup" ]]; then cp "$backup" "$SITE"; else rm -f "$SITE" "$SITE_LINK"; fi
    die "nginx configuration test failed; the previous configuration was restored"
  fi
  systemctl reload nginx
}

certificate() {
  local domain="$1" email="${2:-}"
  local names=(-d "app.$domain" -d "$domain" -d "www.$domain")
  if ! command -v certbot >/dev/null 2>&1; then
    echo "certbot is not installed. Run: apt install certbot python3-certbot-nginx"
    echo "then: sudo certbot --nginx -d app.$domain -d $domain -d www.$domain --redirect"
    return
  fi
  if [[ -n "$email" ]]; then
    certbot --nginx "${names[@]}" --non-interactive --agree-tos -m "$email" --redirect
  else
    certbot --nginx "${names[@]}" --redirect
  fi
}

health() {
  for _ in 1 2 3 4 5 6 7 8 9 10 11 12; do
    if curl -fsS "http://127.0.0.1:$PORT/health" >/dev/null 2>&1; then
      echo "health: ok"
      return 0
    fi
    sleep 2
  done
  echo "health: no answer yet. Logs: journalctl -u $SERVICE -n 80 --no-pager" >&2
  return 1
}

case "${1:-}" in
  install)
    archive="${2:-}"; domain="${3:-}"; email="${4:-}"
    [[ -n "$archive" && -n "$domain" ]] || die "usage: install <release.tar.gz> vellpos.com [certbot-email]"
    command -v dotnet >/dev/null 2>&1 || die "dotnet (ASP.NET Core 8 runtime) is not installed"
    command -v nginx >/dev/null 2>&1 || die "nginx is not installed"
    getent group "$USER_NAME" >/dev/null || groupadd --system "$USER_NAME"
    id "$USER_NAME" >/dev/null 2>&1 || useradd --system --gid "$USER_NAME" --home-dir "$ROOT" --shell /usr/sbin/nologin "$USER_NAME"
    usermod -g "$USER_NAME" "$USER_NAME"
    mkdir -p "$ROOT/releases" "$APP_DATA" "$KEYS"
    chown -R "$USER_NAME":"$USER_NAME" "$SHARED"
    chmod 700 "$APP_DATA" "$KEYS"
    unpack "$archive"
    [[ -f "$ENV_FILE" ]] && echo "settings: $ENV_FILE kept" || write_env "$domain"
    [[ -f "$APP_DATA/central-connection.json" ]] && echo "central: already saved" || write_central
    write_unit
    systemctl enable "$SERVICE" >/dev/null
    systemctl restart "$SERVICE"
    health || true
    write_site "$domain"
    certificate "$domain" "$email"
    echo "Open https://app.$domain"
    ;;
  update)
    archive="${2:-}"
    [[ -n "$archive" ]] || die "usage: update <release.tar.gz>"
    [[ -f "$UNIT" ]] || die "not installed yet; run install first"
    unpack "$archive"
    systemctl restart "$SERVICE"
    health
    ;;
  central)
    [[ -f "$UNIT" ]] || die "not installed yet; run install first"
    write_central
    systemctl restart "$SERVICE"
    health || true
    ;;
  whatsapp)
    [[ -f "$UNIT" ]] || die "not installed yet; run install first"
    write_whatsapp
    systemctl restart "$SERVICE"
    health || true
    ;;
  platform)
    [[ -f "$UNIT" ]] || die "not installed yet; run install first"
    write_platform
    systemctl restart "$SERVICE"
    health || true
    ;;
  license-key)
    [[ -f "$UNIT" ]] || die "not installed yet; run install first"
    license_key
    systemctl restart "$SERVICE"
    health || true
    ;;
  vendor)
    [[ -f "$UNIT" ]] || die "not installed yet; run install first"
    create_vendor "${2:-}"
    ;;
  portal)
    [[ -f "$UNIT" ]] || die "not installed yet; run install first"
    case "${2:-}" in
      "") portal_settings ;;
      on) grep -q '^Subscriptions__Lahza__SecretKey=' "$ENV_FILE" || die "run first: app-site.sh portal"; set_env Subscriptions__Enabled true ;;
      off) set_env Subscriptions__Enabled false ;;
      *) die "usage: portal [on|off]" ;;
    esac
    systemctl restart "$SERVICE"
    health || true
    ;;
  portal-headers)
    portal_headers "${2:-app.vellpos.com}"
    ;;
  vendor-keys-reset)
    [[ -f "$UNIT" ]] || die "not installed yet; run install first"
    reset_vendor_keys "${2:-}"
    ;;
  status)
    systemctl --no-pager status "$SERVICE" | head -n 12 || true
    readlink -f "$ROOT/current" || true
    [[ -f "$APP_DATA/central-connection.json" ]] && echo "central: saved" || echo "central: not saved"
    grep -q '^Platform__Server=' "$ENV_FILE" 2>/dev/null && echo "platform: configured" || echo "platform: not configured"
    grep -q '^WhatsApp__AppSecret=' "$ENV_FILE" 2>/dev/null && echo "whatsapp: configured" || echo "whatsapp: not configured"
    grep -q '^Platform__LicenseSigningKeyPath=' "$ENV_FILE" 2>/dev/null && echo "license key: configured" || echo "license key: not configured"
    grep -q "^Subscriptions__Enabled=.true." "$ENV_FILE" 2>/dev/null && echo "portal: open" || echo "portal: closed"
    ;;
  *)
    die "usage: install <release.tar.gz> vellpos.com [email] | update <release.tar.gz> | central | platform | vendor <name> | license-key | whatsapp | portal [on|off] | portal-headers | vendor-keys-reset <name> | status"
    ;;
esac
