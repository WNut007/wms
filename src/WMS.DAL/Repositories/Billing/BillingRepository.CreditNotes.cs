using System.Data;
using Dapper;

namespace WMS.DAL.Repositories.Billing;

internal sealed partial class BillingRepository
{
    private const string CreditCols = @"
        c.Id, c.CreditNoteNumber, c.InvoiceId, i.InvoiceNumber, c.IssueDate, c.InvoiceLineNumber, c.Reason, c.Amount, c.VatAmount,
        c.WhtAmount, c.Status, c.VoidReason, c.CreatedAt";

    public async Task<IReadOnlyList<BillingCreditNoteRow>> GetCreditNotesAsync(Guid ownerId, Guid invoiceId, CancellationToken ct = default) =>
        (await _db.QueryAsync<BillingCreditNoteRow>(new CommandDefinition(
            $@"SELECT {CreditCols} FROM billing.CreditNotes c JOIN billing.Invoices i ON i.Id = c.InvoiceId
               WHERE c.InvoiceId = @invoiceId AND c.OwnerId = @ownerId ORDER BY c.CreatedAt",
            new { ownerId, invoiceId }, cancellationToken: ct))).ToList();

    public Task<BillingCreditNoteRow?> GetCreditNoteAsync(Guid ownerId, Guid creditNoteId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<BillingCreditNoteRow?>(new CommandDefinition(
            $@"SELECT {CreditCols} FROM billing.CreditNotes c JOIN billing.Invoices i ON i.Id = c.InvoiceId
               WHERE c.Id = @creditNoteId AND c.OwnerId = @ownerId",
            new { ownerId, creditNoteId }, cancellationToken: ct));

    // Locks the invoice; null when it is not Issued/Paid or the notes would credit more than the invoice
    // (or than the chosen line).
    public Task<(Guid Id, string Number)?> CreateCreditNoteAsync(Guid ownerId, Guid invoiceId, NewBillingCreditNote n, Guid? userId,
        CancellationToken ct = default) =>
        InTxAsync(async tx =>
        {
            var r = await _db.QuerySingleOrDefaultAsync<CreditRoom>(new CommandDefinition(
                @"SELECT i.SubTotal AS Invoice,
                         COALESCE((SELECT l.Amount FROM billing.InvoiceLines l WHERE l.InvoiceId = i.Id AND l.LineNumber = @line), -1) AS Line,
                         COALESCE((SELECT SUM(c.Amount) FROM billing.CreditNotes c WHERE c.InvoiceId = i.Id AND c.Status = 'Issued'), 0) AS Credited,
                         COALESCE((SELECT SUM(c.Amount) FROM billing.CreditNotes c WHERE c.InvoiceId = i.Id AND c.Status = 'Issued'
                                   AND c.InvoiceLineNumber = @line), 0) AS LineCredited
                  FROM billing.Invoices i WITH (UPDLOCK, HOLDLOCK)
                  WHERE i.Id = @invoiceId AND i.OwnerId = @ownerId AND i.Status IN ('Issued', 'Paid')",
                new { ownerId, invoiceId, line = n.InvoiceLineNumber }, tx, cancellationToken: ct));
            if (r is null || r.Credited + n.Amount > r.Invoice) return ((Guid, string)?)null;
            if (n.InvoiceLineNumber is not null && (r.Line < 0 || r.LineCredited + n.Amount > r.Line)) return null;
            var id = Guid.NewGuid();
            var number = await _db.ExecuteScalarAsync<string>(new CommandDefinition(
                @"DECLARE @prefix VARCHAR(20) = 'CN-' + FORMAT(@IssueDate, 'yyyyMM') + '-';
                  DECLARE @seq INT = 1 + (SELECT COUNT(*) FROM billing.CreditNotes WITH (UPDLOCK, HOLDLOCK) WHERE CreditNoteNumber LIKE @prefix + '%');
                  INSERT INTO billing.CreditNotes (Id, CreditNoteNumber, InvoiceId, OwnerId, Reason, Amount, VatAmount, WhtAmount, Status,
                         IssueDate, InvoiceLineNumber, CreatedBy)
                  VALUES (@id, @prefix + FORMAT(@seq, '0000'), @invoiceId, @ownerId, @Reason, @Amount, @VatAmount, @WhtAmount, 'Issued',
                          @IssueDate, @InvoiceLineNumber, @userId);
                  SELECT @prefix + FORMAT(@seq, '0000');",
                new
                {
                    id, invoiceId, ownerId, n.Reason, n.Amount, n.VatAmount, n.WhtAmount, IssueDate = n.IssueDate.Date, n.InvoiceLineNumber, userId,
                }, tx, cancellationToken: ct));
            return (id, number!);
        }, ct);

    public async Task<bool> VoidCreditNoteAsync(Guid ownerId, Guid creditNoteId, string reason, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE billing.CreditNotes SET Status = 'Void', VoidReason = @reason, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId,
                     Version = Version + 1
              WHERE Id = @creditNoteId AND OwnerId = @ownerId AND Status = 'Issued'",
            new { ownerId, creditNoteId, reason, userId }, cancellationToken: ct)) == 1;

    private sealed class CreditRoom
    {
        public decimal Invoice { get; set; }
        public decimal Line { get; set; }
        public decimal Credited { get; set; }
        public decimal LineCredited { get; set; }
    }
}
