using WMS.DAL.Repositories.Oms;

namespace WMS.Web.ViewModels.Oms;

public sealed class OmsExternalWmsListViewModel
{
    public IReadOnlyList<ExternalWmsConnectionRow> Connections { get; init; } = Array.Empty<ExternalWmsConnectionRow>();
    public bool CanEdit { get; init; }
    public string ApiBaseUrl { get; init; } = "";
}

public sealed class OmsExternalWmsEditViewModel
{
    public ExternalWmsConnectionRow? Connection { get; init; }
    public IReadOnlyList<ExternalWarehouseOption> Warehouses { get; init; } = Array.Empty<ExternalWarehouseOption>();
    public IReadOnlyList<ExternalWmsCallRow> Calls { get; init; } = Array.Empty<ExternalWmsCallRow>();
    public IReadOnlyList<ExternalOutboxRow> Outbox { get; init; } = Array.Empty<ExternalOutboxRow>();
    public bool CanEdit { get; init; }
    public string ApiBaseUrl { get; init; } = "";
    public string? Error { get; init; }
    // Form values to show again after an error.
    public string? Name { get; init; }
    public string? WebhookUrl { get; init; }
    public IReadOnlyDictionary<Guid, string> Codes { get; init; } = new Dictionary<Guid, string>();
}

// Shown once after a key or secret is made.
public sealed record OmsExternalWmsSecretsView(string? ApiKey, string? WebhookSecret);
