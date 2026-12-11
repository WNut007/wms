using System.Data;
using Dapper;

namespace WMS.DAL.Repositories.Billing;

// Rate cards: header, one line per activity type (with tiers), surcharge rules.
internal sealed partial class BillingRepository
{
    private const string CardSelect =
        @"SELECT c.Id, c.OwnerId, c.Code, c.Name, c.EffectiveFrom, c.EffectiveTo, c.Currency, c.MinimumMonthlyCharge, c.Status, c.Version,
                 (SELECT COUNT(*) FROM billing.RateCardLines l WHERE l.RateCardId = c.Id) AS LineCount
          FROM billing.RateCards c";

    public async Task<IReadOnlyList<RateCardRow>> GetRateCardsAsync(Guid ownerId, CancellationToken ct = default) =>
        (await _db.QueryAsync<RateCardRow>(new CommandDefinition(
            CardSelect + " WHERE c.OwnerId = @ownerId ORDER BY c.EffectiveFrom DESC, c.Code", new { ownerId }, cancellationToken: ct))).ToList();

    public async Task<RateCardSet?> GetRateCardAsync(Guid ownerId, Guid id, CancellationToken ct = default) =>
        (await LoadSetsAsync(CardSelect + " WHERE c.OwnerId = @ownerId AND c.Id = @id", new { ownerId, id }, null, ct)).FirstOrDefault();

    // Active cards of the owner that overlap the period (pricing picks the one in force on each date).
    public Task<IReadOnlyList<RateCardSet>> GetCardsForPricingAsync(Guid ownerId, DateTime from, DateTime to, CancellationToken ct = default) =>
        LoadSetsAsync(CardSelect + @" WHERE c.OwnerId = @ownerId AND c.Status = 'Active'
                                        AND c.EffectiveFrom <= @to AND (c.EffectiveTo IS NULL OR c.EffectiveTo >= @from)",
            new { ownerId, from = from.Date, to = to.Date }, null, ct);

    private async Task<IReadOnlyList<RateCardSet>> LoadSetsAsync(string cardSql, object args, IDbTransaction? tx, CancellationToken ct)
    {
        var cards = (await _db.QueryAsync<RateCardRow>(new CommandDefinition(cardSql, args, tx, cancellationToken: ct))).ToList();
        if (cards.Count == 0) return Array.Empty<RateCardSet>();
        var ids = cards.Select(c => c.Id).ToArray();
        using var grid = await _db.QueryMultipleAsync(new CommandDefinition(
            @"SELECT Id, RateCardId, ActivityType, Basis, UnitPrice, TierMeasure, StorageUnit, MarkupPct, Description, IsActive
              FROM billing.RateCardLines WHERE RateCardId IN @ids ORDER BY ActivityType;
              SELECT t.Id, t.RateCardLineId, t.RangeFrom, t.RangeTo, t.Price
              FROM billing.RateCardTiers t JOIN billing.RateCardLines l ON l.Id = t.RateCardLineId
              WHERE l.RateCardId IN @ids ORDER BY t.RangeFrom;
              SELECT Id, RateCardId, Code, Name, AppliesToActivityType, Measure, WeightBasis, Scope, RangeFrom, RangeTo, MatchText,
                     AmountType, Amount, IsActive
              FROM billing.SurchargeRules WHERE RateCardId IN @ids ORDER BY Code;",
            new { ids }, tx, cancellationToken: ct));
        var lines = (await grid.ReadAsync<RateCardLineRow>()).ToList();
        var tiers = (await grid.ReadAsync<RateCardTierRow>()).ToList();
        var rules = (await grid.ReadAsync<SurchargeRuleRow>()).ToList();
        return cards.Select(c =>
        {
            var l = lines.Where(x => x.RateCardId == c.Id).ToList();
            var lineIds = l.Select(x => x.Id).ToHashSet();
            return new RateCardSet(c, l, tiers.Where(t => lineIds.Contains(t.RateCardLineId)).ToList(),
                rules.Where(r => r.RateCardId == c.Id).ToList());
        }).ToList();
    }

