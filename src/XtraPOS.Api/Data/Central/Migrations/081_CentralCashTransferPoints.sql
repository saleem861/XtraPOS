-- «نقاط تحويل المال» (طلب المالك 17 ديسمبر 2026): بطاقة في الإعدادات تفعّل كل نقطة لإرسال المال و/أو استقباله.
-- One row per point (branch + point number). A point with no row is OFF for both: every new point starts inactive.
-- Points that exist when this runs are seeded ON for both, so the transfers in daily use keep working after deploy.
-- New table + seed rows only. Safe to run again (the seed only adds missing rows when the table is first created).

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.CashTransferPoints', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CashTransferPoints
    (
        BranchID uniqueidentifier NOT NULL,
        PosNumber int NOT NULL,
        CanSend bit NOT NULL CONSTRAINT DF_CashTransferPoints_CanSend DEFAULT (0),
        CanReceive bit NOT NULL CONSTRAINT DF_CashTransferPoints_CanReceive DEFAULT (0),
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_CashTransferPoints_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedBy nvarchar(200) NULL,
        CONSTRAINT PK_CashTransferPoints PRIMARY KEY (BranchID, PosNumber)
    );

    -- Existing points stay enabled (they were all allowed before this setting existed).
    IF OBJECT_ID(N'dbo.POSStations', N'U') IS NOT NULL
        INSERT INTO dbo.CashTransferPoints (BranchID, PosNumber, CanSend, CanReceive, UpdatedBy)
        SELECT DISTINCT station.BranchID, station.StationNumber, 1, 1, N'ترحيل 081'
        FROM dbo.POSStations AS station
        WHERE station.IsActive = 1 AND station.StationNumber > 0 AND station.StationNumber < 100000;

    IF OBJECT_ID(N'dbo.CentralPosRegistry', N'U') IS NOT NULL
        INSERT INTO dbo.CashTransferPoints (BranchID, PosNumber, CanSend, CanReceive, UpdatedBy)
        SELECT DISTINCT registry.BranchID, registry.PosNumber, 1, 1, N'ترحيل 081'
        FROM dbo.CentralPosRegistry AS registry
        WHERE registry.Status = N'Active'
          AND NOT EXISTS (
              SELECT 1 FROM dbo.CashTransferPoints AS existing
              WHERE existing.BranchID = registry.BranchID AND existing.PosNumber = registry.PosNumber);
END;
