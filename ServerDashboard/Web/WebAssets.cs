using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace ServerDashboard.Web;

/// <summary>内嵌的 Web 静态资源（HTML/CSS/JS）；发布时无需额外文件。</summary>
public sealed class WebAssets
{
    private const string ResourcePrefix = "ServerDashboard.WebAssets.";

    private readonly Dictionary<string, (byte[] Bytes, string ContentType, string ETag)> dictAssets =
        new(StringComparer.OrdinalIgnoreCase);

    public WebAssets()
    {
        Assembly oAssembly = typeof(WebAssets).Assembly;
        foreach (string sResourceName in oAssembly.GetManifestResourceNames())
        {
            if (!sResourceName.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            string sFileName = sResourceName[ResourcePrefix.Length..];
            string sPublicPath = sFileName switch
            {
                "index.html" => "/",
                _ => "/" + sFileName
            };

            string sContentType = sFileName switch
            {
                "index.html" => "text/html; charset=utf-8",
                "app.css" => "text/css; charset=utf-8",
                "app.js" => "text/javascript; charset=utf-8",
                _ => "application/octet-stream"
            };

            try
            {
                using Stream? oStream = oAssembly.GetManifestResourceStream(sResourceName);
                if (oStream == null)
                {
                    continue;
                }

                using MemoryStream oMemory = new();
                oStream.CopyTo(oMemory);
                byte[] arrBytes = oMemory.ToArray();
                string sETag = "\"" + Convert.ToHexString(SHA256.HashData(arrBytes))[..24] + "\"";
                dictAssets[sPublicPath] = (arrBytes, sContentType, sETag);
                if (sFileName == "index.html")
                {
                    dictAssets["/index.html"] = (arrBytes, sContentType, sETag);
                }
            }
            catch
            {
                // 忽略损坏资源。
            }
        }
    }

    public bool TryGet(string sPath, out byte[] arrBytes, out string sContentType, out string sETag)
    {
        string sKey = string.IsNullOrEmpty(sPath) ? "/" : sPath;
        if (dictAssets.TryGetValue(sKey, out (byte[] Bytes, string ContentType, string ETag) oAsset))
        {
            arrBytes = oAsset.Bytes;
            sContentType = oAsset.ContentType;
            sETag = oAsset.ETag;
            return true;
        }

        arrBytes = Array.Empty<byte>();
        sContentType = "text/plain; charset=utf-8";
        sETag = string.Empty;
        return false;
    }
}
