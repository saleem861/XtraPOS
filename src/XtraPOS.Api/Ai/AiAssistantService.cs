using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using Microsoft.Data.SqlClient;

namespace XtraPOS.Api.Ai;

/// <summary>من يسأل: المدير والمنشأة.</summary>
public sealed record AiCaller(Guid UserId, string UserName, Guid BusinessId);

/// <summary>تعديل اقترحه المساعد وينتظر موافقة المدير. لا يُنفَّذ شيء قبل الموافقة.</summary>
public sealed record AiPendingWrite(Guid Id, Guid BusinessId, Guid UserId, string Description, string Sql, string Table, int AffectedRows, DateTime ExpiresAt);

public sealed record AiUsage(long InputTokens, long OutputTokens, decimal CostUsd);

public sealed record AiAnalysis(string ProfessionalQuestion, string Note, AiCostEstimator.Estimate Original, AiCostEstimator.Estimate Professional, AiUsage Usage);

public sealed record AiAnswer(string Answer, IReadOnlyList<AiPendingWriteView> PendingWrites, AiUsage Usage, bool Truncated);

public sealed record AiPendingWriteView(Guid Id, string Description, string Sql, string Table, int AffectedRows);

public sealed class AiAssistantException(string message) : Exception(message);

/// <summary>
/// «المساعد الذكي»: يحلل السؤال ويعيد صياغته، ثم يجيب بقراءة قاعدة المركز (SELECT فقط، داخل معاملة تُلغى)،
/// ويقترح تعديلات تنتظر موافقة المدير. الخيار الاقتصادي: Claude Haiku 5.5، جهد منخفض، 50 صفاً لكل استعلام.
/// </summary>
public static class AiAssistantService
{
    public const int MaxSteps = 6;
    public const int MaxCellLength = 120;
    public const int MaxWriteRows = 200;
    public static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(15);

    private static readonly ConcurrentDictionary<Guid, AiPendingWrite> Pending = new();

    /// <summary>جداول المركز المهمة (أسماء فقط لتوفير الرموز؛ الأعمدة عند الحاجة بأداة describe_table).</summary>
    public const string TableHint =
        "Businesses, Branches, POSStations, Users, Items, ItemUnits, ItemPrices, PriceTypes, ItemPriceHistory, ItemBranchInventory, " +
        "BranchStockSnapshots, BranchStockMovements, ItemInventorySettings, Customers, CustomerClassifications, CustomerReceivables, " +
        "CustomerCreditLedger, Sales, SaleItems, SalePayments, Suppliers, SupplierLedger, SupplierPayments, PurchaseInvoices, " +
        "PurchaseInvoiceLines, StockTransfers, StockTransferLines, CashDrawerCounts, CashExpenses, CashExpenseDestinations, " +
        "CashTransfers, FinanceFixedCosts, FinanceCostHistory, QuickItemSets, QuickItemSetLines, CustomerStarThresholds, " +
        "LegacySalesInvoices, LegacySalesLines";

