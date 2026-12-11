using System.Data;
using System.Text.Json;
using Dapper;

namespace WMS.DAL.Repositories.Billing;

// Billing runs (one per owner and period) and the service invoice made from a confirmed run.
// Pricing and invoice grouping are passed in so the whole step runs in one transaction on one connection.
internal sealed partial class BillingRepository
{
    private const string RunSelect =
        @"SELECT r.Id, r.RunNumber, r.OwnerId, r.PeriodFrom, r.PeriodTo, r.Status, r.CalculatedAt, r.ConfirmedAt, r.Version,
                 ISNULL((SELECT SUM(x.Amount) FROM billing.ChargeLines x WHERE x.BillingRunId = r.Id), 0) AS Total,
                 (SELECT COUNT(*) FROM billing.BillableActivities a WHERE a.BillingRunId = r.Id) AS ActivityCount,
                 i.Id AS InvoiceId, i.InvoiceNumber, i.Status AS InvoiceStatus
          FROM billing.BillingRuns r
          OUTER APPLY (SELECT TOP (1) Id, InvoiceNumber, Status FROM billing.Invoices v
                       WHERE v.BillingRunId = r.Id AND v.Status <> 'Void' ORDER BY v.CreatedAt DESC) i";

    public async Task<IReadOnlyList<BillingRunRow>> GetRunsAsync(Guid ownerId, CancellationToken ct = default) =>
        (await _db.QueryAsync<BillingRunRow>(new CommandDefinition(
            RunSelect + " WHERE r.OwnerId = @ownerId ORDER BY r.PeriodFrom DESC, r.CreatedAt DESC",
            new { ownerId }, cancellationToken: ct))).ToList();

    public async Task<BillingRunDetail?> GetRunAsync(Guid ownerId, Guid runId, int topCharges, CancellationToken ct = default)
    {
        var run = await _db.QuerySingleOrDefaultAsync<BillingRunRow>(new CommandDefinition(
            RunSelect + " WHERE r.OwnerId = @ownerId AND r.Id = @runId", new { ownerId, runId }, cancellationToken: ct));
        if (run is null) return null;
        var types = (await _db.QueryAsync<BillingTypeTotal>(new CommandDefinition(
            @"SELECT a.ActivityType, COUNT(*) AS Activities, SUM(a.Quantity) AS Quantity,
                     SUM(CASE WHEN ISNULL(c.Priced, 0) = 0 THEN 1 ELSE 0 END) AS Unpriced, ISNULL(SUM(c.Amt), 0) AS Amount
              FROM billing.BillableActivities a
              OUTER APPLY (SELECT SUM(x.Amount) AS Amt,
                                  SUM(CASE WHEN x.ChargeType IN ('Base', 'PassThrough') THEN 1 ELSE 0 END) AS Priced
                           FROM billing.ChargeLines x WHERE x.BillableActivityId = a.Id AND x.BillingRunId = a.BillingRunId) c
              WHERE a.BillingRunId = @runId
              GROUP BY a.ActivityType
              UNION ALL
              SELECT COALESCE(l.ActivityType, x.ChargeType), 0, SUM(x.Quantity), 0, SUM(x.Amount)
              FROM billing.ChargeLines x LEFT JOIN billing.RateCardLines l ON l.Id = x.RateCardLineId
              WHERE x.BillingRunId = @runId AND x.BillableActivityId IS NULL
              GROUP BY COALESCE(l.ActivityType, x.ChargeType)",
            new { runId }, cancellationToken: ct))).ToList();
        var charges = topCharges > 0 ? await GetChargeLinesAsync(ownerId, runId, 0, topCharges, ct) : Array.Empty<ChargeLineRow>();
        var count = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM billing.ChargeLines WHERE BillingRunId = @runId", new { runId }, cancellationToken: ct));
        return new BillingRunDetail(run, types, charges, count);
    }

