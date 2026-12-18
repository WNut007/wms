using System.Data;
using System.Transactions;
using Dapper;

namespace WMS.DAL.Repositories.Oms;

// Item 9: verification rules, receiving accounts, payment slips, check results, verification holds.
// Every owner-facing query filters by OwnerId (directly or through the order).
internal sealed class VerificationRepository : IVerificationRepository
{
    private readonly IDbConnection _db;
    public VerificationRepository(IDbConnection db) => _db = db;

    private const string OrderNo = "COALESCE(o.ExternalOrderNumber, o.ExternalOrderId)";

    // ── rules ───────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<VerificationRuleRow>> GetRulesAsync(Guid ownerId, CancellationToken ct = default) =>
        (await _db.QueryAsync<VerificationRuleRow>(new CommandDefinition(
            @"SELECT r.Id, r.OwnerId, r.ShopId, s.ShopName, r.Name, r.RuleType, r.ParamsJson, r.ConditionText, r.OnFail, r.OnPassAutoRelease,
                     r.MinConfidencePct, r.Priority, r.IsActive, r.Version
              FROM oms.VerificationRules r
              LEFT JOIN oms.Shops s ON s.Id = r.ShopId
              WHERE (r.OwnerId = @ownerId OR r.OwnerId IS NULL)
                AND (r.ShopId IS NULL OR s.OwnerId = @ownerId)
              ORDER BY r.Priority, r.RuleType, r.Name", new { ownerId }, cancellationToken: ct))).AsList();

    public Task<int> InsertDefaultRulesAsync(Guid ownerId, IReadOnlyList<NewVerificationRule> rules, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx =>
        {
            // Only the first time: an Owner who already has any rule keeps exactly what it set up.
            var any = await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM oms.VerificationRules WITH (UPDLOCK, HOLDLOCK) WHERE OwnerId = @ownerId", new { ownerId }, tx, cancellationToken: ct));
            if (any > 0) return 0;
            var n = 0;
            foreach (var r in rules)
                n += await InsertRuleAsync(r, userId, tx, ct);
            return n;
        }, ct);

    public Task AddRuleAsync(NewVerificationRule rule, Guid? userId, CancellationToken ct = default) => InsertRuleAsync(rule, userId, null, ct);

    private Task<int> InsertRuleAsync(NewVerificationRule r, Guid? userId, IDbTransaction? tx, CancellationToken ct) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"INSERT INTO oms.VerificationRules (Id, OwnerId, ShopId, Name, RuleType, ParamsJson, ConditionText, OnFail, OnPassAutoRelease,
                                                 MinConfidencePct, Priority, IsActive, CreatedBy)
              VALUES (@Id, @OwnerId, @ShopId, @Name, @RuleType, @ParamsJson, @ConditionText, @OnFail, @OnPassAutoRelease,
                      @MinConfidencePct, @Priority, 1, @userId)",
            new { r.Id, r.OwnerId, r.ShopId, r.Name, r.RuleType, r.ParamsJson, r.ConditionText, r.OnFail, r.OnPassAutoRelease, r.MinConfidencePct, r.Priority, userId },
            tx, cancellationToken: ct));

