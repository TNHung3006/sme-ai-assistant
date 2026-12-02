using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Domain;

public static class CounterpartyTypes
{
    public const string Customer = "Customer";
    public const string Supplier = "Supplier";
    public const string Partner = "Partner";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Customer,
        Supplier,
        Partner
    };
}

public static class ContractStatuses
{
    public const string Active = "Active";
    public const string ExpiringSoon = "ExpiringSoon";
    public const string Expired = "Expired";
    public const string Terminated = "Terminated";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Active,
        ExpiringSoon,
        Expired,
        Terminated
    };
}

public sealed class Contract : TenantScopedEntity
{
    public string ContractNo { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string CounterpartyType { get; set; } = CounterpartyTypes.Customer;
    public string CounterpartyName { get; set; } = string.Empty;
    public string? CounterpartyEmail { get; set; }
    public DateOnly StartDate { get; set; }
    public DateOnly EndDate { get; set; }
    public decimal ContractValue { get; set; }
    public string Status { get; set; } = ContractStatuses.Active;
    public Guid? DocumentId { get; set; }
}