    public async Task<IReadOnlyList<ChargeLineRow>> GetChargeLinesAsync(Guid ownerId, Guid runId, int skip, int take, CancellationToken ct = default) =>
        (await _db.QueryAsync<ChargeLineRow>(new CommandDefinition(
            @"SELECT x.Id, x.BillableActivityId, x.ChargeType, COALESCE(a.ActivityType, l.ActivityType) AS ActivityType,
                     a.ActivityDate, a.SourceNumber, x.Description, x.Quantity, x.UnitPrice, x.Amount, s.Name AS SurchargeName
              FROM billing.ChargeLines x
              JOIN billing.BillingRuns r ON r.Id = x.BillingRunId AND r.OwnerId = @ownerId
              LEFT JOIN billing.BillableActivities a ON a.Id = x.BillableActivityId
              LEFT JOIN billing.RateCardLines l ON l.Id = x.RateCardLineId
              LEFT JOIN billing.SurchargeRules s ON s.Id = x.SurchargeRuleId
              WHERE x.BillingRunId = @runId
              ORDER BY CASE WHEN x.BillableActivityId IS NULL THEN 1 ELSE 0 END, a.ActivityDate, x.BillableActivityId, x.Id
              OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY",
            new { ownerId, runId, skip = Math.Max(skip, 0), take = Math.Clamp(take, 0, 100_000) }, cancellationToken: ct))).ToList();

