-- «الرواتب والمستحقات» (المالك 27 ديسمبر 2026): القسائم والدفعات والسلف والمستندات وتواقيع الاستلام.
-- لا حذف ولا تعديل لما اعتُمد: التصحيح بقسيمة لاحقة، والإلغاء والعكس حالة ومعها من نفّذها وسببها.
-- الأوقات UTC، والأيام يوم العمل بتوقيت المحل. على المركز (104) وعلى قاعدة الفرع (099): مع المركز تُستعمل جداوله وحدها،
-- والجهاز الواحد بلا مركز يستعمل قاعدته. جداول جديدة وأعمدة اختيارية، وآمن للتكرار.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

-- «طبيعة العمل»: اليومية، ودورة الاستحقاق (كل كم تُحسب القسيمة).
IF OBJECT_ID(N'dbo.StaffPay', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.StaffPay', N'PayCycle') IS NULL ALTER TABLE dbo.StaffPay ADD PayCycle nvarchar(10) NULL;
    IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_StaffPay_Type' AND definition LIKE N'%Daily%')
    BEGIN
        IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_StaffPay_Type') ALTER TABLE dbo.StaffPay DROP CONSTRAINT CK_StaffPay_Type;
        ALTER TABLE dbo.StaffPay ADD CONSTRAINT CK_StaffPay_Type CHECK (PayType IN (N'Monthly', N'Hourly', N'Daily', N'None'));
    END;
END;

-- النفقة المدفوعة لموظف (سلفة، مكافأة، عمل إضافي): المستفيد غير من سجّلها.
IF OBJECT_ID(N'dbo.CashExpenses', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.CashExpenses', N'BeneficiaryID') IS NULL ALTER TABLE dbo.CashExpenses ADD BeneficiaryID uniqueidentifier NULL;
    IF COL_LENGTH(N'dbo.CashExpenses', N'BeneficiaryName') IS NULL ALTER TABLE dbo.CashExpenses ADD BeneficiaryName nvarchar(150) NULL;
END;

-- وجهة ثابتة لأجور الموظفين من الجرار: غير ظاهرة في شاشة النفقات، ولا يكتبها ولا يعكسها إلا «دفع المستحقات».
IF OBJECT_ID(N'dbo.CashExpenseDestinations', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM dbo.CashExpenseDestinations WHERE DestinationID = N'7B2D9E41-6C08-5F3A-8D17-2E9A4C5B7F60')
BEGIN
    IF EXISTS (SELECT 1 FROM dbo.CashExpenseDestinations WHERE Name = N'رواتب الموظفين')
        UPDATE dbo.CashExpenseDestinations SET Name = N'رواتب الموظفين (قديم)', UpdatedAt = SYSUTCDATETIME() WHERE Name = N'رواتب الموظفين';

    INSERT INTO dbo.CashExpenseDestinations (DestinationID, Name, IsDefault, SortOrder, IsActive, LegacySerial, CreatedAt, UpdatedAt)
    VALUES (N'7B2D9E41-6C08-5F3A-8D17-2E9A4C5B7F60', N'رواتب الموظفين', 0, 100001, 0, NULL, SYSUTCDATETIME(), '2000-01-01');
END;

IF OBJECT_ID(N'dbo.StaffEmployment', N'U') IS NULL
    CREATE TABLE dbo.StaffEmployment
    (
        EmployeeID uniqueidentifier NOT NULL CONSTRAINT PK_StaffEmployment PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        StartDate date NULL,
        FixedDate date NULL,
        EndDate date NULL,
        JobTitle nvarchar(100) NULL,
        BankName nvarchar(100) NULL,
        BankAccount nvarchar(60) NULL,
        UpdatedAt datetime2(0) NOT NULL CONSTRAINT DF_StaffEmployment_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedByName nvarchar(150) NOT NULL
    );

-- علاوات شهرية وإجازات (اختيارية، من «الإعدادات»): تُحسب بالأيام بين تاريخيها، فيدخل كل يوم في فترته.
IF OBJECT_ID(N'dbo.StaffAllowances', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StaffAllowances
    (
        AllowanceID uniqueidentifier NOT NULL CONSTRAINT PK_StaffAllowances PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        Label nvarchar(100) NOT NULL,
        MonthlyAmount decimal(19, 2) NOT NULL,
        FromDate date NOT NULL,
        ToDate date NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_StaffAllowances_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByName nvarchar(150) NOT NULL,
        CONSTRAINT CK_StaffAllowances_Amount CHECK (MonthlyAmount > 0)
    );
    CREATE INDEX IX_StaffAllowances_Employee ON dbo.StaffAllowances (BusinessID, EmployeeID);
END;

IF OBJECT_ID(N'dbo.StaffLeaves', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.StaffLeaves
    (
        LeaveID uniqueidentifier NOT NULL CONSTRAINT PK_StaffLeaves PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        IsPaid bit NOT NULL,
        FromDate date NOT NULL,
        ToDate date NOT NULL,
        -- ساعات اليوم المدفوعة لمن أجره بالساعة.
        HoursPerDay decimal(5, 2) NULL,
        Note nvarchar(300) NULL,
        Cancelled bit NOT NULL CONSTRAINT DF_StaffLeaves_Cancelled DEFAULT (0),
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_StaffLeaves_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByName nvarchar(150) NOT NULL,
        CONSTRAINT CK_StaffLeaves_Range CHECK (ToDate >= FromDate)
    );
    CREATE INDEX IX_StaffLeaves_Employee ON dbo.StaffLeaves (BusinessID, EmployeeID);
END;

-- كل حفظ صف جديد، والأحدث هو الساري. القسائم المعتمدة لا تتغير به.
IF OBJECT_ID(N'dbo.PayrollSettings', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PayrollSettings
    (
        VersionID int IDENTITY(1, 1) NOT NULL CONSTRAINT PK_PayrollSettings PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        Settings nvarchar(max) NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_PayrollSettings_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByID uniqueidentifier NOT NULL,
        CreatedByName nvarchar(150) NOT NULL
    );
    CREATE INDEX IX_PayrollSettings_Business ON dbo.PayrollSettings (BusinessID, VersionID);
END;

IF OBJECT_ID(N'dbo.PayrollSlips', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PayrollSlips
    (
        SlipID uniqueidentifier NOT NULL CONSTRAINT PK_PayrollSlips PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        SlipNumber int NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        EmployeeName nvarchar(150) NOT NULL,
        Cycle nvarchar(10) NOT NULL,
        FromDate date NOT NULL,
        ToDate date NOT NULL,
        Gross decimal(19, 2) NOT NULL,
        Deductions decimal(19, 2) NOT NULL,
        Net decimal(19, 2) NOT NULL,
        Status nvarchar(10) NOT NULL CONSTRAINT DF_PayrollSlips_Status DEFAULT (N'Approved'),
        ApprovedAt datetime2(0) NOT NULL CONSTRAINT DF_PayrollSlips_ApprovedAt DEFAULT (SYSUTCDATETIME()),
        ApprovedByID uniqueidentifier NOT NULL,
        ApprovedByName nvarchar(150) NOT NULL,
        CancelledAt datetime2(0) NULL,
        CancelledByName nvarchar(150) NULL,
        CancelReason nvarchar(300) NULL,
        CONSTRAINT CK_PayrollSlips_Status CHECK (Status IN (N'Approved', N'Cancelled')),
        CONSTRAINT CK_PayrollSlips_Net CHECK (Net >= 0 AND Net = Gross - Deductions)
    );
    CREATE UNIQUE INDEX UX_PayrollSlips_Number ON dbo.PayrollSlips (BusinessID, SlipNumber);
    CREATE INDEX IX_PayrollSlips_Employee ON dbo.PayrollSlips (BusinessID, EmployeeID, ToDate);
END;

IF OBJECT_ID(N'dbo.PayrollSlipLines', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PayrollSlipLines
    (
        SlipID uniqueidentifier NOT NULL CONSTRAINT FK_PayrollSlipLines_Slip REFERENCES dbo.PayrollSlips (SlipID),
        LineIndex int NOT NULL,
        Kind nvarchar(20) NOT NULL,
        Label nvarchar(300) NOT NULL,
        Quantity decimal(19, 4) NULL,
        Rate decimal(19, 4) NULL,
        -- الخصم وقسط السلفة سالبان.
        Amount decimal(19, 2) NOT NULL,
        -- البند أو السلفة التي سُوّيت بهذا السطر.
        SourceID uniqueidentifier NULL,
        CONSTRAINT PK_PayrollSlipLines PRIMARY KEY (SlipID, LineIndex)
    );
    CREATE INDEX IX_PayrollSlipLines_Source ON dbo.PayrollSlipLines (SourceID) WHERE SourceID IS NOT NULL;
END;

-- ما استُحق عن كل يوم في قسيمة معتمدة: المستحق الجديد = أجر اليوم ناقص مجموع هذا، فلا يُدفع يوم مرتين،
-- وتصحيح دوام يوم معتمد يظهر فرقاً في القسيمة التالية. ومنه تكلفة الأجور المعتمدة في الربح والخسارة.
IF OBJECT_ID(N'dbo.PayrollDays', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PayrollDays
    (
        SlipID uniqueidentifier NOT NULL CONSTRAINT FK_PayrollDays_Slip REFERENCES dbo.PayrollSlips (SlipID),
        EmployeeID uniqueidentifier NOT NULL,
        WorkDate date NOT NULL,
        -- Wage: أجر اليوم. Allowance: علاوته. Overtime: زيادة العمل الإضافي. Extra: مكافأة بمبلغ، للتكلفة فقط.
        Kind nvarchar(10) NOT NULL,
        -- الفرع الذي عمل فيه، أو معرّف فارغ لما هو على الشركة كلها.
        BranchID uniqueidentifier NOT NULL,
        Minutes decimal(19, 4) NOT NULL,
        Amount decimal(19, 6) NOT NULL,
        CONSTRAINT PK_PayrollDays PRIMARY KEY (SlipID, WorkDate, Kind, BranchID)
    );
    CREATE INDEX IX_PayrollDays_Employee ON dbo.PayrollDays (EmployeeID, WorkDate) INCLUDE (Kind, Amount, Minutes);
END;

-- إضافات وخصميات بمبلغ: مقترحة ثم معتمدة، وتدخل قسيمة واحدة أو أكثر حتى تُستوفى.
IF OBJECT_ID(N'dbo.PayrollItems', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PayrollItems
    (
        ItemID uniqueidentifier NOT NULL CONSTRAINT PK_PayrollItems PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        EmployeeName nvarchar(150) NOT NULL,
        Kind nvarchar(20) NOT NULL,
        Amount decimal(19, 2) NOT NULL,
        ItemDate date NOT NULL,
        Note nvarchar(300) NULL,
        Status nvarchar(10) NOT NULL,
        -- CashError: خطأ الجرار. Rule: بند متكرر أو اقتراح تلقائي عن فترة.
        Source nvarchar(20) NOT NULL,
        SourceID uniqueidentifier NULL,
        SourceKey nvarchar(60) NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_PayrollItems_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByID uniqueidentifier NOT NULL,
        CreatedByName nvarchar(150) NOT NULL,
        DecidedAt datetime2(0) NULL,
        DecidedByName nvarchar(150) NULL,
        DecisionNote nvarchar(300) NULL,
        CONSTRAINT CK_PayrollItems_Status CHECK (Status IN (N'Proposed', N'Approved', N'Cancelled')),
        CONSTRAINT CK_PayrollItems_Amount CHECK (Amount > 0)
    );
    CREATE INDEX IX_PayrollItems_Employee ON dbo.PayrollItems (BusinessID, EmployeeID, Status);
    -- الخطأ نفسه لا يُخصم مرتين، والبند المتكرر لا يتكرر للفترة نفسها.
    CREATE UNIQUE INDEX UX_PayrollItems_Source ON dbo.PayrollItems (Source, SourceID) WHERE SourceID IS NOT NULL AND Status <> N'Cancelled';
    CREATE UNIQUE INDEX UX_PayrollItems_Key ON dbo.PayrollItems (EmployeeID, SourceKey) WHERE SourceKey IS NOT NULL;
END;

IF OBJECT_ID(N'dbo.PayrollAdvances', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PayrollAdvances
    (
        -- معرّف الدفعة التي صُرفت بها، أو معرّف جديد لرصيد سابق.
        AdvanceID uniqueidentifier NOT NULL CONSTRAINT PK_PayrollAdvances PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        EmployeeName nvarchar(150) NOT NULL,
        Amount decimal(19, 2) NOT NULL,
        GivenOn date NOT NULL,
        -- قسط كل قسيمة. فارغ: تُسوّى كاملة من أول قسيمة.
        Installment decimal(19, 2) NULL,
        -- لا يُقترح خصمها قبل هذا اليوم.
        RepayFrom date NOT NULL,
        IsOpening bit NOT NULL,
        Note nvarchar(300) NULL,
        Status nvarchar(10) NOT NULL CONSTRAINT DF_PayrollAdvances_Status DEFAULT (N'Active'),
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_PayrollAdvances_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByName nvarchar(150) NOT NULL,
        CONSTRAINT CK_PayrollAdvances_Status CHECK (Status IN (N'Active', N'Cancelled')),
        CONSTRAINT CK_PayrollAdvances_Amount CHECK (Amount > 0 AND (Installment IS NULL OR Installment > 0))
    );
    CREATE INDEX IX_PayrollAdvances_Employee ON dbo.PayrollAdvances (BusinessID, EmployeeID, Status);
END;

IF OBJECT_ID(N'dbo.PayrollPayments', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PayrollPayments
    (
        -- هو نفسه معرّف حركة الجرار (CashExpenses) للنقدي.
        PaymentID uniqueidentifier NOT NULL CONSTRAINT PK_PayrollPayments PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        PaymentNumber int NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        EmployeeName nvarchar(150) NOT NULL,
        -- Wage: من المستحق. Advance: سلفة. Bonus وOvertime: صُرفت مباشرة. Repay: الموظف سدّد سلفة (AdvanceID).
        Kind nvarchar(10) NOT NULL,
        Method nvarchar(10) NOT NULL,
        Amount decimal(19, 2) NOT NULL,
        -- Pending: لم يخرج من الجرار بعد، أو تحويل بنكي لم يُؤكَّد.
        Status nvarchar(10) NOT NULL,
        AdvanceID uniqueidentifier NULL,
        BranchID uniqueidentifier NOT NULL,
        BranchName nvarchar(200) NULL,
        Reference nvarchar(100) NULL,
        Note nvarchar(300) NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_PayrollPayments_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CreatedByID uniqueidentifier NOT NULL,
        CreatedByName nvarchar(150) NOT NULL,
        ConfirmedAt datetime2(0) NULL,
        ReversedAt datetime2(0) NULL,
        ReversedByName nvarchar(150) NULL,
        ReverseReason nvarchar(300) NULL,
        CONSTRAINT CK_PayrollPayments_Kind CHECK (Kind IN (N'Wage', N'Advance', N'Bonus', N'Overtime', N'Repay')),
        CONSTRAINT CK_PayrollPayments_Method CHECK (Method IN (N'Cash', N'Bank')),
        CONSTRAINT CK_PayrollPayments_Status CHECK (Status IN (N'Pending', N'Confirmed', N'Reversed')),
        CONSTRAINT CK_PayrollPayments_Amount CHECK (Amount > 0)
    );
    CREATE UNIQUE INDEX UX_PayrollPayments_Number ON dbo.PayrollPayments (BusinessID, PaymentNumber);
    CREATE INDEX IX_PayrollPayments_Employee ON dbo.PayrollPayments (BusinessID, EmployeeID, Kind, Status);
END;

IF OBJECT_ID(N'dbo.PayrollPaymentSlips', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PayrollPaymentSlips
    (
        PaymentID uniqueidentifier NOT NULL CONSTRAINT FK_PayrollPaymentSlips_Payment REFERENCES dbo.PayrollPayments (PaymentID),
        SlipID uniqueidentifier NOT NULL CONSTRAINT FK_PayrollPaymentSlips_Slip REFERENCES dbo.PayrollSlips (SlipID),
        Amount decimal(19, 2) NOT NULL,
        CONSTRAINT PK_PayrollPaymentSlips PRIMARY KEY (PaymentID, SlipID),
        CONSTRAINT CK_PayrollPaymentSlips_Amount CHECK (Amount > 0)
    );
    CREATE INDEX IX_PayrollPaymentSlips_Slip ON dbo.PayrollPaymentSlips (SlipID);
END;

-- المستند كما صدر: Content ثابت وContentHash بصمته SHA-256، والتوقيع على هذه البصمة.
IF OBJECT_ID(N'dbo.PayrollDocuments', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PayrollDocuments
    (
        DocumentID uniqueidentifier NOT NULL CONSTRAINT PK_PayrollDocuments PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        Kind nvarchar(10) NOT NULL,
        SourceID uniqueidentifier NOT NULL,
        VersionNumber int NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        Content nvarchar(max) NOT NULL,
        ContentHash binary(32) NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_PayrollDocuments_CreatedAt DEFAULT (SYSUTCDATETIME()),
        -- None: قسيمة، لا استلام فيها. Paper: إثبات ورقي راجعه المسؤول، ولا يُعرض كتوقيع إلكتروني.
        AckStatus nvarchar(10) NOT NULL,
        AckAt datetime2(0) NULL,
        AckNote nvarchar(300) NULL,
        AckByName nvarchar(150) NULL,
        CONSTRAINT CK_PayrollDocuments_Kind CHECK (Kind IN (N'Slip', N'Receipt')),
        CONSTRAINT CK_PayrollDocuments_Ack CHECK (AckStatus IN (N'None', N'Pending', N'Signed', N'Declined', N'Objection', N'Paper', N'Cancelled'))
    );
    CREATE UNIQUE INDEX UX_PayrollDocuments_Source ON dbo.PayrollDocuments (Kind, SourceID, VersionNumber);
    CREATE INDEX IX_PayrollDocuments_Employee ON dbo.PayrollDocuments (BusinessID, EmployeeID, CreatedAt);
END;

IF OBJECT_ID(N'dbo.PayrollChallenges', N'U') IS NULL
    CREATE TABLE dbo.PayrollChallenges
    (
        Challenge nvarchar(60) COLLATE Latin1_General_BIN2 NOT NULL CONSTRAINT PK_PayrollChallenges PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        DeviceID uniqueidentifier NOT NULL,
        DocumentID uniqueidentifier NOT NULL,
        VersionNumber int NOT NULL,
        ContentHash binary(32) NOT NULL,
        PaymentID uniqueidentifier NOT NULL,
        Amount decimal(19, 2) NOT NULL,
        ExpiresAt datetime2(0) NOT NULL,
        UsedAt datetime2(0) NULL
    );

-- دليل التوقيع كاملاً، ومنه يُعاد التحقق لاحقاً حتى لو أُلغيت بصمة الهاتف بعده.
IF OBJECT_ID(N'dbo.PayrollSignatures', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PayrollSignatures
    (
        SignatureID uniqueidentifier NOT NULL CONSTRAINT PK_PayrollSignatures PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        DocumentID uniqueidentifier NOT NULL CONSTRAINT FK_PayrollSignatures_Document REFERENCES dbo.PayrollDocuments (DocumentID),
        VersionNumber int NOT NULL,
        ContentHash binary(32) NOT NULL,
        PaymentID uniqueidentifier NOT NULL,
        Amount decimal(19, 2) NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        EmployeeName nvarchar(150) NOT NULL,
        DeviceID uniqueidentifier NOT NULL,
        AckText nvarchar(500) NOT NULL,
        Challenge nvarchar(60) NOT NULL,
        CredentialID varbinary(255) NOT NULL,
        AuthenticatorData varbinary(max) NOT NULL,
        ClientDataJSON nvarchar(max) NOT NULL,
        Signature varbinary(max) NOT NULL,
        PublicKeyX varbinary(32) NOT NULL,
        PublicKeyY varbinary(32) NOT NULL,
        RpID nvarchar(255) NOT NULL,
        Origin nvarchar(300) NOT NULL,
        SignedAt datetime2(0) NOT NULL CONSTRAINT DF_PayrollSignatures_SignedAt DEFAULT (SYSUTCDATETIME())
    );
    CREATE UNIQUE INDEX UX_PayrollSignatures_Document ON dbo.PayrollSignatures (DocumentID, VersionNumber);
END;

-- رمز QR مؤقت يفتح السند على هاتف صاحبه. يُحفظ مجموع الرمز لا الرمز، ولا يغني عن دخول الموظف وبصمته.
IF OBJECT_ID(N'dbo.PayrollSignLinks', N'U') IS NULL
    CREATE TABLE dbo.PayrollSignLinks
    (
        TokenHash binary(32) NOT NULL CONSTRAINT PK_PayrollSignLinks PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        DocumentID uniqueidentifier NOT NULL,
        VersionNumber int NOT NULL,
        ExpiresAt datetime2(0) NOT NULL,
        CreatedByName nvarchar(150) NOT NULL
    );

IF OBJECT_ID(N'dbo.PayrollObjections', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PayrollObjections
    (
        ObjectionID uniqueidentifier NOT NULL CONSTRAINT PK_PayrollObjections PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        EmployeeName nvarchar(150) NOT NULL,
        DocumentID uniqueidentifier NULL,
        Note nvarchar(500) NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_PayrollObjections_CreatedAt DEFAULT (SYSUTCDATETIME()),
        Reply nvarchar(500) NULL,
        RepliedAt datetime2(0) NULL,
        RepliedByName nvarchar(150) NULL
    );
    CREATE INDEX IX_PayrollObjections_Business ON dbo.PayrollObjections (BusinessID, RepliedAt, CreatedAt);
END;

IF OBJECT_ID(N'dbo.PayrollLog', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PayrollLog
    (
        LogID bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_PayrollLog PRIMARY KEY,
        BusinessID uniqueidentifier NOT NULL,
        EmployeeID uniqueidentifier NULL,
        Action nvarchar(30) NOT NULL,
        TargetID uniqueidentifier NULL,
        Details nvarchar(max) NULL,
        ActorID uniqueidentifier NOT NULL,
        ActorName nvarchar(150) NOT NULL,
        CreatedAt datetime2(0) NOT NULL CONSTRAINT DF_PayrollLog_CreatedAt DEFAULT (SYSUTCDATETIME())
    );
    CREATE INDEX IX_PayrollLog_Business ON dbo.PayrollLog (BusinessID, EmployeeID, LogID);
END;

-- الصلاحيات: افتراضياً لدور المدير وحده، وتُغيَّر لكل موظف من «صلاحيات».
INSERT INTO dbo.Permissions (PermissionID, PermissionCode, PermissionName, Module, IsActive, CreatedAt)
SELECT NEWID(), wanted.Code, wanted.Name, N'Payroll', 1, SYSUTCDATETIME()
FROM (VALUES
    (N'Payroll.View', N'الرواتب: عرض'),
    (N'Payroll.Prepare', N'الرواتب: إعداد الإضافات والخصميات'),
    (N'Payroll.Approve', N'الرواتب: اعتماد المستحقات'),
    (N'Payroll.Pay', N'الرواتب: دفع الموظفين'),
    (N'Payroll.Advances', N'الرواتب: السلف'),
    (N'Payroll.Settings', N'الرواتب: الإعدادات'),
    (N'Payroll.Audit', N'الرواتب: التواقيع والتدقيق')) AS wanted (Code, Name)
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions AS existing WHERE existing.PermissionCode = wanted.Code);

INSERT INTO dbo.RolePermissions (RoleID, PermissionID, GrantedAt)
SELECT role.RoleID, permission.PermissionID, SYSUTCDATETIME()
FROM dbo.Roles AS role
INNER JOIN dbo.Permissions AS permission ON permission.PermissionCode LIKE N'Payroll.%'
WHERE role.RoleCode IN (N'Admin', N'Manager')
  AND NOT EXISTS (
    SELECT 1 FROM dbo.RolePermissions AS existing
    WHERE existing.RoleID = role.RoleID AND existing.PermissionID = permission.PermissionID);
