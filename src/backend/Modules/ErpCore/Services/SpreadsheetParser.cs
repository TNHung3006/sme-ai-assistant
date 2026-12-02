using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using SmeAssistant.Modules.ErpCore.Contracts;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.ErpCore.Services;

internal sealed record ParsedSpreadsheetRow(
    int RowNumber,
    IReadOnlyDictionary<string, string> Cells);

internal sealed record ParsedSpreadsheet(
    IReadOnlyList<string> Headers,
    IReadOnlyList<ParsedSpreadsheetRow> Rows);

internal sealed record ImportFieldSpec(
    string Key,
    string Label,
    bool Required,
    string[] Aliases);

internal static class SpreadsheetParser
{
    private static readonly IReadOnlyDictionary<string, ImportFieldSpec[]> FieldSpecsByEntity =
        new Dictionary<string, ImportFieldSpec[]>(StringComparer.Ordinal)
        {
            [ImportEntityTypes.Products] =
            [
                new("sku", "Mã SKU", true, ["sku", "productsku", "masp", "masku", "productcode"]),
                new("name", "Tên sản phẩm", true, ["name", "productname", "tensp", "tensanpham", "title"]),
                new("category", "Danh mục", false, ["category", "danhmuc", "nhomhang", "group"]),
                new("unit", "Đơn vị tính", true, ["unit", "uom", "donvitinh", "dvt"]),
                new("cost_price", "Giá vốn", false, ["costprice", "cost", "giavon", "gianhap", "unitcost"]),
                new("sale_price", "Giá bán", true, ["saleprice", "price", "sellingprice", "giaban", "dongia"]),
                new("reorder_point", "Mức tồn tối thiểu", false, ["reorderpoint", "minstock", "muctontoithieu", "dinhmucton"]),
                new("lead_time_days", "Lead time (ngày)", false, ["leadtimedays", "leadtime", "songaynhaphang"]),
                new("is_active", "Đang kinh doanh", false, ["isactive", "active", "trangthai", "status"]),
                new("external_ref_id", "Mã tham chiếu ngoài", false, ["externalrefid", "externalref", "extref", "mathamchieu"])
            ],
            [ImportEntityTypes.Inventory] =
            [
                new("warehouse_code", "Mã kho", false, ["warehousecode", "warehouse", "makho", "khocode"]),
                new("sku", "Mã SKU", true, ["sku", "productsku", "masp", "masku", "productcode"]),
                new("qty_on_hand", "Số lượng tồn thực tế", true, ["qtyonhand", "qty", "quantity", "stock", "soluong", "tonkho", "soluongton"]),
                new("unit_cost", "Đơn giá vốn", false, ["unitcost", "costprice", "giavon"]),
                new("external_ref_id", "Mã tham chiếu ngoài", false, ["externalrefid", "externalref", "extref", "mathamchieu"])
            ],
            [ImportEntityTypes.Orders] =
            [
                new("order_no", "Mã đơn hàng", true, ["orderno", "ordercode", "madon", "madonhang", "so"]),
                new("external_ref_id", "Mã tham chiếu ngoài", false, ["externalrefid", "externalref", "extref", "mathamchieu", "posid"]),
                new("customer_code", "Mã khách hàng", true, ["customercode", "customer", "makh", "makhachhang"]),
                new("sku", "Mã SKU", true, ["sku", "productsku", "masp", "masku", "productcode"]),
                new("qty", "Số lượng", true, ["qty", "quantity", "soluong", "sl"]),
                new("unit_price", "Đơn giá bán", false, ["unitprice", "price", "dongia", "giaban"]),
                new("order_date", "Ngày đặt hàng", false, ["orderdate", "date", "ngaydat", "ngaydon"]),
                new("warehouse_code", "Mã kho", false, ["warehousecode", "warehouse", "makho"]),
                new("discount_amount", "Chiết khấu", false, ["discountamount", "discount", "chietkhau", "giamgia"]),
                new("tax_amount", "Thuế", false, ["taxamount", "tax", "thue", "vat"]),
                new("status", "Trạng thái", false, ["status", "trangthai"])
            ],
            [ImportEntityTypes.Invoices] =
            [
                new("invoice_no", "Số hóa đơn", true, ["invoiceno", "invoicenumber", "sohoadon", "mahoadon"]),
                new("external_ref_id", "Mã tham chiếu ngoài", false, ["externalrefid", "externalref", "extref", "mathamchieu"]),
                new("customer_code", "Mã khách hàng", true, ["customercode", "customer", "makh", "makhachhang"]),
                new("order_no", "Mã đơn hàng liên kết", false, ["orderno", "salesorderno", "madon", "madonhang"]),
                new("issue_date", "Ngày lập hóa đơn", false, ["issuedate", "date", "ngaylap", "ngayhoadon"]),
                new("due_date", "Hạn thanh toán", false, ["duedate", "hanthanhtoan", "ngaydaohan"]),
                new("total_amount", "Tổng tiền", true, ["totalamount", "amount", "total", "tongtien"]),
                new("paid_amount", "Đã thanh toán", false, ["paidamount", "paid", "dathanhtoan"]),
                new("status", "Trạng thái", false, ["status", "trangthai"])
            ]
        };

