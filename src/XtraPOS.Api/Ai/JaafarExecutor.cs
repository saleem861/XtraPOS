using Microsoft.Data.SqlClient;
using XtraPOS.Api.Catalog;
using XtraPOS.Api.CentralHost;
using XtraPOS.Api.Credit;
using XtraPOS.Api.Customers;
using XtraPOS.Api.DailyTasks;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Sales;
using XtraPOS.Api.Security;
using XtraPOS.Api.Sync;
using XtraPOS.Api.Transfers;

namespace XtraPOS.Api.Ai;

/// <summary>نتيجة الموافقة أو التراجع. Changed: تغيّرت الأرقام فلم يُنفَّذ شيء، والبطاقة عادت بالجديدة.</summary>
public sealed record JaafarDecision(bool Ok, string Message, bool Changed = false);

/// <summary>من ينفذ: صاحب الجلسة كما تعرفه الشاشات، وخدماتها.</summary>
public sealed record JaafarHand(IServiceProvider Services, PosDeviceContext Actor, CatalogCaller Catalog)
{
    public T Service<T>() where T : notnull => Services.GetRequiredService<T>();
}

/// <summary>
/// ينفذ الأمر بعد الموافقة عبر خدمات الشاشات نفسها (الصلاحيات والمزامنة والسجل كما في الشاشة)، ولا يكتب على البيانات مباشرة.
/// معرّف البطاقة هو معرّف العملية في الخدمات التي تقبله، فإعادة الطلب لا تكررها.
/// </summary>
public static class JaafarExecutor
{
    private const string Reason = "بأمر المدير من جعفر";

    /// <summary>caller هو من وافق (وباسمه التنفيذ والسجل)، وقد تكون البطاقة طلب موظف.</summary>
    public static async Task<JaafarDecision> ConfirmAsync(JaafarHand hand, SqlConnection central, AiCaller caller, JaafarStoredCommand stored, CancellationToken cancellationToken)
    {
        var id = stored.View.Id;
        if (!await JaafarCommands.MoveAsync(central, stored.Owner, id, "Pending", "Running", cancellationToken)) return new(false, "قُرِّر في هذه البطاقة من قبل.");
        // من هنا يكتمل الأمر وتُحفظ نتيجته حتى لو أُغلقت الشاشة.
        try
        {
            var plan = await JaafarOrders.PlanAsync(central, caller, stored.Order, CancellationToken.None);
            if (plan.Before != stored.Before)
            {
                await JaafarCommands.ReviseAsync(central, stored.Owner, id, plan, CancellationToken.None);
                return new(false, "تغيّر الرقم منذ الاقتراح، فلم يُنفَّذ شيء. راجع البطاقة بالرقم الجديد ثم وافق.", Changed: true);
            }

            var (message, undo) = await ExecuteAsync(hand, central, id, plan.Order);
            await JaafarCommands.MoveAsync(central, stored.Owner, id, "Running", "Done", CancellationToken.None, message, undo);
            await AiAssistantEndpoints.LogAsync(central, caller, "Command", null, $"{Title(stored)}: {message}", null, null, null, CancellationToken.None);
            return new(true, message);
        }
        catch (Exception error)
        {
            var text = Explain(hand, error);
            await JaafarCommands.MoveAsync(central, stored.Owner, id, "Running", "Failed", CancellationToken.None, text);
            return new(false, text);
        }
    }

    public static async Task<JaafarDecision> UndoAsync(JaafarHand hand, SqlConnection central, AiCaller caller, JaafarStoredCommand stored, CancellationToken cancellationToken)
    {
        var id = stored.View.Id;
        if (stored.Undo is not { } undo) return new(false, "لا تراجع عن هذا الأمر.");
        if (!await JaafarCommands.MoveAsync(central, stored.Owner, id, "Done", "Undoing", cancellationToken)) return new(false, "تراجعت عن هذا الأمر من قبل.");
        try
        {
            var message = await UndoAsync(hand, central, id, stored.Order, undo);
            await JaafarCommands.MoveAsync(central, stored.Owner, id, "Undoing", "Undone", CancellationToken.None, message);
            await AiAssistantEndpoints.LogAsync(central, caller, "CommandUndo", null, $"{Title(stored)}: {message}", null, null, null, CancellationToken.None);
            return new(true, message);
        }
        catch (Exception error)
        {
            await JaafarCommands.MoveAsync(central, stored.Owner, id, "Undoing", "Done", CancellationToken.None);
            return new(false, Explain(hand, error));
        }
    }

