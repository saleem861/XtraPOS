-- خطة الشراء التي يعرضها «جعفر» (2 يناير 2027). Central only. Additive. Safe to run again.
-- PurchasePlans: كل نسخة من الخطة صف، والمعروضة آخرها. Body بصيغة JSON (شكلها في JaafarPurchasePlan.cs): الأيام والالتزامات والطلبيات.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.PurchasePlans', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PurchasePlans
    (
        PlanID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_PurchasePlans PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        Body nvarchar(max) NOT NULL CONSTRAINT CK_PurchasePlans_Body CHECK (ISJSON(Body) = 1),
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_PurchasePlans_CreatedAt DEFAULT (SYSUTCDATETIME())
    );
    CREATE INDEX IX_PurchasePlans_Business ON dbo.PurchasePlans (BusinessID, PlanID DESC);
END;
