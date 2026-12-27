using System.Text.Json;
using Anthropic.Models.Messages;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Inventory;
using XtraPOS.Api.Transfers;

namespace XtraPOS.Api.Ai;

/// <summary>أدوات الأوامر الستة: كل واحدة تجهز بطاقة تنتظر الموافقة، ولا تنفذ شيئاً.</summary>
public static class JaafarTools
{
    public const string Prefix = "propose_";

    public static readonly IReadOnlyList<Tool> All =
    [
        Make("propose_quantity", "بطاقة تصحيح كمية صنف في فرع إلى رقم جديد (الكمية النهائية لا الفرق).",
            new() { ["item"] = Text("رقم الصنف أو اسمه"), ["branch"] = Text("اسم الفرع"), ["quantity"] = Number("الكمية الصحيحة"), ["reason"] = Text("السبب باختصار، إن ذكره المدير") },
            "item", "branch", "quantity"),
        Make("propose_price", "بطاقة تغيير سعر بيع صنف لكل الفروع.",
            new() { ["item"] = Text("رقم الصنف أو اسمه"), ["price"] = Number("السعر الجديد بالشيكل"), ["price_type"] = Text("نوع السعر كما قاله المدير (مثل سعر الجملة). اتركه فارغاً للسعر العادي") },
            "item", "price"),
        Make("propose_transfer", "بطاقة موازنة: تجهز مسودة تحويل بضاعة من فرع إلى فرع، والموظف يثبتها ويستلمها. ضع كل أصناف الاتجاه الواحد في بطاقة واحدة.",
            new()
            {
                ["from"] = Text("الفرع المرسِل"), ["to"] = Text("الفرع المستلِم"), ["notes"] = Text("ملاحظة للموظف (اختياري)"),
                ["lines"] = JsonSerializer.SerializeToElement(new
                {
                    type = "array",
                    items = new { type = "object", properties = new { item = new { type = "string", description = "رقم الصنف أو اسمه" }, quantity = new { type = "number" } }, required = new[] { "item", "quantity" } },
                }),
            },
            "from", "to", "lines"),
        Make("propose_special_price", "بطاقة سعر خاص لزبون على صنف.",
            new() { ["customer"] = Text("رقم الزبون أو اسمه"), ["item"] = Text("رقم الصنف أو اسمه"), ["unit_price"] = Number("سعر الوحدة بالشيكل"), ["min_quantity"] = Number("يبدأ السعر من هذه الكمية (اختياري)") },
            "customer", "item", "unit_price"),
        Make("propose_credit_limit", "بطاقة تغيير سقف دين زبون. صفر يمنع البيع له بالدين.",
            new() { ["customer"] = Text("رقم الزبون أو اسمه"), ["limit"] = Number("السقف الجديد بالشيكل") },
            "customer", "limit"),
        Make("propose_reverse", "بطاقة عكس نفقة أو ميزانية مسجلة. اعرف معرّفها أولاً من CashExpenses (ExpenseID) أو CashBudgets (BudgetID)، وإن طابق أكثر من واحدة فاسأل المدير.",
            new() { ["type"] = JsonSerializer.SerializeToElement(new { type = "string", @enum = new[] { "expense", "budget" } }), ["id"] = Text("المعرّف من القاعدة"), ["reason"] = Text("السبب باختصار، إن ذكره المدير") },
            "type", "id"),
        Make("propose_task", "بطاقة مهمة مستعجلة اليوم لموظف.",
            new() { ["employee"] = Text("اسم الموظف"), ["title"] = Text("اسم المهمة، حتى 120 حرف"), ["details"] = Text("تفاصيل (اختياري)"), ["time"] = Text("الموعد اليوم HH:mm بالتوقيت المحلي (اختياري)") },
            "employee", "title"),
    ];

