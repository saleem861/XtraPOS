using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.Catalog;

public sealed record ItemImagePayload(string ContentType, string FullImage, string ThumbImage, int FullWidth, int FullHeight);

public sealed record StoredItemImage(string ContentType, byte[] Bytes, string ContentHash);

public static class ItemImageRules
{
    public const int FullSide = 1200;
    public const int ThumbSide = 240;
    public const int MaxFullBytes = 1_572_864;

    public static (int Width, int Height) Fit(int width, int height, int maxSide)
    {
        if (width <= 0 || height <= 0 || maxSide <= 0)
        {
            throw new ItemEditException(StatusCodes.Status400BadRequest, "أبعاد الصورة غير صالحة.");
        }

        var longest = Math.Max(width, height);
        if (longest <= maxSide)
        {
            return (width, height);
        }

        var scale = (decimal)maxSide / longest;
        return (
            Math.Max(1, (int)Math.Round(width * scale, MidpointRounding.AwayFromZero)),
            Math.Max(1, (int)Math.Round(height * scale, MidpointRounding.AwayFromZero)));
    }

    public static (byte[] Full, byte[] Thumb, string Hash) Validate(ItemImagePayload? payload)
    {
        if (payload is null)
        {
            throw new ItemEditException(StatusCodes.Status400BadRequest, "الصورة غير مكتملة.");
        }

        var type = (payload.ContentType ?? "").Trim().ToLowerInvariant();
        if (type is not "image/jpeg" and not "image/png" and not "image/webp")
        {
            throw new ItemEditException(StatusCodes.Status400BadRequest, "نوع الصورة يجب أن يكون JPEG أو PNG أو WebP.");
        }

        byte[] full;
        byte[] thumb;
        try
        {
            full = Convert.FromBase64String(payload.FullImage ?? "");
            thumb = Convert.FromBase64String(payload.ThumbImage ?? "");
        }
        catch (FormatException)
        {
            throw new ItemEditException(StatusCodes.Status400BadRequest, "بيانات الصورة غير صالحة.");
        }

        if (full.Length == 0 || full.Length > MaxFullBytes)
        {
            throw new ItemEditException(StatusCodes.Status400BadRequest, "الصورة الكبيرة يجب ألا تتجاوز 1.5 ميغابايت.");
        }

        if (thumb.Length == 0 || thumb.Length > 300_000)
        {
            throw new ItemEditException(StatusCodes.Status400BadRequest, "الصورة المصغّرة كبيرة جداً.");
        }

        var fitted = Fit(payload.FullWidth, payload.FullHeight, FullSide);
        if (fitted.Width != payload.FullWidth || fitted.Height != payload.FullHeight || Math.Max(payload.FullWidth, payload.FullHeight) > FullSide)
        {
            throw new ItemEditException(StatusCodes.Status400BadRequest, "أطول ضلع في الصورة الكبيرة يجب ألا يتجاوز 1200.");
        }

        return (full, thumb, Convert.ToHexString(SHA256.HashData(full)).ToLowerInvariant());
    }
}

