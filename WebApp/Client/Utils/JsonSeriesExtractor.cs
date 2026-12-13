using System.Text.Json;

namespace Client.Utils;

public static class JsonSeriesExtractor
{
    private static readonly string[] ArrayKeys = ["data", "observations", "values", "series", "prices", "history", "results"];
    private static readonly string[] LabelKeys = ["date", "timestamp", "time", "period", "year", "label", "name"];
    private static readonly string[] ValueKeys = ["value", "close", "price", "rate", "amount", "y", "c"];

    public static (List<string> Labels, List<double> Values) Extract(JsonElement root)
    {
        var labels = new List<string>();
        var values = new List<double>();

        JsonElement? array = root.ValueKind == JsonValueKind.Array ? root : FindArray(root);
        if (array is null) return (labels, values);

        int idx = 0;
        foreach (var item in array.Value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var num))
            {
                labels.Add($"#{++idx}");
                values.Add(num);
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                if (TryGetNumeric(item, out var val))
                {
                    labels.Add(GetLabel(item, ++idx));
                    values.Add(val);
                }
            }
        }

        return (labels, values);
    }

    private static JsonElement? FindArray(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        foreach (var key in ArrayKeys)
        {
            if (obj.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Array)
                return prop;
        }
        return null;
    }

    private static string GetLabel(JsonElement item, int fallbackIdx)
    {
        foreach (var key in LabelKeys)
        {
            if (item.TryGetProperty(key, out var prop))
                return prop.ToString();
        }
        return $"#{fallbackIdx}";
    }

    private static bool TryGetNumeric(JsonElement item, out double value)
    {
        foreach (var key in ValueKeys)
        {
            if (item.TryGetProperty(key, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out value))
                    return true;
                if (prop.ValueKind == JsonValueKind.String && double.TryParse(prop.GetString(), out value))
                    return true;
            }
        }
        value = 0;
        return false;
    }
}
