-- «توجيه التحقق» log (15 Dec 2026, owner ask): one row each time the sale screen asks the cashier to verify a
-- customer's membership (or add one), and one row for how it ended: Verified (matching scan), Enrolled (scanned
-- account added to a customer with no membership), Refused («الزبون رفض» → one tier lower), Mismatch (scanned
-- account is not the member's → one tier lower), Skipped (optional rule skipped).
-- Written on the branch, relayed to XtraPOS_Central by the outbox worker (RelayedAt), read on central by the
-- «التدقيق والمراجعة ← التحقق» report. Same file on branch (077) and central (071). New table only. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.MembershipRoutingEvents', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.MembershipRoutingEvents
    (
        EventID uniqueidentifier NOT NULL CONSTRAINT PK_MembershipRoutingEvents PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        BranchID uniqueidentifier NOT NULL,
        StationID uniqueidentifier NULL,
        SaleContextID uniqueidentifier NULL,
        CustomerID uniqueidentifier NOT NULL,
        CustomerNumber nvarchar(50) NULL,
        CustomerName nvarchar(300) NULL,
        CashierUserID uniqueidentifier NULL,
        CashierName nvarchar(200) NULL,
        RuleName nvarchar(80) NULL,
        RoutingAction nvarchar(10) NOT NULL,
        IsRequired bit NOT NULL,
        Outcome nvarchar(20) NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_MembershipRoutingEvents_CreatedAt DEFAULT (SYSUTCDATETIME()),
        RelayedAt datetime2(0) NULL,
        CONSTRAINT CK_MembershipRoutingEvents_Outcome CHECK (Outcome IN (N'Shown', N'Verified', N'Enrolled', N'Refused', N'Mismatch', N'Skipped')),
        CONSTRAINT CK_MembershipRoutingEvents_Action CHECK (RoutingAction IN (N'Verify', N'Enroll'))
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_MembershipRoutingEvents_Business' AND object_id = OBJECT_ID(N'dbo.MembershipRoutingEvents'))
BEGIN
    CREATE INDEX IX_MembershipRoutingEvents_Business ON dbo.MembershipRoutingEvents (BusinessID, CreatedAt);
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_MembershipRoutingEvents_Pending' AND object_id = OBJECT_ID(N'dbo.MembershipRoutingEvents'))
BEGIN
    CREATE INDEX IX_MembershipRoutingEvents_Pending ON dbo.MembershipRoutingEvents (CreatedAt) WHERE RelayedAt IS NULL;
END;
