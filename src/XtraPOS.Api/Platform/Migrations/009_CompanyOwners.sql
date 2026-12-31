-- المالك، 31 ديسمبر 2026: شركة قديمة (ليست محلاً سحابياً) تُفتح برسالة واتساب من رقم صاحبها، مثل محلاته السحابية.
-- الرقم مسجل أيضاً لموظفه المدير في مركز الشركة؛ وهذا السطر وحده يعفيه من كلمة المرور. يُكتب بيد صاحب الموقع.
IF OBJECT_ID(N'dbo.CompanyOwners', N'U') IS NULL
    CREATE TABLE dbo.CompanyOwners
    (
        CompanyID uniqueidentifier NOT NULL CONSTRAINT FK_CompanyOwners_Companies REFERENCES dbo.Companies (CompanyID),
        Phone nvarchar(20) NOT NULL,
        -- نقطة هاتف صاحب الشركة: اختيار الشركة من موبايله يعيده إليها وحده، بلا سؤال عن الفرع.
        PointNumber int NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_CompanyOwners_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT PK_CompanyOwners PRIMARY KEY (CompanyID, Phone)
    );