    private static async Task<(string Message, JaafarUndo? Undo)> ExecuteAsync(JaafarHand hand, SqlConnection central, Guid id, JaafarOrder order)
    {
        var actor = hand.Actor;
        switch (order.Kind)
        {
            case JaafarKinds.Quantity:
            {
                var before = await JaafarOrders.StockAsync(central, order.BranchId!.Value, order.ItemId!.Value, CancellationToken.None);
                await hand.Service<InventoryReviewService>().CorrectQuantityAsync(actor, order.ItemId.Value, id, order.Value, Note(order.Text), CancellationToken.None, order.BranchId);
                return ("صُحّحت الكمية.", before is { } old ? new JaafarUndo(Old: old, New: order.Value) : null);
            }

            case JaafarKinds.Price:
            {
                var before = await CurrentPriceAsync(central, order);
                await SavePriceAsync(hand, order, order.Value!.Value, before);
                return ("تغيّر السعر لكل الفروع.", new JaafarUndo(Old: before.Price, New: order.Value));
            }

            case JaafarKinds.Transfer:
                await hand.Service<TransferService>().SaveAsync(actor, new TransferService.SaveRequest
                {
                    FromBranchId = order.BranchId, ToBranchId = order.ToBranchId, Notes = Note(order.Text),
                    Lines = order.Lines!.Select(line => new TransferService.LineRequest { ItemId = line.ItemId, Quantity = line.Quantity }).ToList(),
                }, isAdmin: true, CancellationToken.None, id);
                return ("جُهّزت مسودة التحويل. الموظف يثبّتها من شاشة التحويلات.", new JaafarUndo());

            case JaafarKinds.SpecialPrice:
            {
                var before = await JaafarOrders.SpecialPriceAsync(central, order.CustomerId!.Value, order.ItemId!.Value, CancellationToken.None);
                await SaveSpecialAsync(hand, central, actor, order, before, order.Value!.Value * order.MinQuantity!.Value, order.MinQuantity.Value, true, null, null, before?.Notes);
                return ("حُفظ السعر الخاص.", new JaafarUndo(before?.UnitPrice, order.Value, before?.MinQuantity, before?.BundlePrice, before?.Active ?? false, before?.From, before?.To, before?.Notes));
            }

            case JaafarKinds.CreditLimit:
            {
                var before = await JaafarOrders.CreditAsync(central, order.CustomerId!.Value, CancellationToken.None);
                var limit = order.Value!.Value;
                await SaveCreditAsync(hand, actor, order.CustomerId.Value, before.Limit, new(limit > 0m, limit, before.Terms, limit > 0m ? "Active" : "Inactive", null, Reason));
                return ("تغيّر سقف الدين.", new JaafarUndo(before.Limit, limit, OldEnabled: before.Enabled, OldTerms: before.Terms, OldStatus: before.Status));
            }

            case JaafarKinds.Reverse:
                if (order.Budget) await hand.Service<CashBudgetReviewService>().ReverseAsync(actor, true, order.RecordId!.Value, Note(order.Text), CancellationToken.None);
                else await hand.Service<CashExpenseReviewService>().ReverseAsync(actor, true, order.RecordId!.Value, Note(order.Text), CancellationToken.None);
                return (order.Budget ? "عُكست الميزانية." : "عُكست النفقة.", null);

            case JaafarKinds.Task:
                await hand.Service<DailyTaskService>().UrgentAsync(actor, true, new(id, order.Text, order.Details, order.EmployeeId, null, order.Time), CancellationToken.None);
                return ("وصلت المهمة للموظف.", new JaafarUndo());

            default:
                throw new AiAssistantException("أمر غير معروف.");
        }
    }

