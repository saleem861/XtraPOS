-- «دوامي» (المالك 23 ديسمبر 2026): حضور الموظفين وانصرافهم، طلبات التصحيح، سجل التعديلات، والإعدادات.
-- الأوقات بتوقيت UTC من الخادم، وWorkDate يوم الحضور بتوقيت المحل. لا حذف: الإلغاء علامة Voided فقط،
-- وOriginalIn/OriginalOut يبقيان كما سُجّلا أول مرة. على المركز (092) وعلى قاعدة الفرع (089): مع المركز تُستعمل جداوله وحدها، والجهاز الواحد بلا مركز يستعمل قاعدته. جداول جديدة، وآمن للتكرار.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.StaffAttendance', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StaffAttendance
    (
        AttendanceID uniqueidentifier NOT NULL CONSTRAINT PK_StaffAttendance PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        EmployeeName nvarchar(150) NOT NULL,
        BranchID uniqueidentifier NOT NULL,
        BranchName nvarchar(200) NOT NULL,
        WorkDate date NOT NULL,
        InAt datetime2(0) NOT NULL,
        OutAt datetime2(0) NULL,
        InSource nvarchar(20) NOT NULL,
        OutSource nvarchar(20) NULL,
        OriginalIn datetime2(0) NULL,
        OriginalOut datetime2(0) NULL,
        ConfirmedOpenAt datetime2(0) NULL,
        NeedsReview bit NOT NULL CONSTRAINT DF_StaffAttendance_NeedsReview DEFAULT (0),
        Voided bit NOT NULL CONSTRAINT DF_StaffAttendance_Voided DEFAULT (0),
        InDeviceID uniqueidentifier NULL,
        OutDeviceID uniqueidentifier NULL,
        InKey uniqueidentifier NULL,
        OutKey uniqueidentifier NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_StaffAttendance_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByID uniqueidentifier NOT NULL,
        CreatedByName nvarchar(150) NOT NULL,
        CONSTRAINT CK_StaffAttendance_Out CHECK (OutAt IS NULL OR OutAt >= InAt)
    );

    CREATE INDEX IX_StaffAttendance_Employee ON dbo.StaffAttendance (BusinessID, EmployeeID, WorkDate);
    CREATE INDEX IX_StaffAttendance_Day ON dbo.StaffAttendance (BusinessID, WorkDate, BranchID);
END;

IF OBJECT_ID(N'dbo.StaffAttendanceRequests', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StaffAttendanceRequests
    (
        RequestID uniqueidentifier NOT NULL CONSTRAINT PK_StaffAttendanceRequests PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        EmployeeName nvarchar(150) NOT NULL,
        BranchID uniqueidentifier NOT NULL,
        BranchName nvarchar(200) NOT NULL,
        AttendanceID uniqueidentifier NULL,
        Kind nvarchar(10) NOT NULL,
        WorkDate date NOT NULL,
        OldIn datetime2(0) NULL,
        OldOut datetime2(0) NULL,
        NewIn datetime2(0) NULL,
        NewOut datetime2(0) NULL,
        Reason nvarchar(500) NULL,
        Status nvarchar(20) NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_StaffAttendanceRequests_CreatedAt DEFAULT (SYSUTCDATETIME()),
        DecidedAt datetime2(0) NULL,
        DecidedByID uniqueidentifier NULL,
        DecidedByName nvarchar(150) NULL,
        DecisionNote nvarchar(500) NULL,
        SeenAt datetime2(0) NULL,
        CONSTRAINT CK_StaffAttendanceRequests_Kind CHECK (Kind IN (N'In', N'Out', N'Both', N'Fix')),
        CONSTRAINT CK_StaffAttendanceRequests_Status CHECK (Status IN (N'Pending', N'Approved', N'Rejected', N'Cancelled'))
    );

    CREATE INDEX IX_StaffAttendanceRequests_Employee ON dbo.StaffAttendanceRequests (BusinessID, EmployeeID, CreatedAt);
    CREATE INDEX IX_StaffAttendanceRequests_Status ON dbo.StaffAttendanceRequests (BusinessID, Status, CreatedAt);
END;

IF OBJECT_ID(N'dbo.StaffAttendanceLog', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StaffAttendanceLog
    (
        LogID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_StaffAttendanceLog PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        AttendanceID uniqueidentifier NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        EmployeeName nvarchar(150) NOT NULL,
        BranchID uniqueidentifier NOT NULL,
        WorkDate date NOT NULL,
        Action nvarchar(20) NOT NULL,
        Source nvarchar(20) NOT NULL,
        OldIn datetime2(0) NULL,
        OldOut datetime2(0) NULL,
        NewIn datetime2(0) NULL,
        NewOut datetime2(0) NULL,
        RequestID uniqueidentifier NULL,
        Reason nvarchar(500) NULL,
        ActorID uniqueidentifier NOT NULL,
        ActorName nvarchar(150) NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_StaffAttendanceLog_CreatedAt DEFAULT (SYSUTCDATETIME())
    );

    CREATE INDEX IX_StaffAttendanceLog_Day ON dbo.StaffAttendanceLog (BusinessID, WorkDate, BranchID);
END;

-- إعدادات الدوام: ما يخالف الافتراضي فقط. ScopeID للإعدادات العامة = معرّف المنشأة.
IF OBJECT_ID(N'dbo.StaffAttendanceSettings', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StaffAttendanceSettings
    (
        BusinessID uniqueidentifier NOT NULL,
        ScopeType nvarchar(20) NOT NULL,
        ScopeID uniqueidentifier NOT NULL,
        Settings nvarchar(max) NOT NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_StaffAttendanceSettings_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedByID uniqueidentifier NOT NULL,
        UpdatedByName nvarchar(150) NOT NULL,
        CONSTRAINT PK_StaffAttendanceSettings PRIMARY KEY (BusinessID, ScopeType, ScopeID),
        CONSTRAINT CK_StaffAttendanceSettings_Scope CHECK (ScopeType IN (N'General', N'Branch', N'Group', N'Employee'))
    );

    CREATE TABLE dbo.StaffAttendanceSettingsLog
    (
        LogID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_StaffAttendanceSettingsLog PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        ScopeType nvarchar(20) NOT NULL,
        ScopeID uniqueidentifier NOT NULL,
        OldSettings nvarchar(max) NULL,
        NewSettings nvarchar(max) NOT NULL,
        ActorID uniqueidentifier NOT NULL,
        ActorName nvarchar(150) NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_StaffAttendanceSettingsLog_CreatedAt DEFAULT (SYSUTCDATETIME())
    );
END;