    // Create (Id null) or update the header. Returns the id, or null when the code is taken / the row moved.
    public Task<Guid?> SaveRateCardAsync(Guid ownerId, RateCardHeaderInput h, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
            @"IF EXISTS (SELECT 1 FROM billing.RateCards WHERE OwnerId = @ownerId AND Code = @Code AND (@Id IS NULL OR Id <> @Id))
                  BEGIN SELECT CAST(NULL AS UNIQUEIDENTIFIER); RETURN; END
              IF @Id IS NULL
              BEGIN
                  DECLARE @new UNIQUEIDENTIFIER = NEWID();
                  INSERT INTO billing.RateCards (Id, OwnerId, Code, Name, EffectiveFrom, EffectiveTo, MinimumMonthlyCharge, Status, CreatedBy)
                  VALUES (@new, @ownerId, @Code, @Name, @EffectiveFrom, @EffectiveTo, @MinimumMonthlyCharge, 'Draft', @userId);
                  SELECT @new; RETURN;
              END
              UPDATE billing.RateCards SET Code = @Code, Name = @Name, EffectiveFrom = @EffectiveFrom, EffectiveTo = @EffectiveTo,
                     MinimumMonthlyCharge = @MinimumMonthlyCharge, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @Id AND OwnerId = @ownerId AND Version = @Version AND Status <> 'Expired';
              SELECT CASE WHEN @@ROWCOUNT = 1 THEN @Id END;",
            new { ownerId, h.Id, h.Code, h.Name, EffectiveFrom = h.EffectiveFrom.Date, EffectiveTo = h.EffectiveTo?.Date,
                  h.MinimumMonthlyCharge, h.Version, userId }, tx, cancellationToken: ct)), ct);

    // Draft → Active, Active → Expired (or back to Draft when it was never used to price a run).
    public Task<bool> SetRateCardStatusAsync(Guid ownerId, Guid id, string from, string to, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE billing.RateCards SET Status = @to, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @id AND OwnerId = @ownerId AND Status = @from",
            new { ownerId, id, from, to, userId }, tx, cancellationToken: ct)) == 1, ct);

    // Only a Draft card that has never priced anything can be deleted.
    public Task<bool> DeleteRateCardAsync(Guid ownerId, Guid id, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteAsync(new CommandDefinition(
            @"DELETE c FROM billing.RateCards c
              WHERE c.Id = @id AND c.OwnerId = @ownerId AND c.Status = 'Draft'
                AND NOT EXISTS (SELECT 1 FROM billing.ChargeLines x JOIN billing.RateCardLines l ON l.Id = x.RateCardLineId WHERE l.RateCardId = c.Id)
                AND NOT EXISTS (SELECT 1 FROM billing.ChargeLines x JOIN billing.SurchargeRules s ON s.Id = x.SurchargeRuleId WHERE s.RateCardId = c.Id)",
            new { ownerId, id }, tx, cancellationToken: ct)) == 1, ct);

    // One line per activity type: updates the line in place (charge lines keep pointing at it) and replaces its tiers.
    public Task<bool> SaveRateLineAsync(Guid ownerId, Guid cardId, RateCardLineInput l, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx =>
        {
            var lineId = await _db.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
                @"IF NOT EXISTS (SELECT 1 FROM billing.RateCards WHERE Id = @cardId AND OwnerId = @ownerId AND Status <> 'Expired')
                      BEGIN SELECT CAST(NULL AS UNIQUEIDENTIFIER); RETURN; END
                  DECLARE @id UNIQUEIDENTIFIER = (SELECT Id FROM billing.RateCardLines WITH (UPDLOCK, HOLDLOCK)
                                                  WHERE RateCardId = @cardId AND ActivityType = @ActivityType);
                  IF @id IS NULL
                  BEGIN
                      SET @id = NEWID();
                      INSERT INTO billing.RateCardLines (Id, RateCardId, ActivityType, Basis, UnitPrice, TierMeasure, StorageUnit, MarkupPct,
                             Description, CreatedBy)
                      VALUES (@id, @cardId, @ActivityType, @Basis, @UnitPrice, @TierMeasure, @StorageUnit, @MarkupPct, @Description, @userId);
                  END
                  ELSE
                      UPDATE billing.RateCardLines SET Basis = @Basis, UnitPrice = @UnitPrice, TierMeasure = @TierMeasure,
                             StorageUnit = @StorageUnit, MarkupPct = @MarkupPct, Description = @Description, IsActive = 1,
                             UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                      WHERE Id = @id;
                  UPDATE billing.RateCards SET UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1 WHERE Id = @cardId;
                  SELECT @id;",
                new { ownerId, cardId, l.ActivityType, l.Basis, l.UnitPrice, l.TierMeasure, l.StorageUnit, l.MarkupPct, l.Description, userId },
                tx, cancellationToken: ct));
            if (lineId is null) return false;
            await _db.ExecuteAsync(new CommandDefinition(
                // Charge lines keep their own price and description; only the link to the old tier goes.
                @"UPDATE x SET RateCardTierId = NULL FROM billing.ChargeLines x
                  JOIN billing.RateCardTiers t ON t.Id = x.RateCardTierId WHERE t.RateCardLineId = @lineId;
                  DELETE FROM billing.RateCardTiers WHERE RateCardLineId = @lineId;",
                new { lineId }, tx, cancellationToken: ct));
            foreach (var t in l.Tiers)
                await _db.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO billing.RateCardTiers (RateCardLineId, RangeFrom, RangeTo, Price) VALUES (@lineId, @RangeFrom, @RangeTo, @Price)",
                    new { lineId, t.RangeFrom, t.RangeTo, t.Price }, tx, cancellationToken: ct));
            return true;
        }, ct);

    // Remove a line: deleted when it never priced a run, otherwise switched off.
    public Task<bool> DeleteRateLineAsync(Guid ownerId, Guid cardId, Guid lineId, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            @"IF NOT EXISTS (SELECT 1 FROM billing.RateCardLines l JOIN billing.RateCards c ON c.Id = l.RateCardId
                             WHERE l.Id = @lineId AND c.Id = @cardId AND c.OwnerId = @ownerId AND c.Status <> 'Expired')
                  BEGIN SELECT 0; RETURN; END
              IF EXISTS (SELECT 1 FROM billing.ChargeLines WHERE RateCardLineId = @lineId)
                  UPDATE billing.RateCardLines SET IsActive = 0, UpdatedAt = SYSUTCDATETIME(), Version = Version + 1 WHERE Id = @lineId;
              ELSE
                  DELETE FROM billing.RateCardLines WHERE Id = @lineId;
              SELECT 1;", new { ownerId, cardId, lineId }, tx, cancellationToken: ct)) == 1, ct);

    // Add a surcharge rule, or replace the one with the same code.
    public Task<bool> SaveSurchargeAsync(Guid ownerId, Guid cardId, SurchargeInput s, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            @"IF NOT EXISTS (SELECT 1 FROM billing.RateCards WHERE Id = @cardId AND OwnerId = @ownerId AND Status <> 'Expired')
                  BEGIN SELECT 0; RETURN; END
              UPDATE billing.SurchargeRules SET Name = @Name, AppliesToActivityType = @AppliesToActivityType, Measure = @Measure,
                     WeightBasis = @WeightBasis, Scope = @Scope, RangeFrom = @RangeFrom, RangeTo = @RangeTo, MatchText = @MatchText,
                     AmountType = @AmountType, Amount = @Amount, IsActive = 1, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId,
                     Version = Version + 1
              WHERE RateCardId = @cardId AND Code = @Code;
              IF @@ROWCOUNT = 0
                  INSERT INTO billing.SurchargeRules (RateCardId, Code, Name, AppliesToActivityType, Measure, WeightBasis, Scope,
                         RangeFrom, RangeTo, MatchText, AmountType, Amount, CreatedBy)
                  VALUES (@cardId, @Code, @Name, @AppliesToActivityType, @Measure, @WeightBasis, @Scope, @RangeFrom, @RangeTo,
                          @MatchText, @AmountType, @Amount, @userId);
              SELECT 1;",
            new { ownerId, cardId, s.Code, s.Name, s.AppliesToActivityType, s.Measure, s.WeightBasis, s.Scope, s.RangeFrom, s.RangeTo,
                  s.MatchText, s.AmountType, s.Amount, userId }, tx, cancellationToken: ct)) == 1, ct);

    public Task<bool> DeleteSurchargeAsync(Guid ownerId, Guid cardId, Guid ruleId, CancellationToken ct = default) =>
        InTxAsync(async tx => await _db.ExecuteScalarAsync<int>(new CommandDefinition(
            @"IF NOT EXISTS (SELECT 1 FROM billing.SurchargeRules s JOIN billing.RateCards c ON c.Id = s.RateCardId
                             WHERE s.Id = @ruleId AND c.Id = @cardId AND c.OwnerId = @ownerId AND c.Status <> 'Expired')
                  BEGIN SELECT 0; RETURN; END
              IF EXISTS (SELECT 1 FROM billing.ChargeLines WHERE SurchargeRuleId = @ruleId)
                  UPDATE billing.SurchargeRules SET IsActive = 0, UpdatedAt = SYSUTCDATETIME(), Version = Version + 1 WHERE Id = @ruleId;
              ELSE
                  DELETE FROM billing.SurchargeRules WHERE Id = @ruleId;
              SELECT 1;", new { ownerId, cardId, ruleId }, tx, cancellationToken: ct)) == 1, ct);
}
