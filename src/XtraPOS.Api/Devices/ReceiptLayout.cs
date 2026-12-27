using System.Drawing;
using System.Runtime.Versioning;

namespace XtraPOS.Api.Devices;

/// <summary>سطر في الوصل: نص على اليمين، وقيمة اختيارية على اليسار، أو خط فاصل.</summary>
public sealed record ReceiptRow(string Right, string? Left = null, float Size = 9f, bool Bold = false, bool Center = false, bool Rule = false);

/// <summary>
/// تخطيط وصل البيع الصغير الذي يُطبع مباشرة من برنامج الفرع (بديل تقرير الوصل في النظام القديم).
/// البناء نصي بحت فيُختبر على أي نظام، والرسم على ويندوز فقط.
/// </summary>
public static class ReceiptLayout
{
    private static readonly Dictionary<string, string> PaymentLabels = new(StringComparer.Ordinal)
    {
        ["Cash"] = "نقداً",
        ["Card"] = "بطاقة",
        ["Credit"] = "آجل",
    };

    public static IReadOnlyList<ReceiptRow> Build(ReceiptPrintRequest request)
    {
        var rows = new List<ReceiptRow>
        {
            new(request.BusinessName, Size: 12f, Bold: true, Center: true),
            new(request.BranchName, Center: true),
        };
        if (request.Test)
        {
            rows.Add(new ReceiptRow("وصل تجريبي", Bold: true, Center: true));
        }

        rows.Add(new ReceiptRow("", Rule: true));
        if (request.SaleNumber is { } number)
        {
            rows.Add(new ReceiptRow("رقم الفاتورة", number.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        rows.Add(new ReceiptRow("التاريخ", request.When));
        rows.Add(new ReceiptRow("الكاشير", request.CashierName));
        if (!string.IsNullOrWhiteSpace(request.CustomerName))
        {
            rows.Add(new ReceiptRow("الزبون", request.CustomerName));
        }

        rows.Add(new ReceiptRow("", Rule: true));
        foreach (var line in request.Lines ?? [])
        {
            // الكمية السالبة = صنف مُرجع داخل الفاتورة.
            var returned = line.Quantity.StartsWith('-');
            var quantity = returned ? line.Quantity[1..] : line.Quantity;
            rows.Add(new ReceiptRow(returned ? $"{line.Name} (مرتجع)" : line.Name, Bold: true));
            rows.Add(new ReceiptRow(
                // سطر العرض (خصم الحزمة) بلا سعر وحدة: العدد وحده.
                string.IsNullOrWhiteSpace(line.UnitPrice) ? $"العدد {quantity}" : $"{quantity} × {line.UnitPrice}",
                Signed(line.Total)));
        }

        rows.Add(new ReceiptRow("", Rule: true));
        if (decimal.TryParse(request.DiscountTotal, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var discount) && discount > 0)
        {
            rows.Add(new ReceiptRow("الخصم", request.DiscountTotal));
        }

        rows.Add(new ReceiptRow("المجموع", $"{Signed(request.Total)} ₪", Size: 12f, Bold: true));
        var payments = request.Payments ?? [];
        if (payments.Count > 0)
        {
            rows.Add(new ReceiptRow("", Rule: true));
            foreach (var payment in payments)
            {
                var refund = payment.Amount.StartsWith('-');
                rows.Add(new ReceiptRow(
                    refund ? "مُرجع للزبون نقداً" : PaymentLabels.GetValueOrDefault(payment.Method, payment.Method),
                    refund ? payment.Amount[1..] : payment.Amount));
                if (!string.IsNullOrWhiteSpace(payment.TenderedAmount) && payment.TenderedAmount != payment.Amount)
                {
                    rows.Add(new ReceiptRow("المستلم", payment.TenderedAmount));
                }

                if (decimal.TryParse(payment.ChangeAmount, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var change) && change > 0)
                {
                    rows.Add(new ReceiptRow("الباقي", payment.ChangeAmount));
                }
            }
        }

        rows.Add(new ReceiptRow("شكراً لزيارتكم", Center: true));
        return rows;
    }

    /// <summary>علامة LRM قبل الرقم السالب حتى تبقى الإشارة على يساره في سطر عربي.</summary>
    private static string Signed(string value) => value.StartsWith('-') ? "\u200E" + value : value;

    /// <summary>يرسم الصفوف من start حتى تمتلئ الصفحة، ويعيد رقم أول صف لم يُرسم.</summary>
    [SupportedOSPlatform("windows")]
    public static int Draw(Graphics graphics, Rectangle bounds, IReadOnlyList<ReceiptRow> rows, int start, int paperWidthMm)
    {
        graphics.PageUnit = GraphicsUnit.Display; // 1/100 إنش، كحدود الصفحة.
        var printable = (paperWidthMm - 8) / 25.4f * 100f; // هامش 4 ملم من كل جانب.
        var margin = 4 / 25.4f * 100f;
        var width = Math.Min(printable, bounds.Width - 2 * margin);
        var left = bounds.Left + margin;
        var top = bounds.Top + margin;
        var bottom = bounds.Bottom - margin;

        using var right = new StringFormat(StringFormatFlags.DirectionRightToLeft) { Alignment = StringAlignment.Near };
        using var end = new StringFormat(StringFormatFlags.DirectionRightToLeft) { Alignment = StringAlignment.Far };
        using var center = new StringFormat(StringFormatFlags.DirectionRightToLeft) { Alignment = StringAlignment.Center };
        using var pen = new Pen(Color.Black, 1f) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash };

        var index = start;
        while (index < rows.Count)
        {
            var row = rows[index];
            if (row.Rule)
            {
                const float ruleHeight = 8f;
                if (top + ruleHeight > bottom && index > start) break;
                graphics.DrawLine(pen, left, top + ruleHeight / 2, left + width, top + ruleHeight / 2);
                top += ruleHeight;
                index++;
                continue;
            }

            using var font = new Font("Tahoma", row.Size, row.Bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Point);
            var format = row.Center ? center : right;
            var height = graphics.MeasureString(row.Right.Length == 0 ? " " : row.Right, font, (int)width, format).Height;
            if (row.Left is not null)
            {
                height = Math.Max(height, graphics.MeasureString(row.Left, font, (int)width, end).Height);
            }

            if (top + height > bottom && index > start) break;
            var area = new RectangleF(left, top, width, height);
            graphics.DrawString(row.Right, font, Brushes.Black, area, format);
            if (row.Left is not null)
            {
                graphics.DrawString(row.Left, font, Brushes.Black, area, end);
            }

            top += height + 1f;
            index++;
        }

        return index;
    }
}
