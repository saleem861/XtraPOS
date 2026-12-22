# تطبيق أندرويد VELLPOS

غلاف (Trusted Web Activity) يفتح `https://app.vellpos.com/?apk=1` في متصفح الهاتف (Chrome) بلا شريط عنوان. البصمة والكاميرا والعمل بلا اتصال
تعمل كما في الموقع، وكل تعديل على الموقع يصل التطبيق دون APK جديد. سلوك البداية في `src/XtraPOS.Web/src/membership/androidApp.ts`.

- الحزمة: `com.vellpos.app` (لا تتغير أبداً بعد التوزيع).
- الموقع يعترف بالتطبيق في `src/XtraPOS.Web/public/.well-known/assetlinks.json` ببصمة مفتاح التوقيع. إن لم تطابق يظهر شريط العنوان.
- عند النشر على Google Play: إما رفع المفتاح نفسه إلى Play App Signing، أو إضافة بصمة مفتاح Play إلى الملف نفسه.
- التنزيل: `https://app.vellpos.com/downloads/vellpos.apk`.

## APK جديد (نادراً: الاسم أو الأيقونة أو إصدار أندرويد المستهدف)

1. زد `versionCode` و`versionName` في `app/build.gradle`، ورقم `?apk=` في `AndroidManifest.xml`.
2. يبني `.github/workflows/android.yml` نسخة بلا توقيع (في مسودة release باسم `VELLPOS Android unsigned`) ويفتحها على محاكي.
3. وقّعها بالمفتاح المحفوظ خارج المستودع (المستودع عام، لا يُرفع المفتاح ولا كلمة سره):
   `zipalign -p 4 app-release-unsigned.apk aligned.apk` ثم `apksigner sign --ks vellpos-upload.jks --out vellpos.apk aligned.apk`.
4. ضع الناتج في `src/XtraPOS.Web/public/downloads/vellpos.apk`.

ضياع المفتاح يعني أن الهواتف التي عليها التطبيق لا تستطيع تحديثه، وعليها حذفه وتنزيله من جديد.
