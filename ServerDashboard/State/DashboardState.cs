namespace ServerDashboard.State;

/// <summary>保存最近 10 分钟的采样点，供 Web 端绘制历史折线图。</summary>
public sealed class DashboardState
{
    public const int MaxSamples = 300;

    private readonly object oLock = new();
    private readonly List<MetricSample> lstSamples = new();

    public void AddSample(MetricSample oSample)
    {
        lock (oLock)
        {
            lstSamples.Add(oSample);
            if (lstSamples.Count > MaxSamples)
            {
                lstSamples.RemoveRange(0, lstSamples.Count - MaxSamples);
            }
        }
    }

    public void LoadSamples(IEnumerable<MetricSample> lstLoadedSamples)
    {
        lock (oLock)
        {
            lstSamples.Clear();
            lstSamples.AddRange(lstLoadedSamples
                .Where(o => o.Timestamp != default)
                .OrderBy(o => o.Timestamp)
                .TakeLast(MaxSamples));
        }
    }

    public List<MetricSample> GetSamples()
    {
        lock (oLock)
        {
            return new List<MetricSample>(lstSamples);
        }
    }

    public MetricSample? GetLatestSample()
    {
        lock (oLock)
        {
            return lstSamples.Count == 0 ? null : lstSamples[^1];
        }
    }
}
