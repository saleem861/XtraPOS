-- إعادة تسمية الفروع (طلب المالك 14 ديسمبر 2026): Shop1P2 ← «الفرع الاول»، Shop2 ← «الفرع الثاني»، Store ← «المخزن».
-- يُشغَّل على كل قاعدة بالترتيب: XtraPOS_Central أولاً، ثم قاعدة كل فرع المحلية (Shop1P2، Shop2، المخزن).
-- @Apply = 0: معاينة فقط. ينفّذ التغيير داخل معاملة ويعرض النتيجة ثم يتراجع عنها (لا يُحفظ شيء).
-- @Apply = 1: تنفيذ وحفظ. كله في معاملة واحدة: أي خطأ يلغي كل شيء.
-- ما يفعله:
--   1) dbo.Branches: كل صف اسمه القديم بالضبط ← الاسم الجديد نفسه، مهما كان كوده. للفرع الواحد أكثر من صف (BranchID قديم وجديد)،
--      والتقارير (الجوارير، أخطاء الحسابات، الجرد، الميزانيات، النفقات، التحويلات) تجمع الصفوف بالاسم، فيجب أن تحمل كلها الاسم الجديد.
--      كل صف فيه الاسم القديم ضمن اسم أطول يُستبدل فيه الاسم ككلمة في الخطوة 2.
--   2) كل عمود نصي في كل جدول: يستبدل الاسم القديم ككلمة كاملة فقط (Store داخل StoreRoom لا يتغير، Shop1 لا يتغير).
--      يشمل أخطاء حسابات الموظفين (EmployeeCashErrors وإجراءاتها) والجوارير والجرد والنواقص والميزانيات والنفقات وجهاتها والتحويلات النقدية والمخزنية.
--   3) لا يلمس: أرشيف النظام القديم (Legacy*) لأن Shop2 هناك اسم قاعدة قديمة، طوابير المزامنة، بيانات الأصناف والزبائن والموردين والمستخدمين،
--      وأعمدة الأكواد والمفاتيح وJSON وأسماء القواعد والإعدادات (LegacyItemSpeedSource = Shop2 اسم قاعدة قديمة). تظهر في المعاينة كـ «تخطٍّ» مع السبب.
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON; SET ANSI_PADDING ON; SET ANSI_WARNINGS ON; SET ARITHABORT ON; SET CONCAT_NULL_YIELDS_NULL ON;
SET XACT_ABORT OFF;
DECLARE @Apply bit = 1;

IF DB_NAME() IN (N'master', N'model', N'msdb', N'tempdb', N'Shop1', N'Shop2', N'saleemPOSDB', N'swstore')
    THROW 50001, N'هذه قاعدة قديمة أو نظامية. شغّل السكربت على XtraPOS_Central أو قاعدة الفرع الجديدة فقط.', 1;
IF OBJECT_ID(N'dbo.Branches', N'U') IS NULL
    THROW 50002, N'لا يوجد dbo.Branches في هذه القاعدة.', 1;

DECLARE @Map TABLE (OldName nvarchar(50) NOT NULL, NewName nvarchar(100) NOT NULL);
INSERT INTO @Map VALUES
    (N'Shop1P2', N'الفرع الاول'),
    (N'Shop2', N'الفرع الثاني'),
    (N'Store', N'المخزن');

SELECT N'قبل' AS [المرحلة], DB_NAME() AS [القاعدة], BranchCode, BranchName, BranchType, IsActive FROM dbo.Branches ORDER BY BranchCode;

DROP TABLE IF EXISTS #Cols;
DROP TABLE IF EXISTS #Hits;
CREATE TABLE #Cols (Id int IDENTITY PRIMARY KEY, SchemaName sysname, TableName sysname, ColumnName sysname, MaxChars int, Skip nvarchar(200) NULL);
CREATE TABLE #Hits (TableName nvarchar(300), ColumnName sysname, OldName nvarchar(50), NewName nvarchar(100), Action nvarchar(200),
    RowsFound int, Replacements int NULL, RowsTooLong int NULL, Sample nvarchar(200) NULL);