public static class ItemImageStore
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static async Task<long> SaveAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        Guid itemId,
        Guid userId,
        string contentType,
        byte[] full,
        byte[] thumb,
        int width,
        int height,
        string hash,
        bool writeLog,
        CancellationToken cancellationToken)
    {
        if (await TableMissingAsync(connection, transaction, cancellationToken))
        {
            throw new ItemEditException(StatusCodes.Status503ServiceUnavailable, "قاعدة البيانات لم تُحدَّث بعد لصور الأصناف.");
        }

        await using (var exists = new SqlCommand("SELECT 1 FROM dbo.Items WHERE ItemID = @id;", connection, transaction))
        {
            exists.Parameters.AddWithValue("@id", itemId);
            if (await exists.ExecuteScalarAsync(cancellationToken) is null)
            {
                throw new ItemEditException(StatusCodes.Status404NotFound, "الصنف غير موجود.");
            }
        }

        await using (var save = new SqlCommand(
            """
            UPDATE dbo.ItemImages
            SET FullImage = @full, ThumbImage = @thumb, ContentType = @type, FullWidth = @width, FullHeight = @height,
                ContentHash = @hash, UpdatedAt = SYSUTCDATETIME(), UpdatedByUserID = @user
            WHERE ItemID = @id;
            IF @@ROWCOUNT = 0
                INSERT INTO dbo.ItemImages
                    (ItemID, FullImage, ThumbImage, ContentType, FullWidth, FullHeight, ContentHash, UpdatedAt, UpdatedByUserID)
                VALUES (@id, @full, @thumb, @type, @width, @height, @hash, SYSUTCDATETIME(), @user);
            """,
            connection,
            transaction))
        {
            save.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = itemId;
            save.Parameters.Add("@full", SqlDbType.VarBinary, -1).Value = full;
            save.Parameters.Add("@thumb", SqlDbType.VarBinary, -1).Value = thumb;
            save.Parameters.Add("@type", SqlDbType.NVarChar, 30).Value = contentType;
            save.Parameters.Add("@width", SqlDbType.Int).Value = width;
            save.Parameters.Add("@height", SqlDbType.Int).Value = height;
            save.Parameters.Add("@hash", SqlDbType.Char, 64).Value = hash;
            save.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId == Guid.Empty ? DBNull.Value : userId;
            await save.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!writeLog)
        {
            return 0;
        }

        var payload = JsonSerializer.Serialize(new { contentHash = hash }, Json);
        await using var log = new SqlCommand(
            """
            INSERT INTO dbo.SyncChangeLog (EntityType, EntityId, Operation, Payload, ChangedByUserID)
            OUTPUT inserted.ChangeSequence
            VALUES (N'ItemImages', @id, N'Upsert', @payload, @user);
            """,
            connection,
            transaction);
        log.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = itemId;
        log.Parameters.Add("@payload", SqlDbType.NVarChar, -1).Value = payload;
        log.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
        return (long)(await log.ExecuteScalarAsync(cancellationToken) ?? 0L);
    }

    /// <summary>يحذف صورة الصنف. مع writeLog يُسجَّل تغيير «Delete» ليحذفها كل فرع مرتبط عند المزامنة.</summary>
    public static async Task<long> DeleteAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        Guid itemId,
        Guid userId,
        bool writeLog,
        CancellationToken cancellationToken)
    {
        if (await TableMissingAsync(connection, transaction, cancellationToken))
        {
            return 0;
        }

        await using (var delete = new SqlCommand("DELETE FROM dbo.ItemImages WHERE ItemID = @id;", connection, transaction))
        {
            delete.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = itemId;
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!writeLog)
        {
            return 0;
        }

        var payload = JsonSerializer.Serialize(new { deleted = true }, Json);
        await using var log = new SqlCommand(
            """
            INSERT INTO dbo.SyncChangeLog (EntityType, EntityId, Operation, Payload, ChangedByUserID)
            OUTPUT inserted.ChangeSequence
            VALUES (N'ItemImages', @id, N'Delete', @payload, @user);
            """,
            connection,
            transaction);
        log.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = itemId;
        log.Parameters.Add("@payload", SqlDbType.NVarChar, -1).Value = payload;
        log.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
        return (long)(await log.ExecuteScalarAsync(cancellationToken) ?? 0L);
    }

    public static async Task<StoredItemImage?> ReadAsync(
        SqlConnection connection,
        Guid itemId,
        bool thumb,
        CancellationToken cancellationToken)
    {
        if (await TableMissingAsync(connection, null, cancellationToken))
        {
            return null;
        }

        await using var command = new SqlCommand(
            thumb
                ? "SELECT ContentType, ThumbImage, ContentHash FROM dbo.ItemImages WHERE ItemID = @id;"
                : "SELECT ContentType, FullImage, ContentHash FROM dbo.ItemImages WHERE ItemID = @id;",
            connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = itemId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(1))
        {
            return null;
        }

        return new StoredItemImage(reader.GetString(0), (byte[])reader.GetValue(1), reader.GetString(2).Trim());
    }

    /// <summary>ينسخ الصورة من المركز إلى الفرع إذا اختلفت البصمة. الحمولة تحمل البصمة فقط.</summary>
    public static async Task CopyAsync(
        SqlConnection source,
        string? sourceDatabase,
        SqlConnection destination,
        Guid itemId,
        string? payload,
        CancellationToken cancellationToken)
    {
        if (IsDeletion(payload))
        {
            await DeleteIfGoneAsync(source, sourceDatabase, destination, itemId, cancellationToken);
            return;
        }

        var hash = ReadHash(payload);
        if (hash is null || await TableMissingAsync(destination, null, cancellationToken))
        {
            return;
        }

        await using (var local = new SqlCommand("SELECT ContentHash FROM dbo.ItemImages WHERE ItemID = @id;", destination))
        {
            local.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = itemId;
            if (await local.ExecuteScalarAsync(cancellationToken) is string current
                && string.Equals(current.Trim(), hash, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        var from = string.IsNullOrWhiteSpace(sourceDatabase) ? "dbo.ItemImages" : $"[{sourceDatabase}].dbo.ItemImages";
        await using var read = new SqlCommand(
            $"""
            SELECT ContentType, FullImage, ThumbImage, FullWidth, FullHeight, ContentHash, UpdatedByUserID
            FROM {from}
            WHERE ItemID = @id;
            """,
            source);
        read.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = itemId;
        string? type = null;
        byte[]? full = null;
        byte[]? thumb = null;
        int width = 0;
        int height = 0;
        string? foundHash = null;
        Guid user = Guid.Empty;
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(1))
            {
                type = reader.GetString(0);
                full = (byte[])reader.GetValue(1);
                thumb = (byte[])reader.GetValue(2);
                width = reader.GetInt32(3);
                height = reader.GetInt32(4);
                foundHash = reader.GetString(5).Trim();
                user = reader.IsDBNull(6) ? Guid.Empty : reader.GetGuid(6);
            }
        }

        if (full is null || thumb is null || type is null || foundHash is null
            || !string.Equals(foundHash, hash, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await using (var item = new SqlCommand("SELECT 1 FROM dbo.Items WHERE ItemID = @id;", destination))
        {
            item.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = itemId;
            if (await item.ExecuteScalarAsync(cancellationToken) is null)
            {
                return;
            }
        }

        await SaveAsync(destination, null, itemId, user, type, full, thumb, width, height, foundHash, writeLog: false, cancellationToken);
    }

    /// <summary>يحذف صورة الفرع فقط إذا لم تعد موجودة في المركز (رفع لاحق بعد الحذف يبقى).</summary>
    private static async Task DeleteIfGoneAsync(
        SqlConnection source,
        string? sourceDatabase,
        SqlConnection destination,
        Guid itemId,
        CancellationToken cancellationToken)
    {
        if (await TableMissingAsync(destination, null, cancellationToken))
        {
            return;
        }

        var from = string.IsNullOrWhiteSpace(sourceDatabase) ? "dbo.ItemImages" : $"[{sourceDatabase}].dbo.ItemImages";
        await using (var check = new SqlCommand($"SELECT 1 FROM {from} WHERE ItemID = @id;", source))
        {
            check.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = itemId;
            if (await check.ExecuteScalarAsync(cancellationToken) is not null)
            {
                return;
            }
        }

        await using var delete = new SqlCommand("DELETE FROM dbo.ItemImages WHERE ItemID = @id;", destination);
        delete.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = itemId;
        await delete.ExecuteNonQueryAsync(cancellationToken);
    }

    public static bool IsDeletion(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("deleted", out var value)
                && value.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ReadHash(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.TryGetProperty("contentHash", out var value) ? value.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<bool> TableMissingAsync(SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT OBJECT_ID(N'dbo.ItemImages', N'U');", connection, transaction);
        return await command.ExecuteScalarAsync(cancellationToken) is null or DBNull;
    }
}
