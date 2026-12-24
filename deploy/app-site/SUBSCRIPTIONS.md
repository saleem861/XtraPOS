# بوابة الاشتراك والدفع والترخيص

العميل: `https://app.vellpos.com/account` · المالك وموظفو المبيعات: `https://app.vellpos.com/vendor`

البوابة مغلقة افتراضياً (`Subscriptions__Enabled=false`): لا تسجيل ولا دفع ولا مهام خلفية. التراخيص الحالية تعمل كما هي.
كل البيانات في قاعدة المنصّة `XtraPOS_Platform` (ترحيل `005_Subscriptions`، إضافة فقط). لا تتغير قواعد المحلات.

## ما يلزم من كل خدمة

| الخدمة | المطلوب | أين يُدخل عند المزود |
|---|---|---|
| Lahza | المفتاح السري الحي `sk_live_…` | Webhook: `https://app.vellpos.com/api/payments/lahza/webhook` |
| Twilio Verify | Account SID، API Key SID وSecret، وVerify Service SID (رمز 6 أرقام، واتساب وSMS) | مرسل واتساب باسم Vellpos مربوط بالخدمة |
| Google | Client ID وSecret (Web application) | Redirect URI: `https://app.vellpos.com/api/account/oauth/google/callback` |
| Apple | Services ID، Team ID، Key ID، وملف `.p8` | Return URL: `https://app.vellpos.com/api/account/oauth/apple/callback` |
| خادم SQL للباقات المركزية | حساب بصلاحية `dbcreator` و`ALTER ANY LOGIN` فقط، لا `sa` | — |
| رسائل التذكير | مرسل Twilio أو SMTP، وقوالب واتساب معتمدة | — |

```sql
CREATE LOGIN vellpos_provision WITH PASSWORD = '…';
ALTER SERVER ROLE dbcreator ADD MEMBER vellpos_provision;
GRANT ALTER ANY LOGIN TO vellpos_provision;
```

ملف `.p8` يُنسخ إلى `/opt/xtrapos-app/shared/keys/` بملكية `xtrapos-app` وصلاحية 600.

## التشغيل على الخادم (بالترتيب)

```bash
# 1) نسخة احتياطية من قاعدة XtraPOS_Platform، ثم نشر النسخة (البوابة تبقى مغلقة)
sudo bash app-site.sh portal            # المفاتيح: تُكتب مخفية وتُحفظ في /etc/xtrapos/app.env (root فقط). Enter = إبقاء المحفوظ
sudo bash app-site.sh portal-headers    # HSTS وCSP ومنع التضمين على /account و/vendor، مع رجوع تلقائي إن رفضها nginx
# 2) في /vendor: «الأمان» ← مفتاحا حماية، ثم «الباقات» ← الأسعار، ثم «الملخص» ← لا شيء ناقص
sudo bash app-site.sh portal on         # فتح البوابة
sudo bash app-site.sh portal off        # إغلاقها فوراً؛ التراخيص والبيانات تبقى
sudo bash app-site.sh vendor-keys-reset <name>   # لمن أضاع كل مفاتيحه
```

## التجربة المحلية بلا حسابات حقيقية

`node tests/sandbox/fake-providers.mjs` (Twilio وLahza وهميان، رمز الدخول 246810) و`node tests/sandbox/site.mjs` (بديل nginx بترويسات الحماية نفسها) مع API في بيئة `Staging` وعناوين
`Subscriptions__Otp__BaseUrl` و`Subscriptions__Lahza__BaseUrl` على `http://127.0.0.1:5790`. الموقع الحقيقي (`Public`) يتجاهل هذه العناوين ويرفض مفاتيح `sk_test`، وغيره يرفض `sk_live`.

## قواعد لا تتغير

- السعر من الخادم فقط، ولقطته محفوظة في الطلب. عنوان العودة من الدفع لا يعني نجاحاً: القرار من جواب Lahza المباشر (`verify`) مع تطابق المرجع والمبلغ والعملة والطلب والبيئة.
- الإشعار يُحفظ قبل الرد عليه، ويعالَج مرة واحدة. ترخيص واحد لكل طلب، يفرضه قيد في قاعدة البيانات.
- أي فرق ← «تحتاج مراجعة» في صفحة المالك، بلا ترخيص وبلا رفض صامت.
- لا بطاقات ولا CVV في VellPOS، ولا خصم تلقائي.
- انتهاء الاشتراك أو إيقافه لا يحذف بيانات. مهلة العمل بلا إنترنت 7 أيام كما هي.
