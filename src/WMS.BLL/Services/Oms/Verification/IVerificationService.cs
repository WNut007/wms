using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms.Verification;

// Loads a stored slip image (implemented in Web, where file storage lives). Null when the file is gone.
public interface ISlipImageSource
{
    Task<(byte[] Bytes, string ContentType)?> LoadAsync(Guid tenantId, Guid fileId, CancellationToken ct = default);
}

// Order checks run before an order goes to the warehouse (release calls this when the minutely job
// has not reached the order yet).
public interface IOrderVerifier
{
    Task<OrderCheckResult?> CheckIfNeededAsync(Guid tenantId, Guid ownerId, Guid orderId, Guid? userId, CancellationToken ct = default);
}

public sealed record CheckLine(string RuleName, string RuleType, string Result, string Detail);
public sealed record SlipCheckResult(string MatchStatus, bool AutoReleased, IReadOnlyList<CheckLine> Lines);
public sealed record OrderCheckResult(string Overall, bool Held, string? Detail, IReadOnlyList<CheckLine> Lines);
public sealed record ManualSlipValues(decimal? Amount, DateTime? PaidAtLocal, string? Reference, string? Bank, string? ReceiverAccount, string? ReceiverName);
public sealed record VerifyRunResult(int SlipsRead, int OrdersChecked, int OrdersHeld);

public sealed class VerificationException : InvalidOperationException
{
    public VerificationException(string message) : base(message) { }
}

public interface IVerificationService : IOrderVerifier
{
    bool AiEnabled { get; }

    // settings
    Task<IReadOnlyList<VerificationRuleRow>> GetRulesAsync(Guid tenantId, Guid ownerId, Guid? userId, CancellationToken ct = default);
    Task SaveRuleAsync(Guid tenantId, Guid ownerId, VerificationRuleUpdate rule, Guid? userId, CancellationToken ct = default);
    Task AddCustomRuleAsync(Guid tenantId, Guid ownerId, string name, string condition, string onFail, Guid? userId, CancellationToken ct = default);
    Task AddAccountAsync(Guid tenantId, Guid ownerId, string bankCode, string accountName, string accountNumber, Guid? userId, CancellationToken ct = default);

    // slips
    Task<Guid> AttachSlipAsync(Guid tenantId, Guid ownerId, Guid orderId, Guid fileId, byte[] sha256, string source, Guid? userId, CancellationToken ct = default);
    Task<SlipCheckResult?> ReadSlipAsync(Guid tenantId, Guid ownerId, Guid slipId, CancellationToken ct = default);
    Task<SlipCheckResult> SaveManualReadingAsync(Guid tenantId, Guid ownerId, Guid slipId, ManualSlipValues values, Guid? userId, CancellationToken ct = default);
    Task<SlipCheckResult> CheckSlipAsync(Guid tenantId, Guid ownerId, Guid slipId, Guid? userId, CancellationToken ct = default);
    Task ApproveSlipAsync(Guid tenantId, Guid ownerId, Guid slipId, int version, string? note, Guid? userId, CancellationToken ct = default);
    Task RejectSlipAsync(Guid tenantId, Guid ownerId, Guid slipId, int version, string note, Guid? userId, CancellationToken ct = default);

    // orders
    Task<OrderCheckResult?> CheckOrderAsync(Guid tenantId, Guid ownerId, Guid orderId, Guid? userId, CancellationToken ct = default);
    Task ClearOrderFlagAsync(Guid tenantId, Guid ownerId, Guid orderId, string note, Guid? userId, CancellationToken ct = default);

    // minutely job, one tenant
    Task<VerifyRunResult> RunAsync(Guid tenantId, CancellationToken ct = default);
}
