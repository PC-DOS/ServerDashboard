namespace ServerDashboard.Disks;

/// <summary>已挂载的卷/分区。</summary>
public sealed class MountedVolume
{
    public string Name { get; set; } = string.Empty;
    public string MountPoint { get; set; } = string.Empty;
    public string Device { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string FsType { get; set; } = string.Empty;
    public string DriveType { get; set; } = string.Empty;
    public ulong TotalBytes { get; set; }
    public ulong FreeBytes { get; set; }
    public ulong UsedBytes { get; set; }
    public double UsagePercent { get; set; }
    public bool IsRemovable { get; set; }
}

/// <summary>Linux 下未挂载但可挂载的设备。</summary>
public sealed class UnmountedDevice
{
    public string Device { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string FsType { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Transport { get; set; } = string.Empty;
    public ulong SizeBytes { get; set; }
}

/// <summary>磁盘管理页面的完整快照。</summary>
public sealed class DiskSnapshot
{
    public DateTimeOffset RefreshedAt { get; set; }
    public bool IsLinux { get; set; }
    public bool IsElevated { get; set; }
    public bool IsSupported { get; set; } = true;
    public string? Note { get; set; }
    public List<MountedVolume> Volumes { get; set; } = new();
    public List<UnmountedDevice> UnmountedDevices { get; set; } = new();
}

/// <summary>磁盘详情请求。</summary>
public sealed class DiskDetailRequest
{
    public string Device { get; set; } = string.Empty;
    public string MountPoint { get; set; } = string.Empty;
}

/// <summary>磁盘基础信息与 SMART 信息。</summary>
public sealed class DiskDetailSnapshot
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public MountedVolume Volume { get; set; } = new();
    public string DevicePath { get; set; } = string.Empty;
    public string PhysicalDevice { get; set; } = string.Empty;
    public DiskSmartInfo Smart { get; set; } = new();
}

/// <summary>SMART 数据；无法读取时 Available/Supported 为 false。</summary>
public sealed class DiskSmartInfo
{
    public bool Supported { get; set; }
    public bool Available { get; set; }
    public string Health { get; set; } = "未知";
    public string SerialNumber { get; set; } = string.Empty;
    public string FirmwareVersion { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string MediaType { get; set; } = string.Empty;
    public string BusType { get; set; } = string.Empty;
    public double? TemperatureC { get; set; }
    public double? PowerOnHours { get; set; }
    public double? WearPercent { get; set; }
    public long? ReadErrors { get; set; }
    public long? WriteErrors { get; set; }
    public string Message { get; set; } = string.Empty;
    public List<DiskSmartAttribute> Attributes { get; set; } = new();
}

public sealed class DiskSmartAttribute
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public double? Value { get; set; }
    public double? Worst { get; set; }
    public double? Threshold { get; set; }
    public string Raw { get; set; } = string.Empty;
    public string WhenFailed { get; set; } = string.Empty;
}
