-- قواعد الرواتب (المالك 27 ديسمبر 2026): أعذار الغياب والتأخير، ووحدة العلاوة، ونوع الإجازة ورصيدها، وأرشيف رواتب النظام القديم للقراءة.
-- على المركز (106) وعلى قاعدة الفرع (100). أعمدة اختيارية وجداول جديدة، وآمن للتكرار.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.StaffEmployment', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.StaffEmployment', N'LeaveDays') IS NULL
    ALTER TABLE dbo.StaffEmployment ADD LeaveDays int NULL;

-- Fixed: مبلغ شهري. Percent: نسبة من الراتب الشهري. Yearly: المبلغ عن كل سنة خدمة كاملة. فارغ = Fixed.
IF OBJECT_ID(N'dbo.StaffAllowances', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.StaffAllowances', N'Unit') IS NULL
    ALTER TABLE dbo.StaffAllowances ADD Unit nvarchar(10) NULL;

IF OBJECT_ID(N'dbo.StaffLeaves', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.StaffLeaves', N'Label') IS NULL
    ALTER TABLE dbo.StaffLeaves ADD Label nvarchar(60) NULL;

-- يوم قبل المسؤول عذره: لا يُخصم عنه غياب ولا تأخير.
IF OBJECT_ID(N'dbo.PayrollExcuses', N'U') IS NULL
    CREATE TABLE dbo.PayrollExcuses
    (
        EmployeeID uniqueidentifier NOT NULL,
        WorkDate date NOT NULL,
        BusinessID uniqueidentifier NOT NULL,
        Note nvarchar(300) NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_PayrollExcuses_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByName nvarchar(150) NOT NULL,
        CONSTRAINT PK_PayrollExcuses PRIMARY KEY (EmployeeID, WorkDate)
    );

-- رواتب وعلاوات وسلف مسجلة في النظام القديم: للاطلاع فقط، ولا تدخل أي حساب.
IF OBJECT_ID(N'dbo.PayrollLegacy', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PayrollLegacy
    (
        LegacyID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_PayrollLegacy PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        -- Salary: راتب شهر. Allowance: علاوة أو خصم مقيد. Advance: سلفة أو قسط. Errors: مجموع أخطاء الجرار لشهر.
        Kind nvarchar(10) NOT NULL,
        EntryDate date NOT NULL,
        EndDate date NULL,
        Label nvarchar(300) NOT NULL,
        Amount decimal(19, 2) NOT NULL,
        Basic decimal(19, 2) NULL,
        Additions decimal(19, 2) NULL,
        Deductions decimal(19, 2) NULL,
        ImportedAt datetime2(0) NOT NULL CONSTRAINT DF_PayrollLegacy_ImportedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT CK_PayrollLegacy_Kind CHECK (Kind IN (N'Salary', N'Allowance', N'Advance', N'Errors'))
    );
    CREATE INDEX IX_PayrollLegacy_Employee ON dbo.PayrollLegacy (BusinessID, EmployeeID, EntryDate);
END;
