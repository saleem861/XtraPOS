-- «بطاقة العضوية في المحفظة» (owner, 18 Dec 2026): a customer without a membership scans a QR on the customer
-- screen and gets a membership card in Google Wallet / Apple Wallet with a barcode of their own. In the membership
-- tables the card is one more identity: Provider = N'Wallet', ProviderSubject = the 16-digit card number.
--   1. CustomerMembershipIdentities.Provider now also accepts N'Wallet'.
--   2. MembershipCardDesigns: one row per business with the card design from «تصميم بطاقة العضوية» in settings.
-- Same file on the branch database and on XtraPOS_Central (branch 083, central 082). Additive. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE name = N'CK_CustomerMembershipIdentities_Provider'
      AND parent_object_id = OBJECT_ID(N'dbo.CustomerMembershipIdentities')
      AND definition NOT LIKE N'%Wallet%')
    ALTER TABLE dbo.CustomerMembershipIdentities DROP CONSTRAINT CK_CustomerMembershipIdentities_Provider;

IF OBJECT_ID(N'dbo.CustomerMembershipIdentities', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_CustomerMembershipIdentities_Provider' AND parent_object_id = OBJECT_ID(N'dbo.CustomerMembershipIdentities'))
    EXEC (N'ALTER TABLE dbo.CustomerMembershipIdentities ADD CONSTRAINT CK_CustomerMembershipIdentities_Provider CHECK (Provider IN (N''Google'', N''Apple'', N''Wallet''));');

IF OBJECT_ID(N'dbo.MembershipCardDesigns', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.MembershipCardDesigns
    (
        BusinessID uniqueidentifier NOT NULL CONSTRAINT PK_MembershipCardDesigns PRIMARY KEY,
        DesignJson nvarchar(max) NOT NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_MembershipCardDesigns_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedByName nvarchar(200) NULL,
        CONSTRAINT CK_MembershipCardDesigns_Json CHECK (ISJSON(DesignJson) = 1)
    );
END;