    private static async Task<string> UndoAsync(JaafarHand hand, SqlConnection central, Guid id, JaafarOrder order, JaafarUndo undo)
    {
        var actor = hand.Actor;
        switch (order.Kind)
        {
            case JaafarKinds.Quantity:
            {
                // بيع بعد التصحيح يبقى محسوباً: يُعكس فرق التصحيح على الرصيد الحالي، ولا تُكتب الكمية القديمة فوقه.
                var now = await JaafarOrders.StockAsync(central, order.BranchId!.Value, order.ItemId!.Value, CancellationToken.None) ?? throw new AiAssistantException("كمية الصنف غير معروفة الآن.");
                var back = now + undo.Old!.Value - undo.New!.Value;
                if (back < 0m) throw new AiAssistantException("بِيع من الصنف بعد التصحيح، فالتراجع يجعل كميته تحت الصفر. صحّحها برقم جديد.");
                await hand.Service<InventoryReviewService>().CorrectQuantityAsync(actor, order.ItemId.Value, Guid.NewGuid(), back, "تراجع عن تصحيح من جعفر", CancellationToken.None, order.BranchId);
                return $"تراجعت عن التصحيح. الكمية الآن {JaafarOrders.Number(back)}.";
            }

            case JaafarKinds.Price:
            {
                var now = await CurrentPriceAsync(central, order);
                if (now.Price != undo.New) throw new AiAssistantException($"السعر تغيّر بعد هذا الأمر وصار {JaafarOrders.Number(now.Price)}، فلا يُرجع تلقائياً.");
                await SavePriceAsync(hand, order, undo.Old!.Value, now);
                return $"رجع السعر إلى {JaafarOrders.Number(undo.Old.Value)}.";
            }

            case JaafarKinds.Transfer:
                await hand.Service<TransferService>().DeleteAsync(actor, id, CancellationToken.None);
                return "حُذفت مسودة التحويل.";

            case JaafarKinds.SpecialPrice:
            {
                var now = await JaafarOrders.SpecialPriceAsync(central, order.CustomerId!.Value, order.ItemId!.Value, CancellationToken.None);
                if (now is not { Active: true } || now.UnitPrice != undo.New || now.MinQuantity != order.MinQuantity) throw new AiAssistantException("السعر الخاص تغيّر بعد هذا الأمر، فلا يُرجع تلقائياً.");
                // لم يكن له سعر خاص: يُوقف الجديد (لا حذف). وإلا يرجع كما كان.
                if (undo.Old is null) await SaveSpecialAsync(hand, central, actor, order, now, now.BundlePrice, now.MinQuantity, false, null, null, now.Notes);
                else await SaveSpecialAsync(hand, central, actor, order, now, undo.OldBundle!.Value, undo.OldMinQuantity!.Value, undo.OldActive, undo.OldFrom, undo.OldTo, undo.OldNotes);
                return undo.OldActive ? "رجع السعر الخاص كما كان." : "أُوقف السعر الخاص.";
            }

            case JaafarKinds.CreditLimit:
                await SaveCreditAsync(hand, actor, order.CustomerId!.Value, undo.New!.Value, new(undo.OldEnabled, undo.Old!.Value, undo.OldTerms, undo.OldStatus!, null, "تراجع عن أمر من جعفر"));
                return $"رجع سقف الدين إلى {JaafarOrders.Number(undo.Old.Value)}.";

            case JaafarKinds.Task:
                return await ExemptAsync(hand, central, actor, id);

            default:
                throw new AiAssistantException("لا تراجع عن هذا الأمر.");
        }
    }

    private static async Task<JaafarOrders.PriceInfo> CurrentPriceAsync(SqlConnection central, JaafarOrder order) =>
        await JaafarOrders.PriceAsync(central, order.ItemId!.Value, order.PriceCode!, CancellationToken.None) ?? throw new AiAssistantException("لم يعد لهذا الصنف سعر من هذا النوع.");

