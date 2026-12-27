using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.Offers;

/// <summary>قراءة وكتابة BundleOffers وSaleOffers على أي قاعدة (الفرع أو المركز).</summary>
public static class BundleOfferStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public sealed record Row(BundleOffer Offer, Guid BusinessId, bool IsDeleted, DateTime CreatedAt, string? CreatedByName, DateTime UpdatedAt, string? UpdatedByName);

    public sealed record SaleOffer(Guid OfferId, string Name, decimal Price, int Count, decimal Regular, decimal Discount, decimal? Cost);

    public static async Task<bool> ReadyAsync(SqlConnection connection, CancellationToken cancellationToken, SqlTransaction? transaction = null)
    {
        await using var command = new SqlCommand(
            "SELECT CASE WHEN OBJECT_ID(N'dbo.BundleOffers', N'U') IS NULL OR OBJECT_ID(N'dbo.SaleOffers', N'U') IS NULL THEN 0 ELSE 1 END;",
            connection,
            transaction);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    public static async Task<string?> BranchNameAsync(SqlConnection connection, Guid branchId, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT BranchName FROM dbo.Branches WHERE BranchID = @branch;", connection);
        command.Parameters.Add("@branch", SqlDbType.UniqueIdentifier).Value = branchId;
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>كل العروض، أو العامل منها في يوم (on)، أو ما تغيّر منذ وقت (since، ومعه المحذوف).</summary>
    public static async Task<List<Row>> ReadAsync(
        SqlConnection connection, Guid? businessId, CancellationToken cancellationToken, DateOnly? on = null, DateTime? since = null, bool withDeleted = false)
    {
        var rows = new List<Row>();
        await using var command = new SqlCommand(
            """
            SELECT OfferID, BusinessID, OfferName, OfferPrice, ComponentsJson, BranchesJson, MaxPerSale, StartDate, EndDate,
                   IsActive, IsDeleted, CreatedAt, CreatedByName, UpdatedAt, UpdatedByName
            FROM dbo.BundleOffers
            WHERE (@business IS NULL OR BusinessID = @business)
              AND (@deleted = 1 OR IsDeleted = 0)
              AND (@on IS NULL OR (IsActive = 1 AND StartDate <= @on AND EndDate >= @on))
              AND (@since IS NULL OR UpdatedAt >= @since)
            ORDER BY EndDate DESC, CreatedAt DESC;
            """,
            connection);
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = (object?)businessId ?? DBNull.Value;
        command.Parameters.Add("@deleted", SqlDbType.Bit).Value = withDeleted;
        command.Parameters.Add("@on", SqlDbType.Date).Value = on is DateOnly day ? day.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        command.Parameters.Add("@since", SqlDbType.DateTime2).Value = (object?)since ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new Row(
                new BundleOffer(
                    reader.GetGuid(0),
                    reader.GetString(2),
                    reader.GetDecimal(3),
                    JsonSerializer.Deserialize<List<OfferComponent>>(reader.GetString(4), Json) ?? [],
                    reader.IsDBNull(5) ? null : JsonSerializer.Deserialize<List<OfferBranch>>(reader.GetString(5), Json),
                    reader.IsDBNull(6) ? null : reader.GetInt32(6),
                    DateOnly.FromDateTime(reader.GetDateTime(7)),
                    DateOnly.FromDateTime(reader.GetDateTime(8)),
                    reader.GetBoolean(9)),
                reader.GetGuid(1),
                reader.GetBoolean(10),
                reader.GetDateTime(11),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.GetDateTime(13),
                reader.IsDBNull(14) ? null : reader.GetString(14)));
        }

        return rows;
    }

    public static async Task SaveAsync(SqlConnection connection, Row row, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            UPDATE dbo.BundleOffers
            SET OfferName = @name, OfferPrice = @price, ComponentsJson = @components, BranchesJson = @branches, MaxPerSale = @max,
                StartDate = @start, EndDate = @end, IsActive = @active, IsDeleted = @deleted, UpdatedAt = @updated, UpdatedByName = @updatedBy
            WHERE OfferID = @id AND BusinessID = @business;
            IF @@ROWCOUNT = 0
                INSERT INTO dbo.BundleOffers
                    (OfferID, BusinessID, OfferName, OfferPrice, ComponentsJson, BranchesJson, MaxPerSale, StartDate, EndDate,
                     IsActive, IsDeleted, CreatedAt, CreatedByName, UpdatedAt, UpdatedByName)
                VALUES (@id, @business, @name, @price, @components, @branches, @max, @start, @end, @active, @deleted, @created, @createdBy, @updated, @updatedBy);
            """,
            connection);
        var offer = row.Offer;
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = offer.OfferId;
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = row.BusinessId;
        command.Parameters.Add("@name", SqlDbType.NVarChar, 150).Value = offer.Name;
        Money(command, "@price", offer.Price);
        command.Parameters.Add("@components", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(offer.Components, Json);
        command.Parameters.Add("@branches", SqlDbType.NVarChar, -1).Value =
            offer.Branches is { Count: > 0 } ? JsonSerializer.Serialize(offer.Branches, Json) : DBNull.Value;
        command.Parameters.Add("@max", SqlDbType.Int).Value = (object?)offer.MaxPerSale ?? DBNull.Value;
        command.Parameters.Add("@start", SqlDbType.Date).Value = offer.StartDate.ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("@end", SqlDbType.Date).Value = offer.EndDate.ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("@active", SqlDbType.Bit).Value = offer.IsActive;
        command.Parameters.Add("@deleted", SqlDbType.Bit).Value = row.IsDeleted;
        command.Parameters.Add("@created", SqlDbType.DateTime2).Value = row.CreatedAt;
        command.Parameters.Add("@createdBy", SqlDbType.NVarChar, 200).Value = (object?)row.CreatedByName ?? DBNull.Value;
        command.Parameters.Add("@updated", SqlDbType.DateTime2).Value = row.UpdatedAt;
        command.Parameters.Add("@updatedBy", SqlDbType.NVarChar, 200).Value = (object?)row.UpdatedByName ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static async Task InsertSaleOffersAsync(
        SqlConnection connection, SqlTransaction transaction, Guid saleId, IReadOnlyList<SaleOffer> offers, CancellationToken cancellationToken)
    {
        foreach (var offer in offers)
        {
            await using var command = new SqlCommand(
                """
                INSERT INTO dbo.SaleOffers (SaleOfferID, SaleID, OfferID, OfferName, OfferPrice, OfferCount, RegularTotal, DiscountTotal, CostTotal)
                VALUES (NEWID(), @sale, @offer, @name, @price, @count, @regular, @discount, @cost);
                """,
                connection,
                transaction);
            command.Parameters.Add("@sale", SqlDbType.UniqueIdentifier).Value = saleId;
            command.Parameters.Add("@offer", SqlDbType.UniqueIdentifier).Value = offer.OfferId;
            command.Parameters.Add("@name", SqlDbType.NVarChar, 150).Value = offer.Name;
            Money(command, "@price", offer.Price);
            command.Parameters.Add("@count", SqlDbType.Int).Value = offer.Count;
            Money(command, "@regular", offer.Regular);
            Money(command, "@discount", offer.Discount);
            Money(command, "@cost", offer.Cost);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public static async Task<List<SaleOffer>> ReadSaleOffersAsync(SqlConnection connection, Guid saleId, CancellationToken cancellationToken)
    {
        var rows = new List<SaleOffer>();
        await using var command = new SqlCommand(
            "SELECT OfferID, OfferName, OfferPrice, OfferCount, RegularTotal, DiscountTotal, CostTotal FROM dbo.SaleOffers WHERE SaleID = @sale;", connection);
        command.Parameters.Add("@sale", SqlDbType.UniqueIdentifier).Value = saleId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new SaleOffer(
                reader.GetGuid(0), reader.GetString(1), reader.GetDecimal(2), reader.GetInt32(3), reader.GetDecimal(4), reader.GetDecimal(5),
                reader.IsDBNull(6) ? null : reader.GetDecimal(6)));
        }

        return rows;
    }

    private static void Money(SqlCommand command, string name, decimal? value) =>
        command.Parameters.Add(new SqlParameter(name, SqlDbType.Decimal) { Precision = 19, Scale = 4, Value = (object?)value ?? DBNull.Value });
}