INSERT INTO #Cols (SchemaName, TableName, ColumnName, MaxChars, Skip)
SELECT s.name, t.name, c.name,
       CASE WHEN c.max_length = -1 THEN 2147483647 WHEN ty.name IN (N'nvarchar', N'nchar') THEN c.max_length / 2 ELSE c.max_length END,
       CASE
           WHEN t.name LIKE N'%Backup%' THEN N'جدول نسخة احتياطية'
           WHEN t.name IN (N'DatabaseSchemaHistory', N'AiActivityLog') THEN N'سجل الترحيلات أو سجل المساعد (نص تاريخي)'
           WHEN t.name LIKE N'Legacy%' THEN N'أرشيف النظام القديم (Shop2 فيه اسم قاعدة قديمة)'
           WHEN t.name LIKE N'%Sync%' OR t.name LIKE N'%Outbox%' OR t.name LIKE N'%Inbox%' OR t.name LIKE N'%Queue%'
                OR t.name LIKE N'%Migration%' OR t.name = N'SchemaVersions' OR t.name LIKE N'%Import%' THEN N'مزامنة/ترحيل/سجل استيراد'
           WHEN (t.name LIKE N'Item%' AND t.name NOT LIKE N'%Inventory%' AND t.name NOT LIKE N'%Stock%')
                OR t.name LIKE N'Customer%' OR t.name LIKE N'Supplier%' OR t.name LIKE N'Provider%'
                OR t.name LIKE N'User%' OR t.name IN (N'Employees', N'EmployeeProfiles')
                THEN N'بيانات أساسية (أصناف/زبائن/موردين/مستخدمين)'
           WHEN c.name LIKE N'%Code%' OR c.name LIKE N'%Database%' OR c.name LIKE N'%Catalog%' OR c.name LIKE N'%SourceDb%'
                OR c.name LIKE N'%Legacy%' OR c.name LIKE N'%Hash%' OR c.name LIKE N'%Password%' OR c.name LIKE N'%Token%'
                OR c.name LIKE N'%Key%' OR c.name LIKE N'%Json%' OR c.name LIKE N'%Payload%' OR c.name LIKE N'%Login%'
                OR c.name LIKE N'%Phone%' OR c.name LIKE N'%Barcode%' OR c.name IN (N'SettingValue', N'Value', N'BranchType')
                THEN N'عمود كود/مفتاح/إعداد'
           WHEN ty.name IN (N'varchar', N'char') AND COLLATIONPROPERTY(c.collation_name, 'CodePage') <> 1256 THEN N'varchar لا يحمل العربية'
       END
FROM sys.columns AS c
JOIN sys.tables AS t ON t.object_id = c.object_id
JOIN sys.schemas AS s ON s.schema_id = t.schema_id
JOIN sys.types AS ty ON ty.user_type_id = c.system_type_id AND ty.system_type_id = ty.user_type_id
WHERE t.is_ms_shipped = 0 AND c.is_computed = 0 AND ty.name IN (N'nvarchar', N'nchar', N'varchar', N'char')
  AND (c.max_length = -1 OR c.max_length >= 5);