    public static IReadOnlyList<ImportTargetFieldDto> GetAvailableTargetFields(string entityType, string role)
    {
        if (!FieldSpecsByEntity.TryGetValue(entityType, out var specs))
        {
            return Array.Empty<ImportTargetFieldDto>();
        }

        var isOwner = string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal);
        return specs
            .Where(s => isOwner || (!string.Equals(s.Key, "cost_price", StringComparison.Ordinal)
                && !string.Equals(s.Key, "unit_cost", StringComparison.Ordinal)))
            .Select(s => new ImportFieldSpec(s.Key, s.Label, s.Required, s.Aliases))
            .Select(s => new ImportTargetFieldDto(s.Key, s.Label, s.Required))
            .ToList();
    }

    public static bool ContainsRestrictedCostColumn(string entityType, IEnumerable<string> headers)
    {
        string restrictedKey;
        if (string.Equals(entityType, ImportEntityTypes.Products, StringComparison.Ordinal))
        {
            restrictedKey = "cost_price";
        }
        else if (string.Equals(entityType, ImportEntityTypes.Inventory, StringComparison.Ordinal))
        {
            restrictedKey = "unit_cost";
        }
        else
        {
            return false;
        }

        var spec = FieldSpecsByEntity[entityType].First(s => s.Key == restrictedKey);
        foreach (var header in headers)
        {
            var normalized = NormalizeToken(header);
            if (spec.Aliases.Contains(normalized, StringComparer.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static Dictionary<string, string> SuggestMapping(string entityType, IReadOnlyList<string> headers, string role)
    {
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!FieldSpecsByEntity.TryGetValue(entityType, out var specs))
        {
            return mapping;
        }

        var isOwner = string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal);
        var normalizedHeaders = headers
            .Select(h => (Header: h, Normalized: NormalizeToken(h)))
            .ToList();
        var usedHeaders = new HashSet<string>(StringComparer.Ordinal);

        foreach (var spec in specs)
        {
            if (!isOwner && spec.Key is "cost_price" or "unit_cost")
            {
                continue;
            }

            foreach (var alias in spec.Aliases)
            {
                var match = normalizedHeaders.FirstOrDefault(h =>
                    !usedHeaders.Contains(h.Header) && string.Equals(h.Normalized, alias, StringComparison.Ordinal));
                if (!string.IsNullOrEmpty(match.Header))
                {
                    mapping[spec.Key] = match.Header;
                    usedHeaders.Add(match.Header);
                    break;
                }
            }
        }

        return mapping;
    }

    public static Result<ParsedSpreadsheet> Parse(string fileName, byte[] fileBytes)
    {
        var ext = Path.GetExtension(fileName)?.ToLowerInvariant();
        if (ext is not (".xlsx" or ".csv"))
        {
            return Result<ParsedSpreadsheet>.Failure(
                "UNSUPPORTED_FILE_FORMAT",
                "Only .xlsx and .csv files are supported for import.");
        }

        if (fileBytes.Length == 0)
        {
            return Result<ParsedSpreadsheet>.Failure("EMPTY_IMPORT_FILE", "The uploaded import file is empty.");
        }

        try
        {
            var parsed = ext == ".xlsx" ? ParseXlsx(fileBytes) : ParseCsv(fileBytes);
            if (parsed.Headers.Count == 0)
            {
                return Result<ParsedSpreadsheet>.Failure("EMPTY_IMPORT_FILE", "No header row was found in the uploaded file.");
            }

            if (parsed.Rows.Count == 0)
            {
                return Result<ParsedSpreadsheet>.Failure("EMPTY_IMPORT_FILE", "The uploaded file contains no data rows.");
            }

            return Result<ParsedSpreadsheet>.Success(parsed);
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or IOException)
        {
            return Result<ParsedSpreadsheet>.Failure(
                "INVALID_IMPORT_FILE",
                $"Failed to parse import file: {ex.Message}");
        }
    }

    public static string? GetCell(ParsedSpreadsheetRow row, IReadOnlyDictionary<string, string> mapping, string targetField)
    {
        if (!mapping.TryGetValue(targetField, out var sourceHeader) || string.IsNullOrWhiteSpace(sourceHeader))
        {
            return null;
        }

        return row.Cells.TryGetValue(sourceHeader, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;
    }

    public static bool TryParseDecimal(string? raw, out decimal value)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            value = 0m;
            return false;
        }

        var cleaned = raw.Trim().Replace(" ", string.Empty, StringComparison.Ordinal);
        return decimal.TryParse(cleaned, NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    public static bool TryParseInt(string? raw, out int value)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            value = 0;
            return false;
        }

        if (int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        if (decimal.TryParse(raw.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var dec)
            && dec == Math.Truncate(dec)
            && dec >= int.MinValue
            && dec <= int.MaxValue)
        {
            value = (int)dec;
            return true;
        }

        value = 0;
        return false;
    }

    public static bool TryParseBool(string? raw, out bool value)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            value = true;
            return false;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "true" or "1" or "yes" or "y" or "active" or "co":
                value = true;
                return true;
            case "false" or "0" or "no" or "n" or "inactive" or "khong":
                value = false;
                return true;
            default:
                value = false;
                return false;
        }
    }

    public static bool TryParseDate(string? raw, out DateOnly value)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            value = default;
            return false;
        }

        var trimmed = raw.Trim();
        var formats = new[]
        {
            "yyyy-MM-dd",
            "yyyy/MM/dd",
            "dd/MM/yyyy",
            "dd-MM-yyyy",
            "MM/dd/yyyy",
            "yyyy-MM-ddTHH:mm:ss",
            "yyyy-MM-dd HH:mm:ss"
        };

        if (DateOnly.TryParseExact(trimmed, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out value))
        {
            return true;
        }

        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
        {
            value = DateOnly.FromDateTime(dto.UtcDateTime);
            return true;
        }

        value = default;
        return false;
    }

    public static string NormalizeToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var decomposed = value.Trim().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            var mapped = ch switch
            {
                'đ' or 'Đ' => 'd',
                _ => char.ToLowerInvariant(ch)
            };

            if (char.IsLetterOrDigit(mapped))
            {
                sb.Append(mapped);
            }
        }

        return sb.ToString();
    }

    private static ParsedSpreadsheet ParseXlsx(byte[] fileBytes)
    {
        using var ms = new MemoryStream(fileBytes, writable: false);
        using var workbook = new XLWorkbook(ms);
        var worksheet = workbook.Worksheets.FirstOrDefault()
            ?? throw new InvalidDataException("Workbook contains no worksheets.");

        var firstRow = worksheet.FirstRowUsed();
        if (firstRow is null)
        {
            return new ParsedSpreadsheet(Array.Empty<string>(), Array.Empty<ParsedSpreadsheetRow>());
        }

        var lastCol = worksheet.LastColumnUsed()?.ColumnNumber() ?? 0;
        var lastRow = worksheet.LastRowUsed()?.RowNumber() ?? 0;
        if (lastCol == 0 || lastRow == 0)
        {
            return new ParsedSpreadsheet(Array.Empty<string>(), Array.Empty<ParsedSpreadsheetRow>());
        }

        var headerColumns = new List<(int Col, string Name)>();
        var seenHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var col = 1; col <= lastCol; col++)
        {
            var headerText = FormatCellValue(worksheet.Cell(1, col).Value);
            if (string.IsNullOrWhiteSpace(headerText))
            {
                continue;
            }

            if (!seenHeaders.Add(headerText))
            {
                throw new InvalidDataException($"Duplicate column header '{headerText}'.");
            }

            headerColumns.Add((col, headerText));
        }

        if (headerColumns.Count == 0)
        {
            return new ParsedSpreadsheet(Array.Empty<string>(), Array.Empty<ParsedSpreadsheetRow>());
        }

        var rows = new List<ParsedSpreadsheetRow>();
        for (var r = 2; r <= lastRow; r++)
        {
            var cells = new Dictionary<string, string>(StringComparer.Ordinal);
            var hasValue = false;
            foreach (var (col, name) in headerColumns)
            {
                var cellValue = FormatCellValue(worksheet.Cell(r, col).Value);
                if (!string.IsNullOrWhiteSpace(cellValue))
                {
                    hasValue = true;
                }

                cells[name] = cellValue;
            }

            if (hasValue)
            {
                rows.Add(new ParsedSpreadsheetRow(r, cells));
            }
        }

        return new ParsedSpreadsheet(headerColumns.Select(h => h.Name).ToList(), rows);
    }

    private static string FormatCellValue(XLCellValue value)
    {
        if (value.IsBlank)
        {
            return string.Empty;
        }

        if (value.IsNumber)
        {
            return value.GetNumber().ToString(CultureInfo.InvariantCulture);
        }

        if (value.IsDateTime)
        {
            return value.GetDateTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (value.IsBoolean)
        {
            return value.GetBoolean() ? "true" : "false";
        }

        return value.ToString(CultureInfo.InvariantCulture).Trim();
    }

    private static ParsedSpreadsheet ParseCsv(byte[] fileBytes)
    {
        using var ms = new MemoryStream(fileBytes, writable: false);
        using var reader = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();
        var records = ReadCsvRecords(text);
        if (records.Count == 0)
        {
            return new ParsedSpreadsheet(Array.Empty<string>(), Array.Empty<ParsedSpreadsheetRow>());
        }

        var headerRecord = records[0];
        var headerColumns = new List<(int Index, string Name)>();
        var seenHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < headerRecord.Count; i++)
        {
            var headerText = headerRecord[i].Trim();
            if (string.IsNullOrWhiteSpace(headerText))
            {
                continue;
            }

            if (!seenHeaders.Add(headerText))
            {
                throw new InvalidDataException($"Duplicate column header '{headerText}'.");
            }

            headerColumns.Add((i, headerText));
        }

        if (headerColumns.Count == 0)
        {
            return new ParsedSpreadsheet(Array.Empty<string>(), Array.Empty<ParsedSpreadsheetRow>());
        }

        var rows = new List<ParsedSpreadsheetRow>();
        for (var r = 1; r < records.Count; r++)
        {
            var record = records[r];
            var cells = new Dictionary<string, string>(StringComparer.Ordinal);
            var hasValue = false;

            foreach (var (index, name) in headerColumns)
            {
                var cellValue = index < record.Count ? record[index].Trim() : string.Empty;
                if (!string.IsNullOrWhiteSpace(cellValue))
                {
                    hasValue = true;
                }

                cells[name] = cellValue;
            }

            if (hasValue)
            {
                rows.Add(new ParsedSpreadsheetRow(r + 1, cells));
            }
        }

        return new ParsedSpreadsheet(headerColumns.Select(h => h.Name).ToList(), rows);
    }

    private static List<List<string>> ReadCsvRecords(string text)
    {
        var records = new List<List<string>>();
        var currentRecord = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];

            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(ch);
                }

                continue;
            }

            if (ch == '"' && field.Length == 0)
            {
                inQuotes = true;
            }
            else if (ch == ',')
            {
                currentRecord.Add(field.ToString());
                field.Clear();
            }
            else if (ch is '\r' or '\n')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                currentRecord.Add(field.ToString());
                field.Clear();
                if (currentRecord.Any(c => !string.IsNullOrWhiteSpace(c)))
                {
                    records.Add(currentRecord);
                }

                currentRecord = [];
            }
            else
            {
                field.Append(ch);
            }
        }

        if (inQuotes)
        {
            throw new InvalidDataException("Unterminated quoted field in CSV file.");
        }

        if (field.Length > 0 || currentRecord.Count > 0)
        {
            currentRecord.Add(field.ToString());
            if (currentRecord.Any(c => !string.IsNullOrWhiteSpace(c)))
            {
                records.Add(currentRecord);
            }
        }

        return records;
    }
}