    // The live run for the owner and period, made if missing.
    public Task<Guid> GetOrCreateRunAsync(Guid ownerId, DateTime from, DateTime to, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.QuerySingleAsync<Guid>(new CommandDefinition(
            @"DECLARE @id UNIQUEIDENTIFIER = (SELECT Id FROM billing.BillingRuns WITH (UPDLOCK, HOLDLOCK)
                                              WHERE OwnerId = @ownerId AND PeriodFrom = @from AND PeriodTo = @to AND Status <> 'Voided');
              IF @id IS NULL
              BEGIN
                  SET @id = NEWID();
                  INSERT INTO billing.BillingRuns (Id, RunNumber, OwnerId, PeriodFrom, PeriodTo, Status, CreatedBy)
                  SELECT @id, LEFT('BR-' + FORMAT(@from, 'yyyyMM') + '-' + o.Code + '-'
                                   + CAST(1 + (SELECT COUNT(*) FROM billing.BillingRuns x WHERE x.OwnerId = @ownerId AND x.PeriodFrom = @from) AS VARCHAR(5)), 50),
                         @ownerId, @from, @to, 'Draft', @userId
                  FROM master.Owners o WHERE o.Id = @ownerId;
              END
              SELECT @id;", new { ownerId, from = from.Date, to = to.Date, userId }, tx, cancellationToken: ct)), ct);

    // (Re)price a Draft/Calculated run: unbilled activities of the period are attached, priced, stored.
    // Manual charges stay. Null when the run is missing or already confirmed.
    public Task<BillingCalcOutcome?> CalculateAsync(Guid ownerId, Guid runId, Guid? userId, BillingPricer price, CancellationToken ct = default) =>
        InTxAsync(async tx =>
        {
            var r = await _db.QuerySingleOrDefaultAsync<RunPeriod>(new CommandDefinition(
                @"SELECT PeriodFrom, PeriodTo FROM billing.BillingRuns WITH (UPDLOCK, HOLDLOCK)
                  WHERE Id = @runId AND OwnerId = @ownerId AND Status IN ('Draft', 'Calculated')",
                new { ownerId, runId }, tx, cancellationToken: ct));
            if (r is null) return null;
            await _db.ExecuteAsync(new CommandDefinition(
                @"DELETE FROM billing.ChargeLines WHERE BillingRunId = @runId AND ChargeType <> 'Manual';
                  UPDATE billing.BillableActivities SET BillingRunId = NULL WHERE BillingRunId = @runId;
                  UPDATE billing.BillableActivities SET BillingRunId = @runId
                  WHERE OwnerId = @ownerId AND BillingRunId IS NULL AND ActivityDate BETWEEN @from AND @to;",
                new { ownerId, runId, from = r.PeriodFrom, to = r.PeriodTo }, tx, commandTimeout: 300, cancellationToken: ct));
            var acts = (await _db.QueryAsync<BillableActivityRow>(new CommandDefinition(
                @"SELECT Id, OwnerId, WarehouseId, ActivityType, ActivityDate, Quantity, Unit, PieceCount, LineCount, ParcelCount, WeightKg,
                         VolumetricWeightKg, LongestSideCm, CodAmount, Province, PassThroughCost, SourceType, SourceNumber, IsManual, Note
                  FROM billing.BillableActivities WHERE BillingRunId = @runId ORDER BY ActivityDate, Id",
                new { runId }, tx, cancellationToken: ct))).ToList();
            var cards = await LoadSetsAsync(CardSelect + @" WHERE c.OwnerId = @ownerId AND c.Status = 'Active'
                    AND c.EffectiveFrom <= @to AND (c.EffectiveTo IS NULL OR c.EffectiveTo >= @from)",
                new { ownerId, from = r.PeriodFrom, to = r.PeriodTo }, tx, ct);
            var manual = await _db.ExecuteScalarAsync<decimal>(new CommandDefinition(
                "SELECT ISNULL(SUM(Amount), 0) FROM billing.ChargeLines WHERE BillingRunId = @runId AND ChargeType = 'Manual'",
                new { runId }, tx, cancellationToken: ct));

            var lines = price(acts, cards, r.PeriodTo, manual);
            await _db.ExecuteAsync(new CommandDefinition(
                @"INSERT INTO billing.ChargeLines (BillingRunId, OwnerId, BillableActivityId, ChargeType, RateCardLineId, RateCardTierId,
                         SurchargeRuleId, Description, Quantity, UnitPrice, Amount)
                  SELECT @runId, @ownerId, j.a, j.t, j.l, j.ti, j.s, j.d, j.q, j.p, j.m
                  FROM OPENJSON(@json) WITH (a BIGINT, t VARCHAR(15), l UNIQUEIDENTIFIER, ti UNIQUEIDENTIFIER, s UNIQUEIDENTIFIER,
                       d NVARCHAR(300), q DECIMAL(18,4), p DECIMAL(18,2), m DECIMAL(18,2)) j;
                  UPDATE billing.BillingRuns SET Status = 'Calculated', CalculatedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME(),
                         UpdatedBy = @userId, Version = Version + 1
                  WHERE Id = @runId;",
                new
                {
                    runId, ownerId, userId,
                    json = JsonSerializer.Serialize(lines.Select(x => new
                    {
                        a = x.BillableActivityId, t = x.ChargeType, l = x.RateCardLineId, ti = x.RateCardTierId, s = x.SurchargeRuleId,
                        d = x.Description.Length > 300 ? x.Description[..300] : x.Description, q = x.Quantity, p = x.UnitPrice, m = x.Amount,
                    })),
                }, tx, commandTimeout: 300, cancellationToken: ct));
            return new BillingCalcOutcome(acts.Count, lines.Count, lines.Sum(x => x.Amount) + manual);
        }, ct);

    public Task<bool> ConfirmRunAsync(Guid ownerId, Guid runId, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE billing.BillingRuns SET Status = 'Confirmed', ConfirmedAt = SYSUTCDATETIME(), ConfirmedBy = @userId,
                     UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @runId AND OwnerId = @ownerId AND Status = 'Calculated'",
            new { ownerId, runId, userId }, tx, cancellationToken: ct)) == 1, ct);

    // Void a run that has no live invoice: its activities become unbilled again.
    public Task<bool> VoidRunAsync(Guid ownerId, Guid runId, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            @"UPDATE billing.BillingRuns SET Status = 'Voided', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @runId AND OwnerId = @ownerId AND Status IN ('Draft', 'Calculated', 'Confirmed')
                AND NOT EXISTS (SELECT 1 FROM billing.Invoices i WHERE i.BillingRunId = @runId AND i.Status <> 'Void');
              IF @@ROWCOUNT = 0 BEGIN SELECT 0; RETURN; END
              DELETE FROM billing.ChargeLines WHERE BillingRunId = @runId;
              UPDATE billing.BillableActivities SET BillingRunId = NULL WHERE BillingRunId = @runId;
              SELECT 1;", new { ownerId, runId, userId }, tx, cancellationToken: ct)) == 1, ct);

    public Task<bool> AddManualChargeAsync(Guid ownerId, Guid runId, string description, decimal quantity, decimal unitPrice,
        Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteAsync(new CommandDefinition(
            @"INSERT INTO billing.ChargeLines (BillingRunId, OwnerId, ChargeType, Description, Quantity, UnitPrice, Amount)
              SELECT r.Id, r.OwnerId, 'Manual', @description, @quantity, @unitPrice, ROUND(@quantity * @unitPrice, 2)
              FROM billing.BillingRuns r WHERE r.Id = @runId AND r.OwnerId = @ownerId AND r.Status IN ('Draft', 'Calculated')",
            new { ownerId, runId, description, quantity, unitPrice }, tx, cancellationToken: ct)) == 1, ct);

    public Task<bool> DeleteManualChargeAsync(Guid ownerId, Guid runId, long chargeId, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteAsync(new CommandDefinition(
            @"DELETE x FROM billing.ChargeLines x JOIN billing.BillingRuns r ON r.Id = x.BillingRunId
              WHERE x.Id = @chargeId AND x.ChargeType = 'Manual' AND r.Id = @runId AND r.OwnerId = @ownerId
                AND r.Status IN ('Draft', 'Calculated')",
            new { ownerId, runId, chargeId }, tx, cancellationToken: ct)) == 1, ct);

    // Draft invoice from a confirmed run; the run becomes Invoiced. Null when the run is not confirmed or already invoiced.
    public Task<Guid?> CreateInvoiceAsync(Guid ownerId, Guid runId, InvoiceInput input, Guid? userId, InvoiceGrouper group,
        CancellationToken ct = default) =>
        InTxAsync(async tx =>
        {
            var ok = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                @"SELECT COUNT(*) FROM billing.BillingRuns r WITH (UPDLOCK, HOLDLOCK)
                  WHERE r.Id = @runId AND r.OwnerId = @ownerId AND r.Status = 'Confirmed'
                    AND NOT EXISTS (SELECT 1 FROM billing.Invoices i WHERE i.BillingRunId = r.Id AND i.Status <> 'Void')",
                new { ownerId, runId }, tx, cancellationToken: ct));
            if (ok == 0) return (Guid?)null;
            var charges = (await _db.QueryAsync<ChargeLineRow>(new CommandDefinition(
                @"SELECT x.Id, x.BillableActivityId, x.ChargeType, COALESCE(a.ActivityType, l.ActivityType) AS ActivityType,
                         a.ActivityDate, a.SourceNumber, x.Description, x.Quantity, x.UnitPrice, x.Amount, s.Name AS SurchargeName
                  FROM billing.ChargeLines x
                  LEFT JOIN billing.BillableActivities a ON a.Id = x.BillableActivityId
                  LEFT JOIN billing.RateCardLines l ON l.Id = x.RateCardLineId
                  LEFT JOIN billing.SurchargeRules s ON s.Id = x.SurchargeRuleId
                  WHERE x.BillingRunId = @runId", new { runId }, tx, cancellationToken: ct))).ToList();
            var lines = group(charges);
            var sub = lines.Sum(l => l.Amount);
            var vat = Math.Round(sub * input.VatRate / 100m, 2, MidpointRounding.AwayFromZero);
            var wht = Math.Round(sub * input.WhtRate / 100m, 2, MidpointRounding.AwayFromZero);
            var id = Guid.NewGuid();
            await _db.ExecuteAsync(new CommandDefinition(
                @"DECLARE @prefix VARCHAR(20) = 'INV-' + FORMAT(@InvoiceDate, 'yyyyMM') + '-';
                  DECLARE @seq INT = 1 + (SELECT COUNT(*) FROM billing.Invoices WITH (UPDLOCK, HOLDLOCK) WHERE InvoiceNumber LIKE @prefix + '%');
                  INSERT INTO billing.Invoices (Id, InvoiceNumber, OwnerId, BillingRunId, InvoiceDate, DueDate, SubTotal, VatRate, VatAmount,
                         WhtRate, WhtAmount, GrandTotal, NetPayable, Status, CreatedBy)
                  VALUES (@id, @prefix + FORMAT(@seq, '0000'), @ownerId, @runId, @InvoiceDate, @DueDate, @sub, @VatRate, @vat,
                          @WhtRate, @wht, @sub + @vat, @sub + @vat - @wht, 'Draft', @userId);

                  DECLARE @lines TABLE (Id UNIQUEIDENTIFIER, n INT);
                  INSERT INTO billing.InvoiceLines (Id, InvoiceId, LineNumber, ActivityType, Description, Quantity, UnitPrice, Amount)
                  OUTPUT inserted.Id, inserted.LineNumber INTO @lines
                  SELECT NEWID(), @id, j.n, j.t, j.d, j.q, j.p, j.m
                  FROM OPENJSON(@json) WITH (n INT, t VARCHAR(40), d NVARCHAR(300), q DECIMAL(18,4), p DECIMAL(18,2), m DECIMAL(18,2)) j;

                  UPDATE x SET InvoiceLineId = l.Id
                  FROM billing.ChargeLines x
                  JOIN OPENJSON(@map) WITH (n INT, c BIGINT) m ON m.c = x.Id
                  JOIN @lines l ON l.n = m.n
                  WHERE x.BillingRunId = @runId;

                  UPDATE billing.BillingRuns SET Status = 'Invoiced', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                  WHERE Id = @runId;",
                new
                {
                    id, ownerId, runId, userId, InvoiceDate = input.InvoiceDate.Date, DueDate = input.DueDate?.Date,
                    input.VatRate, input.WhtRate, sub, vat, wht,
                    json = JsonSerializer.Serialize(lines.Select((l, i) => new
                    {
                        n = i + 1, t = l.ActivityType, d = l.Description.Length > 300 ? l.Description[..300] : l.Description,
                        q = l.Quantity, p = l.UnitPrice, m = l.Amount,
                    })),
                    map = JsonSerializer.Serialize(lines.SelectMany((l, i) => l.ChargeLineIds.Select(c => new { n = i + 1, c }))),
                }, tx, cancellationToken: ct));
            return id;
        }, ct);

    public Task<bool> SetInvoiceStatusAsync(Guid ownerId, Guid invoiceId, string from, string to, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteAsync(new CommandDefinition(
            // Issuing freezes our company identity (billing.IssuerProfile) onto the invoice.
            @"UPDATE billing.Invoices SET Status = @to, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1,
                     IssuerJson = CASE WHEN @to = 'Issued' THEN (SELECT LegalName, TaxId, BranchCode, Address, Phone, Email, BankDetails
                                                                 FROM billing.IssuerProfile FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)
                                       ELSE IssuerJson END
              WHERE Id = @invoiceId AND OwnerId = @ownerId AND Status = @from",
            new { ownerId, invoiceId, from, to, userId }, tx, cancellationToken: ct)) == 1, ct);

    // Only a Draft invoice can be voided (an issued one needs a credit note); the run goes back to Confirmed.
    public Task<bool> VoidInvoiceAsync(Guid ownerId, Guid invoiceId, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            @"DECLARE @run UNIQUEIDENTIFIER;
              UPDATE billing.Invoices SET Status = 'Void', @run = BillingRunId, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId,
                     Version = Version + 1
              WHERE Id = @invoiceId AND OwnerId = @ownerId AND Status = 'Draft';
              IF @@ROWCOUNT = 0 BEGIN SELECT 0; RETURN; END
              UPDATE x SET InvoiceLineId = NULL FROM billing.ChargeLines x
              JOIN billing.InvoiceLines l ON l.Id = x.InvoiceLineId WHERE l.InvoiceId = @invoiceId;
              UPDATE billing.BillingRuns SET Status = 'Confirmed', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @run AND Status = 'Invoiced';
              SELECT 1;", new { ownerId, invoiceId, userId }, tx, cancellationToken: ct)) == 1, ct);

    public async Task<InvoiceDetail?> GetInvoiceAsync(Guid ownerId, Guid invoiceId, CancellationToken ct = default)
    {
        using var grid = await _db.QueryMultipleAsync(new CommandDefinition(
            @"SELECT i.Id, i.InvoiceNumber, i.OwnerId, i.BillingRunId, i.InvoiceDate, i.DueDate, i.SubTotal, i.VatRate, i.VatAmount, i.WhtRate,
                     i.WhtAmount, i.GrandTotal, i.NetPayable, i.Status, r.RunNumber, r.PeriodFrom, r.PeriodTo,
                     o.Code AS OwnerCode, o.Name AS OwnerName, o.LegalName AS OwnerLegalName, o.TaxId AS OwnerTaxId, o.Address AS OwnerAddress,
                     i.IssuerJson
              FROM billing.Invoices i
              JOIN billing.BillingRuns r ON r.Id = i.BillingRunId
              JOIN master.Owners o ON o.Id = i.OwnerId
              WHERE i.Id = @invoiceId AND i.OwnerId = @ownerId;
              SELECT l.LineNumber, l.ActivityType, l.Description, l.Quantity, l.UnitPrice, l.Amount
              FROM billing.InvoiceLines l JOIN billing.Invoices i ON i.Id = l.InvoiceId
              WHERE l.InvoiceId = @invoiceId AND i.OwnerId = @ownerId ORDER BY l.LineNumber;",
            new { ownerId, invoiceId }, cancellationToken: ct));
        var inv = await grid.ReadSingleOrDefaultAsync<InvoiceRow>();
        return inv is null ? null : new InvoiceDetail(inv, (await grid.ReadAsync<InvoiceLineRow>()).ToList());
    }
}

internal sealed record RunPeriod(DateTime PeriodFrom, DateTime PeriodTo);

public sealed record BillingCalcOutcome(int Activities, int ChargeLines, decimal Total);

// activities, rate cards in force, period end, manual total → priced lines
public delegate IReadOnlyList<ChargeLineDraft> BillingPricer(
    IReadOnlyList<BillableActivityRow> activities, IReadOnlyList<RateCardSet> cards, DateTime periodTo, decimal manualTotal);

public delegate IReadOnlyList<InvoiceLineDraft> InvoiceGrouper(IReadOnlyList<ChargeLineRow> charges);
