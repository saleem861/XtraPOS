# خادم المركز والموبايل «الجهاز التابع» (الملاحظة 21، 30 نوفمبر 2026)

> **30 نوفمبر:** الموقع الحقيقي هو `app.xtrapos.uk` (`docs/app-site.md`). الأجهزة التابعة تعمل داخله بنفس النقاط أدناه، وقاعدة المركز هي التي أُدخلت عند تفعيل الموقع. وضع «خادم المركز المستقل» (`--central-host`) يبقى خياراً اختيارياً.

## الفكرة

الموبايل لا يتصل بقاعدة البيانات، ولا يُنسخ إليه شيء. يفتح عنوان HTTPS لخادم XtraPOS يعمل بوضع «مركز» (`--central-host`)، كما كان التطبيق القديم يفتح `api.sharbelfashion.com`:

```
الموبايل  →  HTTPS  →  خادم المركز (app.xtrapos.uk ← xtrapos-central.service على 69.197.178.239)  →  SQL (CloudClusters)  →  قاعدة المركز
```

- خادم المركز بلا قاعدة فرع. الجرد والنواقص وتقرير الجرد تعمل بنفس نقاط `/api/inventory` و`/api/shortages`، وهي أصلاً على المركز (المركز مرجع الكمية).
- الجرد يُثبَّت على المركز بالفارق، والترحيل في الخلفية (`InventoryFinalizeWorker` يعمل على خادم المركز أيضاً). الفرع الأصيل يأخذ الفارق في أول مزامنة بالإضافة، لا بالمطابقة.
- المستخدمون وأدوارهم وصلاحياتهم ووصولهم للفروع من قاعدة المركز (المركز مرجع المستخدمين).

## الإعداد الأول (متغيرات يدخلها المستخدم)

الموقع ثابت: `https://app.xtrapos.uk` على السيرفر `69.197.178.239` (نفس سيرفر التطبيق القديم)، و`xtrapos.uk` و`www.xtrapos.uk` يحوّلان إليه. يفتحه الحاسوب والموبايل معاً. المتغيرات فقط: عنوان قاعدة المركز واسمها (وحساب الدخول إليها). شاشة «إعداد XtraPOS مركزي» تظهر عند أول فتح للعنوان:

| الحقل | مثال |
|---|---|
| رمز الإعداد | يطبعه `central-host.sh install` أو `new-token`. لمرة واحدة |
| عنوان خادم قاعدة البيانات | `69.30.235.148` |
| المنفذ | `10173` |
| اسم قاعدة المركز | `XtraPOS_Central` (أي اسم، بشرط أن تكون قاعدة مركز لا قاعدة فرع) |
| مستخدم قاعدة البيانات وكلمة مروره | حساب SQL |

- «اختبار الاتصال وحفظ» يفتح القاعدة، ويتأكد أنها قاعدة مركز (فيها `Branches` و`Users` و`BranchStockSnapshots` و`CentralPosRegistry`، وليس فيها `Sales` أو `Devices`)، ويطبّق ترحيلات المركز (048 يضيف `CentralMobileDevices` فقط)، ثم يحفظ. العنوان العام يُحفظ تلقائياً من عنوان الطلب.
- يُحفظ الاتصال في `/opt/xtrapos-central/shared/data/central-connection.json`، وكلمة المرور مشفّرة بمفاتيح `shared/keys`.
- التغيير لاحقاً: «تغيير إعداد قاعدة المركز» بدخول مدير مركز (`System.Administer`)، أو رمز جديد بـ `central-host.sh new-token`.

## مسار الموبايل

