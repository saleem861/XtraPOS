using System.Data;
using System.Security.Cryptography;
using XtraPOS.Api.Security;
using static XtraPOS.Api.Attendance.AttendanceStore;
using static XtraPOS.Api.DailyTasks.DailyTaskStore;

namespace XtraPOS.Api.DailyTasks;

/// <summary>إثبات التنفيذ بالصور والفيديو. الملفات في القاعدة نفسها، ولا تُفتح إلا لصاحب المهمة ومن يديره.</summary>
public sealed partial class DailyTaskService
{
    /// <param name="Key">معرّف الالتقاط: إعادة الرفع بعد انقطاع لا تضيف نسخة.</param>
    /// <param name="TakenAt">بساعة الجهاز، للعرض فقط.</param>
    public sealed record FileRequest(Guid Key, string? Field, string? Data, string? Thumb = null, DateTime? TakenAt = null);

    public sealed record FileContent(byte[] Bytes, string Type);

    public async Task<object> UploadAsync(PosDeviceContext actor, Guid id, FileRequest request, CancellationToken cancellationToken)
    {
        if (request.Key == Guid.Empty) throw new DailyTaskException("طلب الرفع غير مكتمل.");
        await using var connection = await OpenDatabaseAsync(cancellationToken);
        var now = await NowAsync(connection, null, cancellationToken);
        var (item, context, definition) = await OwnAsync(connection, actor, id, now, cancellationToken);
        var files = (await FilesAsync(connection, null, [id], cancellationToken))[id].ToList();
        if (files.Any(file => file.Id == request.Key)) return new { id = request.Key };

        var field = definition.Tasks!.First(task => task.Key == item.TaskKey).Fields!.FirstOrDefault(entry => entry.Key == request.Field && entry.IsFile) ?? throw new DailyTaskException("هذه المهمة لا تطلب ملفاً هنا.");
        // بعد التسليم لا يُضاف إثبات ولا يُستبدل.
        if (item.Status is not (Pending or Draft or Unable) || Locked(item, context.Day, now)) throw new DailyTaskException("سُلّمت هذه المهمة أو أُقفلت، ولا يُضاف إليها ملف.", StatusCodes.Status409Conflict);
        if (files.Count >= DailyTaskFileRules.MaxPerItem) throw new DailyTaskException("وصلت هذه المهمة إلى أكبر عدد من الملفات.");
        var video = field.Kind == "video";
        var content = DailyTaskFileRules.Read(request.Data, video) ?? throw new DailyTaskException(video ? "الفيديو غير صالح أو أكبر من المسموح. صوّر مقطعاً أقصر." : "الصورة غير صالحة أو أكبر من المسموح.");
        var hash = SHA256.HashData(content.Bytes);
        var taken = request.TakenAt?.ToUniversalTime();
        await RunAsync(Command(connection, null,
            """
            INSERT INTO dbo.DailyTaskFiles (FileID, BusinessID, ItemID, FieldKey, ContentType, Size, Hash, Repeated, TakenAt, CreatedByID, CreatedByName, Content, Thumb)
            SELECT @id, @business, @item, @field, @type, @size, @hash, CASE WHEN EXISTS (SELECT 1 FROM dbo.DailyTaskFiles WHERE BusinessID = @business AND Hash = @hash AND ItemID <> @item) THEN 1 ELSE 0 END,
                   @taken, @actor, @actorName, @content, @thumb
            WHERE NOT EXISTS (SELECT 1 FROM dbo.DailyTaskFiles WITH (UPDLOCK, HOLDLOCK) WHERE FileID = @id);
            """, ("@id", request.Key), ("@business", actor.BusinessId), ("@item", id), ("@field", field.Key), ("@type", content.Type), ("@size", content.Bytes.Length), ("@actor", actor.UserId), ("@actorName", actor.DisplayName))
            .With("@hash", SqlDbType.Binary, hash).With("@content", SqlDbType.VarBinary, content.Bytes).With("@thumb", SqlDbType.VarBinary, DailyTaskFileRules.Thumb(request.Thumb))
            .With("@taken", SqlDbType.DateTime2, taken <= now.AddMinutes(5) && taken > now.AddDays(-3) ? taken : null), cancellationToken);
        return new { id = request.Key };
    }

    /// <param name="all">null: الموظف لمهمته. وإلا المدير (true) لكل الفروع والمشرف (false) لفروعه.</param>
    public async Task<FileContent> FileAsync(PosDeviceContext actor, bool? all, Guid id, bool thumb, CancellationToken cancellationToken)
    {
        await using var connection = await OpenDatabaseAsync(cancellationToken);
        // الموظف: مهمته أو جماعية فرعه أو ما رفعه بنفسه.
        var scope = all is null ? "(item.EmployeeID = @actor OR entry.CreatedByID = @actor OR (item.EmployeeID IS NULL AND item.BranchID = @branch))" : string.Format(Mine, "item");
        var found = await ListAsync(Command(connection, null,
            $"""
             SELECT {(thumb ? "entry.Thumb" : "entry.Content")}, entry.ContentType FROM dbo.DailyTaskFiles AS entry INNER JOIN dbo.DailyTaskItems AS item ON item.ItemID = entry.ItemID
             WHERE entry.FileID = @id AND item.BusinessID = @business AND {(thumb ? "entry.Thumb" : "entry.Content")} IS NOT NULL AND {scope};
             """, [.. Scope(actor, all == true), ("@id", id), ("@branch", actor.BranchId)]),
            reader => new FileContent((byte[])reader.GetValue(0), thumb ? "image/jpeg" : reader.GetString(1)), cancellationToken);
        return found.FirstOrDefault() ?? throw new DailyTaskException("الملف غير موجود، أو انتهت مدة حفظه.", StatusCodes.Status404NotFound);
    }
}
