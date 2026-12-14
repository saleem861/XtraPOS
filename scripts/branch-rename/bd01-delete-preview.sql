-- حذف الفرع المكرر القديم «Shop1P2» بالكود 10 (طلب المالك 14 ديسمبر 2026). الفرع الحقيقي هو الكود 03.
-- يُشغَّل على XtraPOS_Central ثم على كل قاعدة فرع محلية (فيها نسخة من جدول الفروع).
-- @Apply = 0: معاينة: يحذف داخل معاملة، يعرض ما حُذف من كل جدول، ثم يتراجع (لا يُحفظ شيء).
-- @Apply = 1: حذف وحفظ. أي خطأ يلغي كل شيء.
-- حماية: يتوقف إن كان للفرع 10 مبيعات أو جلسات صندوق في هذه القاعدة (يعني أنه ليس فرعاً فارغاً).
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON; SET ANSI_PADDING ON; SET ANSI_WARNINGS ON; SET ARITHABORT ON; SET CONCAT_NULL_YIELDS_NULL ON;
SET XACT_ABORT OFF;
DECLARE @Apply bit = 0;

IF DB_NAME() IN (N'master', N'model', N'msdb', N'tempdb', N'Shop1', N'Shop2', N'saleemPOSDB', N'swstore')
    THROW 50001, N'هذه قاعدة قديمة أو نظامية. شغّل السكربت على XtraPOS_Central أو قاعدة الفرع الجديدة فقط.', 1;
IF OBJECT_ID(N'dbo.Branches', N'U') IS NULL
    THROW 50002, N'لا يوجد dbo.Branches في هذه القاعدة.', 1;

SELECT DB_NAME() AS [القاعدة], BranchCode, BranchName, BranchType, IsActive, BranchID,
       CASE WHEN BranchCode = N'10' AND BranchName IN (N'Shop1P2', N'الفرع الاول', N'الفرع الاول (10)') THEN N'← سيُحذف' ELSE N'' END AS [الإجراء]
FROM dbo.Branches ORDER BY BranchCode;

DROP TABLE IF EXISTS #Target;
SELECT BranchID INTO #Target FROM dbo.Branches
WHERE BranchCode = N'10' AND BranchName IN (N'Shop1P2', N'الفرع الاول', N'الفرع الاول (10)');  -- المقارنة لا تفرّق بين الحروف الكبيرة والصغيرة

