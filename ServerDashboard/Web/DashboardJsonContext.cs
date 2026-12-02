using System.Text.Json;
using System.Text.Json.Serialization;
using ServerDashboard.Configuration;
using ServerDashboard.Devices;
using ServerDashboard.Disks;
using ServerDashboard.Files;
using ServerDashboard.Logging;
using ServerDashboard.Monitoring;
using ServerDashboard.Network;
using ServerDashboard.Processes;
using ServerDashboard.State;
using ServerDashboard.Users;

namespace ServerDashboard.Web;

public sealed class ChartPointDto
{
    public long T { get; set; }
    public double? V { get; set; }
}

public sealed class NetworkPointDto
{
    public long T { get; set; }
    public double Rx { get; set; }
    public double Tx { get; set; }
}

public sealed class HostDto
{
    public string HostName { get; set; } = string.Empty;
    public string OsName { get; set; } = string.Empty;
    public string Kernel { get; set; } = string.Empty;
    public string Architecture { get; set; } = string.Empty;
    public double UptimeSeconds { get; set; }
    public bool IsElevated { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public int ProcessId { get; set; }
}

public sealed class CpuDto
{
    public double UsagePercent { get; set; }
    public double? TemperatureC { get; set; }
    public string Model { get; set; } = string.Empty;
    public int PhysicalCores { get; set; }
    public int LogicalCores { get; set; }
    public double? BaseFrequencyMHz { get; set; }
    public string BaseFrequencyText { get; set; } = "—";
    public List<ChartPointDto> History { get; set; } = new();
    public List<ChartPointDto> TemperatureHistory { get; set; } = new();
}

public sealed class MemoryDto
{
    public ulong TotalBytes { get; set; }
    public ulong UsedBytes { get; set; }
    public ulong AvailableBytes { get; set; }
    public ulong SwapTotalBytes { get; set; }
    public ulong SwapUsedBytes { get; set; }
    public double UsagePercent { get; set; }
    public List<ChartPointDto> History { get; set; } = new();
}

public sealed class GpuDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Vendor { get; set; } = string.Empty;
    public string DriverVersion { get; set; } = string.Empty;
    public string BusId { get; set; } = string.Empty;
    public ulong TotalVramBytes { get; set; }
    public ulong UsedVramBytes { get; set; }
    public double? UtilizationPercent { get; set; }
    public double? VramUsagePercent { get; set; }
    public double? TemperatureC { get; set; }
    public List<ChartPointDto> UsageHistory { get; set; } = new();
    public List<ChartPointDto> VramHistory { get; set; } = new();
    public List<ChartPointDto> TemperatureHistory { get; set; } = new();
}

public sealed class GpuHistoryDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public List<ChartPointDto> Usage { get; set; } = new();
    public List<ChartPointDto> Vram { get; set; } = new();
    public List<ChartPointDto> Temperature { get; set; } = new();
}

public sealed class HistoryDto
{
    public string Range { get; set; } = "10m";
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public int ResolutionSeconds { get; set; }
    public List<ChartPointDto> Cpu { get; set; } = new();
    public List<ChartPointDto> CpuTemperature { get; set; } = new();
    public List<ChartPointDto> Memory { get; set; } = new();
    public List<NetworkPointDto> Network { get; set; } = new();
    public List<GpuHistoryDto> Gpus { get; set; } = new();
}

public sealed class NetworkDto
{
    public double RxBytesPerSec { get; set; }
    public double TxBytesPerSec { get; set; }
    public List<NetworkPointDto> History { get; set; } = new();
}

public sealed class ConfigSummaryDto
{
    public string Title { get; set; } = string.Empty;
    public string IconUrl { get; set; } = string.Empty;
    public string FavIconUrl { get; set; } = string.Empty;
    public string? Notification { get; set; }
    public int TrafficControl { get; set; }
    public double FileUploadSizeLimitGB { get; set; }
    public int Port { get; set; }
    public DateTimeOffset ReloadedAt { get; set; }
    public int Version { get; set; }
    public int ReloadIntervalSeconds { get; set; }
}

public sealed class OverviewDto
{
    public DateTimeOffset ServerTime { get; set; }
    public bool AdminMode { get; set; }
    public HostDto Host { get; set; } = new();
    public CpuDto Cpu { get; set; } = new();
    public MemoryDto Memory { get; set; } = new();
    public List<GpuDto> Gpus { get; set; } = new();
    public NetworkDto Network { get; set; } = new();
    public ConfigSummaryDto Config { get; set; } = new();
    public double SampleIntervalSeconds { get; set; } = 2;
}

