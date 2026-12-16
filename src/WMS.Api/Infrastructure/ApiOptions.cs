namespace WMS.Api.Infrastructure;

public sealed class ApiOptions
{
    public const string Section = "Api";
    /// <summary>live = api.shipcodehub.com, test = sandbox-api.shipcodehub.com.</summary>
    public string Environment { get; set; } = "live";
    /// <summary>Sandbox business data lives in {tenant DB}{suffix}; client config + logs stay in the live DB.</summary>
    public string SandboxDatabaseSuffix { get; set; } = "_Sandbox";
    public int MaxBatchItems { get; set; } = 500;
    public bool IsSandbox => Environment == "test";
}
