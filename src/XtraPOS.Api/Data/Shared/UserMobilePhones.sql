-- موبايل الموظف لدخوله برسالة واتساب (المالك 26 ديسمبر 2026): رقم واحد لكل موظف، ولا يتكرر.
-- على المركز وحده (098): الدخول من الموبايل يعمل على المركز. جدول جديد، وآمن للتكرار.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.UserMobilePhones', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.UserMobilePhones
    (
        UserID uniqueidentifier NOT NULL CONSTRAINT PK_UserMobilePhones PRIMARY KEY,
        Phone nvarchar(20) NOT NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_UserMobilePhones_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedByID uniqueidentifier NOT NULL
    );

    CREATE UNIQUE INDEX UX_UserMobilePhones_Phone ON dbo.UserMobilePhones (Phone);
END;
