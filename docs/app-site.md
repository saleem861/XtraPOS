# الموقع الحقيقي app.xtrapos.uk (30 نوفمبر 2026)

## القرار

- الموقع الحقيقي `https://app.xtrapos.uk` على السيرفر الثابت `69.197.178.239` (سيرفر تطبيق الجرد القديم). `xtrapos.uk` و`www.xtrapos.uk` يحوّلان إليه.
- هو نفس تطبيق `test-pos` كاملاً، بالبيئة `Public` بدل `Staging`، على القواعد الحقيقية. `test-pos` يبقى موقع التجربة على قواعد التجربة.
- المتغيرات يدخلها المالك عند التفعيل: عنوان قاعدة المركز واسمها (وحسابها)، وعنوان خادم SQL وحسابه واسم قاعدة الموقع نفسه.

## الأجهزة

| الجهاز | ماذا يفتح |
|---|---|
| حاسوب جديد | شاشة الإعداد الأساسية، كما في test-pos (فرع مستقل / نقطة تابعة / إدارة مركزية)، ومعالج الإعداد، وبرنامج الفرع من `/downloads` |
| Android / iOS | نفس شاشة الإعداد، و«جهاز تابع» وحده مفعّل. ثم: «هل يتبع إدارة مركزية؟» ← عنوان المركز (الموقع نفسه) ← دخول مدير ← الفرع الأصيل ← رقم نقطة جديد واسم جديد ← دخول الموظف ← الجرد والنواقص على المركز مباشرة، بلا نسخ (`docs/central-host.md`) |

## ما تغيّر في الكود

- `Configuration/HostedSite.cs`: `IsHostedSite()` = Staging أو Public، و`IsPublicSite()`، والمواقع المعروفة (`app.xtrapos.uk`، `test-pos.sharbelfashion.com`).
- سلوك الموقع المستضاف صار لـ `IsHostedSite()`: العضوية، رؤوس nginx، اختيار قاعدة الفرع في الإعداد (`SetupService`، `BranchDestinationRouter`)، معالجة رفض صلاحية 229.
- حمايات التجربة بقيت لـ `Staging` وحده: أسماء قواعد التجربة، رفض المركز الحقيقي، بذور الكتالوج، سجل التشخيص، فرع التجربة الجديد.
- برنامج الفرع يقبل طلبات الموقعين (`BranchAgentLocalEndpoint`)، والتحديث من الموقعين (`PublishedRelease`).
- مثبّت برنامج الفرع يعرف الموقع الذي نُزّل منه من `Zone.Identifier` (يكتبه المتصفح مع الملف)، أو `--site`، وإلا test-pos كما كان. فيرتبط البرنامج بالموقع الصحيح.
- `--write-public-central-connection` (Public فقط): يحفظ اتصال المركز مشفّراً بعد التأكد أنها قاعدة مركز. `SyncEndpointStore` في Public يقرأ المركز منه حتى قبل إعداد قاعدة الموقع.
- الأجهزة التابعة: رأس `X-Device-Kind: Follower` يجعل `AuthService` و`PermissionService` يتعرفان على الجهاز من `CentralMobileDevices` على المركز؛ باقي الأجهزة كما هي.

## التشغيل

1. GoDaddy ← `xtrapos.uk` ← DNS: سجلات A لـ `@` و`www` و`app` ← `69.197.178.239` (احذف سجل الـ Parked لـ `@` وCNAME لـ `www` إن وُجدا).
2. نسخة احتياطية من قاعدة المركز (ترحيل 048).
3. على جهاز المالك: `pull-test-publish.ps1` المعتاد (يبني برنامج الفرع في `artifacts\branch-agent-downloads`)، ثم:
   ```powershell
   cd D:\Google\XtraPOS; powershell -ExecutionPolicy Bypass -File .\deploy\app-site\Publish-AppSite.ps1
   ```
4. على السيرفر بحساب المدير:
   ```bash
   sudo bash /tmp/xtrapos-app/app-site.sh install /tmp/xtrapos-app/release.tar.gz xtrapos.uk
   ```
   يسأل: خادم SQL ومنفذه وحسابه وكلمة مروره، واسم قاعدة الموقع (افتراضياً `XtraPOS_Branch_90`)، ثم عنوان قاعدة المركز ومنفذها واسمها (افتراضياً `XtraPOS_Central`) وحسابها. ينشئ: المستخدم `xtrapos-app`، `/opt/xtrapos-app`، `/etc/xtrapos/app.env` (للجذر فقط)، الخدمة `xtrapos-app` على `127.0.0.1:5095`، موقع nginx منسوخاً من قواعد test-pos (الاسم والمسارات والمنفذ فقط)، وشهادة certbot للأسماء الثلاثة.
5. التحديث لاحقاً: `Publish-AppSite.ps1 -Update` ثم `app-site.sh update ...`. تغيير قاعدة المركز: `app-site.sh central`.

لا يلمس `xtrapos-api.service` ولا `xtrapos-staging.service` ولا مواقعهما في nginx.
