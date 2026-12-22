#!/usr/bin/env bash
# يفتح التطبيق على محاكي ويصور الشاشة. إن وُجد APK الموقّع في الموقع يُجرَّب هو (يفحص ربط الموقع بالتطبيق كذلك).
set -euo pipefail
mkdir -p screens
signed="src/XtraPOS.Web/public/downloads/vellpos.apk"
if [ -f "$signed" ]; then apk="$signed"; else apk="$(find apk -name '*debug*.apk' | head -1)"; fi
echo "Testing $apk"
adb install "$apk"
# بلا شاشات الترحيب في Chrome.
adb shell am set-debug-app --persistent com.android.chrome
adb shell "echo 'chrome --disable-fre --no-default-browser-check --no-first-run' > /data/local/tmp/chrome-command-line"
sleep 10
adb shell pm verify-app-links --re-verify com.vellpos.app || true
sleep 10
adb shell pm get-app-links com.vellpos.app | tee screens/app-links.txt
adb shell am start -W -n com.vellpos.app/com.google.androidbrowserhelper.trusted.LauncherActivity
sleep 40
adb exec-out screencap -p > screens/start.png
adb shell dumpsys activity activities | grep -E "ResumedActivity" | tee screens/activity.txt
adb logcat -d | grep -iE "vellpos|TWA|digital.?asset|OriginVerif" > screens/log.txt || true
adb shell pidof com.android.chrome
grep -qiE "chrome|vellpos" screens/activity.txt