    private static Task SavePriceAsync(JaafarHand hand, JaafarOrder order, decimal price, JaafarOrders.PriceInfo current)
    {
        // إصدار السعر المقروء للتو: إن غيّره أحد في هذه اللحظة ترفضه الخدمة.
        return hand.Service<ItemEditService>().UpdateDefaultPriceAsync(hand.Catalog, order.ItemId!.Value,
            new UpdateDefaultPriceRequest { PriceCode = order.PriceCode, Price = price, RowVersion = RowVersions.Format(current.Version) }, CancellationToken.None);
    }

    private static async Task SaveSpecialAsync(JaafarHand hand, SqlConnection central, PosDeviceContext actor, JaafarOrder order, JaafarOrders.SpecialInfo? existing, decimal bundle, decimal minimum, bool active, DateTime? from, DateTime? to, string? notes)
    {
        await using var command = new SqlCommand("SELECT ItemNumber FROM dbo.Items WHERE ItemID = @item;", central);
        command.Parameters.AddWithValue("@item", order.ItemId!.Value);
        var number = await command.ExecuteScalarAsync() as string;
        await hand.Service<CustomerItemSpecialPriceService>().SaveAsync(actor.UserId, order.CustomerId!.Value, existing?.Id, new CustomerItemSpecialPriceRequest
        {
            ItemNumber = number, BundlePrice = bundle, MinimumQuantity = minimum, IsActive = active, ValidFrom = from, ValidTo = to, Notes = notes,
            RowVersion = existing is null ? null : RowVersions.Format(existing.Version),
        }, CancellationToken.None);
    }

    private static async Task SaveCreditAsync(JaafarHand hand, PosDeviceContext actor, Guid customer, decimal expected, CreditPolicyWrite write)
    {
        var policies = hand.Service<CreditPolicyService>();
        var current = await policies.ReadAsync(customer, CancellationToken.None);
        if (current.CreditLimit != expected) throw new AiAssistantException($"سقف الدين على هذا الجهاز {JaafarOrders.Number(current.CreditLimit)}، غير المتوقع. انتظر دقيقة حتى تكتمل المزامنة ثم حاول.");
        await policies.SaveAsync(customer, actor.UserId, actor.BranchId, write with { RowVersion = current.RowVersion }, CancellationToken.None);
    }

    private static async Task<string> ExemptAsync(JaafarHand hand, SqlConnection central, PosDeviceContext actor, Guid template)
    {
        var items = new List<(Guid Id, int Version, string Status)>();
        await using (var command = new SqlCommand("SELECT ItemID, RecordVersion, Status FROM dbo.DailyTaskItems WHERE TemplateID = @template AND BusinessID = @business AND Status <> N'Void';", central))
        {
            command.Parameters.AddWithValue("@template", template);
            command.Parameters.AddWithValue("@business", actor.BusinessId);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) items.Add((reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2)));
        }

        if (items.Count == 0) throw new AiAssistantException("المهمة غير موجودة في سجل اليوم.");
        if (items.Any(item => item.Status == DailyTaskStore.Done)) throw new AiAssistantException("الموظف أنهى هذه المهمة.");
        foreach (var item in items.Where(item => item.Status != DailyTaskStore.Exempt))
        {
            await hand.Service<DailyTaskService>().ManageAsync(actor, true, item.Id, new("exempt", Guid.NewGuid(), item.Version, "تراجع المدير عن الأمر"), CancellationToken.None);
        }

        return "أُعفي الموظف من المهمة.";
    }

    private static string Title(JaafarStoredCommand stored) => stored.View.RequestedBy is { } employee ? $"{stored.View.Title} (طلب {employee})" : stored.View.Title;

    private static string Note(string? reason) => string.IsNullOrWhiteSpace(reason) ? Reason : $"{reason.Trim()} ({Reason})";

    private static string Explain(JaafarHand hand, Exception error)
    {
        if (error is AiAssistantException or InventoryException or ItemEditException or TransferException or CustomerMasterException or CreditPolicyException
            or CashExpenseException or CashBudgetException or DailyTaskException or CentralHostException) return error.Message;
        hand.Service<ILogger<JaafarTurns>>().LogError(error, "Jaafar command failed.");
        return "انقطع التنفيذ. تأكد من شاشة العملية قبل أن تعيد الأمر.";
    }
}
