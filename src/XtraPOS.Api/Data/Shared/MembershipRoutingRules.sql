-- «توجيه التحقق» (membership verification routing), Dec 2026: the owner's rules that decide when the POS asks the
-- cashier to verify a customer's membership (or add one), mandatory or optional.
-- Append-only: every save is a new row holding the whole rule set as JSON; the newest row is in force.
-- A save on a branch is relayed to XtraPOS_Central (BranchOperationLog type MembershipRoutingRules) and every branch
-- copies the newest central row when it reads the rules.
-- Same file on the branch database and on XtraPOS_Central (branch 075, central 068). Adds one table only. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.MembershipRoutingRules', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.MembershipRoutingRules
    (
        RuleSetID uniqueidentifier NOT NULL CONSTRAINT PK_MembershipRoutingRules PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        RulesJson nvarchar(max) NOT NULL,
        CreatedAt datetime2(3) NOT NULL CONSTRAINT DF_MembershipRoutingRules_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByUserID uniqueidentifier NULL,
        CreatedByName nvarchar(200) NULL,
        Source nvarchar(20) NOT NULL CONSTRAINT DF_MembershipRoutingRules_Source DEFAULT (N'Branch'),
        RelayedAt datetime2(0) NULL,
        CONSTRAINT CK_MembershipRoutingRules_Json CHECK (ISJSON(RulesJson) = 1),
        CONSTRAINT CK_MembershipRoutingRules_Source CHECK (Source IN (N'Branch', N'Central'))
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_MembershipRoutingRules_Business' AND object_id = OBJECT_ID(N'dbo.MembershipRoutingRules'))
BEGIN
    CREATE INDEX IX_MembershipRoutingRules_Business ON dbo.MembershipRoutingRules (BusinessID, CreatedAt DESC);
END;
