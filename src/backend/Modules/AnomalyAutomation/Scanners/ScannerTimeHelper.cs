using System.Globalization;
using System.Text.Json;
using SmeAssistant.Modules.AnomalyAutomation.Services;

namespace SmeAssistant.Modules.AnomalyAutomation.Scanners;

internal static class ScannerTimeHelper
{
    public static TimeZoneInfo ResolveTimeZone(string? timezoneId)
    {
        if (string.IsNullOrWhiteSpace(timezoneId))
        {
            return TimeZoneInfo.Utc;
        }

        var trimmed = timezoneId.Trim();
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(trimmed);
        }
        catch (TimeZoneNotFoundException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(trimmed, out var windowsId))
            {
                try
                {
                    return TimeZoneInfo.FindSystemTimeZoneById(windowsId);
                }
                catch (TimeZoneNotFoundException)
                {
                    // Fall through to UTC
                }
            }
        }
        catch (InvalidTimeZoneException)
        {
            // Fall through to UTC
        }

        return TimeZoneInfo.Utc;
    }

    public static DateOnly GetLocalDate(DateTimeOffset utcNow, string? timezoneId)
    {
        var tz = ResolveTimeZone(timezoneId);
        var local = TimeZoneInfo.ConvertTime(utcNow, tz);
        return DateOnly.FromDateTime(local.DateTime);
    }

    public static string FormatIsoWeekToken(DateOnly date)
    {
        var dt = date.ToDateTime(TimeOnly.MinValue);
        var isoYear = ISOWeek.GetYear(dt);
        var isoWeek = ISOWeek.GetWeekOfYear(dt);
        return $"{isoYear:D4}-W{isoWeek:D2}";
    }

    public static IReadOnlyList<string> SplitRoles(string? rolesCsv)
        => string.IsNullOrWhiteSpace(rolesCsv)
            ? []
            : rolesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static decimal ReadConfigDecimal(string? configJson, string propertyName, decimal fallback)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return fallback;
        }

        try
        {
            using var doc = JsonDocument.Parse(configJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                ProposalPayloadHelper.TryGetDecimalProperty(doc.RootElement, out var value, propertyName))
            {
                return value;
            }
        }
        catch (JsonException)
        {
            // Ignore malformed config JSON and use fallback.
        }

        return fallback;
    }

    public static int ReadConfigInt(string? configJson, string propertyName, int fallback)
    {
        var dec = ReadConfigDecimal(configJson, propertyName, fallback);
        return (int)Math.Round(dec, MidpointRounding.AwayFromZero);
    }
}
