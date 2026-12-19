-- «تقييم الموظفين» (دليل التدقيق المالي وتقييم الموظفين، 19 ديسمبر 2026):
-- المدققة تسجّل فحصاً لكل حركة أو واقعة (بند من بطاقة وظيفة الموظف)، والنظام يحسب العلامة من 100 والتغطية.
-- الفحص لا يُحذف: كل تعديل يُحفظ في السجل بقيمه السابقة والجديدة واسم صاحبه ووقته.
-- اعتماد النتيجة الشهرية يُحفظ كنسخة، ويُلغى (ولا يُحذف) إن تغيّر فحص في نفس الشهر.
-- على المركز فقط. إضافة فقط، وآمن للتكرار.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.StaffAuditChecks', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StaffAuditChecks
    (
        CheckID uniqueidentifier NOT NULL CONSTRAINT PK_StaffAuditChecks PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        BranchID uniqueidentifier NULL,
        BranchName nvarchar(200) NULL,
        StationNumber int NULL,
        EmployeeID uniqueidentifier NOT NULL,
        EmployeeName nvarchar(150) NOT NULL,
        RoleCode nvarchar(20) NOT NULL,
        ItemCode nvarchar(40) NOT NULL,
        CheckDate date NOT NULL,
        Reference nvarchar(150) NULL,
        Methods nvarchar(200) NULL,
        Expected decimal(19, 4) NULL,
        Actual decimal(19, 4) NULL,
        Status nvarchar(20) NOT NULL,
        Responsible bit NOT NULL CONSTRAINT DF_StaffAuditChecks_Responsible DEFAULT (0),
        Severe bit NOT NULL CONSTRAINT DF_StaffAuditChecks_Severe DEFAULT (0),
        FollowUp nvarchar(20) NULL,
        Note nvarchar(1000) NULL,
        Evidence nvarchar(500) NULL,
        AssigneeName nvarchar(150) NULL,
        DueDate date NULL,
        AuditorID uniqueidentifier NOT NULL,
        AuditorName nvarchar(150) NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_StaffAuditChecks_CreatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedAt datetime2(0) NULL,
        UpdatedByName nvarchar(150) NULL,
        CONSTRAINT CK_StaffAuditChecks_Status CHECK (Status IN (N'Pending', N'Matched', N'Inquiry', N'Mismatch', N'NotApplicable')),
        CONSTRAINT CK_StaffAuditChecks_FollowUp CHECK (FollowUp IS NULL OR FollowUp IN (N'Referred', N'Corrected'))
    );

    CREATE INDEX IX_StaffAuditChecks_Employee ON dbo.StaffAuditChecks (BusinessID, EmployeeID, RoleCode, CheckDate);
    CREATE INDEX IX_StaffAuditChecks_Branch ON dbo.StaffAuditChecks (BusinessID, BranchID, CheckDate);
END;

IF OBJECT_ID(N'dbo.StaffAuditCheckHistory', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StaffAuditCheckHistory
    (
        HistoryID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_StaffAuditCheckHistory PRIMARY KEY,
        CheckID uniqueidentifier NOT NULL,
        ChangedAt datetime2(0) NOT NULL CONSTRAINT DF_StaffAuditCheckHistory_ChangedAt DEFAULT (SYSUTCDATETIME()),
        ChangedByID uniqueidentifier NOT NULL,
        ChangedByName nvarchar(150) NOT NULL,
        Action nvarchar(20) NOT NULL,
        Changes nvarchar(max) NOT NULL
    );

    CREATE INDEX IX_StaffAuditCheckHistory_Check ON dbo.StaffAuditCheckHistory (CheckID, ChangedAt);
END;

IF OBJECT_ID(N'dbo.StaffAuditApprovals', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StaffAuditApprovals
    (
        ApprovalID uniqueidentifier NOT NULL CONSTRAINT PK_StaffAuditApprovals PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        RoleCode nvarchar(20) NOT NULL,
        PeriodMonth date NOT NULL,
        Score decimal(5, 1) NOT NULL,
        Grade nvarchar(50) NOT NULL,
        Coverage decimal(5, 1) NOT NULL,
        DecidedCount int NOT NULL,
        Snapshot nvarchar(max) NOT NULL,
        ApprovedByID uniqueidentifier NOT NULL,
        ApprovedByName nvarchar(150) NOT NULL,
        ApprovedAt datetime2(0) NOT NULL CONSTRAINT DF_StaffAuditApprovals_ApprovedAt DEFAULT (SYSUTCDATETIME()),
        RevokedAt datetime2(0) NULL,
        RevokedReason nvarchar(300) NULL
    );

    CREATE INDEX IX_StaffAuditApprovals_Employee ON dbo.StaffAuditApprovals (BusinessID, EmployeeID, RoleCode, PeriodMonth);
END;
