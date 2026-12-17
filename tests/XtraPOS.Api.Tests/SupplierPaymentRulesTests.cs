using XtraPOS.Api.Data.Central;
using XtraPOS.Api.Data.Migrations;
using XtraPOS.Api.Purchases;
using Xunit;

namespace XtraPOS.Api.Tests;

public sealed class SupplierPaymentRulesTests
{
    private static readonly DateOnly Today = new(2026, 12, 6);
    private static readonly Guid InvoiceA = Guid.NewGuid();
    private static readonly Guid InvoiceB = Guid.NewGuid();

    private static ValidatedPayment Validate(
        decimal? amount = 100m,
        string? cheque = "1001",
        DateOnly? paymentDate = null,
        DateOnly? dueDate = null,
        string? receiver = null,
        IReadOnlyList<PaymentAllocationInput>? allocations = null,
        bool allowOnAccount = false) =>
        SupplierPaymentRules.Validate(amount, cheque, paymentDate, dueDate, receiver, allocations ?? [new(InvoiceA, 100m)], allowOnAccount, Today);

    [Fact]
    public void Remaining_is_total_minus_allocated_and_never_negative()
    {
        Assert.Equal(60m, SupplierPaymentRules.Remaining(100m, 40m));
        Assert.Equal(0m, SupplierPaymentRules.Remaining(100m, 100m));
        Assert.Equal(0m, SupplierPaymentRules.Remaining(100m, 130m));
    }