public sealed class WidgetDto
{
    public string Type { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string? ResultVar { get; set; }
}

public sealed class ToolDto
{
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public string IconUrl { get; set; } = string.Empty;
    public string PromptType { get; set; } = "IsSuccess";
    public bool IsAdminOnly { get; set; }
    public List<WidgetDto> Widgets { get; set; } = new();
}

public sealed class ToolsDto
{
    public List<ToolDto> Tools { get; set; } = new();
    public DateTimeOffset ReloadedAt { get; set; }
    public int Version { get; set; }
}

public sealed class ExecuteRequest
{
    public Dictionary<string, string>? Variables { get; set; }
}

public sealed class CommandStepDto
{
    public string Command { get; set; } = string.Empty;
    public int ExitCode { get; set; }
    public string Output { get; set; } = string.Empty;
    public bool TimedOut { get; set; }
}

public sealed class ExecuteResponse
{
    public bool Success { get; set; }
    public string PromptType { get; set; } = "IsSuccess";
    public string Message { get; set; } = string.Empty;
    public List<CommandStepDto> Steps { get; set; } = new();
}

public sealed class MountRequest
{
    public string Device { get; set; } = string.Empty;
    public string? MountName { get; set; }
}

public sealed class AdminLoginRequest
{
    public string Password { get; set; } = string.Empty;
}

public sealed class AdminLoginResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public bool AdminMode { get; set; }
}

public sealed class SimpleResultDto
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? Detail { get; set; }
    public string? MountPoint { get; set; }
}

public sealed class ErrorDto
{
    public string Error { get; set; } = string.Empty;
    public string? Detail { get; set; }
}

public sealed class HealthDto
{
    public string Status { get; set; } = "ok";
    public string Version { get; set; } = string.Empty;
    public DateTimeOffset ServerTime { get; set; }
    public double UptimeSeconds { get; set; }
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNameCaseInsensitive = true,
    AllowTrailingCommas = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(DashboardConfig))]
[JsonSerializable(typeof(OverviewDto))]
[JsonSerializable(typeof(HistoryDto))]
[JsonSerializable(typeof(ToolsDto))]
[JsonSerializable(typeof(ExecuteRequest))]
[JsonSerializable(typeof(ExecuteResponse))]
[JsonSerializable(typeof(MountRequest))]
[JsonSerializable(typeof(AdminLoginRequest))]
[JsonSerializable(typeof(AdminLoginResponse))]
[JsonSerializable(typeof(SimpleResultDto))]
[JsonSerializable(typeof(ErrorDto))]
[JsonSerializable(typeof(HealthDto))]
[JsonSerializable(typeof(DiskSnapshot))]
[JsonSerializable(typeof(DiskDetailRequest))]
[JsonSerializable(typeof(DiskDetailSnapshot))]
[JsonSerializable(typeof(DiskUsageSnapshot))]
[JsonSerializable(typeof(ProcessListResponse))]
[JsonSerializable(typeof(ProcessKillRequest))]
[JsonSerializable(typeof(ProcessKillResponse))]
[JsonSerializable(typeof(ConnectionListResponse))]
[JsonSerializable(typeof(FileMonitorStore))]
[JsonSerializable(typeof(FileMonitorListResponse))]
[JsonSerializable(typeof(FileMonitorDetailResponse))]
[JsonSerializable(typeof(FileMonitorRequest))]
[JsonSerializable(typeof(DeviceListResponse))]
[JsonSerializable(typeof(UserManagementResponse))]
[JsonSerializable(typeof(UserMutationRequest))]
[JsonSerializable(typeof(GroupMutationRequest))]
[JsonSerializable(typeof(FileListResponse))]
[JsonSerializable(typeof(FilePermissionRequest))]
[JsonSerializable(typeof(FileDeleteRequest))]
[JsonSerializable(typeof(FileMkdirRequest))]
[JsonSerializable(typeof(FileOperationRequest))]
[JsonSerializable(typeof(FileArchiveRequest))]
[JsonSerializable(typeof(FileExtractRequest))]
[JsonSerializable(typeof(FileTaskListResponse))]
[JsonSerializable(typeof(FileTaskInfo))]
[JsonSerializable(typeof(LogFile))]
[JsonSerializable(typeof(PersistedHistoryFile))]
internal partial class DashboardJsonContext : JsonSerializerContext
{
}
