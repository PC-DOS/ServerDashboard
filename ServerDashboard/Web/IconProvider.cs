using System.Reflection;

namespace ServerDashboard.Web;

/// <summary>
/// 图标解析：优先读取程序目录 Icons/FavIcons 下的自定义文件，其次读取内嵌图标，最后回退到 controlpanel.png。
/// 只允许访问 Icons 与 FavIcons 两个子目录，防止通过图标接口读取任意文件。
/// </summary>
public sealed class IconProvider
{
    private const string IconResourcePrefix = "ServerDashboard.Assets.Icons.";
    private const string FavIconResourcePrefix = "ServerDashboard.Assets.FavIcons.";
    private const string FallbackFileName = "controlpanel.png";

    private readonly string sIconsDirectory;
    private readonly string sFavIconsDirectory;
    private readonly Dictionary<string, byte[]> dictEmbeddedIcons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]> dictEmbeddedFavIcons = new(StringComparer.OrdinalIgnoreCase);

    public IconProvider(string sIconsDirectory, string sFavIconsDirectory)
    {
        this.sIconsDirectory = sIconsDirectory;
        this.sFavIconsDirectory = sFavIconsDirectory;
        LoadEmbeddedIcons();
    }

    private void LoadEmbeddedIcons()
    {
        Assembly oAssembly = typeof(IconProvider).Assembly;
        foreach (string sResourceName in oAssembly.GetManifestResourceNames())
        {
            Dictionary<string, byte[]>? dictTarget = null;
            string sPrefix = string.Empty;
            if (sResourceName.StartsWith(IconResourcePrefix, StringComparison.Ordinal))
            {
                dictTarget = dictEmbeddedIcons;
                sPrefix = IconResourcePrefix;
            }
            else if (sResourceName.StartsWith(FavIconResourcePrefix, StringComparison.Ordinal))
            {
                dictTarget = dictEmbeddedFavIcons;
                sPrefix = FavIconResourcePrefix;
            }

            if (dictTarget == null)
            {
                continue;
            }

            string sFileName = sResourceName[sPrefix.Length..];
            if (!IsAllowedExtension(Path.GetExtension(sFileName)))
            {
                continue;
            }

            try
            {
                using Stream? oStream = oAssembly.GetManifestResourceStream(sResourceName);
                if (oStream == null)
                {
                    continue;
                }

                using MemoryStream oMemory = new();
                oStream.CopyTo(oMemory);
                dictTarget[sFileName] = oMemory.ToArray();
            }
            catch
            {
                // 忽略损坏的内嵌资源。
            }
        }
    }

    public string GetIconUrl(string? sConfigPath)
    {
        string sPath = string.IsNullOrWhiteSpace(sConfigPath) ? FallbackFileName : sConfigPath.Trim();
        return "/api/icon?path=" + Uri.EscapeDataString(sPath);
    }

    public bool TryGetIcon(string? sConfigPath, out byte[] arrBytes, out string sContentType, out string sResolvedName)
    {
        arrBytes = Array.Empty<byte>();
        sContentType = "image/png";
        sResolvedName = FallbackFileName;

        if (TryReadDiskIcon(sConfigPath, out arrBytes, out sContentType, out sResolvedName))
        {
            return true;
        }

        string sNormalizedPath = (sConfigPath ?? string.Empty).Replace('\\', '/').TrimStart('/');
        string sFileName = Path.GetFileName(sNormalizedPath);
        if (!string.IsNullOrWhiteSpace(sFileName))
        {
            Dictionary<string, byte[]> dictEmbedded = sNormalizedPath.StartsWith("FavIcons/", StringComparison.OrdinalIgnoreCase)
                ? dictEmbeddedFavIcons
                : dictEmbeddedIcons;

            if (dictEmbedded.TryGetValue(sFileName, out byte[]? arrEmbedded))
            {
                arrBytes = arrEmbedded;
                sContentType = GetContentType(sFileName);
                sResolvedName = sFileName;
                return true;
            }
        }

        if (dictEmbeddedIcons.TryGetValue(FallbackFileName, out byte[]? arrFallback))
        {
            arrBytes = arrFallback;
            sContentType = "image/png";
            sResolvedName = FallbackFileName;
            return true;
        }

        return false;
    }

    private bool TryReadDiskIcon(string? sConfigPath, out byte[] arrBytes, out string sContentType, out string sResolvedName)
    {
        arrBytes = Array.Empty<byte>();
        sContentType = "image/png";
        sResolvedName = string.Empty;

        if (string.IsNullOrWhiteSpace(sConfigPath))
        {
            return false;
        }

        string sRelative = sConfigPath.Trim().Replace('\\', '/').TrimStart('/');
        if (sRelative.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        string sRoot;
        string sSubPath;
        if (sRelative.StartsWith("FavIcons/", StringComparison.OrdinalIgnoreCase))
        {
            sRoot = sFavIconsDirectory;
            sSubPath = sRelative["FavIcons/".Length..];
        }
        else if (sRelative.StartsWith("Icons/", StringComparison.OrdinalIgnoreCase))
        {
            sRoot = sIconsDirectory;
            sSubPath = sRelative["Icons/".Length..];
        }
        else
        {
            sRoot = sIconsDirectory;
            sSubPath = sRelative;
        }

        sSubPath = sSubPath.TrimStart('/');
        if (string.IsNullOrWhiteSpace(sSubPath) || !Directory.Exists(sRoot))
        {
            return false;
        }

        string sFileName = Path.GetFileName(sSubPath);
        if (string.IsNullOrWhiteSpace(sFileName) || !IsAllowedExtension(Path.GetExtension(sFileName)))
        {
            return false;
        }

        try
        {
            string sCombined = Path.Combine(sRoot, sSubPath.Replace('/', Path.DirectorySeparatorChar));
            string sFullPath = Path.GetFullPath(sCombined);
            string sRootFull = Path.GetFullPath(sRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!sFullPath.StartsWith(sRootFull, StringComparison.OrdinalIgnoreCase) || !File.Exists(sFullPath))
            {
                return false;
            }

            FileAttributes oAttributes = File.GetAttributes(sFullPath);
            if ((oAttributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            arrBytes = File.ReadAllBytes(sFullPath);
            sContentType = GetContentType(sFileName);
            sResolvedName = sFileName;
            return arrBytes.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsAllowedExtension(string sExtension)
    {
        return sExtension.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".ico";
    }

    private static string GetContentType(string sFileName)
    {
        return Path.GetExtension(sFileName).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".ico" => "image/x-icon",
            _ => "image/png"
        };
    }
}