    [Fact]
    public void Settlement_follows_the_allocated_part()
    {
        Assert.Equal(InvoiceSettlement.Unpaid, SupplierPaymentRules.Settlement(100m, 0m));
        Assert.Equal(InvoiceSettlement.Partial, SupplierPaymentRules.Settlement(100m, 40m));
        Assert.Equal(InvoiceSettlement.Paid, SupplierPaymentRules.Settlement(100m, 100m));
        Assert.Equal(InvoiceSettlement.Paid, SupplierPaymentRules.Settlement(100m, 120m));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-5)]
    public void Amount_must_be_positive(int? amount)
    {
        var error = Assert.Throws<PurchaseException>(() => Validate(amount));
        Assert.Equal(400, error.StatusCode);
    }

    [Fact]
    public void Amount_that_rounds_to_zero_is_refused()
    {
        Assert.Throws<PurchaseException>(() => Validate(0.00004m, allocations: []));
    }

    [Fact]
    public void Amount_over_the_limit_is_refused()
    {
        Assert.Throws<PurchaseException>(() => Validate(SupplierPaymentRules.MaxAmount + 1m, allocations: [new(InvoiceA, 100m)], allowOnAccount: true));
    }

    [Fact]
    public void Cheque_number_is_required_and_cleaned()
    {
        Assert.Throws<PurchaseException>(() => Validate(cheque: null));
        Assert.Throws<PurchaseException>(() => Validate(cheque: "   "));
        Assert.Equal("12345", Validate(cheque: " 12 345 ").ChequeNumber);
        Assert.Throws<PurchaseException>(() => Validate(cheque: new string('9', SupplierPaymentRules.MaxChequeNumberLength + 1)));
    }

    [Fact]
    public void Arabic_indic_digits_become_the_same_cheque_number()
    {
        Assert.Equal("1234", SupplierPaymentRules.CleanChequeNumber("١٢٣٤"));
        Assert.Equal("1234", SupplierPaymentRules.CleanChequeNumber("۱۲۳۴"));
        Assert.Equal(SupplierPaymentRules.CleanChequeNumber("1234"), SupplierPaymentRules.CleanChequeNumber("١٢٣٤"));
    }

    [Theory]
    [InlineData("1001", "1002")]
    [InlineData("000123", "000124")]
    [InlineData("999", "1000")]
    [InlineData("A99", "A100")]
    [InlineData("12-0045", "12-0046")]
    [InlineData("١٢٣", "124")]
    public void Next_cheque_number_adds_one_and_keeps_leading_zeros(string last, string expected)
    {
        Assert.Equal(expected, SupplierPaymentRules.NextChequeNumber(last));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ABC")]
    public void Next_cheque_number_has_no_suggestion_without_digits(string? last)
    {
        Assert.Null(SupplierPaymentRules.NextChequeNumber(last));
    }

    [Fact]
    public void Dates_default_to_today_and_the_cheque_date_to_the_payment_date()
    {
        var payment = Validate();
        Assert.Equal(Today, payment.PaymentDate);
        Assert.Equal(Today, payment.DueDate);

        var later = Validate(dueDate: new DateOnly(2027, 1, 6));
        Assert.Equal(new DateOnly(2027, 1, 6), later.DueDate);
        Assert.Equal(Today, later.PaymentDate);
    }

    [Fact]
    public void Absurd_dates_are_refused()
    {
        Assert.Throws<PurchaseException>(() => Validate(paymentDate: new DateOnly(1999, 12, 31)));
        Assert.Throws<PurchaseException>(() => Validate(dueDate: new DateOnly(2101, 1, 1)));
    }

    [Fact]
    public void Allocation_cannot_exceed_the_payment()
    {
        Assert.Throws<PurchaseException>(() => Validate(100m, allocations: [new(InvoiceA, 70m), new(InvoiceB, 40m)]));
    }

    [Fact]
    public void Allocation_needs_positive_amounts_on_different_invoices()
    {
        Assert.Throws<PurchaseException>(() => Validate(100m, allocations: [new(InvoiceA, 0m)], allowOnAccount: true));
        Assert.Throws<PurchaseException>(() => Validate(100m, allocations: [new(InvoiceA, -10m)], allowOnAccount: true));
        Assert.Throws<PurchaseException>(() => Validate(100m, allocations: [new(InvoiceA, 50m), new(InvoiceA, 50m)]));
        Assert.Throws<PurchaseException>(() => Validate(100m, allocations: [new(Guid.Empty, 50m)], allowOnAccount: true));
    }

    [Fact]
    public void Unallocated_remainder_is_on_account_only_with_confirmation()
    {
        var refused = Assert.Throws<PurchaseException>(() => Validate(100m, allocations: [new(InvoiceA, 60m)]));
        Assert.Equal(409, refused.StatusCode);

        var accepted = Validate(100m, allocations: [new(InvoiceA, 60m)], allowOnAccount: true);
        Assert.Equal(40m, accepted.OnAccount);

        var fully = Validate(100m, allocations: [new(InvoiceA, 60m), new(InvoiceB, 40m)]);
        Assert.Equal(0m, fully.OnAccount);
    }

    [Fact]
    public void Payment_without_any_invoice_is_all_on_account_with_confirmation()
    {
        Assert.Throws<PurchaseException>(() => Validate(100m, allocations: []));
        var payment = Validate(100m, allocations: [], allowOnAccount: true);
        Assert.Equal(100m, payment.OnAccount);
        Assert.Empty(payment.Allocations);
    }

    [Fact]
    public void Receiver_is_optional_and_trimmed()
    {
        Assert.Null(Validate(receiver: "   ").ReceiverName);
        Assert.Equal("أحمد علي", Validate(receiver: " أحمد   علي ").ReceiverName);
    }

    [Fact]
    public void Allocation_cannot_pass_the_remaining_of_its_invoice()
    {
        var balances = new Dictionary<Guid, InvoiceBalance> { [InvoiceA] = new(InvoiceA, 100m, 70m) };
        SupplierPaymentRules.CheckAllocations([new(InvoiceA, 30m)], balances);

        var error = Assert.Throws<PurchaseException>(() => SupplierPaymentRules.CheckAllocations([new(InvoiceA, 30.5m)], balances));
        Assert.Equal(409, error.StatusCode);
    }

    [Fact]
    public void Allocation_to_an_unknown_or_unapproved_invoice_is_refused()
    {
        var balances = new Dictionary<Guid, InvoiceBalance> { [InvoiceA] = new(InvoiceA, 0m, 0m) };
        Assert.Throws<PurchaseException>(() => SupplierPaymentRules.CheckAllocations([new(InvoiceA, 10m)], balances));
        Assert.Throws<PurchaseException>(() => SupplierPaymentRules.CheckAllocations([new(InvoiceB, 10m)], balances));
    }

    [Fact]
    public void Bank_name_and_reason_are_required_and_limited()
    {
        Assert.Equal("بنك فلسطين", SupplierPaymentRules.CleanBankName("  بنك   فلسطين "));
        Assert.Throws<PurchaseException>(() => SupplierPaymentRules.CleanBankName(" "));
        Assert.Throws<PurchaseException>(() => SupplierPaymentRules.CleanBankName(new string('ب', SupplierPaymentRules.MaxBankNameLength + 1)));
        Assert.Equal("شيك مرتجع", SupplierPaymentRules.CleanReason(" شيك   مرتجع "));
        Assert.Throws<PurchaseException>(() => SupplierPaymentRules.CleanReason(null));
        Assert.Throws<PurchaseException>(() => SupplierPaymentRules.CleanReason(new string('س', SupplierPaymentRules.MaxReasonLength + 1)));
    }

    [Fact]
    public void Central_migration_051_is_registered_and_never_deletes_data()
    {
        var sql = ReadResource(typeof(CentralMigrationRunner), CentralMigrationRunner.SupplierPaymentsMigrationId, "XtraPOS.Api.Data.Central.Migrations.051_CentralSupplierPayments.sql");
        Assert.Contains("UX_SupplierPayments_Cheque", sql);
        Assert.Contains("UX_SupplierPayments_Request", sql);
        Assert.Contains("PaymentReversal", sql);
        Assert.Contains("OpeningBalance", sql);
        Assert.Contains("Purchases.ReversePayment", sql);
        Assert.DoesNotContain("DROP TABLE", sql);
        Assert.DoesNotContain("DELETE FROM", sql);
        Assert.DoesNotContain("TRUNCATE", sql);
    }

    [Fact]
    public void Branch_migration_062_adds_only_the_reverse_permission()
    {
        var sql = ReadResource(typeof(MigrationRunner), MigrationRunner.SupplierPaymentPermissionMigrationId, "XtraPOS.Api.Data.Migrations.062_SupplierPaymentPermission.sql");
        Assert.Contains("Purchases.ReversePayment", sql);
        Assert.DoesNotContain("CREATE TABLE", sql);
        Assert.DoesNotContain("DROP ", sql);
        Assert.DoesNotContain("DELETE FROM", sql);
    }

    [Fact]
    public void Method_defaults_to_cheque_and_rejects_unknown()
    {
        Assert.Equal(SupplierPaymentMethods.Cheque, SupplierPaymentMethods.Normalize(null));
        Assert.Equal(SupplierPaymentMethods.Cash, SupplierPaymentMethods.Normalize("cash"));
        Assert.Equal(SupplierPaymentMethods.ExternalCheque, SupplierPaymentMethods.Normalize("ExternalCheque"));
        Assert.Throws<PurchaseException>(() => SupplierPaymentMethods.Normalize("Prepaid"));
    }

    [Fact]
    public void Cash_payment_ignores_everything_about_cheques()
    {
        var payment = SupplierPaymentRules.Validate(SupplierPaymentMethods.Cash, 100m, null, null, new DateOnly(2026, 12, 20), null, [new(InvoiceA, 100m)], false, Today);
        Assert.Equal(SupplierPaymentMethods.Cash, payment.Method);
        Assert.Null(payment.ChequeNumber);
        Assert.Null(payment.DueDate);
    }

    [Fact]
    public void External_cheque_needs_a_bank_name_but_no_book()
    {
        Assert.Throws<PurchaseException>(() =>
            SupplierPaymentRules.Validate(SupplierPaymentMethods.ExternalCheque, 100m, "A-77", null, null, null, [new(InvoiceA, 100m)], false, Today));
        var payment = SupplierPaymentRules.Validate(
            SupplierPaymentMethods.ExternalCheque, 100m, "A-77", null, null, null, [new(InvoiceA, 100m)], false, Today, " بنك  فلسطين ", " زبون أحمد ");
        Assert.Equal("بنك فلسطين", payment.ExternalBankName);
        Assert.Equal("زبون أحمد", payment.ChequeSource);
        Assert.Equal("A-77", payment.ChequeNumber);
    }

    [Fact]
    public void Cheque_value_is_digits_only()
    {
        Assert.Equal(1005L, SupplierPaymentRules.ChequeValue("٠١٠٠٥"));
        Assert.Null(SupplierPaymentRules.ChequeValue("A-77"));
        Assert.Null(SupplierPaymentRules.ChequeValue(""));
    }

    [Fact]
    public void Book_must_be_ordered_and_not_overlap()
    {
        var existing = new List<ChequeBookRange> { new(100, 150) };
        Assert.Throws<PurchaseException>(() => SupplierPaymentRules.ValidateBook(200, 199, existing));
        Assert.Throws<PurchaseException>(() => SupplierPaymentRules.ValidateBook(140, 190, existing));
        Assert.Throws<PurchaseException>(() => SupplierPaymentRules.ValidateBook(null, 10, existing));
        Assert.Throws<PurchaseException>(() => SupplierPaymentRules.ValidateBook(1, 20_000, existing));
        Assert.Equal(new ChequeBookRange(151, 200), SupplierPaymentRules.ValidateBook(151, 200, existing));
    }

    [Theory]
    [InlineData("0120", "0121")]
    [InlineData("150", "300")]
    [InlineData(null, "100")]
    [InlineData("350", null)]
    public void Suggested_cheque_follows_the_last_sheet_inside_the_books(string? last, string? expected)
    {
        var books = new List<ChequeBookRange> { new(300, 349), new(100, 150) };
        Assert.Equal(expected, SupplierPaymentRules.SuggestCheque(last, books));
    }

    [Fact]
    public void Supplier_payment_methods_migrations_are_registered()
    {
        Assert.Equal("077_CentralSupplierPaymentMethods", CentralMigrationRunner.SupplierPaymentMethodsMigrationId);
        Assert.Equal("078_CentralSupplierCashPayments", CentralMigrationRunner.SupplierCashPaymentsMigrationId);
        Assert.Equal("081_SupplierCashPayments", MigrationRunner.SupplierCashPaymentsMigrationId);
        var methods = Resource("XtraPOS.Api.Data.Central.Migrations.077_CentralSupplierPaymentMethods.sql");
        Assert.Contains("ExternalCheque", methods);
        Assert.Contains("dbo.ChequeBooks", methods);
        var cash = Resource("XtraPOS.Api.Data.Shared.SupplierCashPayments.sql");
        Assert.Contains(XtraPOS.Api.Sales.CashExpenseService.SupplierPaymentDestinationId.ToString().ToUpperInvariant(), cash);
    }

    private static string Resource(string resource)
    {
        using var stream = typeof(SupplierPaymentRules).Assembly.GetManifestResourceStream(resource);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string ReadResource(Type anchor, string migrationId, string resource)
    {
        Assert.Equal(migrationId, Path.GetFileNameWithoutExtension(resource).Split('.').Last());
        using var stream = anchor.Assembly.GetManifestResourceStream(resource);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