IF NOT EXISTS (SELECT 1 FROM #Target)
BEGIN
    SELECT N'لا يوجد فرع بالكود 10 في هذه القاعدة: لا شيء للحذف' AS [النتيجة], DB_NAME() AS [القاعدة];
    RETURN;
END;

DECLARE @Sales int = 0, @Sessions int = 0;
IF OBJECT_ID(N'dbo.Sales', N'U') IS NOT NULL SELECT @Sales = COUNT(*) FROM dbo.Sales WHERE BranchID IN (SELECT BranchID FROM #Target);
IF OBJECT_ID(N'dbo.POSCashSessions', N'U') IS NOT NULL SELECT @Sessions = COUNT(*) FROM dbo.POSCashSessions WHERE BranchID IN (SELECT BranchID FROM #Target);
IF @Sales > 0 OR @Sessions > 0
BEGIN
    SELECT N'توقف: للفرع 10 مبيعات أو جلسات صندوق هنا، فليس فارغاً. لم يُحذف شيء.' AS [النتيجة], @Sales AS [مبيعات], @Sessions AS [جلسات صندوق];
    RETURN;
END;

-- كل عمود ينتهي بـ BranchID يشير إلى الفرع (ما عدا جدول الفروع نفسه)
DROP TABLE IF EXISTS #Refs;
SELECT IDENTITY(int, 1, 1) AS Id, s.name AS SchemaName, t.name AS TableName, c.name AS ColumnName, CAST(0 AS int) AS Deleted, CAST(NULL AS nvarchar(2000)) AS LastError
INTO #Refs
FROM sys.columns AS c
JOIN sys.tables AS t ON t.object_id = c.object_id
JOIN sys.schemas AS s ON s.schema_id = t.schema_id
WHERE t.is_ms_shipped = 0 AND c.system_type_id = 36 AND c.name LIKE N'%BranchID' AND t.name <> N'Branches' AND t.name NOT LIKE N'%Backup%';  -- جداول النسخ الاحتياطية لا تُلمس

DECLARE @Failed nvarchar(4000) = NULL, @Pass int = 0, @Progress int, @Left int, @Id int, @Sql nvarchar(max), @N int;
BEGIN TRANSACTION;
-- سجلات الائتمان والحسابات append-only لها مشغّلات تمنع الحذف؛ تُعطَّل داخل المعاملة وتُعاد في النهاية
IF OBJECT_ID(N'dbo.TR_CustomerCreditLedger_AppendOnly', N'TR') IS NOT NULL DISABLE TRIGGER dbo.TR_CustomerCreditLedger_AppendOnly ON dbo.CustomerCreditLedger;
IF OBJECT_ID(N'dbo.TR_CreditAuditLog_AppendOnly', N'TR') IS NOT NULL DISABLE TRIGGER dbo.TR_CreditAuditLog_AppendOnly ON dbo.CreditAuditLog;

-- الحذف على عدة جولات حتى تُحذف الصفوف الأبناء قبل الآباء (لا تعطيل للقيود)
WHILE @Pass < 15
BEGIN
    SET @Pass += 1; SET @Progress = 0; SET @Id = 0;
    WHILE 1 = 1
    BEGIN
        SELECT TOP (1) @Id = Id, @Sql = N'DELETE FROM ' + QUOTENAME(SchemaName) + N'.' + QUOTENAME(TableName)
            + N' WHERE ' + QUOTENAME(ColumnName) + N' IN (SELECT BranchID FROM #Target);'
        FROM #Refs WHERE Id > @Id ORDER BY Id;
        IF @@ROWCOUNT = 0 BREAK;
        BEGIN TRY
            EXEC sys.sp_executesql @Sql;
            SET @N = @@ROWCOUNT;
            UPDATE #Refs SET Deleted += @N, LastError = NULL WHERE Id = @Id;
            SET @Progress += @N;
        END TRY
        BEGIN CATCH
            UPDATE #Refs SET LastError = ERROR_MESSAGE() WHERE Id = @Id;
            IF XACT_STATE() = -1 BEGIN SET @Failed = ERROR_MESSAGE(); BREAK; END;
        END CATCH;
    END;
    IF @Failed IS NOT NULL OR (@Progress = 0 AND NOT EXISTS (SELECT 1 FROM #Refs WHERE LastError IS NOT NULL)) BREAK;
    IF @Progress = 0 BREAK;
END;

IF @Failed IS NULL AND EXISTS (SELECT 1 FROM #Refs WHERE LastError IS NOT NULL)
    SELECT TOP (1) @Failed = N'تعذّر حذف صفوف من ' + TableName + N'.' + ColumnName + N': ' + LastError FROM #Refs WHERE LastError IS NOT NULL;

IF @Failed IS NULL
BEGIN
    BEGIN TRY
        DELETE FROM dbo.Branches WHERE BranchID IN (SELECT BranchID FROM #Target);
    END TRY
    BEGIN CATCH
        SET @Failed = N'تعذّر حذف صف الفرع: ' + ERROR_MESSAGE();
    END CATCH;
END;

SELECT TableName AS [الجدول], ColumnName AS [العمود], Deleted AS [صفوف حُذفت], LastError AS [خطأ]
FROM #Refs WHERE Deleted > 0 OR LastError IS NOT NULL ORDER BY TableName;

IF @Failed IS NOT NULL OR @Apply = 0
BEGIN
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    IF @Failed IS NOT NULL SELECT N'فشل وتم التراجع عن كل شيء' AS [النتيجة], @Failed AS [الخطأ];
    ELSE SELECT N'معاينة فقط: لم يُحذف شيء. للتنفيذ شغّل bd02-delete-apply.sql' AS [النتيجة], DB_NAME() AS [القاعدة];
END
ELSE
BEGIN
    IF OBJECT_ID(N'dbo.TR_CustomerCreditLedger_AppendOnly', N'TR') IS NOT NULL ENABLE TRIGGER dbo.TR_CustomerCreditLedger_AppendOnly ON dbo.CustomerCreditLedger;
    IF OBJECT_ID(N'dbo.TR_CreditAuditLog_AppendOnly', N'TR') IS NOT NULL ENABLE TRIGGER dbo.TR_CreditAuditLog_AppendOnly ON dbo.CreditAuditLog;
    COMMIT TRANSACTION;
    SELECT N'تم حذف الفرع 10' AS [النتيجة], DB_NAME() AS [القاعدة];
END;
