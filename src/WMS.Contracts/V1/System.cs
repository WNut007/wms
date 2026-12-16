namespace WMS.Contracts.V1;

/// <summary>GET /wms/v1/ping: who the key belongs to and what it may do.</summary>
public sealed record PingResponse(
    string Client, string ClientCode, string Environment, IReadOnlyList<OwnerRef> Owners,
    IReadOnlyList<string> Scopes, DateTime ServerTime, string ApiVersion);

public sealed record WarehouseDto(string Code, string Name, string? Type, bool IsActive);
public sealed record UomDto(string Code, string Name, string? Type);
public sealed record CarrierDto(string Code, string Name);
