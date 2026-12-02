using System.ComponentModel;
using System.Text.Json;
using Microsoft.SemanticKernel;
using SmeAssistant.Modules.AiAgent.Contracts;

namespace SmeAssistant.Modules.AiAgent.Plugins;

/// <summary>
/// Semantic Kernel plugin that validates and emits structured ECharts-ready chart specifications.
/// </summary>
public sealed class BuildChartSpecPlugin
{
    public static readonly IReadOnlySet<string> AllowedChartTypes =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "line",
            "bar",
            "stacked_bar",
            "pie",
            "area",
            "kpi"
        };

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly AgentTurnCollector? _collector;

    public BuildChartSpecPlugin(AgentTurnCollector? collector = null)
    {
        _collector = collector;
    }

    [KernelFunction("build_chart_spec")]
    [Description("Tạo cấu hình biểu đồ trực quan từ dữ liệu đã truy vấn (chỉ dùng chartType: line, bar, stacked_bar, pie, area, kpi).")]
    public string BuildChartSpec(
        [Description("Loại biểu đồ: line | bar | stacked_bar | pie | area | kpi")] string chartType,
        [Description("Tiêu đề biểu đồ tiếng Việt")] string title,
        [Description("Danh sách nhãn trục X")] IReadOnlyList<string> xAxis,
        [Description("Danh sách chuỗi dữ liệu, mỗi chuỗi có name và mảng data có độ dài bằng xAxis")] IReadOnlyList<ChartSeriesItem> series,
        [Description("Định dạng đơn vị hiển thị (ví dụ: VND, %, đơn vị)")] string? unitFormat = null)
    {
        if (string.IsNullOrWhiteSpace(chartType) || !AllowedChartTypes.Contains(chartType.Trim()))
        {
            return ValidationError($"chartType '{chartType}' không hợp lệ. Chỉ chấp nhận: line, bar, stacked_bar, pie, area, kpi.");
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            return ValidationError("Tiêu đề biểu đồ (title) không được để trống.");
        }

        if (xAxis is null || xAxis.Count == 0)
        {
            return ValidationError("xAxis phải có ít nhất 1 phần tử.");
        }

        if (series is null || series.Count == 0)
        {
            return ValidationError("series phải có ít nhất 1 chuỗi dữ liệu.");
        }

        foreach (var item in series)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Name))
            {
                return ValidationError("Mỗi phần tử trong series phải có tên (name) hợp lệ.");
            }

            if (item.Data is null || item.Data.Count != xAxis.Count)
            {
                return ValidationError($"Chuỗi '{item.Name}' có độ dài data ({item.Data?.Count ?? 0}) không khớp với xAxis ({xAxis.Count}).");
            }

            if (item.Data.Any(v => double.IsNaN(v) || double.IsInfinity(v)))
            {
                return ValidationError($"Chuỗi '{item.Name}' chứa giá trị số không hợp lệ (NaN/Infinity).");
            }
        }

        var normalizedChartType = chartType.Trim().ToLowerInvariant();
        var spec = new ChartSpecPayload(
            normalizedChartType,
            title.Trim(),
            xAxis.ToList(),
            series.Select(s => new ChartSeriesItem(s.Name.Trim(), s.Data.ToList())).ToList(),
            string.IsNullOrWhiteSpace(unitFormat) ? null : unitFormat.Trim());

        _collector?.SetChartSpec(spec);

        return JsonSerializer.Serialize(new
        {
            isValid = true,
            chartType = spec.ChartType,
            title = spec.Title,
            seriesCount = spec.Series.Count,
            pointCount = spec.XAxis.Count
        }, JsonOptions);
    }

    private static string ValidationError(string message)
        => JsonSerializer.Serialize(new
        {
            isValid = false,
            error = message
        }, JsonOptions);
}
