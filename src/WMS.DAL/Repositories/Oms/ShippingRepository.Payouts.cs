using Dapper;

namespace WMS.DAL.Repositories.Oms;

// Owner COD payouts: COD that a carrier paid to the 3PL (account CodRemitTo = Operator, collection
// Remitted) passed on to the Owner. A payout claims its collections (OwnerCodPayoutId) in the same
// transaction that creates it, so a parcel can be on one live payout only; void releases them.
// Draft → Approved → Paid; Draft / Approved → Void.
internal sealed partial class ShippingRepository
{
    private const string PayoutEligible = @"
        c.OwnerId = @ownerId AND c.RemitTo = 'Operator' AND c.Status = 'Remitted' AND c.OwnerCodPayoutId IS NULL
        AND r.RemittedAt < DATEADD(DAY, 1, CAST(@upTo AS DATE))";

    public Task<CodPayoutCandidate> GetPayoutCandidateAsync(Guid ownerId, DateTime upTo, CancellationToken ct = default) =>
        _db.QuerySingleAsync<CodPayoutCandidate>(new CommandDefinition(
            $@"SELECT COUNT(*) AS Items, ISNULL(SUM(COALESCE(c.AmountCollected, c.AmountDue)), 0) AS Amount,
                      MIN(r.RemittedAt) AS FirstRemittedAt, MAX(r.RemittedAt) AS LastRemittedAt,
                      (SELECT COUNT(*) FROM shipping.CodCollections d
                       WHERE d.OwnerId = @ownerId AND d.RemitTo = 'Operator' AND d.Status = 'Disputed') AS Disputed
               FROM shipping.CodCollections c
               JOIN shipping.CarrierRemittances r ON r.Id = c.CarrierRemittanceId
               WHERE {PayoutEligible}",
            new { ownerId, upTo }, cancellationToken: ct));

    // Null when nothing is eligible or the deductions exceed the COD.
    public async Task<(Guid Id, string Number)?> CreatePayoutAsync(Guid ownerId, NewCodPayout p, Guid? userId, CancellationToken ct = default)
    {
        try
        {
            return await InTxAsync<(Guid Id, string Number)?>(async tx =>
        {
            var id = Guid.NewGuid();
            var prefix = $"CODP-{DateTime.UtcNow.AddHours(7):yyyyMM}-";
            var row = await _db.QuerySingleOrDefaultAsync<(int Items, decimal Gross, DateTime? First, string? Number)>(new CommandDefinition(
                $@"DECLARE @claimed TABLE (Amount DECIMAL(18,2), RemittedAt DATETIME2);
                   DECLARE @seq INT = (SELECT ISNULL(MAX(CAST(RIGHT(PayoutNumber, 4) AS INT)), 0) + 1
                                       FROM shipping.OwnerCodPayouts WITH (UPDLOCK, HOLDLOCK) WHERE PayoutNumber LIKE @prefix + '%');
                   DECLARE @number VARCHAR(50) = @prefix + RIGHT('0000' + CAST(@seq AS VARCHAR(10)), 4);

                   INSERT INTO shipping.OwnerCodPayouts (Id, PayoutNumber, OwnerId, PeriodFrom, PeriodTo, GrossCod, Deductions,
                                                         NetAmount, Status, ItemCount, DeductionNote, Notes, CreatedBy)
                   VALUES (@id, @number, @ownerId, CAST(@upTo AS DATE), CAST(@upTo AS DATE), 0, 0, 0, 'Draft', 0, @DeductionNote, @Notes, @userId);

                   UPDATE c SET OwnerCodPayoutId = @id, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = c.Version + 1
                   OUTPUT COALESCE(inserted.AmountCollected, inserted.AmountDue), r.RemittedAt INTO @claimed
                   FROM shipping.CodCollections c WITH (UPDLOCK)
                   JOIN shipping.CarrierRemittances r ON r.Id = c.CarrierRemittanceId
                   WHERE {PayoutEligible};

                   SELECT COUNT(*) AS Items, ISNULL(SUM(Amount), 0) AS Gross, MIN(RemittedAt) AS First, @number AS Number FROM @claimed;",
                new { id, ownerId, upTo = p.UpTo, prefix, p.DeductionNote, p.Notes, userId }, tx, cancellationToken: ct));
            if (row.Items == 0 || p.Deductions > row.Gross) throw new PayoutRefused();
            await _db.ExecuteAsync(new CommandDefinition(
                @"UPDATE shipping.OwnerCodPayouts
                  SET ItemCount = @Items, GrossCod = @Gross, Deductions = @Deductions, NetAmount = @Gross - @Deductions,
                      PeriodFrom = CAST(@First AS DATE)
                  WHERE Id = @id",
                new { id, row.Items, row.Gross, p.Deductions, row.First }, tx, cancellationToken: ct));
            return (id, row.Number!);
            }, ct);
        }
        catch (PayoutRefused)
        {
            return null;   // rolled back: nothing claimed
        }
    }

