-- «دوامي» المرحلة الثالثة (المالك 23 ديسمبر 2026): الاستراحات، وما جُمع لحظة التسجيل عند تفعيل التحقق، ورمز الدوام الشخصي،
-- وإثبات الطلب وموافقته الأولى. لا شيء منها يُكتب ما لم يُفعَّل خياره. على المركز (094) وقاعدة الفرع (091). إضافي وآمن للتكرار.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.StaffAttendanceBreaks', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StaffAttendanceBreaks
    (
        BreakID uniqueidentifier NOT NULL CONSTRAINT PK_StaffAttendanceBreaks PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        AttendanceID uniqueidentifier NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        StartAt datetime2(0) NOT NULL,
        EndAt datetime2(0) NULL,
        CONSTRAINT CK_StaffAttendanceBreaks_End CHECK (EndAt IS NULL OR EndAt >= StartAt)
    );
    CREATE INDEX IX_StaffAttendanceBreaks_Attendance ON dbo.StaffAttendanceBreaks (AttendanceID);
END;

-- PunchID معرّف الضغطة نفسه. الموقع والصورة والعنوان تُمحى بعد مدة الاحتفاظ، والحركة تبقى.
IF OBJECT_ID(N'dbo.StaffAttendanceChecks', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StaffAttendanceChecks
    (
        PunchID uniqueidentifier NOT NULL CONSTRAINT PK_StaffAttendanceChecks PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        AttendanceID uniqueidentifier NULL,
        EmployeeID uniqueidentifier NOT NULL,
        Side nvarchar(10) NOT NULL,
        PunchedAt datetime2(0) NOT NULL,
        Methods nvarchar(200) NOT NULL,
        OutsideBranch bit NOT NULL CONSTRAINT DF_StaffAttendanceChecks_Outside DEFAULT (0),
        DistanceMeters int NULL,
        Latitude decimal(9, 6) NULL,
        Longitude decimal(9, 6) NULL,
        Accuracy int NULL,
        IpAddress nvarchar(64) NULL,
        DeviceInfo nvarchar(300) NULL,
        Photo varbinary(max) NULL,
        PhotoType nvarchar(50) NULL
    );
    CREATE INDEX IX_StaffAttendanceChecks_Attendance ON dbo.StaffAttendanceChecks (AttendanceID);
    CREATE INDEX IX_StaffAttendanceChecks_Time ON dbo.StaffAttendanceChecks (BusinessID, PunchedAt);
END;

IF OBJECT_ID(N'dbo.StaffAttendancePins', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StaffAttendancePins
    (
        BusinessID uniqueidentifier NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        PinHash nvarchar(500) NOT NULL,
        Failures int NOT NULL CONSTRAINT DF_StaffAttendancePins_Failures DEFAULT (0),
        LockedUntil datetime2(0) NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_StaffAttendancePins_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT PK_StaffAttendancePins PRIMARY KEY (BusinessID, EmployeeID)
    );
END;

-- مفتاح توقيع رمز QR المتغير لكل منشأة، يولَّد أول مرة.
IF OBJECT_ID(N'dbo.StaffAttendanceSecrets', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StaffAttendanceSecrets
    (
        BusinessID uniqueidentifier NOT NULL CONSTRAINT PK_StaffAttendanceSecrets PRIMARY KEY,
        Secret varbinary(32) NOT NULL
    );
END;

IF COL_LENGTH(N'dbo.StaffAttendanceRequests', N'EvidenceType') IS NULL
    ALTER TABLE dbo.StaffAttendanceRequests ADD
        Evidence varbinary(max) NULL,
        EvidenceType nvarchar(50) NULL,
        FirstApprovedByID uniqueidentifier NULL,
        FirstApprovedByName nvarchar(150) NULL,
        FirstApprovedAt datetime2(0) NULL;

-- موقع الفرع موجود على المركز من قبل (077)؛ الجهاز الواحد بلا مركز يحتاج نفس الأعمدة.
IF COL_LENGTH(N'dbo.Branches', N'Latitude') IS NULL
    ALTER TABLE dbo.Branches ADD Latitude decimal(9, 6) NULL, Longitude decimal(9, 6) NULL, LocationSetAt datetime2(0) NULL, LocationSetBy nvarchar(200) NULL;
