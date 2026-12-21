using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Setup;

namespace XtraPOS.Api.Sales;

/// <summary>
/// أرقام فواتير الكاونتر بقاعدة خاصة (المالك 21 ديسمبر 2026): كان تسلسله يبدأ من 1 كحاسوب الفرع، والمركز لا يقبل
/// الرقم نفسه مرتين في الفرع، فتتوقف بيعاته عن الترحيل. الآن له كتلة نقطته كالجهاز التابع (النقطة 23: من 2300000001).
/// البيعة القديمة يبقى رقمها ظاهراً في آخر رقمها الجديد: 17 تصبح 2300000017.
/// </summary>
public static class CounterSaleNumbers
{
    private const long Block = CentralFollowerRoute.SaleNumberBlock;

    public static long Moved(int posNumber, long number) => posNumber * Block + number;

    /// <summary>
    /// ينقل تسلسل القاعدة المحلية إلى كتلة النقطة، ومعه الفواتير المعلّقة (المسودات). لا يفعل شيئاً إن كان التسلسل فيها.
    /// </summary>
    /// <param name="lastUsed">آخر رقم في كتلة النقطة على المركز (إعادة إعداد الكاونتر نفسه بقاعدة جديدة).</param>
    public static async Task PrepareAsync(SqlConnection local, int posNumber, CancellationToken cancellationToken, long lastUsed = 0)
    {
        var (first, last) = CentralFollowerRoute.SaleNumberRange(posNumber);
        await using var transaction = (SqlTransaction)await local.BeginTransactionAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            DECLARE @current bigint = (SELECT CONVERT(bigint, current_value) FROM sys.sequences
                                       WHERE name = N'SaleNumberSequence' AND schema_id = SCHEMA_ID(N'dbo'));
            IF @current IS NOT NULL AND @current NOT BETWEEN @first AND @last
            BEGIN
                DECLARE @low bigint, @high bigint;
                SELECT @low = MAX(CASE WHEN SaleNumber < @block THEN SaleNumber END),
                       @high = MAX(CASE WHEN SaleNumber BETWEEN @first AND @last THEN SaleNumber END)
                FROM dbo.Sales WITH (TABLOCKX, HOLDLOCK);
                -- تسلسل لم يُستعمل بعد (1 ولا فواتير): أول فاتورة هي الأولى في الكتلة.
                IF @current > 1 AND @current < @block SET @low = CASE WHEN ISNULL(@low, 0) > @current THEN @low ELSE @current END;
                SET @low = @first - 1 + ISNULL(@low, 0);
                DECLARE @next bigint = (SELECT MAX(value) FROM (VALUES (@low), (ISNULL(@high, 0)), (@used)) AS numbers(value)) + 1;
                DECLARE @sql nvarchar(200) = N'ALTER SEQUENCE dbo.SaleNumberSequence RESTART WITH ' + CONVERT(nvarchar(20), @next) + N';';
                EXEC (@sql);
                UPDATE dbo.Sales SET SaleNumber = @first - 1 + SaleNumber WHERE Status = N'Draft' AND SaleNumber < @block;
            END;
            """,
            local,
            transaction);
        command.Parameters.Add("@first", SqlDbType.BigInt).Value = first;
        command.Parameters.Add("@last", SqlDbType.BigInt).Value = last;
        command.Parameters.Add("@block", SqlDbType.BigInt).Value = Block;
        command.Parameters.Add("@used", SqlDbType.BigInt).Value = lastUsed;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>عند تشغيل البرنامج: كاونتر أُعد قبل هذا الإصلاح ينتقل إلى كتلته. قاعدة الفرع العادية لا تتغير.</summary>
    public static async Task PrepareIfCounterAsync(SqlConnection local, CancellationToken cancellationToken)
    {
        if (await CounterDatabase.PosNumberAsync(local, cancellationToken) is int posNumber)
        {
            await PrepareAsync(local, posNumber, cancellationToken);
        }
    }

    public static async Task<long> LastUsedOnCentralAsync(SqlConnection central, Guid branchId, int posNumber, CancellationToken cancellationToken)
    {
        var (first, last) = CentralFollowerRoute.SaleNumberRange(posNumber);
        await using var command = new SqlCommand(
            """
            IF OBJECT_ID(N'dbo.Sales', N'U') IS NOT NULL
                SELECT MAX(SaleNumber) FROM dbo.Sales WHERE BranchID = @branch AND SaleNumber BETWEEN @first AND @last;
            """,
            central);
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
        command.Parameters.Add("@first", SqlDbType.BigInt).Value = first;
        command.Parameters.Add("@last", SqlDbType.BigInt).Value = last;
        return await command.ExecuteScalarAsync(cancellationToken) is long number ? number : 0;
    }

    /// <summary>قبل ترحيل بيعة كاونتر لم تصل المركز ورقمها من التسلسل القديم: تأخذ رقماً من كتلة النقطة.</summary>
    public static async Task MoveUnsentAsync(SqlConnection local, SqlConnection central, Guid saleId, CancellationToken cancellationToken)
    {
        if (await CounterDatabase.PosNumberAsync(local, cancellationToken) is not int posNumber) return;
        if (await NumberAsync(local, saleId, cancellationToken) is not long number || number >= Block) return;
        if (await NumberAsync(central, saleId, cancellationToken) is not null) return;
        var target = await FreeNumberAsync(local, posNumber, number, cancellationToken);
        // مرجع الذمة على المركز أولاً: إن انقطع الاتصال تُعاد الخطوتان في المحاولة التالية.
        await RenumberAsync(central, saleId, target, cancellationToken);
        await RenumberAsync(local, saleId, target, cancellationToken);
    }

    /// <summary>
    /// بيعات الكاونتر التي وصلت المركز برقم لم يبلغه حاسوب الفرع بعد: كانت ستوقف بيعة حاسوب الفرع حين يصل إليه،
    /// فتنتقل إلى كتلة النقطة. ما سبقه حاسوب الفرع لا يتصادم ويبقى برقمه المطبوع.
    /// </summary>
    public static async Task<int> MoveAheadOfBranchAsync(SqlConnection local, SqlConnection central, CancellationToken cancellationToken)
    {
        if (await CounterDatabase.PosNumberAsync(local, cancellationToken) is not int posNumber) return 0;
        var sales = new List<(Guid SaleId, Guid BranchId, Guid StationId, long Number)>();
        await using (var read = new SqlCommand(
            "SELECT SaleID, BranchID, POSStationID, SaleNumber FROM dbo.Sales WHERE Status = N'Completed' AND SaleNumber < @block ORDER BY SaleNumber;",
            local))
        {
            read.Parameters.Add("@block", SqlDbType.BigInt).Value = Block;
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                sales.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt64(3)));
            }
        }

        if (sales.Count == 0) return 0;
        long branchLast;
        await using (var highest = new SqlCommand(
            "SELECT ISNULL(MAX(SaleNumber), 0) FROM dbo.Sales WHERE BranchID = @branch AND POSStationID <> @station AND SaleNumber < @block;",
            central))
        {
            highest.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = sales[0].BranchId;
            highest.Parameters.Add("@station", SqlDbType.UniqueIdentifier).Value = sales[0].StationId;
            highest.Parameters.Add("@block", SqlDbType.BigInt).Value = Block;
            branchLast = Convert.ToInt64(await highest.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        }

        var moved = 0;
        foreach (var sale in sales.Where(sale => sale.Number > branchLast))
        {
            if (await NumberAsync(central, sale.SaleId, cancellationToken) is not long sent) continue;
            // انقطع الاتصال بين الخطوتين في مرة سابقة: المركز نُقل والمحلي لم يُنقل.
            var target = sent >= Block ? sent : await FreeNumberAsync(local, posNumber, sale.Number, cancellationToken);
            if (sent != target) await RenumberAsync(central, sale.SaleId, target, cancellationToken);
            await RenumberAsync(local, sale.SaleId, target, cancellationToken);
            moved++;
        }

        return moved;
    }

    private static async Task<long?> NumberAsync(SqlConnection connection, Guid saleId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT SaleNumber FROM dbo.Sales WHERE SaleID = @sale;", connection);
        command.Parameters.Add("@sale", SqlDbType.UniqueIdentifier).Value = saleId;
        return await command.ExecuteScalarAsync(cancellationToken) as long?;
    }

    private static async Task<long> FreeNumberAsync(SqlConnection local, int posNumber, long number, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            IF EXISTS (SELECT 1 FROM dbo.Sales WHERE SaleNumber = @wanted)
                SELECT NEXT VALUE FOR dbo.SaleNumberSequence;
            ELSE
                SELECT @wanted;
            """,
            local);
        command.Parameters.Add("@wanted", SqlDbType.BigInt).Value = Moved(posNumber, number);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    /// <summary>رقم البيعة وكل نسخة منه: الذمة وحركة الزبون، ووصف العملية في سجل الترحيل.</summary>
    private static async Task RenumberAsync(SqlConnection connection, Guid saleId, long number, CancellationToken cancellationToken)
    {
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            UPDATE dbo.Sales SET SaleNumber = @number WHERE SaleID = @sale;
            IF COL_LENGTH(N'dbo.CustomerReceivables', N'SourceSaleNumber') IS NOT NULL
                UPDATE dbo.CustomerReceivables SET SourceSaleNumber = @number WHERE SourceSaleID = @sale;
            IF OBJECT_ID(N'dbo.BranchFinancialInbox', N'U') IS NOT NULL
                UPDATE dbo.BranchFinancialInbox SET SourceSaleNumber = @number WHERE SourceSaleID = @sale;
            IF OBJECT_ID(N'dbo.CentralFinancialEvents', N'U') IS NOT NULL
                UPDATE dbo.CentralFinancialEvents SET SourceSaleNumber = @number WHERE SourceSaleID = @sale;
            IF OBJECT_ID(N'dbo.BranchOperationLog', N'U') IS NOT NULL
                UPDATE dbo.BranchOperationLog SET Description = @description
                WHERE SourceEntityID = @sale AND OperationType = N'CompletedSale';
            """,
            connection,
            transaction);
        command.Parameters.Add("@sale", SqlDbType.UniqueIdentifier).Value = saleId;
        command.Parameters.Add("@number", SqlDbType.BigInt).Value = number;
        command.Parameters.Add("@description", SqlDbType.NVarChar, 200).Value = SaleCentralRelay.Description(number);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