    private static string SystemPrompt(AiCaller caller) =>
        $"""
        أنت مساعد بيانات لنظام نقاط البيع VellPOS. قاعدة البيانات SQL Server (قاعدة المركز، كل الفروع). أجب بالعربية باختصار ووضوح.
        المنشأة الحالية BusinessID = '{caller.BusinessId}'. صفِّ بها حين يوجد العمود. التواريخ مخزنة بتوقيت UTC.
        الجداول المهمة: {TableHint}.
        - كمية صنف في الفروع (المخزون): استعمل أداة item_stock مباشرة (برقم الصنف أو اسمه، واسم الفرع إن ذُكر). رصيد الفروع على المركز في BranchStockSnapshots (OnHandQuantity)، و BranchStockBalances فارغ على المركز. الصنف بلا رصيد في فرع = صفر.
        - المبيعات نوعان: مبيعات VellPOS (Sales + SaleItems، من 2026-12-11) ومبيعات النظام القديم المرحلة (2018-11 حتى 2026-12-10) في LegacySalesInvoices (فاتورة: BranchID, SaleDate محلي, SaleTime, CashierName, CustomerName, CustomerPhone, PaymentMethod, ItemsTotal, CostTotal, ProfitTotal, LineCount) و LegacySalesLines (سطر: LegacyInvoiceID, BranchID, SaleDate, ItemNumber, ItemName, Quantity, UnitPrice, LineTotal, LineCost, LineProfit). كلاهما مبيعات حقيقية: أي سؤال عن فترة قبل 2026-12-11 أو عن «كل الوقت» يشمل الأرشيف القديم.
        - مجموع المبيعات والربح لفترة (لكل فرع، القديم والجديد معاً): استعمل أداة sales_totals مباشرة. لغير ذلك (صنف، زبون، كاشير، شهر) استعمل run_select على الجداول أعلاه مع GROUP BY وفلتر SaleDate (الأرشيف كبير: صفِّ دائماً بالتاريخ أو BranchID).
        - الصنف: Items.ItemNumber (رقم الصنف) و Items.ItemName. الفرع: Branches.BranchName.
        - اعرف الأعمدة بأداة describe_table قبل كتابة الاستعلام. لا تخمن أسماء الأعمدة.
        - اقرأ بأداة run_select (جملة SELECT واحدة). كل نتيجة تُقص عند 50 صفاً: اجمع بـ SUM/COUNT/GROUP BY و TOP بدل جلب صفوف كثيرة.
        - للتعديل استعمل propose_change فقط (جملة UPDATE/INSERT/DELETE واحدة مع وصف عربي). لا يُنفَّذ شيء قبل موافقة المدير على الشاشة. لا تقل إن التعديل تم.
        - الجداول القابلة للتعديل: {string.Join(", ", AiSqlGuard.WritableTables)}.
        - وفّر: أقل عدد من الاستعلامات، ولا تكرر استعلاماً.
        """;

    public static AnthropicClient Client(string apiKey) => new() { ApiKey = apiKey, MaxRetries = 1, Timeout = TimeSpan.FromSeconds(90) };

    // ---------- التحليل ----------

    public static async Task<AiAnalysis> AnalyzeAsync(AnthropicClient client, string model, AiCaller caller, string question, CancellationToken cancellationToken)
    {
        var schema = new Dictionary<string, JsonElement>
        {
            ["type"] = JsonSerializer.SerializeToElement("object"),
            ["properties"] = JsonSerializer.SerializeToElement(new
            {
                professionalQuestion = new { type = "string" },
                note = new { type = "string" },
                originalQueries = new { type = "integer" },
                originalRows = new { type = "integer" },
                professionalQueries = new { type = "integer" },
                professionalRows = new { type = "integer" },
            }),
            ["required"] = JsonSerializer.SerializeToElement(new[] { "professionalQuestion", "note", "originalQueries", "originalRows", "professionalQueries", "professionalRows" }),
            ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
        };

        var response = await client.Messages.Create(new MessageCreateParams
        {
            Model = model,
            MaxTokens = 1024,
            System = $"""
                أنت تعيد صياغة أسئلة مدير متجر عن بيانات نظام نقاط البيع VellPOS (جداول: {TableHint}).
                اكتب «السؤال الاحترافي»: سؤال عربي واحد محدد وقصير يمكن الإجابة عنه بأقل البيانات: حدد الفترة (مثلاً آخر 30 يوماً إن لم تُذكر)،
                واطلب مجاميع أو أعلى 10 بدل القوائم الكاملة، واحتفظ بنية السائل نفسها (سؤال أو طلب تعديل).
                قدّر لكل من السؤال الأصلي والاحترافي: عدد الاستعلامات اللازمة (1-10) وعدد الصفوف التي يجب قراءتها.
                note: جملة عربية قصيرة تشرح ما غيّرته ولماذا يوفر.
                """,
            Messages = [new UserMessageParam { Content = question }],
            OutputConfig = new OutputConfig
            {
                Effort = Effort.Low,
                Format = new JsonOutputFormat { Schema = schema },
            },
        }, cancellationToken: cancellationToken);

        if (response.StopReason == StopReason.Refusal) throw new AiAssistantException("رفض المساعد هذا السؤال. أعد صياغته.");
        var text = string.Concat(response.Content.Select(block => block.Value).OfType<TextBlock>().Select(block => block.Text));
        JsonElement root;
        try
        {
            root = JsonDocument.Parse(text).RootElement;
        }
        catch (JsonException)
        {
            throw new AiAssistantException("تعذر تحليل السؤال. حاول مرة أخرى.");
        }

        var usage = UsageOf(response.Usage);
        return new AiAnalysis(
            Str(root, "professionalQuestion").Trim(),
            Str(root, "note").Trim(),
            AiCostEstimator.For(Int(root, "originalQueries"), Int(root, "originalRows")),
            AiCostEstimator.For(Int(root, "professionalQueries"), Int(root, "professionalRows")),
            usage);
    }