    /// <summary>يحفظ البطاقة ويعيد ما يُقال للنموذج عنها.</summary>
    public static async Task<string> ProposeAsync(SqlConnection central, AiCaller caller, Guid conversationId, string tool, IReadOnlyDictionary<string, JsonElement> input, Action<Guid> proposed, CancellationToken cancellationToken, JaafarStaff? staff = null)
    {
        try
        {
            var order = await OrderAsync(central, caller, tool, input, cancellationToken);
            staff?.CheckOrder(order);
            var plan = await JaafarOrders.PlanAsync(central, caller, order, cancellationToken);
            proposed(await JaafarCommands.ProposeAsync(central, caller, conversationId, plan, cancellationToken, staff is not null));
            var rows = string.Join("، ", plan.Rows.Select(row => row.Before is null ? $"{row.Label}: {row.After}" : $"{row.Label}: من {row.Before} إلى {row.After}"));
            return $"ظهرت بطاقة «{plan.Title}» ({rows}). {plan.Note} لم يُنفَّذ شيء بعد: تنتظر موافقة المدير من البطاقة.";
        }
        catch (Exception error) when (error is InventoryException or TransferException)
        {
            throw new AiAssistantException(error.Message);
        }
    }

    private static async Task<JaafarOrder> OrderAsync(SqlConnection central, AiCaller caller, string tool, IReadOnlyDictionary<string, JsonElement> input, CancellationToken cancellationToken)
    {
        string Arg(string name) => AiAssistantService.Arg(input, name).Trim();
        string? Optional(string name) => Arg(name) is { Length: > 0 } value ? value : null;
        Task<Guid> Item() => JaafarOrders.FindItemAsync(central, Arg("item"), cancellationToken);
        Task<Guid> Branch(string name) => JaafarOrders.FindBranchAsync(central, caller, Arg(name), cancellationToken);
        Task<Guid> Customer() => JaafarOrders.FindCustomerAsync(central, caller, Arg("customer"), cancellationToken);

        switch (tool)
        {
            case "propose_quantity":
                return new(JaafarKinds.Quantity) { ItemId = await Item(), BranchId = await Branch("branch"), Value = Decimal(input, "quantity"), Text = Optional("reason") };
            case "propose_price":
                return new(JaafarKinds.Price) { ItemId = await Item(), PriceCode = await JaafarOrders.FindPriceTypeAsync(central, Arg("price_type"), cancellationToken), Value = Decimal(input, "price") };
            case "propose_transfer":
            {
                var lines = new List<JaafarLine>();
                if (input.TryGetValue("lines", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var line in list.EnumerateArray().Take(TransferRules.MaxLines + 1))
                    {
                        var fields = line.ValueKind == JsonValueKind.Object ? line.EnumerateObject().ToDictionary(field => field.Name, field => field.Value) : [];
                        lines.Add(new(await JaafarOrders.FindItemAsync(central, AiAssistantService.Arg(fields, "item"), cancellationToken), Decimal(fields, "quantity") ?? 0m));
                    }
                }

                return new(JaafarKinds.Transfer) { BranchId = await Branch("from"), ToBranchId = await Branch("to"), Lines = lines, Text = Optional("notes") };
            }

            case "propose_special_price":
                return new(JaafarKinds.SpecialPrice) { CustomerId = await Customer(), ItemId = await Item(), Value = Decimal(input, "unit_price"), MinQuantity = Decimal(input, "min_quantity") };
            case "propose_credit_limit":
                return new(JaafarKinds.CreditLimit) { CustomerId = await Customer(), Value = Decimal(input, "limit") };
            case "propose_reverse":
                return new(JaafarKinds.Reverse)
                {
                    Budget = Arg("type") == "budget", Text = Optional("reason"),
                    RecordId = Guid.TryParse(Arg("id"), out var record) ? record : throw new AiAssistantException("المعرّف غير صحيح. اقرأه من القاعدة أولاً."),
                };
            case "propose_task":
                return new(JaafarKinds.Task)
                {
                    EmployeeId = await JaafarOrders.FindEmployeeAsync(central, caller, Arg("employee"), cancellationToken),
                    Text = Optional("title") ?? throw new AiAssistantException("اكتب اسم المهمة."), Details = Optional("details"), Time = Optional("time"),
                };
            default:
                throw new AiAssistantException("أداة غير معروفة.");
        }
    }

    private static decimal? Decimal(IReadOnlyDictionary<string, JsonElement> input, string name) =>
        input.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) ? number : null;

    private static Tool Make(string name, string description, Dictionary<string, JsonElement> properties, params string[] required) =>
        new() { Name = name, Description = description, InputSchema = new() { Properties = properties, Required = required } };

    private static JsonElement Text(string description) => JsonSerializer.SerializeToElement(new { type = "string", description });

    private static JsonElement Number(string description) => JsonSerializer.SerializeToElement(new { type = "number", description });
}