1. أي جهاز غير مربوط يفتح الموقع (حاسوب أو موبايل) يبدأ بـ«جهاز تابع»: «هل يتبع إدارة مركزية؟». النظام يتعرف على Android وiOS (`centralHost/mobile.ts`) ليسمّي الجهاز «موبايل N»، والحاسوب «حاسوب N». زر «إعدادات الموقع» يعرض العنوان ورمز QR وتغيير إعداد القاعدة.
2. **نعم:** عنوان المركز ← دخول مدير (`System.Administer` أو `Devices.ManageAll`) ← «الفرع الأصيل» ببطاقات (الفعالة غير المخازن، بلا تكرار أسماء: الصف الذي أرسل آخر نسخة) ← رقم نقطة جديد من `CentralPosRegistry` (لا يتكرر مع أي نقطة بيع) واسم جديد (افتراضياً «موبايل N») ← «إنهاء الإعداد».
3. يُحفظ على الموبايل رقم الجهاز ورمزه فقط (`xtrapos.centralHost.device`). ثم دخول الموظف: يجب أن يكون له وصول للفرع الأصيل (أو صف مكرر بنفس الاسم). إن كانت كلمة مروره تحتاج تغييراً: يغيّرها من جهاز الفرع أولاً.
4. بعد الدخول: «الجرد والنواقص» كاملة على المركز.
5. **لا يتبع:** عنوان الفرع على الشبكة ثم الانتقال إليه. يحتاج أن تفتح خدمة الفرع على الشبكة بشهادة HTTPS — **المرحلة التالية**؛ خدمة الفرع اليوم على `127.0.0.1` فقط.

## ما لا يعمل بعد على الموبايل

- أدوات «معالجة الأصناف» التي تقرأ كتالوج الفرع المحلي (التصنيف، «كمية صنف»، التصحيح من التقرير): ترجع «هذه الأداة تعمل من جهاز الفرع حالياً».
- البيع من الموبايل: يحتاج جداول بيع على المركز وترحيلها إلى الفرع كفروق. مرحلة لاحقة.

## النقاط

| النقطة | الوصف |
|---|---|
| `GET /api/setup/status` | `{status: "CentralHost"}`، فتفتح الواجهة `CentralHostApp` |
| `GET /api/central-host/status` | `configured`، `publicOrigin`، `databaseName`، `setupTokenPending` |
| `POST /api/central-host/setup` | الإعداد الأول (رمز) أو التغيير (مدير مركز). 5 محاولات خاطئة توقف 5 دقائق |
| `POST /api/central-host/pairing` | دخول مدير ← الفروع والرقم التالي ورمز ربط 10 دقائق |
| `POST /api/central-host/devices` | تسجيل الموبايل: معاملة واحدة في `CentralPosRegistry` و`CentralMobileDevices` |
| `GET /api/central-host/devices/current` | تحقق الجهاز (`X-Device-Id`، `X-Device-Token`) |
| `POST /api/central-host/auth/login` / `GET /auth/me` / `POST /auth/logout` | دخول الموظف بالكوكي نفسه `XtraPOS.Auth` |

`AuthService.GetCurrentAsync` و`GetPosDeviceContextAsync` و`PermissionService.GetPermissionCodesAsync` تُحال إلى `CentralHostIdentity` في هذا الوضع، فتعمل نقاط الجرد والنواقص كما هي. `InventoryCountService.OpenLocalAsync` يرفض (409) بدل فتح قاعدة فرع غير موجودة.

## التشغيل على الخادم

من جهاز المالك (بعد الدمج و`git pull`):

```powershell
cd D:\Google\XtraPOS; powershell -ExecutionPolicy Bypass -File .\deploy\central-host\Publish-CentralHost.ps1
```

ثم على الخادم بحساب المدير:

```bash
sudo bash /tmp/xtrapos-central/central-host.sh install /tmp/xtrapos-central/release.tar.gz xtrapos.uk
```

- قبلها في GoDaddy (DNS لـ `xtrapos.uk`): سجلات A لـ `@` و`www` و`app` تشير إلى `69.197.178.239` (احذف سجل A الافتراضي لـ `@` وCNAME لـ `www` إن وُجدا). ونسخة احتياطية من قاعدة المركز (ترحيل 048).
- السكربت: مستخدم نظام `xtrapos-central`، خدمة `xtrapos-central.service` على `127.0.0.1:5090`، موقع nginx منفصل `/etc/nginx/sites-available/xtrapos-central` (`app.xtrapos.uk`، وتحويل `xtrapos.uk` و`www`)، شهادة certbot للثلاثة، ورمز الإعداد.
- لا يلمس `xtrapos-api.service` ولا `xtrapos-staging.service`، ولا يفتح SQL، ولا يكتب كلمة مرور قاعدة.
- التحديث: `Publish-CentralHost.ps1 -Update` ثم `central-host.sh update ...`.
