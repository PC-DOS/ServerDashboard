using System.Text.Json.Serialization;

namespace ServerDashboard.Configuration;

/// <summary>Config.cfg 的根对象。</summary>
public sealed class DashboardConfig
{
    public int Port { get; set; } = 5245;
    public string Title { get; set; } = "运维看板";
    public string Icon { get; set; } = "Icons/controlpanel.png";
    public string FavIcon { get; set; } = string.Empty;
    public string? Notification { get; set; }
    public int TrafficControl { get; set; }
    public double FileUploadSizeLimitGB { get; set; } = 5.0;
    public List<MaintenanceToolConfig> MaintenanceTools { get; set; } = new();
}

/// <summary>运维工具定义。</summary>
public sealed class MaintenanceToolConfig
{
    public string Name { get; set; } = "未命名工具";
    public string Icon { get; set; } = "Icons/controlpanel.png";

    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool IsAdminOnly { get; set; }

    public int TrafficControlOverride { get; set; }

    public List<WidgetConfig> Widgets { get; set; } = new();

    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool IsInjectionCheckBypassed { get; set; }

    public List<string> Commands { get; set; } = new();
    public string ResultPromptType { get; set; } = "IsSuccess";
}

/// <summary>工具弹窗中的控件。</summary>
public sealed class WidgetConfig
{
    public string Type { get; set; } = "TextBlock";
    public string Text { get; set; } = string.Empty;
    public string? ResultVar { get; set; }
}

/// <summary>接受 true/false、0/1、字符串形式布尔值的转换器。</summary>
public sealed class FlexibleBoolConverter : JsonConverter<bool>
{
    public override bool Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case System.Text.Json.JsonTokenType.True:
                return true;
            case System.Text.Json.JsonTokenType.False:
                return false;
            case System.Text.Json.JsonTokenType.Number:
                return reader.TryGetInt64(out long lNumber) && lNumber != 0;
            case System.Text.Json.JsonTokenType.String:
                string? sValue = reader.GetString();
                return sValue is not null &&
                       (sValue.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                        sValue.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                        sValue.Equals("on", StringComparison.OrdinalIgnoreCase) ||
                        sValue == "1");
            case System.Text.Json.JsonTokenType.Null:
                return false;
            default:
                reader.Skip();
                return false;
        }
    }

    public override void Write(System.Text.Json.Utf8JsonWriter writer, bool value, System.Text.Json.JsonSerializerOptions options)
    {
        writer.WriteBooleanValue(value);
    }
}
