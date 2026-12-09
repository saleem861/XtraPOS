-- DESTRUCTIVE. Run on XtraPOS_Central only, after a full backup,
-- and only after reading the output of scripts/keep-points-preview.sql.
--
-- Keeps the branches and points named in @keepNames (branch name, branch code or point name).
-- 1) Inside the kept branches, removes every other point: CentralPosRegistry, CentralPosReplica,
--    CentralMobileDevices, CentralPosDeviceSettings rows of that POS number, and its POSStations row
--    when it has no sales. Sales of a kept branch are never deleted.
-- 2) Removes every other branch completely, with its sales, payments, cash sessions, stock,
--    transfers, purchases, prices, user access, points and devices (same method as
--    scripts/delete-central-branch-sharbel.sql).
-- Shared data stays: users, items, customers, suppliers, businesses.
-- Everything runs in one transaction. Any error rolls everything back.
-- Constraints are re-checked at the end; an orphan row anywhere rolls everything back.
SET NOCOUNT ON;
SET XACT_ABORT ON;

---------------------------------------------------------------------------
-- Fill these two numbers from section 6 of the preview, and type the confirmation.
DECLARE @ExpectedBranchesToDelete int = -1;
DECLARE @ExpectedPointsToDelete int = -1;
DECLARE @Confirm nvarchar(50) = N'';   -- must be exactly: DELETE OTHER POINTS
---------------------------------------------------------------------------

DECLARE @keepNames TABLE (Name nvarchar(200) PRIMARY KEY);
INSERT INTO @keepNames (Name) VALUES (N'omen'), (N'Shop1P2');

IF DB_NAME() <> N'XtraPOS_Central'
    THROW 50000, N'Run this on XtraPOS_Central only. Nothing was deleted.', 1;
IF @Confirm <> N'DELETE OTHER POINTS'
    THROW 50001, N'Confirmation text is missing. Nothing was deleted.', 1;

IF OBJECT_ID(N'tempdb..#keepPoints') IS NOT NULL DROP TABLE #keepPoints;
SELECT registry.PosNumber, registry.BranchID
INTO #keepPoints
FROM dbo.CentralPosRegistry AS registry
INNER JOIN dbo.Branches AS branch ON branch.BranchID = registry.BranchID
WHERE registry.PosName IN (SELECT Name FROM @keepNames)
   OR branch.BranchName IN (SELECT Name FROM @keepNames)
   OR branch.BranchCode IN (SELECT Name FROM @keepNames);

