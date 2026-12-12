#!/usr/bin/env bash
# One-time setup (and the way to refresh app-site.sh later) so Publish-AppSite.ps1 -Update can
# finish the update on its own, without the administrator's sudo password.
#
# Run as the administrator, after Publish-AppSite.ps1 copied app-site.sh to /tmp/xtrapos-app:
#   sudo bash /tmp/xtrapos-app/setup-auto-update.sh
#
# It installs:
#   /usr/local/lib/xtrapos/app-site.sh   root-owned copy of app-site.sh (the deploy user cannot change it)
#   /usr/local/sbin/xtrapos-app-update   runs only "app-site.sh update" on /tmp/xtrapos-app/release.tar.gz
#   /etc/sudoers.d/xtrapos-app-update    xtrapos-deploy may run that one command, no arguments, no password
# When app-site.sh itself changes in git, the wrapper refuses until this setup is run again.
set -euo pipefail

[[ "$(id -u)" -eq 0 ]] || { echo "run with sudo" >&2; exit 1; }
SRC="/tmp/xtrapos-app/app-site.sh"
LIB="/usr/local/lib/xtrapos"
WRAPPER="/usr/local/sbin/xtrapos-app-update"
RULE="/etc/sudoers.d/xtrapos-app-update"
DEPLOY_USER="xtrapos-deploy"

[[ -f "$SRC" ]] || { echo "missing $SRC; run Publish-AppSite.ps1 first" >&2; exit 1; }
id "$DEPLOY_USER" >/dev/null

install -d -o root -g root -m 755 "$LIB"
install -o root -g root -m 755 "$SRC" "$LIB/app-site.sh"

cat > "$WRAPPER.new" <<'EOF'
#!/usr/bin/env bash
# Installed by setup-auto-update.sh. Takes no arguments: updates the site from the uploaded release.
set -euo pipefail
[[ $# -eq 0 ]] || { echo "xtrapos-app-update takes no arguments" >&2; exit 2; }
LIB_SCRIPT="/usr/local/lib/xtrapos/app-site.sh"
UPLOAD="/tmp/xtrapos-app"
if [[ -f "$UPLOAD/app-site.sh" ]] && ! cmp -s "$UPLOAD/app-site.sh" "$LIB_SCRIPT"; then
  echo "AUTO_UPDATE_SCRIPT_CHANGED: app-site.sh changed. The administrator runs once:" >&2
  echo "  sudo bash $UPLOAD/setup-auto-update.sh" >&2
  exit 3
fi
[[ -f "$UPLOAD/release.tar.gz" && ! -L "$UPLOAD/release.tar.gz" ]] || { echo "no release at $UPLOAD/release.tar.gz" >&2; exit 1; }
work="$(mktemp -d /root/xtrapos-app-update.XXXXXX)"
trap 'rm -rf "$work"' EXIT
cp -- "$UPLOAD/release.tar.gz" "$work/release.tar.gz"
bash "$LIB_SCRIPT" update "$work/release.tar.gz"
EOF
chown root:root "$WRAPPER.new"
chmod 755 "$WRAPPER.new"
mv -f "$WRAPPER.new" "$WRAPPER"

printf '%s ALL=(root) NOPASSWD: %s ""\n' "$DEPLOY_USER" "$WRAPPER" > "$RULE.new"
chmod 440 "$RULE.new"
visudo -cf "$RULE.new" >/dev/null
mv -f "$RULE.new" "$RULE"

echo "auto-update: ready ($DEPLOY_USER may run: sudo -n $WRAPPER)"
