-- «سجل المهمات اليومية» المرحلة الثالثة (المالك 26 ديسمبر 2026): قرار المسؤول على ملخص وردية الموظف.
-- الملخص نفسه يُحسب من المهام وقت العرض، ولا صف هنا قبل أول قرار. على المركز (101) وقاعدة الفرع (097). إضافي وآمن للتكرار.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.DailyTaskShifts', N'U') IS NULL
    CREATE TABLE dbo.DailyTaskShifts
    (
        BusinessID uniqueidentifier NOT NULL,
        WorkDate date NOT NULL,
        EmployeeID uniqueidentifier NOT NULL,
        -- Approved: اعتُمد. Returned: طُلب تصحيح. Answered: أنهى الموظف التصحيح وينتظر المسؤول.
        State nvarchar(10) NOT NULL CONSTRAINT CK_DailyTaskShifts_State CHECK (State IN (N'Approved', N'Returned', N'Answered')),
        -- الأرقام كما اعتُمدت: تغيّرها بعد ذلك يظهر للمسؤول.
        Summary nvarchar(500) NULL,
        Note nvarchar(500) NULL,
        ReviewedByID uniqueidentifier NOT NULL,
        ReviewedByName nvarchar(150) NOT NULL,
        ReviewedAt datetime2(0) NOT NULL,
        RecordVersion int NOT NULL CONSTRAINT DF_DailyTaskShifts_RecordVersion DEFAULT (1),
        CONSTRAINT PK_DailyTaskShifts PRIMARY KEY (BusinessID, WorkDate, EmployeeID)
    );