IF OBJECT_ID(N'tempdb..#keepBranches') IS NOT NULL DROP TABLE #keepBranches;
SELECT branch.BranchID
INTO #keepBranches
FROM dbo.Branches AS branch
WHERE branch.BranchName IN (SELECT Name FROM @keepNames)
   OR branch.BranchCode IN (SELECT Name FROM @keepNames)
   OR branch.BranchID IN (SELECT BranchID FROM #keepPoints);

IF EXISTS
(
    SELECT 1 FROM @keepNames AS keep
    WHERE NOT EXISTS (SELECT 1 FROM dbo.Branches AS b WHERE b.BranchName = keep.Name OR b.BranchCode = keep.Name)
      AND NOT EXISTS (SELECT 1 FROM dbo.CentralPosRegistry AS r WHERE r.PosName = keep.Name)
)
    THROW 50002, N'A name to keep matched nothing. Nothing was deleted.', 1;

IF OBJECT_ID(N'tempdb..#targets') IS NOT NULL DROP TABLE #targets;
SELECT BranchID INTO #targets FROM dbo.Branches WHERE BranchID NOT IN (SELECT BranchID FROM #keepBranches);

DECLARE @branchesToDelete int = (SELECT COUNT(*) FROM #targets);
DECLARE @pointsToDelete int = (SELECT COUNT(*) FROM dbo.CentralPosRegistry WHERE PosNumber NOT IN (SELECT PosNumber FROM #keepPoints));
IF @branchesToDelete <> @ExpectedBranchesToDelete OR @pointsToDelete <> @ExpectedPointsToDelete
    THROW 50003, N'Counts differ from the preview. Run the preview again. Nothing was deleted.', 1;

BEGIN TRAN;

IF OBJECT_ID(N'dbo.TR_CustomerCreditLedger_AppendOnly', N'TR') IS NOT NULL
    DISABLE TRIGGER dbo.TR_CustomerCreditLedger_AppendOnly ON dbo.CustomerCreditLedger;
IF OBJECT_ID(N'dbo.TR_CreditAuditLog_AppendOnly', N'TR') IS NOT NULL
    DISABLE TRIGGER dbo.TR_CreditAuditLog_AppendOnly ON dbo.CreditAuditLog;
DECLARE @off nvarchar(max) = N'';
SELECT @off = @off + N'ALTER TABLE ' + QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name) + N' NOCHECK CONSTRAINT ALL;'
FROM sys.tables WHERE is_ms_shipped = 0;
EXEC sys.sp_executesql @off;

-- 1) Other points inside the kept branches.
DECLARE @s sysname, @t sysname, @c sysname, @stmt nvarchar(max);
DECLARE posTables CURSOR LOCAL FAST_FORWARD FOR
    SELECT SCHEMA_NAME(t.schema_id), t.name
    FROM sys.columns AS c
    INNER JOIN sys.tables AS t ON t.object_id = c.object_id
    WHERE c.name = N'PosNumber' AND t.is_ms_shipped = 0
      AND EXISTS (SELECT 1 FROM sys.columns AS b WHERE b.object_id = t.object_id AND b.name = N'BranchID');
OPEN posTables;
FETCH NEXT FROM posTables INTO @s, @t;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @stmt = N'DELETE FROM ' + QUOTENAME(@s) + N'.' + QUOTENAME(@t)
        + N' WHERE BranchID IN (SELECT BranchID FROM #keepBranches)'
        + N' AND PosNumber IS NOT NULL AND PosNumber NOT IN (SELECT PosNumber FROM #keepPoints);';
    EXEC sys.sp_executesql @stmt;
    FETCH NEXT FROM posTables INTO @s, @t;
END
CLOSE posTables;
DEALLOCATE posTables;

IF OBJECT_ID(N'dbo.POSStations', N'U') IS NOT NULL
    DELETE station
    FROM dbo.POSStations AS station
    WHERE station.BranchID IN (SELECT BranchID FROM #keepBranches)
      AND station.StationNumber NOT IN (SELECT PosNumber FROM #keepPoints)
      AND NOT EXISTS (SELECT 1 FROM dbo.Sales AS sale WHERE sale.POSStationID = station.StationID)
      AND NOT EXISTS (SELECT 1 FROM dbo.POSCashSessions AS session WHERE session.POSStationID = station.StationID);

-- 2) Every other branch, completely.
IF OBJECT_ID(N'dbo.CreditPaymentAllocations', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.CustomerCreditLedger', N'U') IS NOT NULL
    DELETE allocation
    FROM dbo.CreditPaymentAllocations AS allocation
    INNER JOIN dbo.CustomerCreditLedger AS ledger ON ledger.LedgerEntryID = allocation.LedgerEntryID
    WHERE ledger.SourceBranchID IN (SELECT BranchID FROM #targets);

IF OBJECT_ID(N'dbo.Sales', N'U') IS NOT NULL
BEGIN
    IF OBJECT_ID(N'tempdb..#sales') IS NOT NULL DROP TABLE #sales;
    SELECT SaleID INTO #sales FROM dbo.Sales WHERE BranchID IN (SELECT BranchID FROM #targets);
    DECLARE @saleSql nvarchar(max) = N'';
    SELECT @saleSql = @saleSql + N'DELETE FROM ' + QUOTENAME(SCHEMA_NAME(t.schema_id)) + N'.' + QUOTENAME(t.name) + N' WHERE SaleID IN (SELECT SaleID FROM #sales);'
    FROM sys.columns AS c
    INNER JOIN sys.tables AS t ON t.object_id = c.object_id
    WHERE c.name = N'SaleID' AND t.name <> N'Sales' AND t.is_ms_shipped = 0;
    EXEC sys.sp_executesql @saleSql;
END

DECLARE branchTables CURSOR LOCAL FAST_FORWARD FOR
    SELECT SCHEMA_NAME(t.schema_id), t.name, c.name
    FROM sys.columns AS c
    INNER JOIN sys.tables AS t ON t.object_id = c.object_id
    WHERE c.name IN (N'BranchID', N'OriginBranchID', N'SourceBranchID', N'DestinationBranchID')
      AND t.name <> N'Branches' AND t.is_ms_shipped = 0;
OPEN branchTables;
FETCH NEXT FROM branchTables INTO @s, @t, @c;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @stmt = N'DELETE FROM ' + QUOTENAME(@s) + N'.' + QUOTENAME(@t) + N' WHERE ' + QUOTENAME(@c) + N' IN (SELECT BranchID FROM #targets);';
    EXEC sys.sp_executesql @stmt;
    FETCH NEXT FROM branchTables INTO @s, @t, @c;
END
CLOSE branchTables;
DEALLOCATE branchTables;

DELETE FROM dbo.Branches WHERE BranchID IN (SELECT BranchID FROM #targets);

-- Re-check every constraint. An orphan row anywhere fails here and rolls everything back.
DECLARE @on nvarchar(max) = N'';
SELECT @on = @on + N'ALTER TABLE ' + QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name) + N' WITH CHECK CHECK CONSTRAINT ALL;'
FROM sys.tables WHERE is_ms_shipped = 0;
EXEC sys.sp_executesql @on;
IF OBJECT_ID(N'dbo.TR_CustomerCreditLedger_AppendOnly', N'TR') IS NOT NULL
    ENABLE TRIGGER dbo.TR_CustomerCreditLedger_AppendOnly ON dbo.CustomerCreditLedger;
IF OBJECT_ID(N'dbo.TR_CreditAuditLog_AppendOnly', N'TR') IS NOT NULL
    ENABLE TRIGGER dbo.TR_CreditAuditLog_AppendOnly ON dbo.CreditAuditLog;

COMMIT;

PRINT N'Done. What remains:';
SELECT BranchName, BranchCode, BranchID FROM dbo.Branches ORDER BY BranchName;
SELECT registry.PosNumber, registry.PosName, branch.BranchName
FROM dbo.CentralPosRegistry AS registry
LEFT JOIN dbo.Branches AS branch ON branch.BranchID = registry.BranchID
ORDER BY registry.PosNumber;
