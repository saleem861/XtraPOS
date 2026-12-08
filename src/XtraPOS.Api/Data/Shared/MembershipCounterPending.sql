-- Unregistered account scanned at the sale counter (8 Dec 2026): keep the signed-in account for a few minutes
-- so the seller can add the customer or link the account to an existing customer.
-- Same file on central (054) and branch (065). Safe to run again. Deletes nothing.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.MembershipCounterCodes', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.MembershipCounterCodes', N'PendingProvider') IS NULL
        ALTER TABLE dbo.MembershipCounterCodes ADD PendingProvider nvarchar(20) NULL;
    IF COL_LENGTH(N'dbo.MembershipCounterCodes', N'PendingSubject') IS NULL
        ALTER TABLE dbo.MembershipCounterCodes ADD PendingSubject nvarchar(255) NULL;
    IF COL_LENGTH(N'dbo.MembershipCounterCodes', N'PendingEmail') IS NULL
        ALTER TABLE dbo.MembershipCounterCodes ADD PendingEmail nvarchar(320) NULL;
    IF COL_LENGTH(N'dbo.MembershipCounterCodes', N'PendingAt') IS NULL
        ALTER TABLE dbo.MembershipCounterCodes ADD PendingAt datetime2(3) NULL;
END;
