using System.Text.Json;
using System.Text.Json.Nodes;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.AnomalyAutomation.Services;

internal sealed record ParsedPurchaseItem(
    Guid? ProductId,
    string? Sku,
    decimal QtyRequested,
    decimal? UnitCost);

internal sealed record ParsedPurchasePayload(
    Guid? WarehouseId,
    Guid? SupplierId,
    string? RequestNo,
    string? Reason,
    IReadOnlyList<ParsedPurchaseItem> Items,
    decimal TotalQty,
    bool HasCostFields);

internal sealed record ApprovalAccessDecision(
    bool CanView,
    bool CanApprove,
    string RequiredApproverRole,
    bool IsEscalated,
    string? ErrorCode,
    string? ErrorMessage);

internal static class ProposalPayloadHelper
{
    public const decimal DefaultWarehousePrMaxQtyLimit = 100m;

    private static readonly HashSet<string> CostFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "estimatedAmount",
        "estimated_amount",
        "unitCost",
        "unit_cost",
        "lineTotal",
        "line_total",
        "costPrice",
        "cost_price",
        "stockValue",
        "stock_value",
        "totalCost",
        "total_cost"
    };

    private static readonly HashSet<string> FinancialReportTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "financial",
        "finance",
        "revenue",
        "ar",
        "accounts_receivable",
        "profit",
        "debt",
        "overdue_invoices"
    };

    public static decimal GetWarehousePrMaxQtyLimit(string? settingsJson)
    {
        if (string.IsNullOrWhiteSpace(settingsJson))
        {
            return DefaultWarehousePrMaxQtyLimit;
        }

        try
        {
            using var doc = JsonDocument.Parse(settingsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                TryGetDecimalProperty(doc.RootElement, out var limit, "warehouse_pr_max_qty_limit", "warehousePrMaxQtyLimit") &&
                limit > 0m)
            {
                return limit;
            }
        }
        catch (JsonException)
        {
            // Fall back to default limit on malformed tenant settings JSON.
        }

        return DefaultWarehousePrMaxQtyLimit;
    }

    public static bool TryNormalizeJsonObject(string? rawJson, out string normalizedJson)
    {
        normalizedJson = "{}";
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return true;
        }

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            normalizedJson = doc.RootElement.GetRawText();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool TryParsePurchasePayload(
        string payloadJson,
        string? fallbackReason,
        out ParsedPurchasePayload? parsed,
        out string errorCode,
        out string errorMessage)
    {
        parsed = null;
        errorCode = string.Empty;
        errorMessage = string.Empty;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payloadJson) ? "{}" : payloadJson);
        }
        catch (JsonException)
        {
            errorCode = "INVALID_PAYLOAD_JSON";
            errorMessage = "Proposal payload must be valid JSON.";
            return false;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                errorCode = "INVALID_PAYLOAD_JSON";
                errorMessage = "Proposal payload must be a JSON object.";
                return false;
            }

            var root = doc.RootElement;
            var warehouseId = TryGetGuidProperty(root, "warehouseId", "warehouse_id");
            var supplierId = TryGetGuidProperty(root, "supplierId", "supplier_id");
            var requestNo = TryGetStringProperty(root, "requestNo", "request_no");
            var reason = TryGetStringProperty(root, "reason") ?? fallbackReason;
            var hasCostFields = ContainsAnyCostField(root);

            var items = new List<ParsedPurchaseItem>();
            if (TryGetArrayProperty(root, out var itemsElement, "items"))
            {
                foreach (var itemEl in itemsElement.EnumerateArray())
                {
                    if (itemEl.ValueKind != JsonValueKind.Object)
                    {
                        errorCode = "INVALID_PAYLOAD_JSON";
                        errorMessage = "Purchase request items must be JSON objects.";
                        return false;
                    }

                    if (!TryParsePurchaseItem(itemEl, out var item, out errorCode, out errorMessage))
                    {
                        return false;
                    }

                    items.Add(item!);
                }
            }
            else if (TryGetDecimalProperty(root, out _, "qtyRequested", "qty_requested", "qty"))
            {
                if (!TryParsePurchaseItem(root, out var singleItem, out errorCode, out errorMessage))
                {
                    return false;
                }

                items.Add(singleItem!);
            }

            if (items.Count == 0)
            {
                errorCode = "EMPTY_PR_ITEMS";
                errorMessage = "CreatePurchaseRequest payload must contain at least one item.";
                return false;
            }

            var totalQty = items.Sum(i => i.QtyRequested);
            parsed = new ParsedPurchasePayload(warehouseId, supplierId, requestNo, reason, items, totalQty, hasCostFields);
            return true;
        }
    }

    public static ApprovalAccessDecision EvaluateAccess(
        string role,
        string actionType,
        string payloadJson,
        decimal warehousePrMaxQtyLimit)
    {
        if (string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal))
        {
            var isEscalatedOwner = false;
            if (string.Equals(actionType, ActionTypes.CreatePurchaseRequest, StringComparison.Ordinal) &&
                TryParsePurchasePayload(payloadJson, null, out var parsedPr, out _, out _) &&
                parsedPr is not null)
            {
                isEscalatedOwner = parsedPr.TotalQty > warehousePrMaxQtyLimit;
            }

            var reqRole = string.Equals(actionType, ActionTypes.SendContractRenewalEmail, StringComparison.Ordinal) || isEscalatedOwner
                ? WorkspaceRoles.Owner
                : ResolveStandardApproverRoles(actionType, payloadJson);

            return new ApprovalAccessDecision(true, true, reqRole, isEscalatedOwner, null, null);
        }

        if (string.Equals(actionType, ActionTypes.CreatePurchaseRequest, StringComparison.Ordinal))
        {
            if (!string.Equals(role, WorkspaceRoles.WarehouseManager, StringComparison.Ordinal))
            {
                return new ApprovalAccessDecision(false, false, WorkspaceRoles.Owner, false, "FORBIDDEN_ROLE", "Only Owner or WarehouseManager can access CreatePurchaseRequest proposals.");
            }

            if (!TryParsePurchasePayload(payloadJson, null, out var parsedPr, out var errCode, out var errMsg) || parsedPr is null)
            {
                return new ApprovalAccessDecision(true, false, WorkspaceRoles.Owner, false, errCode, errMsg);
            }

            if (parsedPr.TotalQty > warehousePrMaxQtyLimit)
            {
                return new ApprovalAccessDecision(
                    CanView: true,
                    CanApprove: false,
                    RequiredApproverRole: WorkspaceRoles.Owner,
                    IsEscalated: true,
                    ErrorCode: "APPROVAL_ESCALATED_TO_OWNER",
                    ErrorMessage: $"Requested total quantity ({parsedPr.TotalQty}) exceeds warehouse limit ({warehousePrMaxQtyLimit}) and is escalated to Owner.");
            }

            return new ApprovalAccessDecision(
                CanView: true,
                CanApprove: true,
                RequiredApproverRole: $"{WorkspaceRoles.Owner},{WorkspaceRoles.WarehouseManager}",
                IsEscalated: false,
                ErrorCode: null,
                ErrorMessage: null);
        }

        if (string.Equals(actionType, ActionTypes.SendDebtReminderEmail, StringComparison.Ordinal))
        {
            var allowed = string.Equals(role, WorkspaceRoles.Accountant, StringComparison.Ordinal);
            return new ApprovalAccessDecision(
                allowed,
                allowed,
                $"{WorkspaceRoles.Owner},{WorkspaceRoles.Accountant}",
                false,
                allowed ? null : "FORBIDDEN_ROLE",
                allowed ? null : "Only Owner or Accountant can approve SendDebtReminderEmail proposals.");
        }

        if (string.Equals(actionType, ActionTypes.SendContractRenewalEmail, StringComparison.Ordinal))
        {
            return new ApprovalAccessDecision(
                false,
                false,
                WorkspaceRoles.Owner,
                false,
                "FORBIDDEN_ROLE",
                "Only Owner can approve SendContractRenewalEmail proposals.");
        }

        if (string.Equals(actionType, ActionTypes.GenerateAndSendReport, StringComparison.Ordinal))
        {
            var reportType = ExtractReportType(payloadJson);
            var isFinancial = IsFinancialReportType(reportType);
            var reqRole = isFinancial
                ? $"{WorkspaceRoles.Owner},{WorkspaceRoles.Accountant}"
                : WorkspaceRoles.Owner;

            var allowed = string.Equals(role, WorkspaceRoles.Accountant, StringComparison.Ordinal) && isFinancial;
            return new ApprovalAccessDecision(
                allowed,
                allowed,
                reqRole,
                false,
                allowed ? null : "FORBIDDEN_ROLE",
                allowed ? null : "Only Owner (or Accountant for financial/revenue/ar reports) can approve this report proposal.");
        }

        return new ApprovalAccessDecision(false, false, WorkspaceRoles.Owner, false, "INVALID_ACTION_TYPE", $"Unsupported action type '{actionType}'.");
    }

    public static string RedactCostFieldsFromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return "{}";
        }

        try
        {
            var node = JsonNode.Parse(json);
            if (node is null)
            {
                return "{}";
            }

            StripCostFields(node);
            return node.ToJsonString();
        }
        catch (JsonException)
        {
            return "{}";
        }
    }

    public static bool ContainsAnyCostField(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return ContainsAnyCostField(doc.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string ExtractReportType(string payloadJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payloadJson) ? "{}" : payloadJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                return TryGetStringProperty(doc.RootElement, "reportType", "report_type") ?? "financial";
            }
        }
        catch (JsonException)
        {
            // Ignore malformed JSON here; payload validation handles errors.
        }

        return "financial";
    }

    public static bool IsFinancialReportType(string? reportType)
        => !string.IsNullOrWhiteSpace(reportType) && FinancialReportTypes.Contains(reportType.Trim());

    public static string? TryGetStringProperty(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (names.Any(n => string.Equals(prop.Name, n, StringComparison.OrdinalIgnoreCase)) &&
                prop.Value.ValueKind == JsonValueKind.String)
            {
                var val = prop.Value.GetString();
                return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
            }
        }

        return null;
    }

    public static Guid? TryGetGuidProperty(JsonElement obj, params string[] names)
    {
        var raw = TryGetStringProperty(obj, names);
        return Guid.TryParse(raw, out var parsed) && parsed != Guid.Empty ? parsed : null;
    }

    public static bool TryGetBoolProperty(JsonElement obj, out bool value, params string[] names)
    {
        value = false;
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (names.Any(n => string.Equals(prop.Name, n, StringComparison.OrdinalIgnoreCase)) &&
                prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                value = prop.Value.GetBoolean();
                return true;
            }
        }

        return false;
    }

    public static bool TryGetDecimalProperty(JsonElement obj, out decimal value, params string[] names)
    {
        value = 0m;
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (!names.Any(n => string.Equals(prop.Name, n, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDecimal(out value))
            {
                return true;
            }

            if (prop.Value.ValueKind == JsonValueKind.String &&
                decimal.TryParse(prop.Value.GetString(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out value))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetArrayProperty(JsonElement obj, out JsonElement arrayElement, params string[] names)
    {
        arrayElement = default;
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (names.Any(n => string.Equals(prop.Name, n, StringComparison.OrdinalIgnoreCase)) &&
                prop.Value.ValueKind == JsonValueKind.Array)
            {
                arrayElement = prop.Value;
                return true;
            }
        }

        return false;
    }

    private static bool TryParsePurchaseItem(
        JsonElement itemEl,
        out ParsedPurchaseItem? item,
        out string errorCode,
        out string errorMessage)
    {
        item = null;
        errorCode = string.Empty;
        errorMessage = string.Empty;

        var productId = TryGetGuidProperty(itemEl, "productId", "product_id");
        var sku = TryGetStringProperty(itemEl, "sku");
        if (!productId.HasValue && string.IsNullOrWhiteSpace(sku))
        {
            errorCode = "INVALID_PAYLOAD_JSON";
            errorMessage = "Each purchase request item must specify productId or sku.";
            return false;
        }

        if (!TryGetDecimalProperty(itemEl, out var qty, "qtyRequested", "qty_requested", "qty") || qty <= 0m)
        {
            errorCode = "INVALID_QUANTITY";
            errorMessage = "Purchase request item quantity must be greater than zero.";
            return false;
        }

        decimal? unitCost = null;
        if (TryGetDecimalProperty(itemEl, out var parsedCost, "unitCost", "unit_cost"))
        {
            if (parsedCost < 0m)
            {
                errorCode = "INVALID_PRICE";
                errorMessage = "Unit cost cannot be negative.";
                return false;
            }

            unitCost = parsedCost;
        }

        item = new ParsedPurchaseItem(productId, sku, qty, unitCost);
        return true;
    }

    private static bool ContainsAnyCostField(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (CostFieldNames.Contains(prop.Name) && prop.Value.ValueKind != JsonValueKind.Null)
                {
                    return true;
                }

                if (ContainsAnyCostField(prop.Value))
                {
                    return true;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (ContainsAnyCostField(item))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void StripCostFields(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            var keysToRemove = obj.Select(kvp => kvp.Key)
                .Where(k => CostFieldNames.Contains(k))
                .ToList();

            foreach (var key in keysToRemove)
            {
                obj.Remove(key);
            }

            foreach (var kvp in obj)
            {
                if (kvp.Value is not null)
                {
                    StripCostFields(kvp.Value);
                }
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var child in arr)
            {
                if (child is not null)
                {
                    StripCostFields(child);
                }
            }
        }
    }

    private static string ResolveStandardApproverRoles(string actionType, string payloadJson) => actionType switch
    {
        ActionTypes.CreatePurchaseRequest => $"{WorkspaceRoles.Owner},{WorkspaceRoles.WarehouseManager}",
        ActionTypes.SendDebtReminderEmail => $"{WorkspaceRoles.Owner},{WorkspaceRoles.Accountant}",
        ActionTypes.SendContractRenewalEmail => WorkspaceRoles.Owner,
        ActionTypes.GenerateAndSendReport => IsFinancialReportType(ExtractReportType(payloadJson))
            ? $"{WorkspaceRoles.Owner},{WorkspaceRoles.Accountant}"
            : WorkspaceRoles.Owner,
        _ => WorkspaceRoles.Owner
    };
}
