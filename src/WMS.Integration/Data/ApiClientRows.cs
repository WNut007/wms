namespace WMS.Integration.Data;

public sealed class ApiClientListRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Status { get; set; } = "Active";
    public string Scopes { get; set; } = "";
    public string? OwnerCodes { get; set; }
    public int OwnerCount { get; set; }
    public DateTime? LastCallAt { get; set; }
    public int Calls24h { get; set; }
    public int Errors24h { get; set; }
    // filled from master.ApiKeys by the caller
    public int LiveKeys { get; set; }
    public int TestKeys { get; set; }
}

public sealed record ApiClientFilter(string? Search = null, string? Status = null, int Page = 1, int PageSize = 50);

public sealed class ApiClientEdit
{
    public Guid? Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Status { get; set; } = "Active";
    public List<string> Scopes { get; set; } = new();
    public List<Guid> OwnerIds { get; set; } = new();
    public int RateLimitPerMin { get; set; } = 600;
    public string? IpAllowlist { get; set; }
    public string? ContactName { get; set; }
    public string? ContactEmail { get; set; }
    public string? Notes { get; set; }
    public DateTime? LastCallAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed record ApiOwner(Guid Id, string Code, string Name);

// What the API needs about a client on every call (cached 60 s by ApiKeyResolver).
public sealed record ApiClientAuth(
    Guid Id, string Code, string Name, string Status, IReadOnlyList<string> Scopes, int RateLimitPerMin,
    IReadOnlyList<string> IpAllowlist, IReadOnlyList<ApiOwner> Owners);

public sealed class ApiCallRow
{
    public long Id { get; set; }
    public Guid ApiClientId { get; set; }
    public string KeyId { get; set; } = "";
    public string Environment { get; set; } = "live";
    public string Method { get; set; } = "";
    public string Path { get; set; } = "";
    public int Status { get; set; }
    public int DurationMs { get; set; }
    public string RequestId { get; set; } = "";
    public string? ErrorCode { get; set; }
    public int? ItemCount { get; set; }
    public string? Ip { get; set; }
    public DateTime At { get; set; }
}
