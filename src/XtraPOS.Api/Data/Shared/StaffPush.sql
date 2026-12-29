-- تنبيه من يبيع ولم يسجل حضوره (المالك 29 ديسمبر 2026): هواتف الموظفين التي تستقبل الإشعارات، ومفتاح إرسالها، وما أُرسل لكل موظف كل يوم.
-- على المركز وعلى قاعدة الفرع، حيث جداول الدوام نفسها. جداول جديدة، وآمن للتكرار.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

-- مفتاح VAPID واحد للقاعدة، يولَّد أول مرة. تغييره يُبطل اشتراك كل الهواتف.
IF OBJECT_ID(N'dbo.StaffPushSecrets', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StaffPushSecrets
    (
        KeyID tinyint NOT NULL CONSTRAINT PK_StaffPushSecrets PRIMARY KEY CONSTRAINT CK_StaffPushSecrets_One CHECK (KeyID = 1),
        SecretKey varbinary(500) NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_StaffPushSecrets_CreatedAt DEFAULT (SYSUTCDATETIME())
    );
END;

-- متصفح واحد = صف واحد: من دخل عليه آخراً هو صاحب إشعاراته.
IF OBJECT_ID(N'dbo.StaffPushTokens', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StaffPushTokens
    (
        EndpointHash binary(32) NOT NULL CONSTRAINT PK_StaffPushTokens PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        DeviceID uniqueidentifier NOT NULL,
        Endpoint nvarchar(1000) NOT NULL,
        P256dh varbinary(65) NOT NULL,
        Auth varbinary(16) NOT NULL,
        SeenAt datetime2(0) NOT NULL CONSTRAINT DF_StaffPushTokens_SeenAt DEFAULT (SYSUTCDATETIME())
    );
    CREATE INDEX IX_StaffPushTokens_Employee ON dbo.StaffPushTokens (BusinessID, EmployeeID);
END;

-- الجوال يرن مرة واحدة في يوم الدوام، و«تجاهل» يسري على كل الأجهزة.
IF OBJECT_ID(N'dbo.StaffSaleNotices', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StaffSaleNotices
    (
        BusinessID uniqueidentifier NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        WorkDate date NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_StaffSaleNotices_CreatedAt DEFAULT (SYSUTCDATETIME()),
        DismissedAt datetime2(0) NULL,
        CONSTRAINT PK_StaffSaleNotices PRIMARY KEY (BusinessID, EmployeeID, WorkDate)
    );
END;
