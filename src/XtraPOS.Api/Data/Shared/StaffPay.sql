-- «طبيعة العمل» (المالك 23 ديسمبر 2026): راتب شهري أو أجر بالساعة لكل موظف، بتاريخ سريان.
-- كل تعديل صف جديد: السابق يبقى لحساب الأيام السابقة. على المركز (095) وعلى قاعدة الفرع (092)، حيث جداول الدوام نفسها. جدول جديد، وآمن للتكرار.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.StaffPay', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StaffPay
    (
        PayID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_StaffPay PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        PayType nvarchar(10) NOT NULL,
        Amount decimal(19, 4) NOT NULL,
        EffectiveFrom date NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_StaffPay_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByID uniqueidentifier NOT NULL,
        CreatedByName nvarchar(150) NOT NULL,
        CONSTRAINT CK_StaffPay_Type CHECK (PayType IN (N'Monthly', N'Hourly', N'None')),
        CONSTRAINT CK_StaffPay_Amount CHECK ((PayType = N'None' AND Amount = 0) OR (PayType <> N'None' AND Amount > 0))
    );

    CREATE INDEX IX_StaffPay_Employee ON dbo.StaffPay (BusinessID, EmployeeID, EffectiveFrom);
END;