    // ---------- الإجابة ----------

    private static readonly Tool DescribeTable = new()
    {
        Name = "describe_table",
        Description = "أعمدة جدول في قاعدة المركز وأنواعها.",
        InputSchema = new()
        {
            Properties = new Dictionary<string, JsonElement>
            {
                ["table"] = JsonSerializer.SerializeToElement(new { type = "string", description = "اسم الجدول بدون dbo." }),
            },
            Required = ["table"],
        },
    };

    private static readonly Tool ItemStock = new()
    {
        Name = "item_stock",
        Description = "كمية صنف في كل فرع (من رصيد المركز). ابحث برقم الصنف أو جزء من اسمه، ويمكن تحديد اسم الفرع.",
        InputSchema = new()
        {
            Properties = new Dictionary<string, JsonElement>
            {
                ["item"] = JsonSerializer.SerializeToElement(new { type = "string", description = "رقم الصنف أو جزء من اسمه" }),
                ["branch"] = JsonSerializer.SerializeToElement(new { type = "string", description = "اسم الفرع أو جزء منه (اختياري)" }),
            },
            Required = ["item"],
        },
    };

    private static readonly Tool SalesTotals = new()
    {
        Name = "sales_totals",
        Description = "مجموع المبيعات وعدد الفواتير والربح لكل فرع في فترة (أيام محلية)، يشمل مبيعات VellPOS ومبيعات النظام القديم المرحلة.",
        InputSchema = new()
        {
            Properties = new Dictionary<string, JsonElement>
            {
                ["from"] = JsonSerializer.SerializeToElement(new { type = "string", description = "yyyy-MM-dd" }),
                ["to"] = JsonSerializer.SerializeToElement(new { type = "string", description = "yyyy-MM-dd" }),
            },
            Required = ["from", "to"],
        },
    };

    private static readonly Tool RunSelect = new()
    {
        Name = "run_select",
        Description = "ينفذ جملة SELECT واحدة للقراءة فقط ويعيد حتى 50 صفاً.",
        InputSchema = new()
        {
            Properties = new Dictionary<string, JsonElement>
            {
                ["sql"] = JsonSerializer.SerializeToElement(new { type = "string" }),
            },
            Required = ["sql"],
        },
    };

    private static readonly Tool ProposeChange = new()
    {
        Name = "propose_change",
        Description = "يقترح تعديلاً واحداً (UPDATE/INSERT/DELETE) يظهر للمدير ليوافق عليه أو يلغيه. لا يُنفَّذ الآن.",
        InputSchema = new()
        {
            Properties = new Dictionary<string, JsonElement>
            {
                ["description"] = JsonSerializer.SerializeToElement(new { type = "string", description = "وصف عربي قصير لما سيتغير" }),
                ["sql"] = JsonSerializer.SerializeToElement(new { type = "string" }),
            },
            Required = ["description", "sql"],
        },
    };