    private sealed class PayoutRefused : Exception;

    private const string PayoutSelect = @"
        SELECT p.Id, p.PayoutNumber, p.OwnerId, p.PeriodFrom, p.PeriodTo, p.ItemCount, p.GrossCod, p.Deductions, p.DeductionNote,
               p.NetAmount, p.Status, p.Notes, p.ApprovedAt, p.PaidAt, p.PaymentRef, p.VoidedAt, p.VoidReason, p.CreatedAt,
               COALESCE(u.FullName, u.Email) AS CreatedByName
        FROM shipping.OwnerCodPayouts p
        LEFT JOIN security.Users u ON u.Id = p.CreatedBy";

    public async Task<IReadOnlyList<CodPayoutRow>> GetPayoutsAsync(Guid ownerId, int top, CancellationToken ct = default) =>
        (await _db.QueryAsync<CodPayoutRow>(new CommandDefinition(
            PayoutSelect.Replace("SELECT p.Id", "SELECT TOP (@top) p.Id") + " WHERE p.OwnerId = @ownerId ORDER BY p.CreatedAt DESC",
            new { ownerId, top }, cancellationToken: ct))).AsList();

    public Task<CodPayoutRow?> GetPayoutAsync(Guid ownerId, Guid payoutId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<CodPayoutRow>(new CommandDefinition(
            PayoutSelect + " WHERE p.Id = @payoutId AND p.OwnerId = @ownerId", new { ownerId, payoutId }, cancellationToken: ct));

    // Server-side paged; pageSize 0 = all (print / export).
    public async Task<IReadOnlyList<CodPayoutLine>> GetPayoutLinesAsync(Guid ownerId, Guid payoutId, int page, int pageSize,
        CancellationToken ct = default) =>
        (await _db.QueryAsync<CodPayoutLine>(new CommandDefinition(
            @"SELECT c.Id, co.ExternalOrderNumber AS OrderNumber, co.RecipientName, p.TrackingNumber, p.CarrierNameText AS CarrierName,
                     r.RemittanceRef, r.RemittedAt, COALESCE(c.AmountCollected, c.AmountDue) AS Amount
              FROM shipping.CodCollections c
              JOIN shipping.Parcels p ON p.Id = c.ParcelId
              JOIN oms.FulfillmentOrders fo ON fo.Id = p.FulfillmentOrderId
              JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId AND co.OwnerId = fo.OwnerId
              LEFT JOIN shipping.CarrierRemittances r ON r.Id = c.CarrierRemittanceId
              WHERE c.OwnerCodPayoutId = @payoutId AND c.OwnerId = @ownerId
              ORDER BY r.RemittedAt, co.ExternalOrderNumber, c.Id
              OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY",
            new { ownerId, payoutId, skip = pageSize <= 0 ? 0 : (Math.Max(page, 1) - 1) * pageSize, take = pageSize <= 0 ? int.MaxValue : pageSize },
            cancellationToken: ct))).AsList();

    public async Task<bool> ApprovePayoutAsync(Guid ownerId, Guid payoutId, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE shipping.OwnerCodPayouts
              SET Status = 'Approved', ApprovedAt = SYSUTCDATETIME(), ApprovedBy = @userId,
                  UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @payoutId AND OwnerId = @ownerId AND Status = 'Draft'",
            new { ownerId, payoutId, userId }, cancellationToken: ct)) == 1;

    public async Task<bool> MarkPayoutPaidAsync(Guid ownerId, Guid payoutId, DateTime paidAt, string paymentRef, Guid? userId,
        CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE shipping.OwnerCodPayouts
              SET Status = 'Paid', PaidAt = @paidAt, PaymentRef = @paymentRef, PaidBy = @userId,
                  UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @payoutId AND OwnerId = @ownerId AND Status = 'Approved'",
            new { ownerId, payoutId, paidAt, paymentRef, userId }, cancellationToken: ct)) == 1;

    public Task<bool> VoidPayoutAsync(Guid ownerId, Guid payoutId, string reason, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx =>
        {
            var n = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                @"UPDATE shipping.OwnerCodPayouts
                  SET Status = 'Void', VoidedAt = SYSUTCDATETIME(), VoidedBy = @userId, VoidReason = @reason,
                      UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                  WHERE Id = @payoutId AND OwnerId = @ownerId AND Status IN ('Draft', 'Approved');
                  DECLARE @n INT = @@ROWCOUNT;
                  IF @n = 1
                      UPDATE shipping.CodCollections
                      SET OwnerCodPayoutId = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                      WHERE OwnerCodPayoutId = @payoutId;
                  SELECT @n;",
                new { ownerId, payoutId, reason, userId }, tx, cancellationToken: ct));
            return n > 0;
        }, ct);
}
