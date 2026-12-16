namespace WMS.Contracts.V1;

/// <summary>Cursor page. Pass <c>nextCursor</c> back as <c>cursor</c> until it is null.</summary>
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor);

/// <summary>A Storer (owner of the goods) the API client may use.</summary>
public sealed record OwnerRef(string Code, string Name);

/// <summary>Result of a batch write: one entry per input item, in input order.</summary>
public sealed record BatchResult(int Total, int Succeeded, int Failed, IReadOnlyList<ItemResult> Items);

/// <summary>Outcome of one item. <c>result</c> is created | updated | unchanged | rejected.</summary>
public sealed record ItemResult(int Index, string? Ref, string Result, IReadOnlyList<ItemError>? Errors = null);

public sealed record ItemError(string Code, string Message, string? Field = null);

/// <summary>Stable machine-readable error codes (problem+json <c>code</c> and item errors).</summary>
public static class ErrorCodes
{
    public const string Unauthorized = "unauthorized";
    public const string KeyRevoked = "key_revoked";
    public const string KeyExpired = "key_expired";
    public const string KeyEnvironment = "key_environment_mismatch";
    public const string ClientSuspended = "client_suspended";
    public const string ModuleNotLicensed = "module_not_licensed";
    public const string ScopeMissing = "scope_missing";
    public const string OwnerNotAllowed = "owner_not_allowed";
    public const string OwnerRequired = "owner_required";
    public const string IpNotAllowed = "ip_not_allowed";
    public const string RateLimited = "rate_limited";
    public const string InvalidJson = "invalid_json";
    public const string Validation = "validation_failed";
    public const string TooManyItems = "too_many_items";
    public const string NotFound = "not_found";
    public const string InvalidCursor = "invalid_cursor";
    public const string Required = "required";
    public const string Unknown = "unknown_reference";
    public const string Conflict = "conflict";
    public const string Internal = "internal_error";
}
