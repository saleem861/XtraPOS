-- أرقام واتساب المربوطة بالزبون (المالك 25 ديسمبر 2026): للزبون أرقام بلا حد أقصى، تُضاف برسالة واتساب أو يدوياً وتُحذف.
-- على المركز (097) وعلى قاعدة الفرع (094). جدول جديد، وآمن للتكرار. رقم Customers.WhatsAppPhoneE164 يُنسخ إليه عند أول عرض.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.CustomerWhatsAppNumbers', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CustomerWhatsAppNumbers
    (
        NumberID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_CustomerWhatsAppNumbers PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        CustomerID uniqueidentifier NOT NULL,
        PhoneE164 nvarchar(20) NOT NULL,
        Source nvarchar(10) NOT NULL,
        AddedAt datetime2(0) NOT NULL CONSTRAINT DF_CustomerWhatsAppNumbers_AddedAt DEFAULT (SYSUTCDATETIME()),
        AddedByID uniqueidentifier NULL,
        CONSTRAINT CK_CustomerWhatsAppNumbers_Source CHECK (Source IN (N'WhatsApp', N'Manual'))
    );

    CREATE UNIQUE INDEX UX_CustomerWhatsAppNumbers_Phone ON dbo.CustomerWhatsAppNumbers (BusinessID, PhoneE164);
    CREATE INDEX IX_CustomerWhatsAppNumbers_Customer ON dbo.CustomerWhatsAppNumbers (CustomerID);
END;
