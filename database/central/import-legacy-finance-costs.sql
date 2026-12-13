-- استيراد استثنائي (المالك 13 ديسمبر 2026): التكاليف المتغيرة الفعلية من دفتر صندوق المخزن القديم (swstore)
-- إلى XtraPOS_Central.dbo.FinanceCostHistory، ليقدّر «تقرير الربح والخسارة» الأجور والرواتب والكهرباء من الفترة القريبة.
-- يُشغَّل على XtraPOS_Central بعد ترحيل 062، بدخول يقرأ swstore على نفس الخادم (نافذة READ WRITE). آمن للتكرار:
-- (Source, SourceRef) فريد، فالصف الموجود لا يُكرر.
-- لا يُستورد ما ليس مصروفاً تشغيلياً: مسحوبات المالكين، الديون، دفعات الموردين، الإيداعات. ولا البنود الثابتة
-- (إيجار، إنترنت، جوال، ضريبة): تُدخل في «التكاليف الثابتة» حتى لا تُحسب مرتين.

SET XACT_ABORT ON;
DECLARE @business uniqueidentifier = (SELECT TOP 1 BusinessID FROM dbo.Branches GROUP BY BusinessID ORDER BY COUNT(*) DESC);
DECLARE @from date = '2026-06-01';

;WITH legacy AS
(
    SELECT N'legacy:swstore.Budgets' AS Source, CAST(b.Serial AS nvarchar(100)) AS SourceRef, b.BudgetDate AS CostDate,
           LTRIM(RTRIM(b.BudgetDestination)) AS Dest, CAST(b.BudgetAmount AS decimal(19, 4)) AS Amount,
           CAST(CAST(b.Comments AS nvarchar(300)) AS nvarchar(300)) AS Note
    FROM swstore.dbo.Budgets AS b
    WHERE b.BudgetDate >= @from AND b.BudgetAmount > 0
      AND (b.BudgetDestination LIKE N'%رواتب%' OR b.BudgetDestination LIKE N'%متفرقات%' OR b.BudgetDestination LIKE N'%مواصلات%')
    UNION ALL
    SELECT N'legacy:swstore.OperatingExpenses', CAST(o.Serial AS nvarchar(100)), o.OPEXDate,
           LTRIM(RTRIM(o.OPEXDestination)), CAST(o.OPEXAmount AS decimal(19, 4)), CAST(CAST(o.Comments AS nvarchar(300)) AS nvarchar(300))
    FROM swstore.dbo.OperatingExpenses AS o
    WHERE o.OPEXDate >= @from AND o.OPEXAmount > 0 AND o.OPEXDestination IS NOT NULL
      AND o.OPEXDestination NOT LIKE N'%مسحوبات%'
      AND o.OPEXDestination NOT LIKE N'%نفقات شاربل%'
      AND o.OPEXDestination NOT LIKE N'%دين%'
      AND o.OPEXDestination NOT LIKE N'%ديون%'
      AND o.OPEXDestination NOT LIKE N'%ارباح%'
      AND o.OPEXDestination NOT LIKE N'%ايجار%'
      AND o.OPEXDestination NOT LIKE N'%انترنت%'
      AND o.OPEXDestination NOT LIKE N'فوا%ير%'
      AND o.OPEXDestination NOT LIKE N'فرواتير%'
      AND o.OPEXDestination NOT LIKE N'%جوال%'
      AND o.OPEXDestination NOT LIKE N'%ضريبة%'
),
classified AS
(
    SELECT Source, SourceRef, CostDate, Amount, Note, Dest,
           CASE
               WHEN Dest LIKE N'%رواتب%' OR Dest LIKE N'سلفة%' OR Dest LIKE N'عمل اضافي%' OR Dest LIKE N'مكافأة%' OR Dest LIKE N'%يومي%' THEN N'رواتب ويوميات'
               WHEN Dest LIKE N'شحن كهرباء%' THEN N'كهرباء'
               WHEN Dest LIKE N'%مواصلات%' OR Dest LIKE N'نقليات%' THEN N'مواصلات ونقل'
               ELSE N'مصاريف تشغيل متفرقة'
           END AS Category
    FROM legacy
)
INSERT INTO dbo.FinanceCostHistory (BusinessID, BranchID, CostDate, Category, Amount, Description, Source, SourceRef)
SELECT @business, NULL, c.CostDate, c.Category, c.Amount,
       LEFT(c.Dest + CASE WHEN NULLIF(c.Note, N'') IS NULL THEN N'' ELSE N' — ' + c.Note END, 400),
       c.Source, c.SourceRef
FROM classified AS c
WHERE NOT EXISTS (SELECT 1 FROM dbo.FinanceCostHistory AS h WHERE h.Source = c.Source AND h.SourceRef = c.SourceRef);

SELECT @@ROWCOUNT AS Imported;

SELECT CONVERT(char(7), CostDate, 120) AS Month, Category, COUNT(*) AS Rows, SUM(Amount) AS Amount
FROM dbo.FinanceCostHistory
GROUP BY CONVERT(char(7), CostDate, 120), Category
ORDER BY Month, Amount DESC;
