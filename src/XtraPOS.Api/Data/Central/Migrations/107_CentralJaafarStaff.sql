-- «جعفر» للموظفين (قرار المالك 27 ديسمبر 2026). Central only. Additive. Safe to run again.
-- AiStaffAccess: من يُفتح له جعفر، ورصيده بالدولار كل شهر، والمدة (أيام محلية، EndsOn آخر يوم وفارغ = مفتوحة). بلا سطر = مطفي.
-- AiCommands.RequestedBy: اسم الموظف الذي طلب الأمر؛ لا يوافق عليه إلا مدير النظام. فارغ = أمر المدير نفسه.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.AiStaffAccess', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.AiStaffAccess
    (
        BusinessID uniqueidentifier NOT NULL,
        UserID uniqueidentifier NOT NULL,
        Enabled bit NOT NULL,
        MonthlyLimitUsd decimal(9, 2) NOT NULL,
        StartsOn date NOT NULL,
        EndsOn date NULL,
        CanCommand bit NOT NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_AiStaffAccess_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedByUserID uniqueidentifier NOT NULL,
        CONSTRAINT PK_AiStaffAccess PRIMARY KEY (BusinessID, UserID),
        CONSTRAINT CK_AiStaffAccess_Limit CHECK (MonthlyLimitUsd > 0),
        CONSTRAINT CK_AiStaffAccess_Dates CHECK (EndsOn IS NULL OR EndsOn >= StartsOn)
    );
END;

IF COL_LENGTH(N'dbo.AiCommands', N'RequestedBy') IS NULL
    ALTER TABLE dbo.AiCommands ADD RequestedBy nvarchar(150) NULL;
