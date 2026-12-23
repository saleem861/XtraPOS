-- «دوامي» المرحلة الثانية (المالك 23 ديسمبر 2026): مجموعات الموظفين، وتاريخ سريان كل تعديل على الإعدادات
-- فلا تتغير نتائج الفترات السابقة. على المركز (093) وقاعدة الفرع (090). إضافي وآمن للتكرار.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF COL_LENGTH(N'dbo.StaffAttendanceSettingsLog', N'EffectiveFrom') IS NULL
    ALTER TABLE dbo.StaffAttendanceSettingsLog ADD EffectiveFrom date NULL;

IF OBJECT_ID(N'dbo.StaffAttendanceGroups', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StaffAttendanceGroups
    (
        GroupID uniqueidentifier NOT NULL CONSTRAINT PK_StaffAttendanceGroups PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        GroupName nvarchar(150) NOT NULL,
        -- الأصغر أولاً عند وجود الموظف في أكثر من مجموعة.
        Priority int NOT NULL,
        IsActive bit NOT NULL CONSTRAINT DF_StaffAttendanceGroups_IsActive DEFAULT (1),
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_StaffAttendanceGroups_CreatedAt DEFAULT (SYSUTCDATETIME())
    );
END;

-- ToDate غير مشمول. الخروج من المجموعة لا يحذف الصف حتى تبقى نتائج الأيام السابقة كما هي.
IF OBJECT_ID(N'dbo.StaffAttendanceGroupMembers', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StaffAttendanceGroupMembers
    (
        MemberID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_StaffAttendanceGroupMembers PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        GroupID uniqueidentifier NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        FromDate date NOT NULL,
        ToDate date NULL
    );
    CREATE INDEX IX_StaffAttendanceGroupMembers_Business ON dbo.StaffAttendanceGroupMembers (BusinessID, EmployeeID);
END;