DECLARE @Failed nvarchar(4000) = NULL, @Where nvarchar(400) = N'';
BEGIN TRANSACTION;
BEGIN TRY
    -- 1) جدول الفروع
    SET @Where = N'dbo.Branches';
    UPDATE b
    SET BranchName = m.NewName,
        UpdatedAt = SYSUTCDATETIME()
    FROM dbo.Branches AS b
    JOIN @Map AS m ON LTRIM(RTRIM(b.BranchName)) = m.OldName COLLATE Latin1_General_CI_AS;
    INSERT INTO #Hits (TableName, ColumnName, OldName, NewName, Action, RowsFound, Replacements)
    VALUES (N'dbo.Branches', N'BranchName', N'*', N'*', N'كل صفوف الاسم القديم ← الاسم الجديد', @@ROWCOUNT, NULL);

    -- 2) بقية الأعمدة النصية
    DECLARE @Id int = 0, @Schema sysname, @Table sysname, @Col sysname, @Max int, @Skip nvarchar(200), @Full nvarchar(300), @Q nvarchar(300);
    DECLARE @Old nvarchar(50), @New nvarchar(100), @Pat nvarchar(100), @Sql nvarchar(max), @Found int, @Sample nvarchar(200), @Long int, @Done int, @N int;
    WHILE 1 = 1
    BEGIN
        SELECT TOP (1) @Id = Id, @Schema = SchemaName, @Table = TableName, @Col = ColumnName, @Max = MaxChars, @Skip = Skip
        FROM #Cols WHERE Id > @Id ORDER BY Id;
        IF @@ROWCOUNT = 0 BREAK;
        SET @Full = QUOTENAME(@Schema) + N'.' + QUOTENAME(@Table);
        SET @Q = N't.' + QUOTENAME(@Col);

        DECLARE m CURSOR LOCAL FAST_FORWARD FOR SELECT OldName, NewName FROM @Map;
        OPEN m;
        FETCH NEXT FROM m INTO @Old, @New;
        WHILE @@FETCH_STATUS = 0
        BEGIN
            SET @Where = @Full + N'.' + QUOTENAME(@Col) + N' ← ' + @Old;
            SET @Pat = N'%[^a-z0-9_]' + LOWER(@Old) + N'[^a-z0-9_]%';
            SET @Sql = N'SELECT @found = COUNT(*), @sample = LEFT(MIN(CAST(' + @Q + N' AS nvarchar(max))), 200) FROM ' + @Full + N' AS t
                WHERE ' + @Q + N' IS NOT NULL AND PATINDEX(@pat, (N''|'' + CAST(' + @Q + N' AS nvarchar(max)) + N''|'') COLLATE Latin1_General_CI_AS) > 0;';
            EXEC sp_executesql @Sql, N'@pat nvarchar(100), @found int OUTPUT, @sample nvarchar(200) OUTPUT', @Pat, @Found OUTPUT, @Sample OUTPUT;

            IF @Found > 0
            BEGIN
                SET @Done = NULL; SET @Long = NULL;
                IF @Skip IS NULL
                BEGIN
                    SET @Done = 0;
                    SET @Sql = N'UPDATE t SET ' + QUOTENAME(@Col) + N' = STUFF(' + @Q + N', p.pos, LEN(@old), @new)
                        FROM ' + @Full + N' AS t
                        CROSS APPLY (SELECT PATINDEX(@pat, (N''|'' + CAST(' + @Q + N' AS nvarchar(max)) + N''|'') COLLATE Latin1_General_CI_AS) AS pos) AS p
                        WHERE ' + @Q + N' IS NOT NULL AND p.pos > 0 AND LEN(' + @Q + N') - LEN(@old) + LEN(@new) <= @max;';
                    WHILE 1 = 1
                    BEGIN
                        EXEC sp_executesql @Sql, N'@pat nvarchar(100), @old nvarchar(50), @new nvarchar(100), @max int', @Pat, @Old, @New, @Max;
                        SET @N = @@ROWCOUNT;
                        IF @N = 0 BREAK;
                        SET @Done += @N;
                    END;
                    SET @Sql = N'SELECT @long = COUNT(*) FROM ' + @Full + N' AS t
                        WHERE ' + @Q + N' IS NOT NULL AND PATINDEX(@pat, (N''|'' + CAST(' + @Q + N' AS nvarchar(max)) + N''|'') COLLATE Latin1_General_CI_AS) > 0;';
                    EXEC sp_executesql @Sql, N'@pat nvarchar(100), @long int OUTPUT', @Pat, @Long OUTPUT;
                END;
                INSERT INTO #Hits (TableName, ColumnName, OldName, NewName, Action, RowsFound, Replacements, RowsTooLong, Sample)
                VALUES (@Full, @Col, @Old, @New, ISNULL(N'تخطٍّ: ' + @Skip, N'استبدال'), @Found, @Done, NULLIF(@Long, 0), @Sample);
            END;
            FETCH NEXT FROM m INTO @Old, @New;
        END;
        CLOSE m; DEALLOCATE m;
    END;
END TRY
BEGIN CATCH
    SET @Failed = ERROR_MESSAGE() + N' — عند: ' + @Where;
    IF CURSOR_STATUS('local', 'm') >= 0 BEGIN CLOSE m; DEALLOCATE m; END;
END CATCH;

IF @Failed IS NULL
    SELECT N'بعد' AS [المرحلة], DB_NAME() AS [القاعدة], BranchCode, BranchName, BranchType, IsActive FROM dbo.Branches ORDER BY BranchCode;

SELECT TableName AS [الجدول], ColumnName AS [العمود], OldName AS [القديم], NewName AS [الجديد], Action AS [الإجراء],
       RowsFound AS [صفوف فيها الاسم], Replacements AS [استبدالات], RowsTooLong AS [بقيت لأن العمود قصير], Sample AS [مثال قبل التغيير]
FROM #Hits
ORDER BY CASE WHEN Action LIKE N'تخط%' THEN 1 ELSE 0 END, TableName, ColumnName, OldName;

IF @Failed IS NOT NULL
BEGIN
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    SELECT N'فشل وتم التراجع عن كل شيء' AS [النتيجة], @Failed AS [الخطأ];
END
ELSE IF @Apply = 1
BEGIN
    COMMIT TRANSACTION;
    SELECT N'تم الحفظ' AS [النتيجة], DB_NAME() AS [القاعدة];
END
ELSE
BEGIN
    ROLLBACK TRANSACTION;
    SELECT N'معاينة فقط: لم يُحفظ شيء. للتنفيذ شغّل bn02-apply.sql' AS [النتيجة], DB_NAME() AS [القاعدة];
END;
