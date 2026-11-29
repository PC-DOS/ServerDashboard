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
