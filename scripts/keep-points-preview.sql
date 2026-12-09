-- READ-ONLY preview. Run on XtraPOS_Central. Changes nothing.
-- Shows which branches and points (POS numbers) match the names to keep,
-- and what scripts/keep-points-delete.sql would remove.
-- A name matches a branch name, a branch code, or a point name (PosName).
SET NOCOUNT ON;

DECLARE @keepNames TABLE (Name nvarchar(200) PRIMARY KEY);
INSERT INTO @keepNames (Name) VALUES (N'omen'), (N'Shop1P2');

-- Points kept: a point whose own name matches, or any point of a branch whose name/code matches.
IF OBJECT_ID(N'tempdb..#keepPoints') IS NOT NULL DROP TABLE #keepPoints;
SELECT registry.PosNumber, registry.BranchID
INTO #keepPoints
FROM dbo.CentralPosRegistry AS registry
INNER JOIN dbo.Branches AS branch ON branch.BranchID = registry.BranchID
WHERE registry.PosName IN (SELECT Name FROM @keepNames)
   OR branch.BranchName IN (SELECT Name FROM @keepNames)
   OR branch.BranchCode IN (SELECT Name FROM @keepNames);

-- Branches kept: matched by name/code, or owning a kept point.
IF OBJECT_ID(N'tempdb..#keepBranches') IS NOT NULL DROP TABLE #keepBranches;
SELECT branch.BranchID
INTO #keepBranches
FROM dbo.Branches AS branch
WHERE branch.BranchName IN (SELECT Name FROM @keepNames)
   OR branch.BranchCode IN (SELECT Name FROM @keepNames)
   OR branch.BranchID IN (SELECT BranchID FROM #keepPoints);

PRINT N'=== 1) Names to keep and what each matched ===';
SELECT keep.Name,
       (SELECT COUNT(*) FROM dbo.Branches AS b WHERE b.BranchName = keep.Name OR b.BranchCode = keep.Name) AS MatchedBranches,
       (SELECT COUNT(*) FROM dbo.CentralPosRegistry AS r WHERE r.PosName = keep.Name) AS MatchedPoints
FROM @keepNames AS keep;

PRINT N'=== 2) All branches: KEEP or DELETE ===';
SELECT CASE WHEN branch.BranchID IN (SELECT BranchID FROM #keepBranches) THEN N'KEEP' ELSE N'DELETE' END AS Action,
       branch.BranchName, branch.BranchCode, branch.BranchType, branch.IsActive, branch.BranchID,
       business.BusinessName,
       (SELECT COUNT(*) FROM dbo.Sales AS sale WHERE sale.BranchID = branch.BranchID) AS SalesCount,
       (SELECT COUNT(*) FROM dbo.CentralPosRegistry AS r WHERE r.BranchID = branch.BranchID) AS PointCount
FROM dbo.Branches AS branch
LEFT JOIN dbo.Businesses AS business ON business.BusinessID = branch.BusinessID
ORDER BY Action DESC, branch.BranchName;

PRINT N'=== 3) All points (POS numbers): KEEP or DELETE ===';
SELECT CASE WHEN registry.PosNumber IN (SELECT PosNumber FROM #keepPoints) THEN N'KEEP' ELSE N'DELETE' END AS Action,
       registry.PosNumber, registry.PosName, branch.BranchName, registry.Status, registry.DeviceID
FROM dbo.CentralPosRegistry AS registry
LEFT JOIN dbo.Branches AS branch ON branch.BranchID = registry.BranchID
ORDER BY Action DESC, registry.PosNumber;

IF OBJECT_ID(N'dbo.CentralMobileDevices', N'U') IS NOT NULL
BEGIN
    PRINT N'=== 4) Mobile (follower) devices: KEEP or DELETE ===';
    SELECT CASE WHEN device.PosNumber IN (SELECT PosNumber FROM #keepPoints) THEN N'KEEP' ELSE N'DELETE' END AS Action,
           device.PosNumber, device.DeviceName, device.Platform, branch.BranchName, device.IsActive, device.LastSeenAt
    FROM dbo.CentralMobileDevices AS device
    LEFT JOIN dbo.Branches AS branch ON branch.BranchID = device.BranchID
    ORDER BY Action DESC, device.PosNumber;
END

PRINT N'=== 5) Rows that will be deleted, per table (branches marked DELETE) ===';
IF OBJECT_ID(N'tempdb..#counts') IS NOT NULL DROP TABLE #counts;
CREATE TABLE #counts (TableName sysname, ColumnName sysname, RowsToDelete int);
DECLARE @s sysname, @t sysname, @c sysname, @stmt nvarchar(max);
DECLARE cur CURSOR LOCAL FAST_FORWARD FOR
    SELECT SCHEMA_NAME(t.schema_id), t.name, c.name
    FROM sys.columns AS c
    INNER JOIN sys.tables AS t ON t.object_id = c.object_id
    WHERE c.name IN (N'BranchID', N'OriginBranchID', N'SourceBranchID', N'DestinationBranchID')
      AND t.is_ms_shipped = 0;
OPEN cur;
FETCH NEXT FROM cur INTO @s, @t, @c;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @stmt = N'INSERT INTO #counts SELECT @t, @c, COUNT(*) FROM ' + QUOTENAME(@s) + N'.' + QUOTENAME(@t)
        + N' WHERE ' + QUOTENAME(@c) + N' IS NOT NULL AND ' + QUOTENAME(@c) + N' NOT IN (SELECT BranchID FROM #keepBranches);';
    EXEC sys.sp_executesql @stmt, N'@t sysname, @c sysname', @t = @t, @c = @c;
    FETCH NEXT FROM cur INTO @s, @t, @c;
END
CLOSE cur;
DEALLOCATE cur;
SELECT TableName, ColumnName, RowsToDelete FROM #counts WHERE RowsToDelete > 0 ORDER BY TableName;

PRINT N'=== 6) Summary ===';
SELECT (SELECT COUNT(*) FROM dbo.Branches WHERE BranchID NOT IN (SELECT BranchID FROM #keepBranches)) AS BranchesToDelete,
       (SELECT COUNT(*) FROM #keepBranches) AS BranchesToKeep,
       (SELECT COUNT(*) FROM dbo.CentralPosRegistry WHERE PosNumber NOT IN (SELECT PosNumber FROM #keepPoints)) AS PointsToDelete,
       (SELECT COUNT(*) FROM #keepPoints) AS PointsToKeep;
