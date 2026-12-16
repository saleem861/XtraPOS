-- «أجهزة الشركة» in the license screen (owner, 16 Dec 2026): the admin lists phones and POS computers, renames them,
-- stops one («فصل») so it no longer opens, or lets it work again. A stopped point keeps its number and name
-- (Status = N'Stopped'); nothing is deleted. Phones also remember the last employee who signed in on them.
-- Rebuilt CHECK and two nullable columns only. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.CentralPosRegistry', N'U') IS NOT NULL
   AND EXISTS (
       SELECT 1 FROM sys.check_constraints
       WHERE name = N'CK_CentralPosRegistry_Status'
         AND parent_object_id = OBJECT_ID(N'dbo.CentralPosRegistry')
         AND definition NOT LIKE N'%Stopped%')
    ALTER TABLE dbo.CentralPosRegistry DROP CONSTRAINT CK_CentralPosRegistry_Status;

IF OBJECT_ID(N'dbo.CentralPosRegistry', N'U') IS NOT NULL
   AND NOT EXISTS (
       SELECT 1 FROM sys.check_constraints
       WHERE name = N'CK_CentralPosRegistry_Status'
         AND parent_object_id = OBJECT_ID(N'dbo.CentralPosRegistry'))
    ALTER TABLE dbo.CentralPosRegistry ADD CONSTRAINT CK_CentralPosRegistry_Status
        CHECK (Status IN (N'Active', N'Revoked', N'Stopped'));

IF OBJECT_ID(N'dbo.CentralMobileDevices', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.CentralMobileDevices', N'LastUserID') IS NULL
    ALTER TABLE dbo.CentralMobileDevices ADD LastUserID uniqueidentifier NULL;

IF OBJECT_ID(N'dbo.CentralMobileDevices', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.CentralMobileDevices', N'LastLoginAt') IS NULL
    ALTER TABLE dbo.CentralMobileDevices ADD LastLoginAt datetime2(0) NULL;
