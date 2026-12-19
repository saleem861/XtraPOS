-- «أيقونة بطاقة العضوية» (owner, 19 Dec 2026): the owner uploads an icon image in «تصميم بطاقة العضوية»; it becomes
-- the home-screen icon of the membership card installed on the customer's phone.
-- Three nullable columns on MembershipCardDesigns: the 192 px and 512 px PNG files and a version that changes
-- with every upload. Same file on the branch database and on XtraPOS_Central (branch 084, central 083).
-- Additive. Safe to run again.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.MembershipCardDesigns', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.MembershipCardDesigns', N'IconVersion') IS NULL
    ALTER TABLE dbo.MembershipCardDesigns ADD
        Icon192 varbinary(max) NULL,
        Icon512 varbinary(max) NULL,
        IconVersion nvarchar(32) NULL;
