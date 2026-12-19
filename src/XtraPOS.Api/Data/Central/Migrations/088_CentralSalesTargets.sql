-- «أهداف البائعين» و«ملاحظات الزبائن» (المالك 19 ديسمبر 2026). على المركز فقط. إضافة فقط، وآمن للتكرار.
--   SalesTargets: هدف حسب الشيفت (صباحي/مسائي/الكل) أو حسب الموظف (واحد/الكل)، بين تاريخ بداية ونهاية.
--     المقياس: ItemQty (كمية صنف)، SalesTotal (مجموع المبيعات)، MemberLink (ربط عضوية)، MemberRegister (تسجيل عضوية)،
--     CustomerNotes (ملاحظات زبائن)، DrawerMatch (صحة عد الجرار). الهدف لكل شيفت في اليوم، أو لكل موظف في اليوم.
--   SalesTargetSettings: بداية الوردية المسائية لحساب الشيفت (الافتراضي 16:00).
--   CustomerFeedback: ملاحظة زبون على الجودة أو السعر من شاشة البيع، والإجراء الذي سجله المدير أو المشرف.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.SalesTargets', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.SalesTargets
    (
        TargetID uniqueidentifier NOT NULL CONSTRAINT PK_SalesTargets PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        ScopeType nvarchar(10) NOT NULL,
        ShiftKind nvarchar(10) NULL,
        UserID uniqueidentifier NULL,
        UserName nvarchar(200) NULL,
        Metric nvarchar(20) NOT NULL,
        ItemID uniqueidentifier NULL,
        ItemNumber nvarchar(100) NULL,
        ItemName nvarchar(500) NULL,
        TargetValue decimal(19, 4) NOT NULL,
        StartDate date NOT NULL,
        EndDate date NOT NULL,
        IsActive bit NOT NULL CONSTRAINT DF_SalesTargets_IsActive DEFAULT (1),
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_SalesTargets_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByName nvarchar(200) NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_SalesTargets_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT CK_SalesTargets_Scope CHECK (ScopeType IN (N'Shift', N'Employee')),
        CONSTRAINT CK_SalesTargets_Shift CHECK (ShiftKind IS NULL OR ShiftKind IN (N'Morning', N'Evening', N'All')),
        CONSTRAINT CK_SalesTargets_Metric CHECK (Metric IN (N'ItemQty', N'SalesTotal', N'MemberLink', N'MemberRegister', N'CustomerNotes', N'DrawerMatch')),
        CONSTRAINT CK_SalesTargets_Value CHECK (TargetValue > 0),
        CONSTRAINT CK_SalesTargets_Dates CHECK (EndDate >= StartDate)
    );
    CREATE INDEX IX_SalesTargets_Business ON dbo.SalesTargets (BusinessID, IsActive, StartDate, EndDate);
END;

IF OBJECT_ID(N'dbo.SalesTargetSettings', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.SalesTargetSettings
    (
        BusinessID uniqueidentifier NOT NULL CONSTRAINT PK_SalesTargetSettings PRIMARY KEY,
        EveningShiftStart nvarchar(5) NOT NULL CONSTRAINT DF_SalesTargetSettings_Evening DEFAULT (N'16:00'),
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_SalesTargetSettings_UpdatedAt DEFAULT (SYSUTCDATETIME())
    );
END;

IF OBJECT_ID(N'dbo.CustomerFeedback', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CustomerFeedback
    (
        FeedbackID uniqueidentifier NOT NULL CONSTRAINT PK_CustomerFeedback PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        BranchID uniqueidentifier NOT NULL,
        BranchName nvarchar(200) NULL,
        StationID uniqueidentifier NULL,
        UserID uniqueidentifier NOT NULL,
        UserName nvarchar(200) NULL,
        Kind nvarchar(10) NOT NULL,
        ItemID uniqueidentifier NULL,
        ItemNumber nvarchar(100) NULL,
        ItemName nvarchar(500) NULL,
        RequestedPrice decimal(19, 4) NULL,
        QualityIssue nvarchar(1000) NULL,
        CustomerID uniqueidentifier NULL,
        CustomerNumber nvarchar(50) NULL,
        CustomerName nvarchar(300) NULL,
        Status nvarchar(10) NOT NULL CONSTRAINT DF_CustomerFeedback_Status DEFAULT (N'Open'),
        ActionTaken nvarchar(1000) NULL,
        ActionByName nvarchar(200) NULL,
        ActionAt datetime2(0) NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_CustomerFeedback_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT CK_CustomerFeedback_Kind CHECK (Kind IN (N'Quality', N'Price')),
        CONSTRAINT CK_CustomerFeedback_Status CHECK (Status IN (N'Open', N'Done'))
    );
    CREATE INDEX IX_CustomerFeedback_Business ON dbo.CustomerFeedback (BusinessID, Status, CreatedAt);
    CREATE INDEX IX_CustomerFeedback_User ON dbo.CustomerFeedback (UserID, CreatedAt);
END;
