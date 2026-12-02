using System.Collections.Concurrent;

namespace ServerDashboard.Files;

public sealed class FileTaskInfo
{
    public string Id { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Status { get; set; } = "queued";
    public string Message { get; set; } = string.Empty;
    public double Progress { get; set; }
    public long BytesDone { get; set; }
    public long BytesTotal { get; set; }
    public int ItemsDone { get; set; }
    public int ItemsTotal { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public bool CanCancel { get; set; }
}

public sealed class FileTaskListResponse
{
    public DateTimeOffset RefreshedAt { get; set; }
    public List<FileTaskInfo> Tasks { get; set; } = new();
}

public sealed class FileTaskProgress
{
    public double? Progress { get; set; }
    public long? BytesDone { get; set; }
    public long? BytesTotal { get; set; }
    public int? ItemsDone { get; set; }
    public int? ItemsTotal { get; set; }
    public string? Message { get; set; }
}

/// <summary>
/// 文件操作后台任务队列。任务在入队时已经通过管理员鉴权，执行期间不再依赖 Cookie 会话，
/// 因此管理员会话中途失效不会导致已开始的文件任务失败。
/// </summary>
public sealed class FileTaskQueueService : IDisposable
{
    private const int MaxConcurrentTasks = 2;
    private readonly object oLock = new();
    private readonly List<TaskEntry> lstTasks = new();
    private readonly HashSet<string> setActiveStaging = new(StringComparer.OrdinalIgnoreCase);
    private int iRunning;
    private bool bDisposed;

    public string CreateStagingDirectory(string sTaskId)
    {
        string sRoot = Path.Combine(ServerDashboard.AppPaths.DataDirectory, "task-staging");
        Directory.CreateDirectory(sRoot);
        string sPath = Path.Combine(sRoot, sTaskId);
        if (Directory.Exists(sPath))
        {
            Directory.Delete(sPath, recursive: true);
        }

        Directory.CreateDirectory(sPath);
        lock (oLock)
        {
            setActiveStaging.Add(sPath);
        }

        return sPath;
    }

    public void ReleaseStaging(string sPath)
    {
        lock (oLock)
        {
            setActiveStaging.Remove(sPath);
        }

        TryDeleteDirectory(sPath);
    }

    /// <summary>清理已结束任务关联的暂存目录，以及没有活动任务关联的残留目录。</summary>
    public int CleanupStaging()
    {
        string sRoot = Path.Combine(ServerDashboard.AppPaths.DataDirectory, "task-staging");
        if (!Directory.Exists(sRoot))
        {
            return 0;
        }

        int iRemoved = 0;
        foreach (string sDirectory in Directory.EnumerateDirectories(sRoot))
        {
            bool bDelete;
            lock (oLock)
            {
                if (setActiveStaging.Contains(sDirectory))
                {
                    continue;
                }

                string sTaskId = Path.GetFileName(sDirectory);
                TaskEntry? oEntry = lstTasks.FirstOrDefault(o => o.Id == sTaskId);
                bDelete = oEntry == null || oEntry.Status is "completed" or "failed" or "cancelled";
            }

            if (bDelete)
            {
                TryDeleteDirectory(sDirectory);
                iRemoved++;
            }
        }

        return iRemoved;
    }

    public string Enqueue(
        string sKind,
        string sTitle,
        Func<CancellationToken, IProgress<FileTaskProgress>, Task<string>> oOperation,
        Action? oOnCancelled = null,
        string? sTaskId = null)
    {
        TaskEntry oEntry;
        lock (oLock)
        {
            string sId = string.IsNullOrWhiteSpace(sTaskId) ? Guid.NewGuid().ToString("N") : sTaskId;
            if (lstTasks.Any(o => o.Id == sId))
            {
                sId = Guid.NewGuid().ToString("N");
            }

            oEntry = new TaskEntry
            {
                Id = sId,
                Kind = sKind,
                Title = sTitle,
                Status = "queued",
                CreatedAt = DateTimeOffset.Now,
                Cancellation = new CancellationTokenSource(),
                Operation = oOperation,
                OnCancelled = oOnCancelled
            };
            lstTasks.Add(oEntry);
            TryStartLocked();
        }

        return oEntry.Id;
    }

    public FileTaskListResponse Get()
    {
        lock (oLock)
        {
            return new FileTaskListResponse
            {
                RefreshedAt = DateTimeOffset.Now,
                Tasks = lstTasks.Select(o => new FileTaskInfo
                {
                    Id = o.Id,
                    Kind = o.Kind,
                    Title = o.Title,
                    Status = o.Status,
                    Message = o.Message,
                    Progress = Math.Clamp(o.Progress, 0, 100),
                    BytesDone = o.BytesDone,
                    BytesTotal = o.BytesTotal,
                    ItemsDone = o.ItemsDone,
                    ItemsTotal = o.ItemsTotal,
                    CreatedAt = o.CreatedAt,
                    StartedAt = o.StartedAt,
                    FinishedAt = o.FinishedAt,
                    CanCancel = o.Status is "queued" or "running" or "cancelling"
                }).ToList()
            };
        }
    }

    public bool Cancel(string sId)
    {
        lock (oLock)
        {
            TaskEntry? oEntry = lstTasks.FirstOrDefault(o => o.Id == sId);
            if (oEntry == null || oEntry.Status is "completed" or "failed" or "cancelled")
            {
                return false;
            }

            if (oEntry.Status == "queued")
            {
                oEntry.Status = "cancelled";
                oEntry.Message = "已取消";
                oEntry.FinishedAt = DateTimeOffset.Now;
                InvokeCancelled(oEntry);
                return true;
            }

            oEntry.Status = "cancelling";
            oEntry.Message = "正在取消…";
            try
            {
                oEntry.Cancellation.Cancel();
            }
            catch
            {
                // ignored
            }

            return true;
        }
    }

    public int ClearCompleted()
    {
        lock (oLock)
        {
            return lstTasks.RemoveAll(o => o.Status is "completed" or "failed" or "cancelled");
        }
    }

    public int ClearAll()
    {
        lock (oLock)
        {
            int iCount = lstTasks.Count;
            foreach (TaskEntry oEntry in lstTasks)
            {
                if (oEntry.Status == "queued")
                {
                    InvokeCancelled(oEntry);
                }

                if (oEntry.Status is "queued" or "running" or "cancelling")
                {
                    try
                    {
                        oEntry.Cancellation.Cancel();
                    }
                    catch
                    {
                        // ignored
                    }
                }
            }

            lstTasks.Clear();
            return iCount;
        }
    }

    public void Dispose()
    {
        lock (oLock)
        {
            bDisposed = true;
            foreach (TaskEntry oEntry in lstTasks)
            {
                try
                {
                    oEntry.Cancellation.Cancel();
                }
                catch
                {
                    // ignored
                }
            }
        }
    }

    private static void TryDeleteDirectory(string sPath)
    {
        try
        {
            if (Directory.Exists(sPath))
            {
                Directory.Delete(sPath, recursive: true);
            }
        }
        catch
        {
            // ignored
        }
    }

    private static void InvokeCancelled(TaskEntry oEntry)
    {
        try
        {
            oEntry.OnCancelled?.Invoke();
        }
        catch
        {
            // ignored
        }
    }

    private void TryStartLocked()
    {
        while (!bDisposed && iRunning < MaxConcurrentTasks)
        {
            TaskEntry? oEntry = lstTasks.FirstOrDefault(o => o.Status == "queued");
            if (oEntry == null)
            {
                break;
            }

            oEntry.Status = "running";
            oEntry.StartedAt = DateTimeOffset.Now;
            oEntry.Message = "正在执行…";
            iRunning++;
            _ = Task.Run(() => RunAsync(oEntry));
        }
    }

    private async Task RunAsync(TaskEntry oEntry)
    {
        Progress<FileTaskProgress> oProgress = new(oUpdate => ApplyProgress(oEntry.Id, oUpdate));
        try
        {
            string sMessage = await oEntry.Operation(oEntry.Cancellation.Token, oProgress).ConfigureAwait(false);
            lock (oLock)
            {
                if (oEntry.Status == "cancelling" || oEntry.Cancellation.IsCancellationRequested)
                {
                    oEntry.Status = "cancelled";
                    oEntry.Message = "已取消";
                }
                else
                {
                    oEntry.Status = "completed";
                    oEntry.Progress = 100;
                    oEntry.Message = string.IsNullOrWhiteSpace(sMessage) ? "已完成" : sMessage;
                }

                oEntry.FinishedAt = DateTimeOffset.Now;
            }
        }
        catch (OperationCanceledException)
        {
            lock (oLock)
            {
                oEntry.Status = "cancelled";
                oEntry.Message = "已取消";
                oEntry.FinishedAt = DateTimeOffset.Now;
            }
        }
        catch (Exception oException)
        {
            lock (oLock)
            {
                oEntry.Status = "failed";
                oEntry.Message = oException.Message;
                oEntry.FinishedAt = DateTimeOffset.Now;
            }
        }
        finally
        {
            lock (oLock)
            {
                iRunning = Math.Max(0, iRunning - 1);
                TryStartLocked();
            }
        }
    }

    private void ApplyProgress(string sId, FileTaskProgress oUpdate)
    {
        lock (oLock)
        {
            TaskEntry? oEntry = lstTasks.FirstOrDefault(o => o.Id == sId);
            if (oEntry == null)
            {
                return;
            }

            if (oUpdate.Progress is double dProgress)
            {
                oEntry.Progress = dProgress;
            }

            if (oUpdate.BytesDone is long lBytesDone)
            {
                oEntry.BytesDone = lBytesDone;
            }

            if (oUpdate.BytesTotal is long lBytesTotal)
            {
                oEntry.BytesTotal = lBytesTotal;
            }

            if (oUpdate.ItemsDone is int iItemsDone)
            {
                oEntry.ItemsDone = iItemsDone;
            }

            if (oUpdate.ItemsTotal is int iItemsTotal)
            {
                oEntry.ItemsTotal = iItemsTotal;
            }

            if (!string.IsNullOrWhiteSpace(oUpdate.Message))
            {
                oEntry.Message = oUpdate.Message;
            }
        }
    }

    private sealed class TaskEntry
    {
        public string Id { get; init; } = string.Empty;
        public string Kind { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Status { get; set; } = "queued";
        public string Message { get; set; } = string.Empty;
        public double Progress { get; set; }
        public long BytesDone { get; set; }
        public long BytesTotal { get; set; }
        public int ItemsDone { get; set; }
        public int ItemsTotal { get; set; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset? StartedAt { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }
        public CancellationTokenSource Cancellation { get; init; } = new();
        public Func<CancellationToken, IProgress<FileTaskProgress>, Task<string>> Operation { get; init; } = null!;
        public Action? OnCancelled { get; init; }
    }
}