    public static async Task<AiAnswer> AnswerAsync(
        AnthropicClient client,
        string model,
        AiCaller caller,
        string question,
        Func<CancellationToken, Task<SqlConnection>> openCentral,
        CancellationToken cancellationToken)
    {
        List<MessageParam> messages = [new UserMessageParam { Content = question }];
        var proposals = new List<AiPendingWriteView>();
        long input = 0, output = 0;
        var answer = new StringBuilder();
        var truncated = false;

        for (var step = 0; step < MaxSteps; step++)
        {
            var finalStep = step == MaxSteps - 1;
            var response = await client.Messages.Create(new MessageCreateParams
            {
                Model = model,
                MaxTokens = 1500,
                System = SystemPrompt(caller),
                Tools = finalStep ? null : [ItemStock, SalesTotals, DescribeTable, RunSelect, ProposeChange],
                Messages = messages,
                OutputConfig = new OutputConfig { Effort = Effort.Low },
            }, cancellationToken: cancellationToken);

            input += response.Usage.InputTokens;
            output += response.Usage.OutputTokens;
            if (response.StopReason == StopReason.Refusal) throw new AiAssistantException("رفض المساعد هذا السؤال. أعد صياغته.");

            List<ContentBlockParam> assistant = [];
            List<ContentBlockParam> results = [];
            answer.Clear();
            foreach (var block in response.Content)
            {
                if (block.TryPickText(out TextBlock? text))
                {
                    answer.Append(text.Text);
                    assistant.Add(new TextBlockParam { Text = text.Text });
                }
                else if (block.TryPickToolUse(out ToolUseBlock? use))
                {
                    assistant.Add(new ContentBlockParam(block.Json));
                    string result;
                    var isError = false;
                    try
                    {
                        result = await RunToolAsync(caller, use.Name, use.Input, openCentral, proposals, cancellationToken);
                    }
                    catch (AiAssistantException error)
                    {
                        result = error.Message;
                        isError = true;
                    }

                    results.Add(new ToolResultBlockParam { ToolUseID = use.ID, Content = result, IsError = isError });
                }
                else
                {
                    // كتل التفكير وغيرها تُعاد كما هي.
                    assistant.Add(new ContentBlockParam(block.Json));
                }
            }

            if (results.Count == 0)
            {
                truncated = response.StopReason == StopReason.MaxTokens;
                break;
            }

            messages.Add(new AssistantMessageParam { Content = assistant });
            messages.Add(new UserMessageParam { Content = results });
            if (finalStep) truncated = true;
        }

        var reply = answer.ToString().Trim();
        if (reply.Length == 0) reply = proposals.Count > 0 ? "اقترحت التعديل أدناه. راجعه ثم وافق أو ألغِ." : "لم أصل إلى إجابة. جرّب «حلل السؤال» ثم أجب عن السؤال الاحترافي.";
        return new AiAnswer(reply, proposals, new AiUsage(input, output, AiCostEstimator.Cost(input, output)), truncated);
    }