    public async Task<bool> UpdateRuleAsync(Guid ownerId, VerificationRuleUpdate r, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.VerificationRules
              SET Name = @Name, ParamsJson = @ParamsJson, ConditionText = @ConditionText, OnFail = @OnFail, OnPassAutoRelease = @OnPassAutoRelease,
                  MinConfidencePct = @MinConfidencePct, IsActive = @IsActive, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @Id AND OwnerId = @ownerId AND Version = @Version",
            new { ownerId, userId, r.Id, r.Name, r.ParamsJson, r.ConditionText, r.OnFail, r.OnPassAutoRelease, r.MinConfidencePct, r.IsActive, r.Version },
            cancellationToken: ct)) == 1;

    // ── accounts ────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<OwnerBankAccountRow>> GetAccountsAsync(Guid ownerId, bool activeOnly, CancellationToken ct = default) =>
        (await _db.QueryAsync<OwnerBankAccountRow>(new CommandDefinition(
            @"SELECT Id, BankCode, AccountName, AccountNumberEncrypted, AccountLast4, IsActive
              FROM oms.OwnerBankAccounts WHERE OwnerId = @ownerId AND (@activeOnly = 0 OR IsActive = 1)
              ORDER BY IsActive DESC, BankCode, AccountName", new { ownerId, activeOnly }, cancellationToken: ct))).AsList();

    public Task AddAccountAsync(Guid ownerId, string bankCode, string accountName, byte[] numberEncrypted, string last4, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"INSERT INTO oms.OwnerBankAccounts (OwnerId, BankCode, AccountName, AccountNumberEncrypted, AccountLast4, CreatedBy)
              VALUES (@ownerId, @bankCode, @accountName, @numberEncrypted, @last4, @userId)",
            new { ownerId, bankCode, accountName, numberEncrypted, last4, userId }, cancellationToken: ct));

    public async Task<bool> SetAccountActiveAsync(Guid ownerId, Guid accountId, bool active, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.OwnerBankAccounts SET IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @accountId AND OwnerId = @ownerId", new { ownerId, accountId, active, userId }, cancellationToken: ct)) == 1;

    // ── slips ───────────────────────────────────────────────────────────

    public Task InsertSlipAsync(NewPaymentSlip s, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"INSERT INTO oms.PaymentSlips (Id, OwnerId, ChannelOrderId, FileId, Source, FileSha256, DuplicateOfSlipId, MatchStatus, CreatedBy)
              SELECT @Id, @OwnerId, o.Id, @FileId, @Source, @FileSha256, @DuplicateOfSlipId, 'Pending', @userId
              FROM oms.ChannelOrders o WHERE o.Id = @ChannelOrderId AND o.OwnerId = @OwnerId",
            new { s.Id, s.OwnerId, s.ChannelOrderId, s.FileId, s.Source, s.FileSha256, s.DuplicateOfSlipId, userId }, cancellationToken: ct));

    private const string SlipSelect = $@"
        SELECT p.Id, p.OwnerId, p.ChannelOrderId, {OrderNo} AS OrderNumber, o.Status AS OrderStatus, o.PaymentStatus, o.TotalAmount AS OrderTotal,
               p.FileId, f.FileName, f.ContentType, p.Source, p.ExtractedAmount, p.ExtractedPaidAt, p.ExtractedRef, p.ExtractedBank,
               p.ReceiverAccountLast4, p.ReceiverAccountMasked, p.ReceiverName, p.SenderNameMasked, p.ConfidencePct, p.DuplicateOfSlipId,
               COALESCE(dup.ExternalOrderNumber, dup.ExternalOrderId) AS DuplicateOrderNumber,
               p.MatchStatus, COALESCE(ru.FullName, ru.Email) AS ReviewedByName, p.ReviewedAt, p.ReviewNote, p.ReadBy, p.ReadAt, p.ReadError,
               p.FileSha256, p.CreatedAt, COALESCE(cu.FullName, cu.Email) AS CreatedByName, p.Version
        FROM oms.PaymentSlips p
        JOIN oms.ChannelOrders o ON o.Id = p.ChannelOrderId AND o.OwnerId = p.OwnerId
        LEFT JOIN documents.Files f ON f.Id = p.FileId
        LEFT JOIN oms.PaymentSlips ds ON ds.Id = p.DuplicateOfSlipId
        LEFT JOIN oms.ChannelOrders dup ON dup.Id = ds.ChannelOrderId
        LEFT JOIN security.Users ru ON ru.Id = p.ReviewedBy
        LEFT JOIN security.Users cu ON cu.Id = p.CreatedBy";

    public Task<PaymentSlipRow?> GetSlipAsync(Guid ownerId, Guid slipId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<PaymentSlipRow?>(new CommandDefinition(
            SlipSelect + " WHERE p.Id = @slipId AND p.OwnerId = @ownerId", new { ownerId, slipId }, cancellationToken: ct));

    public async Task<IReadOnlyList<PaymentSlipRow>> GetSlipsForOrderAsync(Guid ownerId, Guid orderId, CancellationToken ct = default) =>
        (await _db.QueryAsync<PaymentSlipRow>(new CommandDefinition(
            SlipSelect + " WHERE p.ChannelOrderId = @orderId AND p.OwnerId = @ownerId ORDER BY p.CreatedAt DESC",
            new { ownerId, orderId }, cancellationToken: ct))).AsList();

    // View: waiting = a person still has to decide; done = matched/approved/rejected; all.
    public async Task<(IReadOnlyList<PaymentSlipRow> Rows, int Total)> GetSlipPageAsync(Guid ownerId, SlipFilter f, CancellationToken ct = default)
    {
        var where = "p.OwnerId = @ownerId";
        where += f.View switch
        {
            "waiting" => " AND p.MatchStatus IN ('Pending', 'Mismatch', 'Duplicate', 'Unreadable') AND o.PaymentStatus <> 'Verified'",
            "done" => " AND (p.MatchStatus IN ('Matched', 'Approved', 'Rejected') OR o.PaymentStatus = 'Verified')",
            _ => "",
        };
        if (f.Search is not null)
            where += " AND (o.ExternalOrderNumber LIKE @like OR o.ExternalOrderId LIKE @like OR p.ExtractedRef LIKE @like)";
        var args = new { ownerId, like = "%" + f.Search?.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%", skip = (f.Page - 1) * f.PageSize, take = f.PageSize };
        using var grid = await _db.QueryMultipleAsync(new CommandDefinition(
            $@"SELECT COUNT(*) FROM oms.PaymentSlips p JOIN oms.ChannelOrders o ON o.Id = p.ChannelOrderId AND o.OwnerId = p.OwnerId WHERE {where};
               {SlipSelect} WHERE {where} ORDER BY p.CreatedAt DESC, p.Id OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;",
            args, cancellationToken: ct));
        var total = await grid.ReadSingleAsync<int>();
        var rows = (await grid.ReadAsync<PaymentSlipRow>()).AsList();
        return (rows, total);
    }

    public Task<Guid?> FindSlipByHashAsync(Guid ownerId, byte[] sha256, Guid exceptSlipId, CancellationToken ct = default) =>
        _db.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            @"SELECT TOP 1 Id FROM oms.PaymentSlips
              WHERE OwnerId = @ownerId AND FileSha256 = @sha256 AND Id <> @exceptSlipId AND MatchStatus <> 'Rejected'
              ORDER BY CreatedAt", new { ownerId, sha256, exceptSlipId }, cancellationToken: ct));

    public Task<Guid?> FindSlipByRefAsync(Guid ownerId, string reference, Guid exceptSlipId, CancellationToken ct = default) =>
        _db.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            @"SELECT TOP 1 Id FROM oms.PaymentSlips
              WHERE OwnerId = @ownerId AND ExtractedRef = @reference AND Id <> @exceptSlipId AND MatchStatus <> 'Rejected'
              ORDER BY CreatedAt", new { ownerId, reference, exceptSlipId }, cancellationToken: ct));

    public async Task<bool> SaveReadingAsync(Guid ownerId, Guid slipId, SlipReadingInput r, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.PaymentSlips
              SET ExtractedAmount = @Amount, ExtractedPaidAt = @PaidAtUtc, ExtractedRef = @Reference, ExtractedBank = @Bank,
                  ReceiverName = @ReceiverName, ReceiverAccountMasked = @ReceiverAccountMasked, ReceiverAccountLast4 = @last4,
                  SenderNameMasked = @SenderNameMasked, ConfidencePct = @ConfidencePct, ReadBy = @ReadBy, ReadAt = SYSUTCDATETIME(),
                  ReadError = @ReadError, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @slipId AND OwnerId = @ownerId AND MatchStatus NOT IN ('Approved', 'Rejected')",
            new
            {
                ownerId, slipId, userId, r.Amount, r.PaidAtUtc, r.Reference, r.Bank, r.ReceiverName, r.ReceiverAccountMasked,
                last4 = Last4(r.ReceiverAccountMasked), r.SenderNameMasked, r.ConfidencePct, r.ReadBy, r.ReadError,
            }, cancellationToken: ct)) == 1;

    private static string? Last4(string? masked)
    {
        if (masked is null) return null;
        var tail = new string(masked.Where(c => char.IsDigit(c) || c is 'x' or 'X' or '*').ToArray());
        return tail.Length == 0 ? null : tail[^Math.Min(4, tail.Length)..];
    }

    public async Task<bool> SetSlipStatusAsync(Guid ownerId, Guid slipId, string matchStatus, Guid? duplicateOf, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.PaymentSlips SET MatchStatus = @matchStatus, DuplicateOfSlipId = @duplicateOf, UpdatedAt = SYSUTCDATETIME(), Version = Version + 1
              WHERE Id = @slipId AND OwnerId = @ownerId AND MatchStatus NOT IN ('Approved', 'Rejected')",
            new { ownerId, slipId, matchStatus, duplicateOf }, cancellationToken: ct)) == 1;

    public async Task<bool> ReviewSlipAsync(Guid ownerId, Guid slipId, string decision, string? note, int expectedVersion, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.PaymentSlips
              SET MatchStatus = @decision, ReviewedBy = @userId, ReviewedAt = SYSUTCDATETIME(), ReviewNote = @note,
                  UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @slipId AND OwnerId = @ownerId AND Version = @expectedVersion AND MatchStatus NOT IN ('Approved', 'Rejected')",
            new { ownerId, slipId, decision, note, expectedVersion, userId }, cancellationToken: ct)) == 1;

    public async Task<IReadOnlyList<OwnerSlipRef>> GetUnreadSlipsAsync(int limit, CancellationToken ct = default) =>
        (await _db.QueryAsync<OwnerSlipRef>(new CommandDefinition(
            @"SELECT TOP (@limit) OwnerId, Id AS SlipId FROM oms.PaymentSlips
              WHERE MatchStatus = 'Pending' AND ReadAt IS NULL AND CreatedAt > DATEADD(DAY, -7, SYSUTCDATETIME())
              ORDER BY CreatedAt", new { limit }, cancellationToken: ct))).AsList();

    // ── orders ──────────────────────────────────────────────────────────

    public Task<OrderVerifyFactsRow?> GetOrderFactsAsync(Guid ownerId, Guid orderId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<OrderVerifyFactsRow?>(new CommandDefinition(
            $@"SELECT o.Id, o.OwnerId, o.ShopId, {OrderNo} AS OrderNumber, o.Status, o.Version, o.TotalAmount, o.OrderedAt,
                      o.RecipientName, o.RecipientPhone, o.AddressLine, o.PostalCode, COALESCE(d.NameTh, o.District) AS District,
                      COALESCE(pv.NameTh, o.Province) AS Province, o.DeliveryMethod, o.PaymentMethod, o.PaymentStatus, o.VerificationStatus,
                      o.VerificationCheckedAt, o.BuyerNote
               FROM oms.ChannelOrders o
               LEFT JOIN master.GeoDistricts d ON d.Id = o.DistrictId
               LEFT JOIN master.GeoProvinces pv ON pv.Id = o.ProvinceId
               WHERE o.Id = @orderId AND o.OwnerId = @ownerId", new { ownerId, orderId }, cancellationToken: ct));

    public async Task<IReadOnlyList<VerifyLineRow>> GetLinesAsync(Guid ownerId, Guid orderId, CancellationToken ct = default) =>
        (await _db.QueryAsync<VerifyLineRow>(new CommandDefinition(
            @"SELECT l.SellerSku, l.ItemName, l.Quantity - l.CancelledQty AS Quantity, l.UnitPrice FROM oms.ChannelOrderLines l
              JOIN oms.ChannelOrders o ON o.Id = l.ChannelOrderId AND o.OwnerId = @ownerId
              WHERE l.ChannelOrderId = @orderId AND l.Status = 'Active' AND l.Quantity - l.CancelledQty > 0 AND l.LineKind <> 'Component'
              ORDER BY l.LineNumber", new { ownerId, orderId }, cancellationToken: ct))).AsList();

    // Parcels that came back to sender (RTS) on the Owner's other orders to the same phone.
    public Task<int> CountPriorRefusalsAsync(Guid ownerId, Guid orderId, string? phone, int lookbackDays, CancellationToken ct = default) =>
        string.IsNullOrWhiteSpace(phone)
            ? Task.FromResult(0)
            : _db.ExecuteScalarAsync<int>(new CommandDefinition(
                @"SELECT COUNT(DISTINCT rr.ChannelOrderId)
                  FROM returns.ReturnRequests rr
                  JOIN oms.ChannelOrders o ON o.Id = rr.ChannelOrderId AND o.OwnerId = @ownerId
                  WHERE rr.OwnerId = @ownerId AND rr.ReturnType = 'RTS' AND o.RecipientPhone = @phone AND o.Id <> @orderId
                    AND rr.CreatedAt > DATEADD(DAY, -@lookbackDays, SYSUTCDATETIME())",
                new { ownerId, orderId, phone, lookbackDays }, cancellationToken: ct));

    public async Task<IReadOnlyList<OwnerOrderRef>> GetUncheckedOrdersAsync(int limit, CancellationToken ct = default) =>
        (await _db.QueryAsync<OwnerOrderRef>(new CommandDefinition(
            @"SELECT TOP (@limit) OwnerId, Id AS OrderId FROM oms.ChannelOrders
              WHERE VerificationStatus = 'NotChecked' AND Status IN ('Received', 'OnHold')
                AND CreatedAt > DATEADD(DAY, -30, SYSUTCDATETIME())
              ORDER BY CreatedAt", new { limit }, cancellationToken: ct))).AsList();

    public Task SetVerificationStatusAsync(Guid ownerId, Guid orderId, string status, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.ChannelOrders SET VerificationStatus = @status, VerificationCheckedAt = SYSUTCDATETIME()
              WHERE Id = @orderId AND OwnerId = @ownerId", new { ownerId, orderId, status }, cancellationToken: ct));

    public async Task<bool> SetPaymentStatusAsync(Guid ownerId, Guid orderId, string status, Guid? userId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE oms.ChannelOrders SET PaymentStatus = @status, PaidAt = CASE WHEN @status = 'Verified' THEN COALESCE(PaidAt, SYSUTCDATETIME()) ELSE PaidAt END,
                     UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
              WHERE Id = @orderId AND OwnerId = @ownerId AND PaymentStatus <> @status",
            new { ownerId, orderId, status, userId }, cancellationToken: ct)) == 1;

    public async Task<(IReadOnlyList<FlaggedOrderRow> Rows, int Total)> GetFlaggedPageAsync(
        Guid ownerId, string? search, int page, int pageSize, CancellationToken ct = default)
    {
        var where = "o.OwnerId = @ownerId AND o.VerificationStatus IN ('Flagged', 'Failed') AND o.Status IN ('Received', 'OnHold')";
        if (search is not null) where += " AND (o.ExternalOrderNumber LIKE @like OR o.ExternalOrderId LIKE @like)";
        var args = new { ownerId, like = "%" + search?.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%", skip = (page - 1) * pageSize, take = pageSize };
        using var grid = await _db.QueryMultipleAsync(new CommandDefinition(
            $@"SELECT COUNT(*) FROM oms.ChannelOrders o WHERE {where};
               SELECT o.Id, {OrderNo} AS OrderNumber, o.Status, o.VerificationStatus, o.TotalAmount, o.VerificationCheckedAt,
                      (SELECT STRING_AGG(CAST(v.Detail AS NVARCHAR(MAX)), N' · ') FROM oms.OrderVerifications v
                       WHERE v.ChannelOrderId = o.Id AND v.PaymentSlipId IS NULL AND v.Result <> 'Pass' AND v.OverriddenAt IS NULL
                         AND v.CheckedAt >= DATEADD(SECOND, -5, o.VerificationCheckedAt)) AS Reasons,
                      CASE WHEN EXISTS (SELECT 1 FROM oms.ChannelOrderHolds h WHERE h.ChannelOrderId = o.Id AND h.Status = 'Open' AND h.ReasonCode = 'AiFlagged')
                           THEN 1 ELSE 0 END AS HasOpenHold
               FROM oms.ChannelOrders o WHERE {where}
               ORDER BY o.VerificationCheckedAt DESC, o.Id OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;",
            args, cancellationToken: ct));
        var total = await grid.ReadSingleAsync<int>();
        return ((await grid.ReadAsync<FlaggedOrderRow>()).AsList(), total);
    }

    public Task<VerifyCounts> GetCountsAsync(Guid ownerId, CancellationToken ct = default) =>
        _db.QuerySingleAsync<VerifyCounts>(new CommandDefinition(
            @"SELECT
                (SELECT COUNT(*) FROM oms.PaymentSlips p JOIN oms.ChannelOrders o ON o.Id = p.ChannelOrderId AND o.OwnerId = p.OwnerId
                 WHERE p.OwnerId = @ownerId AND p.MatchStatus IN ('Pending', 'Mismatch', 'Duplicate', 'Unreadable') AND o.PaymentStatus <> 'Verified') AS SlipsWaiting,
                (SELECT COUNT(*) FROM oms.PaymentSlips p WHERE p.OwnerId = @ownerId) AS SlipsAll,
                (SELECT COUNT(*) FROM oms.ChannelOrders o WHERE o.OwnerId = @ownerId AND o.VerificationStatus IN ('Flagged', 'Failed')
                   AND o.Status IN ('Received', 'OnHold')) AS OrdersFlagged", new { ownerId }, cancellationToken: ct));

    // ── results ─────────────────────────────────────────────────────────

    public async Task InsertResultsAsync(Guid orderId, IReadOnlyList<NewVerificationResult> results, CancellationToken ct = default)
    {
        if (results.Count == 0) return;
        // One timestamp per run, so a run reads back as one group in rule-priority order.
        var checkedAt = DateTime.UtcNow;
        await _db.ExecuteAsync(new CommandDefinition(
            @"INSERT INTO oms.OrderVerifications (ChannelOrderId, VerificationRuleId, PaymentSlipId, Result, Detail, ConfidencePct, ModelName, CheckedAt)
              VALUES (@orderId, @RuleId, @PaymentSlipId, @Result, @Detail, @ConfidencePct, @ModelName, @checkedAt)",
            results.Select(r => new
            {
                orderId, checkedAt, r.RuleId, r.PaymentSlipId, r.Result,
                Detail = r.Detail is { Length: > 1000 } d ? d[..1000] : r.Detail, r.ConfidencePct, r.ModelName,
            }), cancellationToken: ct));
    }

    public async Task<IReadOnlyList<VerificationResultRow>> GetResultsAsync(Guid ownerId, Guid orderId, CancellationToken ct = default) =>
        (await _db.QueryAsync<VerificationResultRow>(new CommandDefinition(
            @"SELECT v.Id, v.VerificationRuleId, r.Name AS RuleName, r.RuleType, v.PaymentSlipId, v.Result, v.Detail, v.ConfidencePct, v.ModelName,
                     v.CheckedAt, COALESCE(u.FullName, u.Email) AS OverriddenByName, v.OverriddenAt, v.OverrideNote
              FROM oms.OrderVerifications v
              JOIN oms.ChannelOrders o ON o.Id = v.ChannelOrderId AND o.OwnerId = @ownerId
              JOIN oms.VerificationRules r ON r.Id = v.VerificationRuleId
              LEFT JOIN security.Users u ON u.Id = v.OverriddenBy
              WHERE v.ChannelOrderId = @orderId
              ORDER BY v.CheckedAt DESC, r.Priority", new { ownerId, orderId }, cancellationToken: ct))).AsList();

    // A person's decision stays on the checks it overrules (slip checks for that slip, or the order checks).
    public Task<int> OverrideResultsAsync(Guid ownerId, Guid orderId, Guid? slipId, string note, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(
            @"UPDATE v SET OverriddenBy = @userId, OverriddenAt = SYSUTCDATETIME(), OverrideNote = @note
              FROM oms.OrderVerifications v JOIN oms.ChannelOrders o ON o.Id = v.ChannelOrderId AND o.OwnerId = @ownerId
              WHERE v.ChannelOrderId = @orderId AND v.Result <> 'Pass' AND v.OverriddenAt IS NULL
                AND ((@slipId IS NULL AND v.PaymentSlipId IS NULL) OR v.PaymentSlipId = @slipId)",
            new { ownerId, orderId, slipId, note, userId }, cancellationToken: ct));

    // ── holds ───────────────────────────────────────────────────────────

    public Task<bool> HoldAsync(Guid ownerId, Guid orderId, string reasonCode, string? detail, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx =>
        {
            var status = await _db.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT Status FROM oms.ChannelOrders WITH (UPDLOCK) WHERE Id = @orderId AND OwnerId = @ownerId",
                new { ownerId, orderId }, tx, cancellationToken: ct));
            if (status is not ("Received" or "OnHold")) return false;
            await _db.ExecuteAsync(new CommandDefinition(
                @"IF NOT EXISTS (SELECT 1 FROM oms.ChannelOrderHolds WHERE ChannelOrderId = @orderId AND Status = 'Open' AND ReasonCode = @reasonCode)
                      INSERT INTO oms.ChannelOrderHolds (ChannelOrderId, ReasonCode, Detail, Status, CreatedBy)
                      VALUES (@orderId, @reasonCode, @detail, 'Open', @userId);",
                new { orderId, reasonCode, detail = detail is { Length: > 500 } d ? d[..500] : detail, userId }, tx, cancellationToken: ct));
            if (status == "OnHold") return false;
            await _db.ExecuteAsync(new CommandDefinition(
                @"UPDATE oms.ChannelOrders SET Status = 'OnHold', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                  WHERE Id = @orderId AND OwnerId = @ownerId AND Status = 'Received';
                  INSERT INTO oms.ChannelOrderStatusHistory (ChannelOrderId, FromStatus, ToStatus, Source, Note, ChangedBy)
                  VALUES (@orderId, 'Received', 'OnHold', 'System', @note, @userId);",
                new { ownerId, orderId, userId, note = detail is { Length: > 500 } n ? n[..500] : detail }, tx, cancellationToken: ct));
            return true;
        }, ct);

    public Task<bool> ResolveHoldAsync(Guid ownerId, Guid orderId, string reasonCode, string note, Guid? userId, CancellationToken ct = default) =>
        InTxAsync(async tx =>
        {
            await _db.ExecuteAsync(new CommandDefinition(
                @"UPDATE h SET Status = 'Resolved', ResolutionAction = 'Released', ResolvedAt = SYSUTCDATETIME(), ResolvedBy = @userId,
                             UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = h.Version + 1
                  FROM oms.ChannelOrderHolds h JOIN oms.ChannelOrders o ON o.Id = h.ChannelOrderId AND o.OwnerId = @ownerId
                  WHERE h.ChannelOrderId = @orderId AND h.Status = 'Open' AND h.ReasonCode = @reasonCode",
                new { ownerId, orderId, reasonCode, userId }, tx, cancellationToken: ct));
            var moved = await _db.ExecuteAsync(new CommandDefinition(
                @"UPDATE oms.ChannelOrders SET Status = 'Received', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
                  WHERE Id = @orderId AND OwnerId = @ownerId AND Status = 'OnHold'
                    AND NOT EXISTS (SELECT 1 FROM oms.ChannelOrderHolds h WHERE h.ChannelOrderId = @orderId AND h.Status = 'Open');
                  IF @@ROWCOUNT = 1
                      INSERT INTO oms.ChannelOrderStatusHistory (ChannelOrderId, FromStatus, ToStatus, Source, Note, ChangedBy)
                      VALUES (@orderId, 'OnHold', 'Received', CASE WHEN @userId IS NULL THEN 'System' ELSE 'User' END, @note, @userId);",
                new { ownerId, orderId, userId, note }, tx, cancellationToken: ct));
            return moved > 0;
        }, ct);

    private async Task<T> InTxAsync<T>(Func<IDbTransaction?, Task<T>> work, CancellationToken ct)
    {
        var opened = false;
        if (_db.State != ConnectionState.Open) { _db.Open(); opened = true; }
        var hasAmbient = Transaction.Current is not null;
        using IDbTransaction? tx = hasAmbient ? null : _db.BeginTransaction();
        try
        {
            var result = await work(tx);
            tx?.Commit();
            return result;
        }
        catch
        {
            tx?.Rollback();
            throw;
        }
        finally
        {
            if (opened && !hasAmbient) _db.Close();
        }
    }
}
