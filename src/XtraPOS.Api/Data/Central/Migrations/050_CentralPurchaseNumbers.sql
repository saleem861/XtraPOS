-- Company-wide purchase invoice numbers. A branch device reserves the next number here when a new invoice opens.
-- One row per business. Numbers of invoices closed empty are not reused, as in other accounting systems.
-- New table only. Back up XtraPOS_Central before running. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.PurchaseInvoiceCounters', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PurchaseInvoiceCounters
    (
        BusinessID uniqueidentifier NOT NULL CONSTRAINT PK_PurchaseInvoiceCounters PRIMARY KEY,
        LastNumber int NOT NULL CONSTRAINT DF_PurchaseInvoiceCounters_Last DEFAULT (0),
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_PurchaseInvoiceCounters_UpdatedAt DEFAULT (SYSUTCDATETIME())
    );
END;