    private static async Task<string> RunToolAsync(
        AiCaller caller,
        string name,
        IReadOnlyDictionary<string, JsonElement> input,
        Func<CancellationToken, Task<SqlConnection>> openCentral,
        List<AiPendingWriteView> proposals,
        CancellationToken cancellationToken)
    {
        switch (name)
        {
            case "item_stock":
            {
                var item = Arg(input, "item").Trim();
                if (item.Length == 0) throw new AiAssistantException("اكتب رقم الصنف أو اسمه.");
                await using var central = await openCentral(cancellationToken);
                return await ItemStockAsync(central, caller.BusinessId, item, Arg(input, "branch").Trim(), cancellationToken);
            }
            case "sales_totals":
            {
                if (!DateOnly.TryParseExact(Arg(input, "from"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
                    || !DateOnly.TryParseExact(Arg(input, "to"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to))
                {
                    throw new AiAssistantException("اكتب التاريخين بصيغة yyyy-MM-dd.");
                }

                if (from > to) (from, to) = (to, from);
                await using var central = await openCentral(cancellationToken);
                List<XtraPOS.Api.Sales.BranchSales> branches;
                try
                {
                    branches = await XtraPOS.Api.Endpoints.SalesInquiryEndpoints.BranchSalesAsync(central, caller.BusinessId, from, to, cancellationToken);
                }
                catch (SqlException error)
                {
                    throw new AiAssistantException("خطأ SQL: " + error.Message);
                }

                return SalesTotalsText(from, to, branches);
            }
            case "describe_table":
            {
                var table = Arg(input, "table").Replace("dbo.", "", StringComparison.OrdinalIgnoreCase).Trim('[', ']', ' ');
                await using var central = await openCentral(cancellationToken);
                return await DescribeAsync(central, table, cancellationToken);
            }
            case "run_select":
            {
                var sql = Arg(input, "sql");
                var problem = AiSqlGuard.CheckRead(sql);
                if (problem is not null) throw new AiAssistantException(problem);
                await using var central = await openCentral(cancellationToken);
                return await SelectAsync(central, sql, cancellationToken);
            }
            case "propose_change":
            {
                var sql = Arg(input, "sql").Trim().TrimEnd(';');
                var description = Arg(input, "description").Trim();
                if (description.Length == 0) throw new AiAssistantException("اكتب وصفاً للتعديل.");
                var problem = AiSqlGuard.CheckWrite(sql, out var table);
                if (problem is not null) throw new AiAssistantException(problem);
                await using var central = await openCentral(cancellationToken);
                var rows = await DryRunAsync(central, sql, cancellationToken);
                if (rows == 0) throw new AiAssistantException("هذا التعديل لا يغير أي صف. تحقق من الشرط.");
                if (rows > MaxWriteRows) throw new AiAssistantException($"التعديل يغير {rows} صفاً. الحد {MaxWriteRows} صف في المرة.");
                Sweep();
                var pending = new AiPendingWrite(Guid.NewGuid(), caller.BusinessId, caller.UserId, description, sql, table, rows, DateTime.UtcNow + PendingLifetime);
                Pending[pending.Id] = pending;
                proposals.Add(new AiPendingWriteView(pending.Id, description, sql, table, rows));
                return $"اقتُرح التعديل ({rows} صف) وينتظر موافقة المدير على الشاشة. لم يُنفَّذ بعد.";
            }
            default:
                throw new AiAssistantException("أداة غير معروفة.");
        }
    }

    private static string Arg(IReadOnlyDictionary<string, JsonElement> input, string key) =>
        input.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    /// <summary>
    /// كمية الصنف في الفروع من مرجع المركز (BranchStockSnapshots)؛ لا رصيد = صفر.
    /// رقم الصنف يطابق تماماً، أو بعد حذف الأصفار في أوله (00599 = 599)؛ وإلا يُبحث في الاسم (أول 5 أصناف).
    /// </summary>
    public const string ItemStockSql =
        """
        DECLARE @trimmed nvarchar(100) = CASE WHEN @item NOT LIKE N'%[^0-9]%' AND @item <> N'' THEN ISNULL(NULLIF(SUBSTRING(@item, PATINDEX(N'%[^0]%', @item + N'.'), 100), N''), N'0') ELSE @item END;
        DECLARE @items TABLE (ItemID uniqueidentifier PRIMARY KEY, ItemNumber nvarchar(100), ItemName nvarchar(500));
        INSERT INTO @items
        SELECT TOP (5) ItemID, ItemNumber, ItemName FROM dbo.Items
        WHERE ItemNumber = @item
           OR (@trimmed <> @item AND ItemNumber = @trimmed)
           OR (ItemNumber NOT LIKE N'%[^0-9]%' AND @item NOT LIKE N'%[^0-9]%' AND ItemNumber <> N''
               AND ISNULL(NULLIF(SUBSTRING(ItemNumber, PATINDEX(N'%[^0]%', ItemNumber + N'.'), 100), N''), N'0') = @trimmed);
        IF NOT EXISTS (SELECT 1 FROM @items)
            INSERT INTO @items
            SELECT TOP (5) ItemID, ItemNumber, ItemName FROM dbo.Items
            WHERE REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ItemName, N'أ', N'ا'), N'إ', N'ا'), N'آ', N'ا'), N'ة', N'ه'), N'ى', N'ي'), N' ', N'') LIKE N'%' + REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(@item, N'أ', N'ا'), N'إ', N'ا'), N'آ', N'ا'), N'ة', N'ه'), N'ى', N'ي'), N' ', N'') + N'%' ORDER BY IsActive DESC, ItemName;
        SELECT i.ItemNumber, i.ItemName, b.BranchName,
               CAST(ISNULL(s.OnHandQuantity, 0) AS decimal(18, 2)) AS Quantity,
               s.BalanceUpdatedAt
        FROM @items i
        CROSS JOIN dbo.Branches b
        LEFT JOIN dbo.BranchStockSnapshots s ON s.ItemID = i.ItemID AND s.BranchID = b.BranchID
        WHERE b.BusinessID = @business AND b.IsActive = 1 AND (@branch = N'' OR REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(b.BranchName, N'أ', N'ا'), N'إ', N'ا'), N'آ', N'ا'), N'ة', N'ه'), N'ى', N'ي'), N' ', N'') LIKE N'%' + REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(@branch, N'أ', N'ا'), N'إ', N'ا'), N'آ', N'ا'), N'ة', N'ه'), N'ى', N'ي'), N' ', N'') + N'%')
        ORDER BY i.ItemNumber, b.BranchName;
        """;

    private static async Task<string> ItemStockAsync(SqlConnection central, Guid businessId, string item, string branch, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(ItemStockSql, central) { CommandTimeout = 20 };
        command.Parameters.Add("@item", SqlDbType.NVarChar, 100).Value = item.Length > 100 ? item[..100] : item;
        command.Parameters.Add("@branch", SqlDbType.NVarChar, 200).Value = branch.Length > 200 ? branch[..200] : branch;
        command.Parameters.Add("@business", SqlDbType.UniqueIdentifier).Value = businessId;
        var lines = new List<string> { "ItemNumber|ItemName|Branch|Quantity|UpdatedAtUtc" };
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken) && lines.Count <= AiCostEstimator.MaxRowsPerQuery)
            {
                lines.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(index => Cell(reader.GetValue(index)))));
            }
        }
        catch (SqlException error)
        {
            throw new AiAssistantException("خطأ SQL: " + error.Message);
        }

        if (lines.Count == 1)
        {
            return string.IsNullOrEmpty(branch)
                ? $"لا يوجد صنف برقم أو اسم «{item}»."
                : $"لا يوجد صنف «{item}» أو لا يوجد فرع نشط اسمه يشبه «{branch}». جرّب بدون اسم الفرع.";
        }

        return string.Join('\n', lines);
    }

    public static string SalesTotalsText(DateOnly from, DateOnly to, IReadOnlyList<XtraPOS.Api.Sales.BranchSales> branches)
    {
        var lines = new List<string> { $"الفترة {from:yyyy-MM-dd} إلى {to:yyyy-MM-dd} (تشمل مبيعات النظام القديم)", "Branch|Invoices|Sales|Profit" };
        lines.AddRange(branches.Where(branch => branch.SaleCount > 0 || branch.Sales != 0)
            .Select(branch => $"{branch.BranchName}|{branch.SaleCount}|{Cell(branch.Sales)}|{Cell(branch.Earn)}"));
        lines.Add($"المجموع|{branches.Sum(branch => branch.SaleCount)}|{Cell(branches.Sum(branch => branch.Sales))}|{Cell(branches.Sum(branch => branch.Earn))}");
        return string.Join('\n', lines);
    }

    private static async Task<string> DescribeAsync(SqlConnection central, string table, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT c.name, t.name, c.max_length, c.is_nullable
            FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
            WHERE c.object_id = OBJECT_ID(N'dbo.' + QUOTENAME(@table), N'U')
            ORDER BY c.column_id;
            """,
            central) { CommandTimeout = 15 };
        command.Parameters.Add("@table", SqlDbType.NVarChar, 128).Value = table;
        var columns = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                columns.Add($"{reader.GetString(0)} {reader.GetString(1)}{(reader.GetBoolean(3) ? "?" : "")}");
            }
        }

        return columns.Count == 0 ? throw new AiAssistantException($"لا يوجد جدول باسم {table}.") : $"{table}: {string.Join(", ", columns)}";
    }

    /// <summary>القراءة داخل معاملة تُلغى دائماً، بحد 50 صفاً وقص النصوص الطويلة.</summary>
    private static async Task<string> SelectAsync(SqlConnection central, string sql, CancellationToken cancellationToken)
    {
        await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(IsolationLevel.ReadUncommitted, cancellationToken);
        try
        {
            await using var command = new SqlCommand(sql, central, transaction) { CommandTimeout = 60 };
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var builder = new StringBuilder();
            builder.AppendJoin('|', Enumerable.Range(0, reader.FieldCount).Select(reader.GetName)).Append('\n');
            var count = 0;
            var more = false;
            while (await reader.ReadAsync(cancellationToken))
            {
                if (count == AiCostEstimator.MaxRowsPerQuery)
                {
                    more = true;
                    break;
                }

                builder.AppendJoin('|', Enumerable.Range(0, reader.FieldCount).Select(index => Cell(reader.GetValue(index)))).Append('\n');
                count++;
            }

            if (count == 0) builder.Append("(لا صفوف)");
            if (more) builder.Append("(قُصّت النتيجة عند 50 صفاً: استعمل مجاميع أو TOP)");
            return builder.ToString();
        }
        catch (SqlException error)
        {
            throw new AiAssistantException("خطأ SQL: " + error.Message);
        }
        finally
        {
            try { await transaction.RollbackAsync(CancellationToken.None); } catch (InvalidOperationException) { }
        }
    }

    private static string Cell(object value) => value switch
    {
        DBNull => "",
        DateTime date => date.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        decimal number => number.ToString("0.##", CultureInfo.InvariantCulture),
        byte[] => "[bin]",
        _ => Short(Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""),
    };

    private static string Short(string text)
    {
        text = text.Replace('\n', ' ').Replace('|', '/');
        return text.Length > MaxCellLength ? text[..MaxCellLength] + "…" : text;
    }

    /// <summary>تجربة التعديل داخل معاملة تُلغى: كم صفاً سيتغير.</summary>
    private static async Task<int> DryRunAsync(SqlConnection central, string sql, CancellationToken cancellationToken)
    {
        await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken);
        try
        {
            await using var command = new SqlCommand(sql, central, transaction) { CommandTimeout = 20 };
            return await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException error)
        {
            throw new AiAssistantException("خطأ SQL: " + error.Message);
        }
        finally
        {
            try { await transaction.RollbackAsync(CancellationToken.None); } catch (InvalidOperationException) { }
        }
    }

    // ---------- الموافقة على التعديل ----------

    public static AiPendingWrite? Take(Guid id, AiCaller caller)
    {
        Sweep();
        if (!Pending.TryGetValue(id, out var pending) || pending.BusinessId != caller.BusinessId || pending.UserId != caller.UserId) return null;
        return Pending.TryRemove(id, out pending) ? pending : null;
    }

    /// <summary>ينفذ التعديل الموافق عليه. يُلغى إذا تغير عدد الصفوف عن المعاينة.</summary>
    public static async Task<int> ApplyAsync(SqlConnection central, AiPendingWrite pending, CancellationToken cancellationToken)
    {
        var problem = AiSqlGuard.CheckWrite(pending.Sql, out _);
        if (problem is not null) throw new AiAssistantException(problem);
        await using var transaction = (SqlTransaction)await central.BeginTransactionAsync(cancellationToken);
        int rows;
        try
        {
            await using var command = new SqlCommand(pending.Sql, central, transaction) { CommandTimeout = 30 };
            rows = await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException error)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw new AiAssistantException("خطأ SQL: " + error.Message);
        }

        if (rows != pending.AffectedRows)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw new AiAssistantException($"تغيرت البيانات منذ الاقتراح ({rows} صف بدل {pending.AffectedRows}). لم يُنفَّذ شيء. اسأل مرة أخرى.");
        }

        await transaction.CommitAsync(cancellationToken);
        return rows;
    }

    private static void Sweep()
    {
        var now = DateTime.UtcNow;
        foreach (var entry in Pending.Where(entry => entry.Value.ExpiresAt < now).ToList())
        {
            Pending.TryRemove(entry.Key, out _);
        }
    }

    // ---------- أدوات ----------

    private static AiUsage UsageOf(Usage usage) =>
        new(usage.InputTokens, usage.OutputTokens, AiCostEstimator.Cost(usage.InputTokens, usage.OutputTokens));

    private static string Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static int Int(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : 1;

    /// <summary>رسالة عربية لأخطاء الاتصال بـ Claude.</summary>
    public static string Explain(Exception error) => error switch
    {
        AiAssistantException ai => ai.Message,
        AnthropicApiException api when api.Message.Contains("401", StringComparison.Ordinal) || api.Message.Contains("authentication", StringComparison.OrdinalIgnoreCase)
            => "مفتاح الذكاء الاصطناعي غير صحيح. صححه من «إعداد المفتاح».",
        AnthropicApiException api when api.Message.Contains("credit", StringComparison.OrdinalIgnoreCase) || api.Message.Contains("billing", StringComparison.OrdinalIgnoreCase)
            => "رصيد حساب الذكاء الاصطناعي لا يكفي. اشحن الرصيد ثم حاول مرة أخرى.",
        AnthropicApiException api when api.Message.Contains("429", StringComparison.Ordinal)
            => "طلبات كثيرة الآن. انتظر دقيقة ثم حاول مرة أخرى.",
        AnthropicException => "تعذر الاتصال بخدمة الذكاء الاصطناعي. تحقق من الإنترنت وحاول مرة أخرى.",
        HttpRequestException or TaskCanceledException => "تعذر الاتصال بخدمة الذكاء الاصطناعي. تحقق من الإنترنت وحاول مرة أخرى.",
        _ => "حدث خطأ في المساعد الذكي. حاول مرة أخرى.",
    };
}
